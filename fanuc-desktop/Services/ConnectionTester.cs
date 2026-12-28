using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using FanucStudio.Contracts.Models;

namespace FanucStudio.Desktop.Services;

public sealed record ConnectionTestResult(bool Success, string Message, long LatencyMs);

public sealed class ConnectionTester
{
    public Task<ConnectionTestResult> TestTransportAsync(TransportConfig transport, CancellationToken ct = default) =>
        transport switch
        {
            NullTransportConfig => Task.FromResult(new ConnectionTestResult(true, "Null transport (local only) requires no network connection.", 0)),
            MqttTransportConfig mqtt => TestMqttAsync(mqtt.NetType, mqtt.Ip, mqtt.Port, ct: ct),
            SparkplugBTransportConfig spb => TestMqttAsync(spb.NetType, spb.Ip, spb.Port, ct: ct),
            InfluxLpTransportConfig influx => TestInfluxAsync(influx.Host, ct: ct),
            ShdrTransportConfig shdr => TestShdrPortBindAsync(shdr.Port, ct),
            _ => Task.FromResult(new ConnectionTestResult(false, $"Unsupported transport type '{transport.GetType().Name}'.", 0))
        };

    public async Task<ConnectionTestResult> TestFocasAsync(
        string host,
        int port,
        int timeoutSeconds = 3,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(host))
            return new ConnectionTestResult(false, "FOCAS host is required.", 0);

        if (port is < 1 or > 65535)
            return new ConnectionTestResult(false, "FOCAS port must be between 1 and 65535.", 0);

        return await ProbeTcpAsync("FOCAS", host, port, timeoutSeconds, ct).ConfigureAwait(false);
    }

    public async Task<ConnectionTestResult> TestMqttAsync(
        string netType,
        string host,
        int port,
        int timeoutSeconds = 5,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(host))
            return new ConnectionTestResult(false, "MQTT broker host is required.", 0);

        if (port is < 1 or > 65535)
            return new ConnectionTestResult(false, "MQTT broker port must be between 1 and 65535.", 0);

        if (string.Equals(netType, "ws", StringComparison.OrdinalIgnoreCase))
        {
            var sw = Stopwatch.StartNew();
            using var ws = new ClientWebSocket();
            ws.Options.AddSubProtocol("mqtt");
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 30)));

            try
            {
                var uriHost = IPAddress.TryParse(host, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                    ? $"[{host}]"
                    : host;
                await ws.ConnectAsync(new Uri($"ws://{uriHost}:{port}/mqtt"), timeoutCts.Token).ConfigureAwait(false);
                sw.Stop();
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "probe", CancellationToken.None).ConfigureAwait(false);
                return new ConnectionTestResult(true, $"MQTT WebSocket reachable at {host}:{port}.", sw.ElapsedMilliseconds);
            }
            catch (WebSocketException ex)
            {
                sw.Stop();
                // Fall back to raw TCP check so brokers mounted on a custom WS path are still diagnosed clearly.
                var tcp = await ProbeTcpAsync("MQTT WebSocket TCP", host, port, timeoutSeconds, ct).ConfigureAwait(false);
                return tcp.Success
                    ? new ConnectionTestResult(true, $"TCP reachable at {host}:{port}; WebSocket handshake returned: {ex.Message}", sw.ElapsedMilliseconds)
                    : new ConnectionTestResult(false, $"MQTT WebSocket connection failed: {ex.Message}", sw.ElapsedMilliseconds);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                sw.Stop();
                return new ConnectionTestResult(false, $"MQTT WebSocket probe timed out after {timeoutSeconds}s.", sw.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new ConnectionTestResult(false, $"MQTT WebSocket probe failed: {ex.Message}", sw.ElapsedMilliseconds);
            }
        }

        return await ProbeTcpAsync("MQTT broker", host, port, timeoutSeconds, ct).ConfigureAwait(false);
    }

    public async Task<ConnectionTestResult> TestInfluxAsync(
        string host,
        int timeoutSeconds = 5,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(host, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            return new ConnectionTestResult(false, "InfluxDB host must be a valid HTTP or HTTPS URI.", 0);
        }

        var healthUri = new Uri(baseUri.AbsoluteUri.TrimEnd('/') + "/health");
        using var http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 30))
        };

        var sw = Stopwatch.StartNew();
        try
        {
            using var resp = await http.GetAsync(healthUri, ct).ConfigureAwait(false);
            sw.Stop();
            return resp.IsSuccessStatusCode
                ? new ConnectionTestResult(true, $"InfluxDB /health responded {(int)resp.StatusCode} {resp.ReasonPhrase}.", sw.ElapsedMilliseconds)
                : new ConnectionTestResult(false, $"InfluxDB /health responded {(int)resp.StatusCode} {resp.ReasonPhrase}.", sw.ElapsedMilliseconds);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            return new ConnectionTestResult(false, $"InfluxDB /health timed out after {timeoutSeconds}s.", sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ConnectionTestResult(false, $"InfluxDB /health check failed: {ex.Message}", sw.ElapsedMilliseconds);
        }
    }

    public Task<ConnectionTestResult> TestShdrPortBindAsync(int port, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (port is < 1 or > 65535)
            return Task.FromResult(new ConnectionTestResult(false, "SHDR port must be between 1 and 65535.", 0));

        var sw = Stopwatch.StartNew();
        TcpListener? listener = null;
        try
        {
            listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            sw.Stop();
            return Task.FromResult(new ConnectionTestResult(true, $"SHDR local port {port} is available to bind.", sw.ElapsedMilliseconds));
        }
        catch (SocketException ex)
        {
            sw.Stop();
            return Task.FromResult(new ConnectionTestResult(false, $"SHDR port {port} could not be bound: {ex.Message}", sw.ElapsedMilliseconds));
        }
        finally
        {
            try
            {
                listener?.Stop();
            }
            catch
            {
            }
        }
    }

    private static async Task<ConnectionTestResult> ProbeTcpAsync(
        string label,
        string host,
        int port,
        int timeoutSeconds,
        CancellationToken ct)
    {
        using var client = new TcpClient();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 30)));

        var sw = Stopwatch.StartNew();
        try
        {
            await client.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            sw.Stop();
            return new ConnectionTestResult(true, $"{label} TCP connection succeeded ({host}:{port}).", sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            return new ConnectionTestResult(false, $"{label} TCP probe timed out after {timeoutSeconds}s ({host}:{port}).", sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ConnectionTestResult(false, $"{label} TCP connection failed ({host}:{port}): {ex.Message}", sw.ElapsedMilliseconds);
        }
    }
}
