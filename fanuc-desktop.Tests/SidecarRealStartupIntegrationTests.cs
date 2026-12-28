using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using FanucStudio.Contracts.Models;
using FanucStudio.Contracts.Serialization;
using Xunit;
using static FanucStudio.Tests.SidecarSimulateIntegrationTests;

namespace FanucStudio.Tests;

public class SidecarRealStartupIntegrationTests
{
    private const string TestToken = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    private const string MinimalNlogConfig = """
        <?xml version="1.0" encoding="utf-8" ?>
        <nlog xmlns="http://www.nlog-project.org/schemas/NLog.xsd"
              xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
          <targets>
            <target xsi:type="File" name="fileTarget"
                    fileName="logs/driver.log"
                    layout="${date}|${level:uppercase=true}|${message} ${exception:format=tostring}|${logger}" />
          </targets>
          <rules>
            <logger name="*" minlevel="INFO" writeTo="fileTarget" />
          </rules>
        </nlog>
        """;

    [Fact]
    public async Task Bad_transport_type_reports_failed_status_in_health_and_ws_and_shuts_down_cleanly()
    {
        using var tempDir = new TempConfigDir();
        tempDir.WriteFile("nlog.config", MinimalNlogConfig);
        tempDir.WriteFile("config.system.yml", string.Empty);
        tempDir.WriteFile("config.user.yml", string.Empty);
        tempDir.WriteFile("config.machines.yml", """
            machines:
              - id: BadTransport-01
                enabled: !!bool true
                type: l99.driver.fanuc.FanucMachine, fanuc
                strategy: l99.driver.fanuc.strategies.FanucMultiStrategy, fanuc
                handler: l99.driver.fanuc.handlers.FanucOne, fanuc
                transport: l99.driver.fanuc.transports.DoesNotExist, fanuc
                l99.driver.fanuc.FanucMachine, fanuc:
                  sweep_ms: !!int 500
                  net:
                    ip: 127.0.0.1
                    port: !!int 8193
                    timeout_s: !!int 1
                l99.driver.fanuc.strategies.FanucMultiStrategy, fanuc:
                  stay_connected: !!bool false
                  collectors:
                    - l99.driver.fanuc.collectors.StateData, fanuc
                l99.driver.fanuc.handlers.FanucOne, fanuc:
                  iso8601: !!bool false
                  change_only: !!bool false
                  skip_internal: !!bool true
                l99.driver.fanuc.transports.DoesNotExist, fanuc:
                  enabled: !!bool true
            """);

        using var sidecar = await SidecarHandle.StartAsync(tempDir.Path, TestToken, simulate: false);
        Assert.DoesNotContain("--simulate", sidecar.CommandLineArgs, StringComparison.OrdinalIgnoreCase);

        using var client = sidecar.CreateHttpClient(TestToken);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        HealthResponse? health = null;
        MachineStatusDto? machineHealth = null;
        while (!cts.IsCancellationRequested)
        {
            Assert.False(
                sidecar.Process.HasExited,
                $"Sidecar exited early with code {(sidecar.Process.HasExited ? sidecar.Process.ExitCode : -1)}. Stderr: {sidecar.Stderr}");

            using var resp = await client.GetAsync("/health", cts.Token);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            health = IpcJson.Deserialize<HealthResponse>(await resp.Content.ReadAsStringAsync(cts.Token));
            Assert.NotNull(health);
            Assert.False(health!.Simulate);

            machineHealth = health.Machines.FirstOrDefault(m => m.MachineId == "BadTransport-01");
            if (machineHealth is not null)
                break;

            await Task.Delay(50, cts.Token);
        }

        Assert.NotNull(machineHealth);
        Assert.Equal("failed", machineHealth!.Status);
        Assert.Contains(machineHealth.Stage, new[] { "create", "transport" });
        Assert.NotNull(machineHealth.Error);
        Assert.Contains("DoesNotExist", machineHealth.Error, StringComparison.Ordinal);

        using var ws = await sidecar.ConnectWebSocketAsync(TestToken, cts.Token);
        JsonElement? wsStatus = null;
        while (wsStatus is null)
        {
            var raw = await sidecar.ReceiveTextMessageAsync(ws, cts.Token);
            Assert.NotNull(raw);

            using var doc = JsonDocument.Parse(raw!);
            var root = doc.RootElement.Clone();
            if (root.GetProperty("kind").GetString() == "status" &&
                root.GetProperty("machineId").GetString() == "BadTransport-01")
            {
                wsStatus = root;
            }
        }

        Assert.Equal("failed", wsStatus.Value.GetProperty("status").GetString());
        Assert.Contains(wsStatus.Value.GetProperty("stage").GetString(), new[] { "create", "transport" });
        Assert.Contains("DoesNotExist", wsStatus.Value.GetProperty("error").GetString() ?? string.Empty, StringComparison.Ordinal);

        var exitCode = await sidecar.ShutdownAsync(client, TimeSpan.FromSeconds(5));
        Assert.Equal(0, exitCode);
    }

    [SkipOnMacOsArm64Fact]
    public async Task Unreachable_ip_transitions_initializing_to_offline_with_focas_rc_and_shuts_down_within_5s()
    {
        using var tempDir = new TempConfigDir();
        tempDir.WriteFile("nlog.config", MinimalNlogConfig);
        tempDir.WriteFile("config.system.yml", string.Empty);
        tempDir.WriteFile("config.user.yml", string.Empty);
        tempDir.WriteFile("config.machines.yml", """
            machines:
              - id: Unreachable-01
                enabled: !!bool true
                type: l99.driver.fanuc.FanucMachine, fanuc
                strategy: l99.driver.fanuc.strategies.FanucMultiStrategy, fanuc
                handler: l99.driver.fanuc.handlers.FanucOne, fanuc
                transport: l99.driver.fanuc.transports.Null, fanuc
                l99.driver.fanuc.FanucMachine, fanuc:
                  sweep_ms: !!int 500
                  net:
                    ip: 192.0.2.1
                    port: !!int 8193
                    timeout_s: !!int 1
                l99.driver.fanuc.strategies.FanucMultiStrategy, fanuc:
                  stay_connected: !!bool false
                  collectors:
                    - l99.driver.fanuc.collectors.StateData, fanuc
                l99.driver.fanuc.handlers.FanucOne, fanuc:
                  iso8601: !!bool false
                  change_only: !!bool false
                  skip_internal: !!bool true
                l99.driver.fanuc.transports.Null, fanuc:
                  enabled: !!bool true
            """);

        using var sidecar = await SidecarHandle.StartAsync(tempDir.Path, TestToken, simulate: false);
        Assert.DoesNotContain("--simulate", sidecar.CommandLineArgs, StringComparison.OrdinalIgnoreCase);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var ws = await sidecar.ConnectWebSocketAsync(TestToken, cts.Token);

        var seenStates = new List<string>();
        string? offlineError = null;
        string? offlineStage = null;

        while (offlineError is null)
        {
            Assert.False(
                sidecar.Process.HasExited,
                $"Sidecar exited early with code {(sidecar.Process.HasExited ? sidecar.Process.ExitCode : -1)}. Stderr: {sidecar.Stderr}");

            var raw = await sidecar.ReceiveTextMessageAsync(ws, cts.Token);
            Assert.NotNull(raw);

            using var doc = JsonDocument.Parse(raw!);
            var root = doc.RootElement;
            if (root.GetProperty("kind").GetString() != "status" ||
                root.GetProperty("machineId").GetString() != "Unreachable-01")
            {
                continue;
            }

            var status = root.GetProperty("status").GetString() ?? string.Empty;
            seenStates.Add(status);

            if (status == "offline")
            {
                offlineStage = root.TryGetProperty("stage", out var stageProp) ? stageProp.GetString() : null;
                offlineError = root.TryGetProperty("error", out var errorProp) ? errorProp.GetString() : null;
            }
        }

        var initIndex = seenStates.IndexOf("initializing");
        var offlineIndex = seenStates.IndexOf("offline");
        Assert.True(initIndex >= 0, $"Expected to observe 'initializing' status, saw: [{string.Join(", ", seenStates)}]");
        Assert.True(offlineIndex > initIndex, $"Expected 'initializing' before 'offline', saw: [{string.Join(", ", seenStates)}]");
        Assert.Equal("connect", offlineStage);
        Assert.NotNull(offlineError);
        Assert.Contains("FOCAS rc=", offlineError, StringComparison.Ordinal);

        using var client = sidecar.CreateHttpClient(TestToken);
        var exitCode = await sidecar.ShutdownAsync(client, TimeSpan.FromSeconds(5));
        Assert.Equal(0, exitCode);
    }

    private sealed class SkipOnMacOsArm64FactAttribute : FactAttribute
    {
        public SkipOnMacOsArm64FactAttribute()
        {
            if (OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
            {
                Skip = "Skipped on macOS arm64: no native Fanuc FOCAS library exists for this platform (test runs on Linux x64 and Windows x86/x64).";
            }
        }
    }
}
