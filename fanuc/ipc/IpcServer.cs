using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using FanucStudio.Contracts.Models;
using FanucStudio.Contracts.Serialization;
using l99.driver.@base;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

// ReSharper disable once CheckNamespace
namespace l99.driver.fanuc.ipc;

public sealed class IpcServer : IAsyncDisposable
{
    private const int TelemetryQueueCapacity = 512;

    private readonly int _requestedPort;
    private readonly byte[] _expectedAuthBytes;
    private readonly bool _simulate;
    private readonly Action? _onShutdown;
    private readonly Stopwatch _uptime = Stopwatch.StartNew();
    private readonly ConcurrentDictionary<Guid, Channel<byte[]>> _telemetryClients = new();
    private readonly CancellationTokenSource _shutdownCts = new();

    private WebApplication? _app;
    private Task? _broadcasterTask;
    private int _started;
    private int _stopped;

    public int BoundPort { get; private set; }

    public IpcServer(
        int port,
        string bearerToken,
        bool simulate = false,
        Action? onShutdown = null)
    {
        if (port is < 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), port, "Port must be between 0 and 65535.");

        if (string.IsNullOrEmpty(bearerToken))
            throw new ArgumentException("Bearer token must not be empty.", nameof(bearerToken));

        _requestedPort = port;
        _expectedAuthBytes = Encoding.UTF8.GetBytes("Bearer " + bearerToken);
        _simulate = simulate;
        _onShutdown = onShutdown;
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("IpcServer has already been started.");

        var builder = WebApplication.CreateBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new[]
        {
            new KeyValuePair<string, string?>(WebHostDefaults.ServerUrlsKey, string.Empty)
        });
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IHostLifetime, NoopHostLifetime>();
        builder.Host.ConfigureHostOptions(o => o.ShutdownTimeout = TimeSpan.FromSeconds(3));
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, _requestedPort));

        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(15)
        });

        app.Use(async (context, next) =>
        {
            var authHeader = context.Request.Headers.Authorization;
            if (authHeader.Count != 1 || !IsAuthorized(authHeader[0]))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await next().ConfigureAwait(false);
        });

        app.MapGet("/health", HandleHealth);
        app.MapGet("/ws", HandleWebSocketAsync);
        app.MapPost("/shutdown", HandleShutdown);

        _app = app;

        try
        {
            await app.StartAsync(ct).ConfigureAwait(false);

            var addresses = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()?
                .Addresses;

            var address = addresses?.FirstOrDefault()
                ?? throw new InvalidOperationException("Kestrel did not report a bound loopback address.");

            BoundPort = new Uri(address).Port;
            _broadcasterTask = Task.Run(() => RunBroadcasterAsync(_shutdownCts.Token), CancellationToken.None);
        }
        catch
        {
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
            return;

        _shutdownCts.Cancel();

        foreach (var kvp in _telemetryClients)
        {
            kvp.Value.Writer.TryComplete();
        }
        _telemetryClients.Clear();

        if (_broadcasterTask is not null)
        {
            try
            {
                await _broadcasterTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            _broadcasterTask = null;
        }

        if (_app is not null)
        {
            try
            {
                await _app.StopAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                await _app.DisposeAsync().ConfigureAwait(false);
                _app = null;
            }
        }

        _shutdownCts.Dispose();
    }

    public ValueTask DisposeAsync() => new(StopAsync(CancellationToken.None));

    public static async Task<string?> ReadTokenFromStdinAsync(
        TextReader reader,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reader);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        string? line;
        try
        {
            var readTask = Task.Run(reader.ReadLine, CancellationToken.None);
            line = await readTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(line))
            return null;

        IpcTokenMessage? message;
        try
        {
            message = IpcJson.Deserialize<IpcTokenMessage>(line);
        }
        catch (JsonException)
        {
            return null;
        }

        if (message?.Token is not { Length: 64 } token)
            return null;

        foreach (var ch in token)
        {
            if (!char.IsAsciiHexDigit(ch))
                return null;
        }

        return token;
    }

    public static Task StartStdinEofMonitor(
        TextReader reader,
        Action onEof,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(onEof);

        return Task.Factory.StartNew(() =>
        {
            var buffer = new char[256];
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var read = reader.Read(buffer, 0, buffer.Length);
                    if (read == 0)
                        break;
                }
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }

            if (ct.IsCancellationRequested)
                return;

            try
            {
                onEof();
            }
            catch
            {
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private bool IsAuthorized(string? headerValue)
    {
        if (string.IsNullOrEmpty(headerValue))
            return false;

        var actualBytes = Encoding.UTF8.GetBytes(headerValue);
        return CryptographicOperations.FixedTimeEquals(actualBytes, _expectedAuthBytes);
    }

    private IResult HandleHealth()
    {
        var machines = MachineStatusRegistry.Snapshot()
            .Select(ToStatusDto)
            .ToArray();

        var response = new HealthResponse(
            Pid: Environment.ProcessId,
            Version: typeof(IpcServer).Assembly.GetName().Version?.ToString() ?? "0.0.0",
            Arch: IntPtr.Size == 8 ? "x64" : "x86",
            Simulate: _simulate,
            UptimeMs: _uptime.ElapsedMilliseconds,
            Machines: machines);

        return Results.Content(IpcJson.Serialize(response), "application/json", Encoding.UTF8);
    }

    private IResult HandleShutdown()
    {
        var callback = _onShutdown;
        if (callback is not null)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    callback();
                }
                catch
                {
                }
            });
        }

        return Results.Accepted();
    }

    private async Task RunBroadcasterAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var envelope in TelemetryTap.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (_telemetryClients.IsEmpty)
                    continue;

                byte[] payload;
                try
                {
                    payload = Encoding.UTF8.GetBytes(IpcJson.Serialize(envelope));
                }
                catch
                {
                    continue;
                }

                foreach (var kvp in _telemetryClients)
                {
                    kvp.Value.Writer.TryWrite(payload);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task HandleWebSocketAsync(HttpContext context)
    {
        if (_shutdownCts.IsCancellationRequested)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var connCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token, context.RequestAborted);

        var statusChannel = Channel.CreateUnbounded<MachineStatusEntry>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        void OnStatusChanged(MachineStatusEntry entry) => statusChannel.Writer.TryWrite(entry);

        var telemetryId = Guid.NewGuid();
        var telemetryChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(TelemetryQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        WebSocket? socket = null;
        Task? receiveTask = null;

        try
        {
            // Subscribe before AcceptWebSocketAsync (and before Snapshot) so clients never miss transitions or live telemetry after connect returns.
            MachineStatusRegistry.StatusChanged += OnStatusChanged;
            _telemetryClients[telemetryId] = telemetryChannel;

            if (_shutdownCts.IsCancellationRequested)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            var activeSocket = socket;

            receiveTask = Task.Run(async () =>
            {
                var buffer = new byte[256];
                try
                {
                    while (!connCts.IsCancellationRequested && activeSocket.State == WebSocketState.Open)
                    {
                        var result = await activeSocket.ReceiveAsync(buffer, connCts.Token).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close)
                            break;
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (WebSocketException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
                finally
                {
                    connCts.Cancel();
                }
            }, CancellationToken.None);

            var snapshot = MachineStatusRegistry.Snapshot();
            var sentSeq = new Dictionary<string, long>(StringComparer.Ordinal);

            foreach (var entry in snapshot)
            {
                var prev = sentSeq.GetValueOrDefault(entry.MachineId, 0);
                if (entry.Sequence > prev)
                    sentSeq[entry.MachineId] = entry.Sequence;

                await SendJsonFrameAsync(activeSocket, ToStatusEnvelope(entry), connCts.Token).ConfigureAwait(false);
            }

            while (statusChannel.Reader.TryRead(out var pending))
            {
                if (!ShouldSendStatus(sentSeq, pending))
                    continue;

                await SendJsonFrameAsync(activeSocket, ToStatusEnvelope(pending), connCts.Token).ConfigureAwait(false);
            }

            // Single outbound writer loop guarantees WebSocket.SendAsync is never invoked concurrently.
            Task<bool>? statusWait = null;
            Task<bool>? telemetryWait = null;

            while (!connCts.IsCancellationRequested && activeSocket.State == WebSocketState.Open)
            {
                var sentAny = false;

                while (statusChannel.Reader.TryRead(out var liveStatus))
                {
                    if (!ShouldSendStatus(sentSeq, liveStatus))
                        continue;

                    await SendJsonFrameAsync(activeSocket, ToStatusEnvelope(liveStatus), connCts.Token).ConfigureAwait(false);
                    sentAny = true;
                }

                if (telemetryChannel.Reader.TryRead(out var telemetryFrame))
                {
                    await SendBytesAsync(activeSocket, telemetryFrame, connCts.Token).ConfigureAwait(false);
                    sentAny = true;
                }

                if (sentAny)
                    continue;

                if (statusWait is null || statusWait.IsCompleted)
                    statusWait = statusChannel.Reader.WaitToReadAsync(connCts.Token).AsTask();

                if (telemetryWait is null || telemetryWait.IsCompleted)
                    telemetryWait = telemetryChannel.Reader.WaitToReadAsync(connCts.Token).AsTask();

                var completed = await Task.WhenAny(statusWait, telemetryWait).ConfigureAwait(false);
                if (!await completed.ConfigureAwait(false))
                    break;
            }
        }
        catch (OperationCanceledException) when (connCts.IsCancellationRequested)
        {
        }
        catch (WebSocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            MachineStatusRegistry.StatusChanged -= OnStatusChanged;
            _telemetryClients.TryRemove(telemetryId, out _);
            statusChannel.Writer.TryComplete();
            telemetryChannel.Writer.TryComplete();

            connCts.Cancel();
            if (receiveTask is not null)
            {
                try
                {
                    await receiveTask.ConfigureAwait(false);
                }
                catch
                {
                }
            }

            if (socket is not null)
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    try
                    {
                        using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closing", closeCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }

                socket.Dispose();
            }
        }
    }

    private static bool ShouldSendStatus(Dictionary<string, long> sentSeq, MachineStatusEntry entry)
    {
        var prev = sentSeq.GetValueOrDefault(entry.MachineId, 0);
        if (entry.Sequence <= prev)
            return false;

        sentSeq[entry.MachineId] = entry.Sequence;
        return true;
    }

    private static Task SendJsonFrameAsync(WebSocket socket, object payload, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(IpcJson.Serialize(payload));
        return SendBytesAsync(socket, bytes, ct);
    }

    private static Task SendBytesAsync(WebSocket socket, byte[] utf8Payload, CancellationToken ct) =>
        socket.SendAsync(new ArraySegment<byte>(utf8Payload), WebSocketMessageType.Text, endOfMessage: true, ct);

    private static MachineStatusDto ToStatusDto(MachineStatusEntry entry) => new(
        entry.MachineId,
        entry.State.ToString().ToLowerInvariant(),
        entry.Stage,
        entry.Error,
        entry.Sequence,
        entry.TimestampMs);

    private static IpcEnvelope ToStatusEnvelope(MachineStatusEntry entry) => new()
    {
        Kind = "status",
        MachineId = entry.MachineId,
        TimestampMs = entry.TimestampMs,
        Sequence = entry.Sequence,
        Status = entry.State.ToString().ToLowerInvariant(),
        Stage = entry.Stage,
        Error = entry.Error
    };

    private sealed class NoopHostLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
