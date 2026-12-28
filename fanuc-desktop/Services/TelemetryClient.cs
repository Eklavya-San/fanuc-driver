using System.Net.WebSockets;
using System.Text;
using FanucStudio.Contracts.Models;
using FanucStudio.Contracts.Serialization;

namespace FanucStudio.Desktop.Services;

public sealed class TelemetryClient : IAsyncDisposable
{
    private readonly Action<IpcEnvelope> _onEnvelope;
    private ClientWebSocket? _socket;
    private CancellationTokenSource? _receiveCts;
    private Task? _receiveTask;
    private bool _disposed;

    public bool IsConnected => _socket?.State == WebSocketState.Open;

    public event EventHandler<(bool Connected, string? Error)>? ConnectionStateChanged;

    public TelemetryClient(TelemetryStore store)
        : this(store.Ingest)
    {
    }

    public TelemetryClient(Action<IpcEnvelope> onEnvelope)
    {
        _onEnvelope = onEnvelope ?? throw new ArgumentNullException(nameof(onEnvelope));
    }

    public async Task ConnectAsync(int port, string bearerToken, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), port, "Port must be between 1 and 65535.");
        if (string.IsNullOrWhiteSpace(bearerToken))
            throw new ArgumentException("Bearer token must not be empty.", nameof(bearerToken));

        await DisconnectAsync().ConfigureAwait(false);

        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", $"Bearer {bearerToken}");

        try
        {
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws"), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ws.Dispose();
            ConnectionStateChanged?.Invoke(this, (false, ex.Message));
            throw;
        }

        var cts = new CancellationTokenSource();
        _socket = ws;
        _receiveCts = cts;
        ConnectionStateChanged?.Invoke(this, (true, null));
        _receiveTask = Task.Run(() => ReceiveLoopAsync(ws, cts.Token), CancellationToken.None);
    }

    public async Task DisconnectAsync()
    {
        var cts = _receiveCts;
        var ws = _socket;
        var task = _receiveTask;

        _receiveCts = null;
        _socket = null;
        _receiveTask = null;

        if (cts is not null)
            cts.Cancel();

        if (ws is not null && ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "disconnect", closeCts.Token).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        if (task is not null)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        ws?.Dispose();
        cts?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        await DisconnectAsync().ConfigureAwait(false);
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[8192];
        string? disconnectError = null;

        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;

                do
                {
                    result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;

                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text || ms.Length == 0)
                    continue;

                var json = Encoding.UTF8.GetString(ms.ToArray());
                var envelope = IpcJson.Deserialize<IpcEnvelope>(json);
                if (envelope is not null)
                    _onEnvelope(envelope);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (WebSocketException ex)
        {
            disconnectError = ex.Message;
        }
        catch (Exception ex)
        {
            disconnectError = ex.Message;
        }
        finally
        {
            ConnectionStateChanged?.Invoke(this, (false, disconnectError));
        }
    }
}
