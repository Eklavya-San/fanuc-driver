using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FanucStudio.Contracts.Models;
using FanucStudio.Contracts.Serialization;
using Xunit;

namespace FanucStudio.Tests;

public class SidecarSimulateIntegrationTests
{
    private const string TestToken = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task Empty_machines_stays_alive_serves_health_hides_token_from_args_and_shuts_down_cleanly()
    {
        using var tempDir = new TempConfigDir();
        tempDir.WriteFile("config.system.yml", string.Empty);
        tempDir.WriteFile("config.user.yml", string.Empty);
        tempDir.WriteFile("config.machines.yml", "machines: []\n");

        using var sidecar = await SidecarHandle.StartAsync(tempDir.Path, TestToken);

        Assert.DoesNotContain(TestToken, sidecar.CommandLineArgs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(TestToken, await sidecar.ReadOsCommandLineAsync(), StringComparison.OrdinalIgnoreCase);

        await Task.Delay(TimeSpan.FromSeconds(1.1));
        Assert.False(sidecar.Process.HasExited, $"Sidecar exited early with code {(sidecar.Process.HasExited ? sidecar.Process.ExitCode : -1)}. Stderr: {sidecar.Stderr}");

        using var client = sidecar.CreateHttpClient(TestToken);
        using var healthResp = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);

        var health = IpcJson.Deserialize<HealthResponse>(await healthResp.Content.ReadAsStringAsync());
        Assert.NotNull(health);
        Assert.True(health!.Simulate);
        Assert.Empty(health.Machines);

        var exitCode = await sidecar.ShutdownAsync(client);
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task Configured_machine_emits_only_configured_veneers_with_exact_shapes_and_sweep_end()
    {
        using var tempDir = new TempConfigDir();
        tempDir.WriteFile("config.system.yml", string.Empty);
        tempDir.WriteFile("config.user.yml", string.Empty);
        tempDir.WriteFile("config.machines.yml", """
            machines:
              - id: SimMill-01
                enabled: !!bool true
                type: l99.driver.fanuc.FanucMachine, fanuc
                strategy: l99.driver.fanuc.strategies.FanucMultiStrategy, fanuc
                handler: l99.driver.fanuc.handlers.FanucOne, fanuc
                transport: l99.driver.fanuc.transports.Null, fanuc
                l99.driver.fanuc.FanucMachine, fanuc:
                  sweep_ms: !!int 100
                  net:
                    ip: 127.0.0.1
                    port: !!int 8193
                    timeout_s: !!int 3
                l99.driver.fanuc.strategies.FanucMultiStrategy, fanuc:
                  stay_connected: !!bool true
                  collectors:
                    - l99.driver.fanuc.collectors.MachineInfo, fanuc
                    - l99.driver.fanuc.collectors.StateData, fanuc
                    - l99.driver.fanuc.collectors.ProductionData, fanuc
                    - l99.driver.fanuc.collectors.ToolData, fanuc
                    - l99.driver.fanuc.collectors.GCodeData, fanuc
                    - l99.driver.fanuc.collectors.AxisData, fanuc
                    - l99.driver.fanuc.collectors.SpindleData, fanuc
                    - l99.driver.fanuc.collectors.Macro, fanuc
                    - l99.driver.fanuc.collectors.Pmc, fanuc
                l99.driver.fanuc.handlers.FanucOne, fanuc:
                  iso8601: !!bool false
                  change_only: !!bool false
                  skip_internal: !!bool true
                l99.driver.fanuc.transports.Null, fanuc:
                  enabled: !!bool true
                l99.driver.fanuc.collectors.Macro, fanuc:
                  map:
                    - id: macro_100
                      path: 1
                      address: !!int 100
                    - id: macro_730
                      path: "%"
                      address: !!int 730
                    - id: macro_path2_only
                      path: 2
                      address: !!int 999
                l99.driver.fanuc.collectors.Pmc, fanuc:
                  map:
                    - id: last_cycle_time
                      address: R0050
                      type: word
                    - id: run_status_running_tracking
                      address: D0000.0
                      type: bit
            """);

        using var sidecar = await SidecarHandle.StartAsync(tempDir.Path, TestToken);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var ws = await sidecar.ConnectWebSocketAsync(TestToken, cts.Token);

        var expectedVeneers = new HashSet<string>(StringComparer.Ordinal)
        {
            VeneerNames.Machine,
            VeneerNames.State,
            VeneerNames.Production,
            VeneerNames.Tool,
            VeneerNames.GCode,
            VeneerNames.Axis,
            VeneerNames.Spindle,
            VeneerNames.Macro,
            VeneerNames.Pmc,
            VeneerNames.FocasPerf
        };

        var seenVeneers = new HashSet<string>(StringComparer.Ordinal);
        var payloads = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        JsonElement? sweepFrame = null;

        while (sweepFrame is null || !expectedVeneers.IsSubsetOf(seenVeneers))
        {
            var raw = await sidecar.ReceiveTextMessageAsync(ws, cts.Token);
            Assert.NotNull(raw);

            using var doc = JsonDocument.Parse(raw!);
            var root = doc.RootElement.Clone();
            var kind = root.GetProperty("kind").GetString();
            var machineId = root.GetProperty("machineId").GetString();
            Assert.Equal("SimMill-01", machineId);

            if (kind == "sweep")
            {
                sweepFrame = root;
            }
            else if (kind == "data")
            {
                var veneer = root.GetProperty("veneer").GetString()!;
                seenVeneers.Add(veneer);
                payloads[veneer] = root.GetProperty("data").Clone();
            }
        }

        // Wait one more sweep cycle to ensure no unconfigured veneers sneak in on later sweeps.
        var extraRaw = await sidecar.ReceiveTextMessageAsync(ws, cts.Token);
        Assert.NotNull(extraRaw);
        using (var extraDoc = JsonDocument.Parse(extraRaw!))
        {
            if (extraDoc.RootElement.GetProperty("kind").GetString() == "data")
                seenVeneers.Add(extraDoc.RootElement.GetProperty("veneer").GetString()!);
        }

        Assert.DoesNotContain(VeneerNames.Alarms, seenVeneers);
        Assert.DoesNotContain(VeneerNames.Messages, seenVeneers);
        Assert.Equal(expectedVeneers, seenVeneers);

        Assert.True(sweepFrame!.Value.GetProperty("online").GetBoolean());
        Assert.True(sweepFrame.Value.GetProperty("healthy").GetBoolean());

        // machine (SysInfo.cs)
        var machine = payloads[VeneerNames.Machine];
        Assert.True(machine.TryGetProperty("model", out _));
        Assert.True(machine.TryGetProperty("cnc_type", out _));
        Assert.True(machine.TryGetProperty("mt_type", out _));
        Assert.True(machine.TryGetProperty("series", out _));
        Assert.True(machine.TryGetProperty("version", out _));
        Assert.True(machine.TryGetProperty("axes", out _));
        Assert.True(machine.TryGetProperty("focas_support", out _));

        // state (StateData.cs)
        var state = payloads[VeneerNames.State];
        Assert.True(state.TryGetProperty("mode", out _));
        Assert.True(state.TryGetProperty("execution", out _));
        Assert.True(state.TryGetProperty("emergency", out _));
        Assert.True(state.TryGetProperty("alarm", out _));
        Assert.True(state.GetProperty("timers").TryGetProperty("poweron_min", out _));
        Assert.True(state.GetProperty("timers").TryGetProperty("operating_min", out _));
        Assert.True(state.GetProperty("timers").TryGetProperty("cutting_min", out _));
        Assert.True(state.GetProperty("override").TryGetProperty("feed", out _));
        Assert.True(state.GetProperty("override").TryGetProperty("rapid", out _));
        Assert.True(state.GetProperty("override").TryGetProperty("spindle", out _));
        Assert.True(state.GetProperty("modal").TryGetProperty("m1", out _));
        Assert.True(state.GetProperty("modal").TryGetProperty("t", out _));

        // production (ProductionData.cs)
        var production = payloads[VeneerNames.Production];
        Assert.True(production.GetProperty("program").GetProperty("executing").TryGetProperty("name", out _));
        Assert.True(production.GetProperty("program").GetProperty("current").TryGetProperty("number", out _));
        Assert.True(production.GetProperty("program").GetProperty("selected").TryGetProperty("number", out _));
        Assert.True(production.GetProperty("pieces").TryGetProperty("produced", out _));
        Assert.True(production.GetProperty("pieces").TryGetProperty("produced_life", out _));
        Assert.True(production.GetProperty("pieces").TryGetProperty("remaining", out _));
        Assert.True(production.GetProperty("timers").TryGetProperty("cycle_time_ms", out _));

        // tool (ToolData.cs)
        var tool = payloads[VeneerNames.Tool];
        Assert.True(tool.TryGetProperty("tool", out _));
        Assert.True(tool.TryGetProperty("group", out _));

        // gcode (GCodeBlocks.cs)
        var gcode = payloads[VeneerNames.GCode];
        var blocks = gcode.GetProperty("blocks");
        Assert.Equal(JsonValueKind.Array, blocks.ValueKind);
        Assert.True(blocks.GetArrayLength() > 0);
        Assert.True(blocks[0].TryGetProperty("blockNumber", out _));
        Assert.True(blocks[0].TryGetProperty("blockText", out _));

        // axis (AxisData.cs)
        var axis = payloads[VeneerNames.Axis];
        Assert.True(axis.TryGetProperty("number", out _));
        Assert.True(axis.TryGetProperty("name", out _));
        Assert.True(axis.TryGetProperty("feed", out _));
        Assert.True(axis.TryGetProperty("load", out _));
        Assert.True(axis.TryGetProperty("servo_temp", out _));
        Assert.True(axis.TryGetProperty("coder_temp", out _));
        Assert.True(axis.TryGetProperty("power", out _));
        Assert.True(axis.GetProperty("alarms").TryGetProperty("overtravel", out _));
        Assert.True(axis.GetProperty("alarms").TryGetProperty("overheat", out _));
        Assert.True(axis.GetProperty("position").TryGetProperty("absolute", out _));
        Assert.True(axis.GetProperty("position").TryGetProperty("machine", out _));
        Assert.True(axis.GetProperty("position").TryGetProperty("relative", out _));
        Assert.True(axis.GetProperty("position").TryGetProperty("distance", out _));
        Assert.True(axis.TryGetProperty("motion", out _));

        // spindle (SpindleData.cs)
        var spindle = payloads[VeneerNames.Spindle];
        Assert.True(spindle.TryGetProperty("number", out _));
        Assert.True(spindle.TryGetProperty("name", out _));
        Assert.True(spindle.TryGetProperty("speed", out _));
        Assert.True(spindle.TryGetProperty("load", out _));
        Assert.True(spindle.TryGetProperty("maxrpm", out _));
        Assert.True(spindle.TryGetProperty("gearratio", out _));
        Assert.True(spindle.TryGetProperty("temperature", out _));
        Assert.True(spindle.TryGetProperty("power", out _));
        Assert.True(spindle.TryGetProperty("status_lnk", out _));
        Assert.True(spindle.TryGetProperty("error", out _));
        Assert.True(spindle.TryGetProperty("warning", out _));

        // macro (Macro.cs)
        var macro = payloads[VeneerNames.Macro];
        Assert.Equal(100, macro.GetProperty("macro_100").GetProperty("address").GetInt32());
        Assert.Equal(JsonValueKind.Number, macro.GetProperty("macro_100").GetProperty("value").ValueKind);
        Assert.Equal(730, macro.GetProperty("macro_730").GetProperty("address").GetInt32());
        Assert.Equal(JsonValueKind.Number, macro.GetProperty("macro_730").GetProperty("value").ValueKind);
        Assert.False(macro.TryGetProperty("macro_path2_only", out _));

        // pmc (Pmc.cs)
        var pmc = payloads[VeneerNames.Pmc];
        var pmcWord = pmc.GetProperty("last_cycle_time");
        Assert.Equal("R0050", pmcWord.GetProperty("address").GetString());
        Assert.Equal("word", pmcWord.GetProperty("type").GetString());
        Assert.Equal(JsonValueKind.Number, pmcWord.GetProperty("value").ValueKind);

        var pmcBit = pmc.GetProperty("run_status_running_tracking");
        Assert.Equal("D0000.0", pmcBit.GetProperty("address").GetString());
        Assert.Equal("bit", pmcBit.GetProperty("type").GetString());
        var bitValue = pmcBit.GetProperty("value").GetInt32();
        Assert.InRange(bitValue, 0, 1);

        // focas_perf (FocasPerf.cs)
        var perf = payloads[VeneerNames.FocasPerf];
        Assert.True(perf.TryGetProperty("sweep_ms", out _));
        var inv = perf.GetProperty("invocation");
        Assert.True(inv.TryGetProperty("count", out _));
        Assert.True(inv.TryGetProperty("max_method", out _));
        Assert.True(inv.TryGetProperty("max_ms", out _));
        Assert.True(inv.TryGetProperty("min_ms", out _));
        Assert.True(inv.TryGetProperty("avg_ms", out _));
        Assert.True(inv.TryGetProperty("sum_ms", out _));
        Assert.Equal(JsonValueKind.Array, inv.GetProperty("failed_methods").ValueKind);

        using var client = sidecar.CreateHttpClient(TestToken);
        Assert.Equal(0, await sidecar.ShutdownAsync(client));
    }

    [Fact]
    public async Task Invalid_sibling_machine_reports_failed_config_status_while_healthy_sibling_streams()
    {
        using var tempDir = new TempConfigDir();
        tempDir.WriteFile("config.system.yml", string.Empty);
        tempDir.WriteFile("config.user.yml", string.Empty);
        tempDir.WriteFile("config.machines.yml", """
            machines:
              - id: BadMill-01
                enabled: !!bool true
                type: l99.driver.fanuc.FanucMachine, fanuc
                strategy: l99.driver.fanuc.strategies.FanucMultiStrategy, fanuc
                handler: l99.driver.fanuc.handlers.FanucOne, fanuc
                transport: l99.driver.fanuc.transports.Null, fanuc
                l99.driver.fanuc.FanucMachine, fanuc:
                  sweep_ms: !!int 10
                  net:
                    ip: "not a valid host!"
                    port: !!int 8193
                    timeout_s: !!int 3
                l99.driver.fanuc.strategies.FanucMultiStrategy, fanuc:
                  stay_connected: !!bool true
                  collectors:
                    - l99.driver.fanuc.collectors.StateData, fanuc
                l99.driver.fanuc.handlers.FanucOne, fanuc:
                  iso8601: !!bool false
                  change_only: !!bool false
                  skip_internal: !!bool true
                l99.driver.fanuc.transports.Null, fanuc:
                  enabled: !!bool true

              - id: GoodMill-01
                enabled: !!bool true
                type: l99.driver.fanuc.FanucMachine, fanuc
                strategy: l99.driver.fanuc.strategies.FanucMultiStrategy, fanuc
                handler: l99.driver.fanuc.handlers.FanucOne, fanuc
                transport: l99.driver.fanuc.transports.Null, fanuc
                l99.driver.fanuc.FanucMachine, fanuc:
                  sweep_ms: !!int 100
                  net:
                    ip: 127.0.0.1
                    port: !!int 8193
                    timeout_s: !!int 3
                l99.driver.fanuc.strategies.FanucMultiStrategy, fanuc:
                  stay_connected: !!bool true
                  exclusions:
                    1: [ Y ]
                  collectors:
                    - l99.driver.fanuc.collectors.MachineInfo, fanuc
                    - l99.driver.fanuc.collectors.StateData, fanuc
                    - l99.driver.fanuc.collectors.AxisData, fanuc
                l99.driver.fanuc.handlers.FanucOne, fanuc:
                  iso8601: !!bool false
                  change_only: !!bool false
                  skip_internal: !!bool true
                l99.driver.fanuc.transports.Null, fanuc:
                  enabled: !!bool true
            """);

        using var sidecar = await SidecarHandle.StartAsync(tempDir.Path, TestToken);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var ws = await sidecar.ConnectWebSocketAsync(TestToken, cts.Token);

        JsonElement? badStatus = null;
        var goodOk = false;
        var goodSawSweep = false;
        var badDataCount = 0;
        var goodAxes = new HashSet<string>(StringComparer.Ordinal);

        while (badStatus is null || !goodOk || !goodSawSweep)
        {
            var raw = await sidecar.ReceiveTextMessageAsync(ws, cts.Token);
            Assert.NotNull(raw);

            using var doc = JsonDocument.Parse(raw!);
            var root = doc.RootElement.Clone();
            var kind = root.GetProperty("kind").GetString();
            var machineId = root.GetProperty("machineId").GetString();

            if (kind == "status" && machineId == "BadMill-01" && root.GetProperty("status").GetString() == "failed")
            {
                badStatus = root;
            }
            else if (kind == "status" && machineId == "GoodMill-01" && root.GetProperty("status").GetString() == "ok")
            {
                goodOk = true;
            }
            else if (kind == "data" && machineId == "BadMill-01")
            {
                badDataCount++;
            }
            else if (kind == "data" && machineId == "GoodMill-01" && root.GetProperty("veneer").GetString() == VeneerNames.Axis)
            {
                goodAxes.Add(root.GetProperty("sliceKey").GetString()!);
            }
            else if (kind == "sweep" && machineId == "GoodMill-01")
            {
                goodSawSweep = true;
            }
        }

        Assert.Equal("config", badStatus!.Value.GetProperty("stage").GetString());
        Assert.False(string.IsNullOrWhiteSpace(badStatus.Value.GetProperty("error").GetString()));
        Assert.Equal(0, badDataCount);
        Assert.Contains("X", goodAxes);
        Assert.Contains("Z", goodAxes);
        Assert.DoesNotContain("Y", goodAxes);

        using var client = sidecar.CreateHttpClient(TestToken);
        Assert.Equal(0, await sidecar.ShutdownAsync(client));
    }

    internal sealed class TempConfigDir : IDisposable
    {
        public string Path { get; }

        public TempConfigDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "fanuc-sim-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public void WriteFile(string name, string content)
        {
            File.WriteAllText(System.IO.Path.Combine(Path, name), content);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch
            {
            }
        }
    }

    internal sealed class SidecarHandle : IDisposable
    {
        private readonly StringBuilder _stderr = new();

        public Process Process { get; }
        public int Port { get; }
        public string CommandLineArgs { get; }
        public string Stderr
        {
            get
            {
                lock (_stderr) return _stderr.ToString();
            }
        }

        private SidecarHandle(Process process, int port, string commandLineArgs)
        {
            Process = process;
            Port = port;
            CommandLineArgs = commandLineArgs;
        }

        public static async Task<SidecarHandle> StartAsync(string configDir, string token, bool simulate = true)
        {
            var fanucDll = ResolveFanucDllPath();
            var simFlag = simulate ? "--simulate " : string.Empty;
            var args = $"\"{fanucDll}\" {simFlag}--ipc-port 0 --config-dir \"{configDir}\"";

            var psi = new ProcessStartInfo("dotnet")
            {
                Arguments = args,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.Environment["DOTNET_ROLL_FORWARD"] = "Major";

            var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start fanuc sidecar process.");
            var stderrBuffer = new StringBuilder();
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    lock (stderrBuffer) stderrBuffer.AppendLine(e.Data);
                }
            };
            process.BeginErrorReadLine();

            await process.StandardInput.WriteLineAsync(IpcJson.Serialize(new IpcTokenMessage(token)));
            await process.StandardInput.FlushAsync();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            string? readyLine = null;
            var stdoutLog = new StringBuilder();

            while (!cts.IsCancellationRequested)
            {
                var line = await process.StandardOutput.ReadLineAsync(cts.Token);
                if (line is null)
                    break;

                stdoutLog.AppendLine(line);
                if (line.StartsWith("IPC_READY ", StringComparison.Ordinal))
                {
                    readyLine = line;
                    break;
                }
            }

            if (readyLine is null)
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch
                {
                }

                string err;
                lock (stderrBuffer) err = stderrBuffer.ToString();
                process.Dispose();
                throw new InvalidOperationException(
                    $"Sidecar did not emit IPC_READY. Stdout:\n{stdoutLog}\nStderr:\n{err}");
            }

            // Drain remaining stdout so the child never blocks on a full pipe buffer.
            _ = Task.Run(async () =>
            {
                try
                {
                    while (await process.StandardOutput.ReadLineAsync() is not null)
                    {
                    }
                }
                catch
                {
                }
            });

            var readyJson = readyLine.Substring("IPC_READY ".Length);
            var ready = IpcJson.Deserialize<IpcReadyMessage>(readyJson)
                        ?? throw new InvalidOperationException($"Failed to parse IPC_READY payload: {readyJson}");

            var handle = new SidecarHandle(process, ready.Port, args);
            lock (stderrBuffer) handle._stderr.Append(stderrBuffer);
            return handle;
        }

        public HttpClient CreateHttpClient(string token)
        {
            var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{Port}") };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }

        public async Task<ClientWebSocket> ConnectWebSocketAsync(string token, CancellationToken ct)
        {
            var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("Authorization", $"Bearer {token}");
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{Port}/ws"), ct);
            return ws;
        }

        public async Task<string?> ReceiveTextMessageAsync(ClientWebSocket ws, CancellationToken ct)
        {
            var buffer = new byte[8192];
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

        public async Task<string> ReadOsCommandLineAsync()
        {
            if (OperatingSystem.IsWindows())
                return CommandLineArgs;

            using var ps = Process.Start(new ProcessStartInfo("ps")
            {
                Arguments = $"-o args= -p {Process.Id}",
                RedirectStandardOutput = true,
                UseShellExecute = false
            });
            if (ps is null)
                return string.Empty;

            var output = await ps.StandardOutput.ReadToEndAsync();
            await ps.WaitForExitAsync();
            return output;
        }

        public async Task<int> ShutdownAsync(HttpClient client, TimeSpan? timeout = null)
        {
            using var resp = await client.PostAsync("/shutdown", null);
            Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);

            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
            await Process.WaitForExitAsync(cts.Token);
            return Process.ExitCode;
        }

        public void Dispose()
        {
            try
            {
                if (!Process.HasExited)
                    Process.Kill(entireProcessTree: true);
            }
            catch
            {
            }

            Process.Dispose();
        }

        private static string ResolveFanucDllPath()
        {
            var bundledRuntimeConfig = System.IO.Path.Combine(AppContext.BaseDirectory, "fanuc.runtimeconfig.json");
            var bundledDll = System.IO.Path.Combine(AppContext.BaseDirectory, "fanuc.dll");
            if (File.Exists(bundledRuntimeConfig) && File.Exists(bundledDll))
                return bundledDll;

            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(System.IO.Path.Combine(dir.FullName, "fanuc.sln")))
                dir = dir.Parent;

            if (dir is null)
                throw new DirectoryNotFoundException("fanuc.sln not found.");

            var debugDll = System.IO.Path.Combine(dir.FullName, "fanuc", "bin", "Debug", "net9.0", "fanuc.dll");
            if (File.Exists(debugDll))
                return debugDll;

            var releaseDll = System.IO.Path.Combine(dir.FullName, "fanuc", "bin", "Release", "net9.0", "fanuc.dll");
            if (File.Exists(releaseDll))
                return releaseDll;

            throw new FileNotFoundException("Could not locate built fanuc.dll.", debugDll);
        }
    }
}
