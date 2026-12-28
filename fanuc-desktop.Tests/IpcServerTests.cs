using System.Collections.Concurrent;
using System.Dynamic;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FanucStudio.Contracts.Models;
using FanucStudio.Contracts.Serialization;
using l99.driver.@base;
using l99.driver.fanuc.ipc;
using Newtonsoft.Json.Linq;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace FanucStudio.Tests;

public class IpcServerTests : IDisposable
{
    private const string ValidToken = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string WrongToken = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    public IpcServerTests()
    {
        ResetState();
    }

    public void Dispose()
    {
        ResetState();
    }

    private static void ResetState()
    {
        TelemetryTap.IsEnabled = false;
        while (TelemetryTap.Reader.TryRead(out _))
        {
        }

        MachineStatusRegistry.Clear();
    }

    private static HttpClient CreateClient(int port, string? bearerToken = null)
    {
        var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        if (bearerToken is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        return client;
    }

    private static async Task<ClientWebSocket> ConnectWebSocketAsync(int port, string bearerToken, CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", $"Bearer {bearerToken}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws"), ct);
        return ws;
    }

    private static async Task<string?> ReceiveTextMessageAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var ms = new MemoryStream();

        while (true)
        {
            var result = await ws.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;

            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(ms.ToArray());
        }
    }

    private sealed class BlockingTextReader : TextReader
    {
        private readonly ManualResetEventSlim _release = new(false);

        public override string? ReadLine()
        {
            _release.Wait(TimeSpan.FromSeconds(5));
            return null;
        }

        protected override void Dispose(bool disposing)
        {
            _release.Set();
            _release.Dispose();
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task Missing_or_wrong_bearer_token_returns_401_on_all_endpoints()
    {
        await using var server = new IpcServer(0, ValidToken);
        await server.StartAsync();

        using var noAuth = CreateClient(server.BoundPort);
        using var wrongAuth = CreateClient(server.BoundPort, WrongToken);

        foreach (var client in new[] { noAuth, wrongAuth })
        {
            using var healthResp = await client.GetAsync("/health");
            Assert.Equal(HttpStatusCode.Unauthorized, healthResp.StatusCode);

            using var wsReq = new HttpRequestMessage(HttpMethod.Get, "/ws");
            wsReq.Headers.Connection.Add("Upgrade");
            wsReq.Headers.TryAddWithoutValidation("Upgrade", "websocket");
            wsReq.Headers.TryAddWithoutValidation("Sec-WebSocket-Version", "13");
            wsReq.Headers.TryAddWithoutValidation("Sec-WebSocket-Key", "dGhlIHNhbXBsZSBub25jZQ==");
            using var wsResp = await client.SendAsync(wsReq);
            Assert.Equal(HttpStatusCode.Unauthorized, wsResp.StatusCode);

            using var shutdownResp = await client.PostAsync("/shutdown", null);
            Assert.Equal(HttpStatusCode.Unauthorized, shutdownResp.StatusCode);
        }

        using var wsClient = new ClientWebSocket();
        if (wrongAuth.DefaultRequestHeaders.Authorization is { } authHeader)
            wsClient.Options.SetRequestHeader("Authorization", authHeader.ToString());
        await Assert.ThrowsAsync<WebSocketException>(() =>
            wsClient.ConnectAsync(new Uri($"ws://127.0.0.1:{server.BoundPort}/ws"), CancellationToken.None));
    }

    [Fact]
    public async Task Valid_bearer_token_returns_200_on_health_with_machine_status_dtos()
    {
        var e1 = MachineStatusRegistry.Set("Mill-01", MachineLifecycleState.Ok);
        var e2 = MachineStatusRegistry.Set("Lathe-02", MachineLifecycleState.Offline, "connect", "FOCAS rc=-16");

        await using var server = new IpcServer(0, ValidToken, simulate: true);
        await server.StartAsync();

        using var client = CreateClient(server.BoundPort, ValidToken);
        using var resp = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var body = await resp.Content.ReadAsStringAsync();
        var health = IpcJson.Deserialize<HealthResponse>(body);

        Assert.NotNull(health);
        Assert.Equal(Environment.ProcessId, health!.Pid);
        Assert.False(string.IsNullOrWhiteSpace(health.Version));
        Assert.False(string.IsNullOrWhiteSpace(health.Arch));
        Assert.True(health.Simulate);
        Assert.True(health.UptimeMs >= 0);

        Assert.Equal(2, health.Machines.Count);
        Assert.Equal("Lathe-02", health.Machines[0].MachineId);
        Assert.Equal("offline", health.Machines[0].Status);
        Assert.Equal("connect", health.Machines[0].Stage);
        Assert.Equal("FOCAS rc=-16", health.Machines[0].Error);
        Assert.Equal(e2.Sequence, health.Machines[0].Sequence);
        Assert.Equal(e2.TimestampMs, health.Machines[0].TimestampMs);

        Assert.Equal("Mill-01", health.Machines[1].MachineId);
        Assert.Equal("ok", health.Machines[1].Status);
        Assert.Null(health.Machines[1].Stage);
        Assert.Null(health.Machines[1].Error);
        Assert.Equal(e1.Sequence, health.Machines[1].Sequence);
        Assert.Equal(e1.TimestampMs, health.Machines[1].TimestampMs);
    }

    [Fact]
    public async Task Broadcaster_drains_telemetry_with_zero_clients_so_late_client_never_sees_old_items()
    {
        TelemetryTap.IsEnabled = true;

        await using var server = new IpcServer(0, ValidToken);
        await server.StartAsync();

        for (var i = 0; i < 100; i++)
        {
            TelemetryTap.PublishData("Mill-01", "state", 1, null, 1.0, new { seq = i, tag = "stale" });
        }

        await Task.Delay(200);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var ws = await ConnectWebSocketAsync(server.BoundPort, ValidToken, cts.Token);

        TelemetryTap.PublishData("Mill-01", "state", 1, null, 2.0, new { seq = 999, tag = "live" });

        var message = await ReceiveTextMessageAsync(ws, cts.Token);
        Assert.NotNull(message);

        var parsed = JObject.Parse(message!);
        Assert.Equal("data", parsed["kind"]?.Value<string>());
        Assert.Equal("live", parsed["data"]?["tag"]?.Value<string>());
        Assert.Equal(999, parsed["data"]?["seq"]?.Value<int>());
    }

    [Fact]
    public async Task WebSocket_subscribe_before_snapshot_delivers_latest_status_without_lost_or_duplicate_sequences()
    {
        MachineStatusRegistry.Set("Mill-01", MachineLifecycleState.Initializing, "boot");

        await using var server = new IpcServer(0, ValidToken);
        await server.StartAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        MachineStatusEntry? lastEntry = null;
        var writerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var writerTask = Task.Run(async () =>
        {
            writerStarted.SetResult();
            for (var i = 1; i <= 50; i++)
            {
                var state = i == 50 ? MachineLifecycleState.Ok : MachineLifecycleState.Initializing;
                var stage = i == 50 ? "ready" : $"step-{i}";
                lastEntry = MachineStatusRegistry.Set("Mill-01", state, stage);
                await Task.Yield();
            }
        }, cts.Token);

        await writerStarted.Task;
        using var ws = await ConnectWebSocketAsync(server.BoundPort, ValidToken, cts.Token);
        await writerTask;

        var expectedSeq = lastEntry!.Sequence;
        var seenSeqByMachine = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        JObject? finalFrame = null;

        while (!cts.IsCancellationRequested)
        {
            var message = await ReceiveTextMessageAsync(ws, cts.Token);
            Assert.NotNull(message);

            var parsed = JObject.Parse(message!);
            if (parsed["kind"]?.Value<string>() != "status")
                continue;

            var machineId = parsed["machineId"]!.Value<string>()!;
            var sequence = parsed["sequence"]!.Value<long>();

            if (seenSeqByMachine.TryGetValue(machineId, out var prevSeq))
            {
                Assert.True(sequence > prevSeq, $"Expected strictly increasing sequence for {machineId}, got {sequence} after {prevSeq}");
            }

            seenSeqByMachine[machineId] = sequence;
            if (machineId == "Mill-01" && sequence == expectedSeq)
            {
                finalFrame = parsed;
                break;
            }
        }

        Assert.NotNull(finalFrame);
        Assert.Equal("ok", finalFrame!["status"]?.Value<string>());
        Assert.Equal("ready", finalFrame["stage"]?.Value<string>());
    }

    [Fact]
    public async Task Nan_float_payload_serializes_as_strict_json_null_over_websocket()
    {
        TelemetryTap.IsEnabled = true;

        await using var server = new IpcServer(0, ValidToken);
        await server.StartAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var ws = await ConnectWebSocketAsync(server.BoundPort, ValidToken, cts.Token);

        dynamic payload = new ExpandoObject();
        payload.nanVal = double.NaN;
        payload.infVal = double.PositiveInfinity;
        payload.negInfFloat = float.NegativeInfinity;
        payload.ok = 12.5;

        TelemetryTap.PublishData("Mill-01", "macro", 1, "100", 3.0, payload);

        var message = await ReceiveTextMessageAsync(ws, cts.Token);
        Assert.NotNull(message);

        using var doc = JsonDocument.Parse(message!);
        Assert.Equal("data", doc.RootElement.GetProperty("kind").GetString());
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal(JsonValueKind.Null, data.GetProperty("nanVal").ValueKind);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("infVal").ValueKind);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("negInfFloat").ValueKind);
        Assert.Equal(12.5, data.GetProperty("ok").GetDouble());
    }

    [Fact]
    public async Task ReadTokenFromStdinAsync_parses_valid_64_hex_token_and_rejects_invalid_or_missing_input()
    {
        var lower = ValidToken;
        var upper = ValidToken.ToUpperInvariant();

        using (var reader = new StringReader($"{{\"token\":\"{lower}\"}}\n"))
        {
            Assert.Equal(lower, await IpcServer.ReadTokenFromStdinAsync(reader, TimeSpan.FromSeconds(2)));
        }

        using (var reader = new StringReader($"{{\"token\":\"{upper}\"}}\n"))
        {
            Assert.Equal(upper, await IpcServer.ReadTokenFromStdinAsync(reader, TimeSpan.FromSeconds(2)));
        }

        var invalidInputs = new[]
        {
            "",
            "   \n",
            "not json\n",
            "{}\n",
            "{\"token\":null}\n",
            $"{{\"token\":\"{lower[..63]}\"}}\n",
            $"{{\"token\":\"{lower}0\"}}\n",
            $"{{\"token\":\"{lower[..63]}g\"}}\n",
            $"{{\"token\":\"{lower}\"}} trailing\n"
        };

        foreach (var invalid in invalidInputs)
        {
            using var reader = new StringReader(invalid);
            Assert.Null(await IpcServer.ReadTokenFromStdinAsync(reader, TimeSpan.FromSeconds(2)));
        }

        using (var blocking = new BlockingTextReader())
        {
            Assert.Null(await IpcServer.ReadTokenFromStdinAsync(blocking, TimeSpan.FromMilliseconds(150)));
        }
    }

    [Fact]
    public async Task Shutdown_endpoint_returns_202_and_invokes_callback()
    {
        var callbackInvoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new IpcServer(0, ValidToken, onShutdown: () => callbackInvoked.TrySetResult());
        await server.StartAsync();

        using var client = CreateClient(server.BoundPort, ValidToken);
        using var resp = await client.PostAsync("/shutdown", null);

        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
        await callbackInvoked.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void IpcOptions_parses_flags_and_validates_port()
    {
        var defaults = IpcOptions.Parse(Array.Empty<string>());
        Assert.Null(defaults.ConfigDir);
        Assert.Null(defaults.IpcPort);
        Assert.False(defaults.Simulate);
        Assert.False(defaults.IpcEnabled);

        var parsed = IpcOptions.Parse(new[] { "--config-dir", "/tmp/cfg", "--ipc-port", "0", "--simulate", "--nlog", "nlog.config" });
        Assert.Equal("/tmp/cfg", parsed.ConfigDir);
        Assert.Equal(0, parsed.IpcPort);
        Assert.True(parsed.Simulate);
        Assert.True(parsed.IpcEnabled);

        var eqParsed = IpcOptions.Parse(new[] { "--config-dir=/tmp/cfg2", "--ipc-port=5050" });
        Assert.Equal("/tmp/cfg2", eqParsed.ConfigDir);
        Assert.Equal(5050, eqParsed.IpcPort);
        Assert.True(eqParsed.IpcEnabled);

        Assert.Throws<ArgumentException>(() => IpcOptions.Parse(new[] { "--ipc-port", "-1" }));
        Assert.Throws<ArgumentException>(() => IpcOptions.Parse(new[] { "--ipc-port", "70000" }));
        Assert.Throws<ArgumentException>(() => IpcOptions.Parse(new[] { "--ipc-port", "abc" }));
        Assert.Throws<ArgumentException>(() => IpcOptions.Parse(new[] { "--ipc-port" }));
        Assert.Throws<ArgumentException>(() => IpcOptions.Parse(new[] { "--config-dir" }));
    }

    [Fact]
    public async Task Kestrel_ignores_external_endpoint_env_vars_and_binds_loopback_only()
    {
        int externalPort;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            externalPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        const string endpointKey = "ASPNETCORE_Kestrel__Endpoints__Http__Url";
        const string urlsKey = "ASPNETCORE_URLS";
        var prevEndpoint = Environment.GetEnvironmentVariable(endpointKey);
        var prevUrls = Environment.GetEnvironmentVariable(urlsKey);

        Environment.SetEnvironmentVariable(endpointKey, $"http://0.0.0.0:{externalPort}");
        Environment.SetEnvironmentVariable(urlsKey, $"http://0.0.0.0:{externalPort}");

        try
        {
            await using var server = new IpcServer(0, ValidToken);
            await server.StartAsync();

            Assert.NotEqual(externalPort, server.BoundPort);

            using var loopbackClient = CreateClient(server.BoundPort, ValidToken);
            using var healthResp = await loopbackClient.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);

            using var externalClient = CreateClient(externalPort, ValidToken);
            await Assert.ThrowsAsync<HttpRequestException>(() => externalClient.GetAsync("/health"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(endpointKey, prevEndpoint);
            Environment.SetEnvironmentVariable(urlsKey, prevUrls);
        }
    }
}
