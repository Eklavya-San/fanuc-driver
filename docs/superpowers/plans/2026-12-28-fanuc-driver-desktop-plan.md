# Fanuc Driver Studio Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build Fanuc Driver Studio — a cross-platform Avalonia UI (`.NET 9`) desktop app for Windows (`win-x64` UI bundling `win-x86` and `win-x64` sidecars) and Linux (`linux-x64`) that manages a local `fanuc-driver` sidecar, configures machines into fully expanded YAML, and displays live CNC telemetry with staleness and failure reporting.

**Architecture:** `fanuc.sln` adds `fanuc-contracts` (shared config models, `YamlDotNet` expanded writer/loader, validator, IPC DTOs), `fanuc-desktop` (Avalonia UI + `FluentAvaloniaUI` + `CommunityToolkit.Mvvm` + `LiveChartsCore.SkiaSharpView.Avalonia`), and `fanuc-desktop.Tests` (xUnit). The existing `fanuc/` collector gains minimal surgical hooks: Kestrel loopback IPC (`127.0.0.1:0`, Bearer token over stdin), a single-placement `TelemetryTap` in `FanucOne`, config-driven `--simulate`, cancellable `InitializeAsync`, an empty-list shutdown guard, and a small `base-driver` fork change recording init/component failures directly.

**Tech Stack:** .NET 9 (`net9.0`, C# 13), ASP.NET Core Kestrel (`Microsoft.AspNetCore.App` framework reference), Avalonia UI 11, FluentAvaloniaUI, CommunityToolkit.Mvvm, LiveChartsCore.SkiaSharpView.Avalonia, YamlDotNet 16.3.0, xUnit.

**Design Spec:** [2026-12-28-fanuc-driver-desktop-design.md](../specs/2026-12-28-fanuc-driver-desktop-design.md)

## Global Constraints

- Target OSes: Windows (`win-x64` UI bundling `drivers/win-x86/` and `drivers/win-x64/`) and Linux (`linux-x64` UI bundling `drivers/linux-x64/`). Native macOS FOCAS is out of scope; `--simulate` runs on macOS/Linux/Windows.
- Preprocessor defines for `fanuc/fwlib.cs`: publish with `-p:DefineConstants=WIN64` for `win-x64` and `-p:DefineConstants=LINUX64` for `linux-x64`; `win-x86` uses the default (`FWLIB32.dll`).
- Config writer emits `!!bool` and `!!int` on typed scalars, matching the examples. `config.machines.yml` contains fully expanded machine blocks with no cross-file aliases.
- Default shipped `defaults/config.machines.yml` is empty (`machines: []`) with zero sample machines, enabled dummy entries, or example credentials.
- Macro addresses MUST be integers in `0..32767` (matching `(short)` cast in `fanuc/collectors/Macro.cs`).
- PMC address regex: `^[GFYXARTKCDMNEZ]\d+\.[0-7]$` for `bit` and `^[GFYXARTKCDMNEZ]\d+$` for `byte`/`word`/`long`/`float32`/`float64`.
- `TelemetryTap` hooks `FanucOne.OnDataArrivalAsync` (before early returns) and `FanucOne.AfterSweepCompleteAsync` only — never `AfterDataArrivalAsync` or `AfterDataChangeAsync`.
- IPC runs loopback-only ASP.NET Core Kestrel on `127.0.0.1:0` (no `HttpListener`, no URL reservations). Token (32 random bytes, 64 hex chars) is delivered exclusively over redirected stdin as `{"token":"<64-hex>"}\n` — never on command line, env vars, logs, or disk.
- WebSocket `/ws` sends a full `STATUS` snapshot for every configured machine on connect, stored outside the bounded `Channel<TelemetryEnvelope>` (capacity `2048`, `DropOldest`).
- In IPC mode, with empty/finished `machines.RunAsync`, wait on `Task.Delay(Timeout.Infinite, stoppingToken)` before calling `Bootstrap.Stop()`.
- Linux file permissions: `0700` on `<config-dir>` and `<config-dir>/backups/`; `0600` created at open time (`FileStreamOptions.UnixCreateMode`) on `config.machines.yml`, `config.machines.yml.tmp`, and every `.bak` file. Raw `config.machines.yml` and `backups/` are excluded from diagnostics `.zip` exports.
- Staleness uses age + `online` state with `observedSweepMs` (smoothed rolling average of recent `SWEEP_END` gaps, fallback `sweep_ms` until 2 sweeps): **Stale** at `max(3 * observedSweepMs, 5000)` ms or `online == false`; clear motion readouts at `max(10 * observedSweepMs, 30000)` ms offline or sidecar exit. `FocasPerf.invocation.failed_methods` is machine-level diagnostic only.
- Open pre-installer gate: confirm Fanuc FOCAS library redistribution rights before shipping public/client installers (bundle vs customer-supplied drop-in).
- Existing `fanuc/` standalone CLI / Windows Service behavior MUST remain unchanged when launched without `--config-dir`, `--ipc-port`, or `--simulate`.

---

## File Structure

### `base-driver` Fork (`Eklavya-San/base-driver`, submodule at `base-driver/`)
- Create: `base/MachineStatusRegistry.cs` — thread-safe per-machine status (`initializing`/`offline`/`ok`/`failed`, `stage`, `error`) and event hook.
- Modify: `base/Machine.cs` — record component failures in `AddHandlerAsync`, `AddStrategyAsync`, `AddTransportAsync`; add virtual `InitStrategyAsync(CancellationToken)` overload.
- Modify: `base/Machines.cs` — record `Add` failures, pass `stoppingToken` into `InitStrategyAsync(stoppingToken)`, guard null `config["machines"]`.
- Modify: `base/Strategy.cs` — add virtual `InitializeAsync(CancellationToken)` defaulting to `InitializeAsync()`.

### `fanuc-contracts/` (`net9.0` class library)
- Create: `fanuc-contracts/fanuc-contracts.csproj`
- Create: `fanuc-contracts/Models/AppConfigModels.cs` — `AppConfig`, `MachineConfig`, `FanucEndpointConfig`, `StrategyConfig`, `HandlerConfig`, `CollectorConfigs`, `MacroMapEntry`, `PmcMapEntry`.
- Create: `fanuc-contracts/Models/TransportModels.cs` — `TransportConfig` hierarchy (`Null`, `Mqtt`, `SparkplugB`, `InfluxLp`, `Shdr`).
- Create: `fanuc-contracts/Models/IpcModels.cs` — `TelemetryEnvelope`, `HealthResponse`, `MachineStatusDto`, `DriverArchitecture`, `IpcTokenMessage`, `IpcReadyMessage`.
- Create: `fanuc-contracts/Validation/ConfigValidator.cs` — all validation rules from spec §4.3.
- Create: `fanuc-contracts/Yaml/YamlTypeTagEmitter.cs` — `YamlDotNet` event emitter adding `!!bool` and `!!int` tags.
- Create: `fanuc-contracts/Yaml/ConfigYamlSerializer.cs` — expanded long-form writer/reader with zero cross-file aliases, system-default seeding, and `SecretRedactor`.
- Create: `fanuc-contracts/Yaml/DemoMachineFactory.cs` — credential-free 4-machine demo seed (`Null` transport).

### `fanuc/` (minimal surgical changes)
- Modify: `fanuc/fanuc.csproj` — add `Microsoft.AspNetCore.App` framework reference + `ProjectReference` to `fanuc-contracts`.
- Modify: `fanuc/collectors/Pmc.cs` — extract `PmcAddressParser` & `PmcValueDecoder`, fix `byte` address parse and `float64` two-word assembly.
- Modify: `fanuc/handlers/FanucOne.cs` — two `TelemetryTap` calls (`OnDataArrivalAsync` before early returns, `AfterSweepCompleteAsync`).
- Modify: `fanuc/strategies/FanucExtendedStrategy.cs` — override `InitializeAsync(CancellationToken)`, honor cancellation, report `initializing`/`offline`/`ok` to `MachineStatusRegistry`.
- Create: `fanuc/ipc/TelemetryTap.cs` — bounded channel (`2048`, `DropOldest`) + no-op when disabled.
- Create: `fanuc/ipc/IpcOptions.cs` — CLI flag parsing (`--config-dir`, `--ipc-port`, `--simulate`).
- Create: `fanuc/ipc/IpcServer.cs` — stdin token handshake, stdin-EOF watcher, loopback Kestrel host (`/health`, `/ws` with connect snapshot, `/shutdown`).
- Create: `fanuc/simulation/SimulatedMachineRunner.cs` — config-driven simulation honoring enabled machines, `sweep_ms`, collectors, `path`/`exclusions`, `Macro.map`, `Pmc.map`.
- Modify: `fanuc/Program.cs` — parse flags, start `IpcServer`, wire `--simulate` or `Machines.CreateMachines`, guard empty list before `Bootstrap.Stop()`.

### `fanuc-desktop/` (`net9.0` Avalonia UI, 64-bit)
- Create: `fanuc-desktop/fanuc-desktop.csproj`, `Program.cs`, `App.axaml`, `App.axaml.cs`.
- Create: `fanuc-desktop/Services/ConfigRepository.cs` — OS config dir, `0700`/`0600` atomic writes, backups (last 10), `studio-settings.json`, redacted `.zip` export.
- Create: `fanuc-desktop/Services/WindowsJobObject.cs` — `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` (Windows-only guard).
- Create: `fanuc-desktop/Services/CrashBackoffPolicy.cs` — `1s → 2s → 5s → 10s`, pause after 3 crashes in 60s.
- Create: `fanuc-desktop/Services/SidecarProcessManager.cs` — arch selection, stdin token pipe, `IPC_READY` parse, 5,000-line redacted ring buffer, `/health` watchdog, restart/stop.
- Create: `fanuc-desktop/Services/TelemetryStore.cs` — keyed concurrent store, `observedSweepMs`, staleness/clearing, 10 Hz batching.
- Create: `fanuc-desktop/Services/TelemetryClient.cs` — `ClientWebSocket` with Bearer header & reconnect.
- Create: `fanuc-desktop/Services/ConnectionTester.cs` — FOCAS TCP, MQTT connect, Influx `/health`, SHDR bind check.
- Create: `fanuc-desktop/Services/TrayService.cs` — Avalonia `TrayIcon` + Linux fallback.
- Create: `fanuc-desktop/Services/CsvRegisterCodec.cs` — Macro/PMC CSV import/export.
- Create: `fanuc-desktop/ViewModels/` — `MainWindowViewModel`, `DashboardViewModel`, `MachineDetailViewModel`, `MachinesManagerViewModel`, `CollectorsSettingsViewModel`, `MacroPmcMapperViewModel`, `TransportsViewModel`, `LogsSettingsViewModel`.
- Create: `fanuc-desktop/Views/` — matching `.axaml` + `.axaml.cs` for all 7 screens + `MainWindow`.

### `fanuc-desktop.Tests/` (`net9.0` xUnit)
- Create: `fanuc-desktop.Tests/fanuc-desktop.Tests.csproj`
- Create: `fanuc-desktop.Tests/ConfigValidatorTests.cs`
- Create: `fanuc-desktop.Tests/ConfigYamlSerializerTests.cs`
- Create: `fanuc-desktop.Tests/PmcHelperTests.cs`
- Create: `fanuc-desktop.Tests/TelemetryTapAndStoreTests.cs`
- Create: `fanuc-desktop.Tests/IpcServerTests.cs`
- Create: `fanuc-desktop.Tests/SidecarSimulateIntegrationTests.cs`
- Create: `fanuc-desktop.Tests/ConfigRepositoryTests.cs`
- Create: `fanuc-desktop.Tests/CrashBackoffPolicyTests.cs`

### Packaging & Scripts
- Create: `defaults/config.machines.yml`, `scripts/prepare-defaults.py` (or inline in build scripts), `scripts/build-release.sh`, `scripts/build-release.ps1`, `installer/fanuc-driver-studio.iss`, `docs/BUILD.md`.

---

### Task 1: Fork & Patch `base-driver` Submodule

**Files:**
- Modify: `.gitmodules`
- Create (in `base-driver` fork): `base-driver/base/MachineStatusRegistry.cs`
- Modify (in `base-driver` fork): `base-driver/base/Machine.cs`, `base-driver/base/Machines.cs`, `base-driver/base/Strategy.cs`

**Interfaces:**
- Produces (namespace `l99.driver.@base`):
  - `public enum MachineLifecycleState { Initializing, Offline, Ok, Failed }`
  - `public sealed record MachineStatusEntry(string MachineId, MachineLifecycleState State, string? Stage, string? Error, long TimestampMs);`
  - `public static class MachineStatusRegistry { public static event Action<MachineStatusEntry>? StatusChanged; public static void Set(string machineId, MachineLifecycleState state, string? stage = null, string? error = null); public static IReadOnlyList<MachineStatusEntry> Snapshot(); public static void Clear(); }`
  - `public virtual Task InitStrategyAsync(CancellationToken stoppingToken)` on `Machine`
  - `public virtual Task<dynamic?> InitializeAsync(CancellationToken stoppingToken)` on `Strategy`

- [ ] **Step 1: Confirm fork setup and initialize `base-driver` submodule**

Run:
```bash
gh repo fork Ladder99/base-driver --clone=false
git config submodule.base-driver.url github-personal:Eklavya-San/base-driver.git
git submodule update --init --recursive
```
Expected: `base-driver/base/Bootstrap.cs`, `Machine.cs`, `Machines.cs`, `Strategy.cs` exist locally.

- [ ] **Step 2: Create `base-driver/base/MachineStatusRegistry.cs`**

```csharp
using System.Collections.Concurrent;

// ReSharper disable once CheckNamespace
namespace l99.driver.@base;

public enum MachineLifecycleState
{
    Initializing,
    Offline,
    Ok,
    Failed
}

public sealed record MachineStatusEntry(
    string MachineId,
    MachineLifecycleState State,
    string? Stage,
    string? Error,
    long TimestampMs);

public static class MachineStatusRegistry
{
    private static readonly ConcurrentDictionary<string, MachineStatusEntry> Entries =
        new(StringComparer.Ordinal);

    public static event Action<MachineStatusEntry>? StatusChanged;

    public static void Set(
        string machineId,
        MachineLifecycleState state,
        string? stage = null,
        string? error = null)
    {
        if (string.IsNullOrWhiteSpace(machineId))
            return;

        var entry = new MachineStatusEntry(
            machineId,
            state,
            stage,
            error,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        Entries[machineId] = entry;
        StatusChanged?.Invoke(entry);
    }

    public static IReadOnlyList<MachineStatusEntry> Snapshot() =>
        Entries.Values.OrderBy(e => e.MachineId, StringComparer.Ordinal).ToArray();

    public static void Clear() => Entries.Clear();
}
```

- [ ] **Step 3: Patch `base-driver/base/Strategy.cs`, `Machine.cs`, and `Machines.cs`**

In `Strategy.cs`, add overload delegating to existing parameterless `InitializeAsync()`:
```csharp
public virtual Task<dynamic?> InitializeAsync(CancellationToken stoppingToken) =>
    InitializeAsync();
```

In `Machine.cs`:
- In `AddHandlerAsync`, `AddStrategyAsync`, `AddTransportAsync`, change bare `catch` to `catch (Exception ex)` and call:
  - `Logger.Error(ex, $"[{Id}] Unable to add handler: {type.FullName}");`
  - `MachineStatusRegistry.Set(Id, MachineLifecycleState.Failed, "handler", ex.Message);` (and `"strategy"` / `"transport"` respectively).
- Add cancellable method alongside existing `InitStrategyAsync()`:
```csharp
public async Task InitStrategyAsync(CancellationToken stoppingToken)
{
    Logger.Debug($"[{Id}] Initializing strategy...");
    MachineStatusRegistry.Set(Id, MachineLifecycleState.Initializing);
    await Strategy.InitializeAsync(stoppingToken);
}
```
- Track `public bool HasInitFailure { get; set; }` so `RunMachineAsync` skips machines whose `handler`/`strategy`/`transport` failed to create instead of throwing `NullReferenceException`.

In `Machines.cs`:
- In `Add(dynamic configuration)`, change `catch (Exception e)` to log `e` and call `MachineStatusRegistry.Set((string)configuration.machine.id, MachineLifecycleState.Failed, "machine", e.Message);`.
- In `AddHandlerAsync`/`AddStrategyAsync`/`AddTransportAsync` failure paths, set `machine.HasInitFailure = true`.
- In `CreateMachines(dynamic config)`:
  - Guard `if (!config.ContainsKey("machines") || config["machines"] == null) return machines;`
  - For each enabled machine with no recorded failure, keep state `Initializing` until `InitializeAsync` finishes.
- In `RunMachineAsync(Machine machine, CancellationToken stoppingToken)`:
  - Return early if `machine.HasInitFailure`.
  - Call `await machine.InitStrategyAsync(stoppingToken);`
  - Guard `if (stoppingToken.IsCancellationRequested) return;` before the `while (!stoppingToken.IsCancellationRequested)` loop.
  - Catch `OperationCanceledException` cleanly so shutdown logs normally.

- [ ] **Step 4: Commit & push `base-driver` fork, update submodule pointer in `fanuc-driver`**

Run:
```bash
git -C base-driver remote add personal github-personal:Eklavya-San/base-driver.git
git -C base-driver checkout -b feat/machine-status-registry
git -C base-driver add base/MachineStatusRegistry.cs base/Machine.cs base/Machines.cs base/Strategy.cs
git -C base-driver commit -m "feat: record machine init failures and pass CancellationToken to InitStrategyAsync"
git -C base-driver push -u personal feat/machine-status-registry
```
Update `.gitmodules` URL to `https://github.com/Eklavya-San/base-driver.git` and commit in parent repo:
```bash
git add .gitmodules base-driver
git commit -m "chore: point base-driver submodule to fork with status registry and cancellation"
```

---

### Task 2: Scaffold `fanuc-contracts` & `fanuc-desktop.Tests` + Models & `ConfigValidator`

**Files:**
- Create: `fanuc-contracts/fanuc-contracts.csproj`
- Create: `fanuc-contracts/Models/AppConfigModels.cs`
- Create: `fanuc-contracts/Models/TransportModels.cs`
- Create: `fanuc-contracts/Models/IpcModels.cs`
- Create: `fanuc-contracts/Validation/ConfigValidator.cs`
- Create: `fanuc-desktop.Tests/fanuc-desktop.Tests.csproj`
- Test: `fanuc-desktop.Tests/ConfigValidatorTests.cs`
- Modify: `fanuc.sln`

**Interfaces:**
- Produces (namespace `FanucStudio.Contracts`):
  - `AppConfig`, `MachineConfig`, `FanucEndpointConfig`, `StrategyConfig`, `HandlerConfig`, `AlarmsCollectorConfig`, `MessagesCollectorConfig`, `ProductionDataCollectorConfig`, `GCodeDataCollectorConfig`, `ExternalSubprogramConfig`, `MacroMapEntry`, `PmcMapEntry`, `PathExclusion`
  - `TransportKind { Null, Mqtt, SparkplugB, InfluxLp, Shdr }`, `TransportConfig` subclasses (`NullTransportConfig`, `MqttTransportConfig`, `SparkplugBTransportConfig`, `InfluxLpTransportConfig`, `ShdrTransportConfig`)
  - `ValidationSeverity { Warning, Error }`, `ValidationIssue(string MachineId, string FieldPath, ValidationSeverity Severity, string Message)`
  - `ConfigValidator.Validate(AppConfig config) : IReadOnlyList<ValidationIssue>`
  - `DriverArchitecture { Auto, X86, X64 }`, `MachineStatusDto(string MachineId, string Status, string? Stage, string? Error)`, `HealthResponse`, `IpcEnvelope` (`status` / `sweep` / `data`), `IpcTokenMessage`, `IpcReadyMessage`

- [ ] **Step 1: Create `fanuc-contracts.csproj`, `fanuc-desktop.Tests.csproj`, and add to `fanuc.sln`**

`fanuc-contracts/fanuc-contracts.csproj`:
```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net9.0</TargetFramework>
    <LangVersion>13</LangVersion>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <RootNamespace>FanucStudio.Contracts</RootNamespace>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="YamlDotNet" Version="16.3.0" />
  </ItemGroup>
</Project>
```

`fanuc-desktop.Tests/fanuc-desktop.Tests.csproj`:
```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net9.0</TargetFramework>
    <LangVersion>13</LangVersion>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <IsPackable>false</IsPackable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.12.0" />
    <PackageReference Include="xunit" Version="2.9.2" />
    <PackageReference Include="xunit.runner.visualstudio" Version="2.8.2" />
  </ItemGroup>
  <ItemGroup>
    <ProjectReference Include="..\fanuc-contracts\fanuc-contracts.csproj" />
    <ProjectReference Include="..\fanuc\fanuc.csproj" />
  </ItemGroup>
</Project>
```

Run: `dotnet sln fanuc.sln add fanuc-contracts/fanuc-contracts.csproj fanuc-desktop.Tests/fanuc-desktop.Tests.csproj`

- [ ] **Step 2: Write the failing `ConfigValidatorTests.cs`**

```csharp
using FanucStudio.Contracts.Models;
using FanucStudio.Contracts.Validation;
using Xunit;

namespace FanucStudio.Tests;

public class ConfigValidatorTests
{
    private static MachineConfig ValidMachine(string id = "Mill-01") => new()
    {
        Id = id,
        Enabled = true,
        Endpoint = new() { Ip = "192.168.10.21", Port = 8193, TimeoutSeconds = 3, SweepMs = 1000 },
        Strategy = new()
        {
            StayConnected = true,
            Collectors = ["MachineInfo", "StateData", "ProductionData"]
        },
        Transport = new NullTransportConfig()
    };

    [Fact]
    public void Valid_machine_passes_without_errors()
    {
        var issues = ConfigValidator.Validate(new AppConfig { Machines = [ValidMachine()] });
        Assert.DoesNotContain(issues, i => i.Severity == ValidationSeverity.Error);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(32767, true)]
    [InlineData(-1, false)]
    [InlineData(32768, false)]
    public void Macro_address_must_fit_signed_short(int address, bool shouldPass)
    {
        var m = ValidMachine();
        m.Strategy.Collectors.Add("Macro");
        m.MacroMap.Add(new MacroMapEntry { Id = "bar_len", Paths = ["1"], Address = address });
        var issues = ConfigValidator.Validate(new AppConfig { Machines = [m] });
        Assert.Equal(shouldPass, !issues.Any(i => i.Severity == ValidationSeverity.Error));
    }

    [Fact]
    public void Macro_empty_path_emits_warning()
    {
        var m = ValidMachine();
        m.Strategy.Collectors.Add("Macro");
        m.MacroMap.Add(new MacroMapEntry { Id = "ej", Paths = [], Address = 718 });
        var issues = ConfigValidator.Validate(new AppConfig { Machines = [m] });
        Assert.Contains(issues, i => i.Severity == ValidationSeverity.Warning && i.FieldPath.Contains("macro"));
    }

    [Theory]
    [InlineData("G0001.0", "bit", true)]
    [InlineData("F0010.7", "bit", true)]
    [InlineData("Y0002.3", "bit", true)]
    [InlineData("X0003.4", "bit", true)]
    [InlineData("A0004.5", "bit", true)]
    [InlineData("R0050.6", "bit", true)]
    [InlineData("T0001.1", "bit", true)]
    [InlineData("K0002.2", "bit", true)]
    [InlineData("C0003.3", "bit", true)]
    [InlineData("D0000.0", "bit", true)]
    [InlineData("M0005.0", "bit", true)]
    [InlineData("N0006.0", "bit", true)]
    [InlineData("E0007.0", "bit", true)]
    [InlineData("Z0008.7", "bit", true)]
    [InlineData("D0000.8", "bit", false)]
    [InlineData("D4068", "long", true)]
    [InlineData("R0050", "word", true)]
    [InlineData("Q0010", "word", false)]
    [InlineData("D4068.1", "word", false)]
    public void Pmc_address_validates_all_14_prefixes_and_bit_suffix(string address, string type, bool ok)
    {
        var m = ValidMachine();
        m.Strategy.Collectors.Add("Pmc");
        m.PmcMap.Add(new PmcMapEntry { Id = "tag1", Address = address, Type = type });
        var issues = ConfigValidator.Validate(new AppConfig { Machines = [m] });
        Assert.Equal(ok, !issues.Any(i => i.Severity == ValidationSeverity.Error));
    }

    [Fact]
    public void Duplicate_enabled_shdr_port_is_an_error()
    {
        var m1 = ValidMachine("M1");
        m1.Transport = new ShdrTransportConfig { DeviceName = "m1", Port = 7878, HeartbeatMs = 10000 };
        var m2 = ValidMachine("M2");
        m2.Transport = new ShdrTransportConfig { DeviceName = "m2", Port = 7878, HeartbeatMs = 10000 };
        var issues = ConfigValidator.Validate(new AppConfig { Machines = [m1, m2] });
        Assert.Contains(issues, i => i.Severity == ValidationSeverity.Error && i.Message.Contains("7878"));
    }

    [Fact]
    public void Non_anonymous_mqtt_requires_username()
    {
        var m = ValidMachine();
        m.Transport = new MqttTransportConfig { Ip = "127.0.0.1", Port = 1883, Anonymous = false, User = "" };
        var issues = ConfigValidator.Validate(new AppConfig { Machines = [m] });
        Assert.Contains(issues, i => i.Severity == ValidationSeverity.Error && i.FieldPath.Contains("user"));
    }
}
```

- [ ] **Step 3: Run tests to confirm failure**

Run: `dotnet test fanuc-desktop.Tests --filter ConfigValidatorTests`
Expected: FAIL — missing model and validator types.

- [ ] **Step 4: Implement models and `ConfigValidator`**

Create `AppConfigModels.cs`, `TransportModels.cs`, `IpcModels.cs` containing the exact DTOs listed in **Interfaces**, with `CollectorCatalog.All` listing all 12 standard collectors + 3 dump collectors (`ParameterDump`, `DiagnosisDump`, `PmcDump`), and `ConfigValidator.cs` implementing every rule in spec §4.3:
- ID regex `^[A-Za-z0-9_-]{1,64}$`, unique across `Machines`.
- Endpoint `Uri.CheckHostName(ip) != UriHostNameType.Unknown`, `Port` `1..65535`, `TimeoutSeconds` `1..60`, `SweepMs >= 50`.
- Collectors empty → `Warning`. `GCodeData.BufferLength >= 64`.
- Macro: unique `Id`, `Address` in `0..32767`, `Paths` empty → `Warning`; entries must be `"%"` or positive int string.
- PMC: unique `Id`, `Type` in `["bit","byte","word","long","float32","float64"]`, regex `^[GFYXARTKCDMNEZ]\d+\.[0-7]$` for `bit` and `^[GFYXARTKCDMNEZ]\d+$` otherwise.
- Transports: MQTT (`tcp`/`ws`, host, port, topic, non-empty user if `!Anonymous`), SpB (host, port, `ReconnectSeconds >= 1`, user if `!Anonymous`), InfluxLP (`Uri.TryCreate(..., UriKind.Absolute)` with `http`/`https`, org, bucket, token), SHDR (`DeviceName`, port, `HeartbeatMs >= 1000`, unique port among enabled SHDR machines).

- [ ] **Step 5: Run tests to verify pass**

Run: `dotnet test fanuc-desktop.Tests --filter ConfigValidatorTests`
Expected: PASS (all tests green).

- [ ] **Step 6: Commit**

```bash
git add fanuc.sln fanuc-contracts fanuc-desktop.Tests
git commit -m "feat: add fanuc-contracts models, IPC DTOs, and ConfigValidator"
```

---

### Task 3: Expanded YAML Serializer/Loader (`!!bool` / `!!int`, Zero Cross-File Aliases) & Secret Redactor

**Files:**
- Create: `fanuc-contracts/Yaml/YamlTypeTagEmitter.cs`
- Create: `fanuc-contracts/Yaml/ConfigYamlSerializer.cs`
- Create: `fanuc-contracts/Yaml/SecretRedactor.cs`
- Create: `fanuc-contracts/Yaml/DemoMachineFactory.cs`
- Test: `fanuc-desktop.Tests/ConfigYamlSerializerTests.cs`

**Interfaces:**
- Produces:
  - `ConfigYamlSerializer.Load(string systemYaml, string userYaml, string machinesYaml) : AppConfig`
  - `ConfigYamlSerializer.SerializeMachines(AppConfig config, SystemTemplates defaults) : string` (starts and ends with `\n` because `Bootstrap.ReadConfig` concatenates raw file strings without separators; emits `!!bool` on booleans and `!!int` on ints; expands SHDR/Influx default transformers and generator blocks inline with zero `*` aliases; writes `machines: []\n` when empty)
  - `SystemTemplates.LoadFromSystemYaml(string systemYaml) : SystemTemplates`
  - `SecretRedactor.RedactYaml(string yaml) : string` and `SecretRedactor.RedactLogLine(string line) : string`
  - `DemoMachineFactory.CreateFourDemoMachines() : List<MachineConfig>` (all `NullTransportConfig`, zero credentials)

- [ ] **Step 1: Write the failing `ConfigYamlSerializerTests.cs`**

Include tests verifying:
1. Loading `examples/windows/config.system.yml` + `config.user.yml` + `config.machines.yml` produces all 4 example machines (`f_sim_mqtt_long`, `f_sim_mtc_long`, `f_sim_spb_long`, `f_sim_influx_long`) with every field preserved (`Macro`, `Pmc`, `ProductionDataExternalSubprogramDetails`, SHDR transformers/generator, Influx transformers, MQTT, SpB).
2. Re-serializing with `SerializeMachines` produces **no `*` alias references** (`Assert.DoesNotContain("<<:", output)`), emits `!!bool` and `!!int` on typed scalars (`Assert.Contains("!!bool true", output)`, `Assert.Contains("!!int 8193", output)`).
3. Writing the serialized output alongside `config.system.yml` and `config.user.yml` into a temp directory and calling `l99.driver.@base.Bootstrap.Start(new[] { "--config", $"{sys},{user},{machines}", "--nlog", nlog })` succeeds without throwing!
4. Empty `AppConfig` serializes as `\nmachines: []\n` and passes `Bootstrap.Start(...)`.
5. `SecretRedactor.RedactYaml` replaces `password:` and `token:` values with `***REDACTED***`.

- [ ] **Step 2: Run test to verify failure**

Run: `dotnet test fanuc-desktop.Tests --filter ConfigYamlSerializerTests`
Expected: FAIL — missing serializer/redactor classes.

- [ ] **Step 3: Implement `YamlTypeTagEmitter`, `ConfigYamlSerializer`, `SecretRedactor`, and `DemoMachineFactory`**

`YamlTypeTagEmitter : ChainedEventEmitter`:
```csharp
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.EventEmitters;

namespace FanucStudio.Contracts.Yaml;

public sealed class YamlTypeTagEmitter(IEventEmitter nextEmitter) : ChainedEventEmitter(nextEmitter)
{
    public override void Emit(ScalarEventInfo eventInfo, IEmitter emitter)
    {
        if (eventInfo.Source.Type == typeof(bool))
        {
            eventInfo.Tag = "tag:yaml.org,2002:bool";
            eventInfo.RenderedValue = (bool)eventInfo.Source.Value! ? "true" : "false";
            eventInfo.IsPlainImplicit = false;
        }
        else if (eventInfo.Source.Type == typeof(int) || eventInfo.Source.Type == typeof(long))
        {
            eventInfo.Tag = "tag:yaml.org,2002:int";
            eventInfo.IsPlainImplicit = false;
        }
        base.Emit(eventInfo, emitter);
    }
}
```
Use `new SerializerBuilder().WithEventEmitter(next => new YamlTypeTagEmitter(next)).ConfigureDefaultValuesHandling(DefaultValuesHandling.Preserve).Build()` (post-processing `tag:yaml.org,2002:bool` / `int` only if YamlDotNet prints verbose form instead of `!!bool` / `!!int` — assert exact `!!bool` and `!!int` substring in the test!).
Expand `default-shdr-transformers`, `default-shdr-model-genny`, and `default-influx-transformers` inline from `SystemTemplates.LoadFromSystemYaml(...)` whenever serializing a `ShdrTransportConfig` or `InfluxLpTransportConfig` whose custom template dictionary is empty.

- [ ] **Step 4: Run tests to verify pass**

Run: `dotnet test fanuc-desktop.Tests --filter ConfigYamlSerializerTests`
Expected: PASS (including `Bootstrap.Start` loading concatenated files!).

- [ ] **Step 5: Commit**

```bash
git add fanuc-contracts/Yaml fanuc-desktop.Tests/ConfigYamlSerializerTests.cs
git commit -m "feat: add expanded YAML serializer with !!bool/!!int tags and Bootstrap compatibility"
```

---

### Task 4: `Pmc.cs` Bug Fixes, Cancellable `InitializeAsync`, and `TelemetryTap`

**Files:**
- Modify: `fanuc/collectors/Pmc.cs`
- Create: `fanuc/ipc/TelemetryTap.cs`
- Modify: `fanuc/handlers/FanucOne.cs`
- Modify: `fanuc/strategies/FanucExtendedStrategy.cs`
- Test: `fanuc-desktop.Tests/PmcHelperTests.cs`
- Test: `fanuc-desktop.Tests/TelemetryTapTests.cs`

**Interfaces:**
- Produces:
  - `public static class PmcValueHelper { public static (short dataType, ushort startNumber, ushort endNumber, ushort length, int bufType, int bit) ParseRange(string address, string type); public static double CombineFloat64(int lowWord, int highWord); }`
  - `public static class TelemetryTap { public static bool IsEnabled { get; set; } public static ChannelReader<IpcEnvelope> Reader { get; } public static void PublishData(string machineId, string veneer, int? path, string? sliceKey, double deltaMs, object data); public static void PublishSweep(string machineId, bool online, bool healthy, double uptimeMs); }`

- [ ] **Step 1: Write failing tests `PmcHelperTests.cs` and `TelemetryTapTests.cs`**

`PmcHelperTests.cs`:
```csharp
using l99.driver.fanuc.collectors;
using Xunit;

namespace FanucStudio.Tests;

public class PmcHelperTests
{
    [Fact]
    public void Byte_address_parses_requested_start_number()
    {
        var r = PmcValueHelper.ParseRange("D0125", "byte");
        Assert.Equal((ushort)125, r.startNumber);
        Assert.Equal((ushort)125, r.endNumber);
        Assert.Equal((short)0, r.dataType);
    }

    [Fact]
    public void Float64_combines_low_and_high_32bit_words()
    {
        double expected = 12345.67890123;
        long bits = BitConverter.DoubleToInt64Bits(expected);
        int low = unchecked((int)(bits & 0xFFFFFFFFL));
        int high = unchecked((int)((bits >> 32) & 0xFFFFFFFFL));
        Assert.Equal(expected, PmcValueHelper.CombineFloat64(low, high), precision: 10);
    }
}
```
`TelemetryTapTests.cs`:
- Verifies `PublishData` is a no-op when `IsEnabled == false`.
- Verifies `PublishData` + `PublishSweep` enqueue `IpcEnvelope` items with exact `Kind` (`"data"` / `"sweep"`), `MachineId`, `Veneer`, `Path`, `SliceKey`, and drops oldest past capacity `2048` without blocking.

- [ ] **Step 2: Run tests to verify failure**

Run: `dotnet test fanuc-desktop.Tests --filter "PmcHelperTests|TelemetryTapTests"`
Expected: FAIL — missing `PmcValueHelper` and `TelemetryTap`.

- [ ] **Step 3: Implement `PmcValueHelper`, `TelemetryTap`, `FanucOne` hooks, and `FanucExtendedStrategy` cancellation**

1. In `fanuc/collectors/Pmc.cs`, extract `PmcValueHelper` (fix `case "byte": s_number = ushort.Parse(address.Substring(1)); e_number = s_number;`, fix `case "float64": value = PmcValueHelper.CombineFloat64(buf.ldata[0], buf.ldata[1]);`).
2. Create `fanuc/ipc/TelemetryTap.cs` using `Channel.CreateBounded<IpcEnvelope>(new BoundedChannelOptions(2048) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = false, SingleWriter = false })`.
3. In `fanuc/handlers/FanucOne.cs`:
   - In `OnDataArrivalAsync`, right at the top (before `if (veneer.GetType().Name == "FocasPerf")` and before `change_only`/`skip_internal` returns):
     ```csharp
     if (TelemetryTap.IsEnabled && veneer.LastArrivedValue != null)
     {
         var (path, sliceKey) = ExtractMarker(veneer.Marker);
         TelemetryTap.PublishData(veneers.Machine.Id, veneer.Name, path, sliceKey, veneer.ArrivalDelta.TotalMilliseconds, veneer.LastArrivedValue);
     }
     ```
   - In `AfterSweepCompleteAsync`, call `TelemetryTap.PublishSweep(machine.Id, machine.StrategySuccess, machine.StrategyHealthy, (DateTime.UtcNow - _startTime).TotalMilliseconds);`.
   - Do **not** touch `AfterDataArrivalAsync` or `AfterDataChangeAsync`.
4. In `fanuc/strategies/FanucExtendedStrategy.cs`:
   - Override `public override async Task<dynamic?> InitializeAsync(CancellationToken stoppingToken)` (existing parameterless `InitializeAsync()` delegates with `CancellationToken.None`).
   - Change `while (!Machine.VeneersApplied)` to `while (!Machine.VeneersApplied && !stoppingToken.IsCancellationRequested)`.
   - On connect success and veneers applied, call `MachineStatusRegistry.Set(Machine.Id, MachineLifecycleState.Ok);`.
   - On connect failure branch, call `MachineStatusRegistry.Set(Machine.Id, MachineLifecycleState.Offline, "connect", connect.error?.ToString() ?? "Controller unreachable");` and replace `await Task.Delay(SweepMs);` with `await Task.Delay(SweepMs, stoppingToken);`.
   - Catch `OperationCanceledException` cleanly without logging as an error.

- [ ] **Step 4: Run tests to verify pass**

Run: `dotnet test fanuc-desktop.Tests --filter "PmcHelperTests|TelemetryTapTests"`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add fanuc/collectors/Pmc.cs fanuc/ipc/TelemetryTap.cs fanuc/handlers/FanucOne.cs fanuc/strategies/FanucExtendedStrategy.cs fanuc-desktop.Tests/PmcHelperTests.cs fanuc-desktop.Tests/TelemetryTapTests.cs
git commit -m "feat: fix PMC byte/float64 decoding, add TelemetryTap, and make strategy init cancellable"
```

---

### Task 5: Loopback Kestrel IPC Host, Stdin Token Handshake & Empty-List Shutdown Guard

**Files:**
- Modify: `fanuc/fanuc.csproj` (add `<FrameworkReference Include="Microsoft.AspNetCore.App" />` and `<ProjectReference Include="..\fanuc-contracts\fanuc-contracts.csproj" />`)
- Create: `fanuc/ipc/IpcOptions.cs`
- Create: `fanuc/ipc/IpcServer.cs`
- Modify: `fanuc/Program.cs`
- Test: `fanuc-desktop.Tests/IpcServerTests.cs`

**Interfaces:**
- Produces:
  - `IpcOptions.Parse(string[] args) : IpcOptions` (`string? ConfigDir`, `int? IpcPort`, `bool Simulate`, `bool IpcEnabled`)
  - `IpcServer` (`StartAsync(CancellationToken ct)`, `int BoundPort`, `StopAsync()`, `ReadTokenFromStdinAsync(TextReader reader, TimeSpan timeout) : Task<string>`, `StartStdinEofMonitor(TextReader reader, Action onEof)`)
  - Endpoints (all require `Authorization: Bearer <token>`, `401` otherwise): `GET /health`, `GET /ws` (full `STATUS` snapshot first, then live `STATUS` + `TelemetryTap` frames), `POST /shutdown` (`202` → triggers host shutdown).

- [ ] **Step 1: Write failing `IpcServerTests.cs`**

Tests:
1. Missing or wrong Bearer token returns `401 Unauthorized` for `/health`, `/ws`, and `/shutdown`.
2. Valid Bearer token returns `200` on `/health` with machine status entries (`ok`, `failed` + `stage` + `error`).
3. Flood `TelemetryTap` with 3,000 data items (`> 2048`, triggering `DropOldest`), then connect a late WebSocket client — assert the **first frames received are the complete `STATUS` snapshot** for every machine in `MachineStatusRegistry`.
4. `ReadTokenFromStdinAsync` parses `{"token":"<64-hex>"}\n` and throws on missing/short/non-hex tokens.
5. `POST /shutdown` returns `202` and cancels the supplied shutdown callback.

- [ ] **Step 2: Run test to verify failure**

Run: `dotnet test fanuc-desktop.Tests --filter IpcServerTests`
Expected: FAIL — missing `IpcOptions` / `IpcServer`.

- [ ] **Step 3: Implement `IpcOptions`, `IpcServer`, and wire `Program.cs`**

1. Update `fanuc/fanuc.csproj`:
   ```xml
   <ItemGroup>
     <FrameworkReference Include="Microsoft.AspNetCore.App" />
   </ItemGroup>
   <ItemGroup>
     <ProjectReference Include="..\fanuc-contracts\fanuc-contracts.csproj" />
   </ItemGroup>
   ```
2. `IpcServer.cs`:
   - Configure `WebApplication.CreateSlimBuilder` with `builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, requestedPort));` and suppress ASP.NET Core noise (`builder.Logging.ClearProviders()`).
   - Middleware validating `Authorization: Bearer <token>` using `CryptographicOperations.FixedTimeEquals` on UTF-8 bytes.
   - `app.UseWebSockets();`
   - On `/ws`: accept socket, **immediately iterate `MachineStatusRegistry.Snapshot()`** and send one `status` JSON frame per entry, subscribe to `MachineStatusRegistry.StatusChanged` (pushed through an unbounded per-client status queue so `DropOldest` never drops status transitions!), and fan out `TelemetryTap.Reader` data/sweep frames.
   - Read bound port from `app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()`.
   - Print `Console.WriteLine($"IPC_READY {{\"port\":{BoundPort}}}"); Console.Out.Flush();`.
3. `Program.cs`:
   - Parse `IpcOptions`. Set `Directory.SetCurrentDirectory(options.ConfigDir ?? AppDomain.CurrentDomain.BaseDirectory)`.
   - When `options.IpcEnabled`:
     - Read token from `Console.In` (5s timeout; exit code 2 if missing/invalid).
     - Enable `TelemetryTap.IsEnabled = true`.
     - Start `IpcServer` and emit `IPC_READY`.
     - Start stdin-EOF monitor calling `lifetime.StopApplication()`.
   - Call `var config = await Bootstrap.Start(args);`
   - Branch on `options.Simulate` (Task 6) vs `Machines.CreateMachines(config)` + `machines.RunAsync(stoppingToken)`.
   - **Empty list guard:** If `options.IpcEnabled && !stoppingToken.IsCancellationRequested`, `try { await Task.Delay(Timeout.Infinite, stoppingToken); } catch (OperationCanceledException) { }` **before** calling `await Bootstrap.Stop()` and `await ipc.StopAsync()`.

- [ ] **Step 4: Run tests to verify pass**

Run: `dotnet test fanuc-desktop.Tests --filter IpcServerTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add fanuc/fanuc.csproj fanuc/ipc/IpcOptions.cs fanuc/ipc/IpcServer.cs fanuc/Program.cs fanuc-desktop.Tests/IpcServerTests.cs
git commit -m "feat: add loopback Kestrel IPC server with stdin token handshake and empty-list guard"
```

---

### Task 6: Config-Driven `--simulate` Runner

**Files:**
- Create: `fanuc/simulation/SimulatedMachineRunner.cs`
- Modify: `fanuc/Program.cs` (dispatch to `SimulatedMachineRunner.RunAsync` when `options.Simulate`)
- Test: `fanuc-desktop.Tests/SidecarSimulateIntegrationTests.cs`

**Interfaces:**
- Produces:
  - `SimulatedMachineRunner.RunAsync(AppConfig config, CancellationToken stoppingToken) : Task`

- [ ] **Step 1: Write failing `SidecarSimulateIntegrationTests.cs`**

Spawn the built `fanuc` executable with `--simulate --ipc-port 0 --config-dir <tmp>` and redirected stdio:
1. **Empty config (`machines: []`):** send token over stdin, wait for `IPC_READY`, call `GET /health` (200, empty `machines`), wait 1s, confirm process is still alive (empty-list guard works!) and `POST /shutdown` exits `0`. Confirm token does not appear in `Environment` or command-line args.
2. **Configured machine (`SimMill-01` with `StateData`, `ProductionData`, `AxisData`, `SpindleData`, `GCodeData`, `Macro` `#100`/`#730`, `Pmc` `R0050`/`D0000.0`):** verify WebSocket emits `STATUS: ok`, `DATA` for configured collectors ONLY (no unconfigured `Alarms`), matching `Macro` and `Pmc` IDs, and `SWEEP_END`.
3. **Invalid machine entry (bad transport in YAML):** verify `/health` and WebSocket `STATUS` snapshot report `status: "failed"` for that entry while healthy sibling machine still runs.

- [ ] **Step 2: Run test to verify failure**

Run: `dotnet test fanuc-desktop.Tests --filter SidecarSimulateIntegrationTests`
Expected: FAIL — `SimulatedMachineRunner` not implemented yet.

- [ ] **Step 3: Implement `SimulatedMachineRunner.cs` and wire into `Program.cs`**

- Validate each enabled machine with `ConfigValidator`; any machine with `Error`-level issues records `MachineStatusRegistry.Set(m.Id, MachineLifecycleState.Failed, "config", firstError)` and is skipped instead of crashing the runner.
- For each valid enabled machine, run a `Task` honoring `m.Endpoint.SweepMs` and `stoppingToken`:
  - Emit `MachineStatusRegistry.Set(m.Id, MachineLifecycleState.Initializing)` → short 50ms delay → `MachineStatusRegistry.Set(m.Id, MachineLifecycleState.Ok)`.
  - Emit synthetic `DATA` envelopes **only** for enabled collectors (`MachineInfo`→`sys_info`, `StateData`→`state_data`, `ProductionData`→`production_data`, `ToolData`→`tool_data`, `Alarms`→`alarms`, `Messages`→`messages`, `GCodeData`→`gcode_blocks`, `AxisData`→`axis_data` skipping `Strategy.Exclusions`, `SpindleData`→`spindle_data` skipping exclusions, `Macro`→`macro` emitting exact `m.MacroMap` entries for non-empty paths, `Pmc`→`pmc` emitting exact `m.PmcMap` entries typed per `byte`/`bit`/`word`/`long`/`float32`/`float64`, plus `focas_perf`).
  - Emit `TelemetryTap.PublishSweep(m.Id, online: true, healthy: true, uptimeMs)`.
  - Never open external sockets or load native FOCAS DLLs in simulate mode.

- [ ] **Step 4: Run integration tests to verify pass**

Run: `dotnet build fanuc/fanuc.csproj && dotnet test fanuc-desktop.Tests --filter SidecarSimulateIntegrationTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add fanuc/simulation/SimulatedMachineRunner.cs fanuc/Program.cs fanuc-desktop.Tests/SidecarSimulateIntegrationTests.cs
git commit -m "feat: add config-driven --simulate runner for end-to-end QA"
```

---

### Task 7: `fanuc-desktop` Core Services & Unit Tests

**Files:**
- Create: `fanuc-desktop/fanuc-desktop.csproj`
- Create: `fanuc-desktop/Services/ConfigRepository.cs`
- Create: `fanuc-desktop/Services/WindowsJobObject.cs`
- Create: `fanuc-desktop/Services/CrashBackoffPolicy.cs`
- Create: `fanuc-desktop/Services/SidecarProcessManager.cs`
- Create: `fanuc-desktop/Services/TelemetryStore.cs`
- Create: `fanuc-desktop/Services/TelemetryClient.cs`
- Create: `fanuc-desktop/Services/ConnectionTester.cs`
- Create: `fanuc-desktop/Services/TrayService.cs`
- Create: `fanuc-desktop/Services/CsvRegisterCodec.cs`
- Test: `fanuc-desktop.Tests/ConfigRepositoryTests.cs`
- Test: `fanuc-desktop.Tests/TelemetryStoreTests.cs`
- Test: `fanuc-desktop.Tests/CrashBackoffPolicyTests.cs`
- Modify: `fanuc.sln`

**Interfaces:**
- Produces:
  - `ConfigRepository` — `ConfigDir`, `BackupsDir`, `EnsureInitialized()`, `LoadConfig() : LoadConfigResult`, `SaveAndBackup(AppConfig config)`, `RestoreBackup(string backupPath)`, `ListBackups()`, `ExportRedactedDiagnosticsZip(string destPath)`, `LoadSettings()`/`SaveSettings(StudioSettings)`
  - `CrashBackoffPolicy` — `RecordCrash(DateTimeOffset now) : TimeSpan?` (`1s → 2s → 5s → 10s`; returns `null` when 3 crashes occur within 60s), `Reset()`
  - `SidecarProcessManager` — `StartAsync(bool simulate, DriverArchitecture arch)`, `StopAsync()`, `RestartAsync(...)`, `Logs` (`ObservableRingBuffer`, 5,000 lines, redacted), `State` (`Stopped`/`Starting`/`Running`/`Unresponsive`/`Faulted`), `Pid`, `IpcPort`, `IpcToken`
  - `TelemetryStore` — `ApplyEnvelope(IpcEnvelope env, DateTimeOffset now)`, `EvaluateStaleness(DateTimeOffset now)`, `GetMachineSnapshot(string machineId)`, `Ticked` event (10 Hz `DispatcherTimer`), `SetConfiguredSweepMs(string machineId, int sweepMs)`
  - `TelemetryClient` — connects `ClientWebSocket` to `ws://127.0.0.1:<port>/ws` with `Authorization: Bearer <token>`
  - `ConnectionTester` — `TestFocasAsync`, `TestMqttAsync`, `TestInfluxAsync`, `TestShdrBindAsync`
  - `CsvRegisterCodec` — `ExportMacroCsv`/`ImportMacroCsv`, `ExportPmcCsv`/`ImportPmcCsv`

- [ ] **Step 1: Scaffold `fanuc-desktop.csproj` and add to `fanuc.sln`**

Include `Avalonia` (`11.2.*`), `Avalonia.Desktop`, `FluentAvaloniaUI` (`2.1.*`), `CommunityToolkit.Mvvm` (`8.3.*`), `LiveChartsCore.SkiaSharpView.Avalonia` (`2.0.0-rc*`), and `<ProjectReference Include="..\fanuc-contracts\fanuc-contracts.csproj" />`. Add `fanuc-desktop` reference to `fanuc-desktop.Tests.csproj` (for service tests).

- [ ] **Step 2: Write failing tests (`ConfigRepositoryTests.cs`, `TelemetryStoreTests.cs`, `CrashBackoffPolicyTests.cs`)**

Cover:
1. `ConfigRepositoryTests`:
   - `EnsureInitialized()` writes empty `config.machines.yml` (`machines: []`).
   - On Linux/macOS (`!OperatingSystem.IsWindows()`), verify `<config-dir>` and `<config-dir>/backups/` have mode `0700`, and `config.machines.yml` + every `.bak` file have mode `0600`.
   - Keeps only the newest 10 `.bak` files.
   - `ExportRedactedDiagnosticsZip` contains redacted `config.machines.yml` (no real password/token) and does **not** include raw `config.machines.yml` or `backups/`.
   - Corrupt YAML leaves original file untouched and surfaces line/column.
2. `TelemetryStoreTests`:
   - Slow machine sweeping every 4,000 ms (configured `sweep_ms = 1000`) stays **Fresh** after 5,000 ms because `observedSweepMs` is ~4,000 ms (`staleAfter = 12,000 ms`).
   - `online: false` marks entries **Stale** immediately; offline for `>= max(10 * observedSweepMs, 30_000)` ms clears motion readouts (`RPM`, `Load`, `Feed`, `Overrides`) while keeping static `SysInfo`.
   - `FocasPerf.failed_methods` is stored at machine level and does **not** mark individual Macro/PMC readings stale.
   - `STATUS: failed` sets failed card state with `Stage` and `Error`.
3. `CrashBackoffPolicyTests`:
   - Returns `1s`, `2s`, `null` on 3rd crash within 60s; resets cleanly after 60s quiet window.

- [ ] **Step 3: Run tests to verify failure**

Run: `dotnet test fanuc-desktop.Tests --filter "ConfigRepositoryTests|TelemetryStoreTests|CrashBackoffPolicyTests"`
Expected: FAIL.

- [ ] **Step 4: Implement all services in `fanuc-desktop/Services/`**

Key implementation details:
- `ConfigRepository`: On Unix use `Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)` and `new FileStream(path, new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite })` so files are `0600` from creation with no race window.
- `SidecarProcessManager`: Generates token via `Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))`; writes `{"token":"..."}\n` to `process.StandardInput` (UTF-8 without BOM); holds `StandardInput` stream open until shutdown; parses `IPC_READY {"port":...}` line; attaches `WindowsJobObject` when `OperatingSystem.IsWindows()`. Auto-selects `drivers/win-x86/fanuc.exe` on Windows when `DriverArchitecture.Auto`.
- `TelemetryStore`: Smooths `observedSweepMs` via EWMA (`0.3 * gap + 0.7 * prev`, seeded from first gap, fallback `sweepMs` until 2 sweeps observed).

- [ ] **Step 5: Run tests to verify pass**

Run: `dotnet test fanuc-desktop.Tests --filter "ConfigRepositoryTests|TelemetryStoreTests|CrashBackoffPolicyTests"`
Expected: PASS.

- [ ] **Step 6: Commit**

```bash
git add fanuc.sln fanuc-desktop/fanuc-desktop.csproj fanuc-desktop/Services fanuc-desktop.Tests
git commit -m "feat: add desktop core services (config repo, sidecar manager, telemetry store, tray)"
```

---

### Task 8: Desktop Shell, Live Dashboard (A) & Machine Live Detail (A)

**Files:**
- Create: `fanuc-desktop/Program.cs`, `fanuc-desktop/App.axaml`, `fanuc-desktop/App.axaml.cs`
- Create: `fanuc-desktop/ViewModels/MainWindowViewModel.cs`, `DashboardViewModel.cs`, `MachineDetailViewModel.cs`
- Create: `fanuc-desktop/Views/MainWindow.axaml(.cs)`, `DashboardView.axaml(.cs)`, `MachineDetailView.axaml(.cs)`
- Test: `fanuc-desktop.Tests/DashboardViewModelTests.cs`

- [ ] **Step 1: Write failing `DashboardViewModelTests.cs`**

Verify:
- Empty `machines: []` displays `IsEmpty == true` with working `SeedDemoMachinesCommand` (adds 4 credential-free `Null` machines).
- Status filter (`All`, `Running`, `Hold`, `Alarm`, `Failed/Offline`) and search box filter cards accurately.
- A machine with `STATUS: failed` renders as `Failed to Load` with stage/error text and navigation commands to Machines Manager and Logs.
- A stale machine card exposes `IsStale == true` and age badge text (e.g. `stale · 14s ago`).

- [ ] **Step 2: Run test to verify failure**

Run: `dotnet test fanuc-desktop.Tests --filter DashboardViewModelTests`
Expected: FAIL.

- [ ] **Step 3: Implement Avalonia shell, `DashboardView`, and `MachineDetailView`**

- `MainWindow`: 72px persistent left navigation rail (Live Dashboard, Machines, Macro & PMC, Output Transports, Logs & Settings) + slim top status strip (sidecar status dot, PID/arch, online machine count, `Unsaved Changes` + `Apply & Restart` button). Closing hides window to tray when `TrayService.IsSupported && settings.MinimizeToTray`, otherwise prompts minimize vs quit (clean `StopAsync()` on quit).
- `DashboardView` (Option A — Status Cards Grid): summary pills, search, filter, `+ Machine`, responsive `WrapPanel`/grid cards showing mode/exec badge, model & IP:port, active program, spindle RPM/load bar, parts progress bar, F/R/S overrides, sweep ms, staleness/offline state, active alarm or `Failed to Load` banner.
- `MachineDetailView` (Option A — Tabbed Telemetry Console): sticky header + 6 tabs (`Overview`, `Axes & Spindles`, `Alarms & Messages`, `G-Code`, `Macro & PMC`, `Diagnostics` with `LiveChartsCore` rolling sweep latency chart + machine-level `FocasPerf.failed_methods` + raw JSON veneer inspector).

- [ ] **Step 4: Build & run tests**

Run: `dotnet build fanuc-desktop/fanuc-desktop.csproj && dotnet test fanuc-desktop.Tests --filter DashboardViewModelTests`
Expected: Build succeeds and tests PASS.

- [ ] **Step 5: Commit**

```bash
git add fanuc-desktop fanuc-desktop.Tests/DashboardViewModelTests.cs
git commit -m "feat: add Avalonia shell, Live Dashboard cards, and tabbed Machine Detail view"
```

---

### Task 9: Configuration & Diagnostics Screens (Machines B, Collectors B, Macro/PMC A, Transports A, Logs A)

**Files:**
- Create: `fanuc-desktop/ViewModels/MachinesManagerViewModel.cs`, `CollectorsSettingsViewModel.cs`, `MacroPmcMapperViewModel.cs`, `TransportsViewModel.cs`, `LogsSettingsViewModel.cs`
- Create: `fanuc-desktop/Views/MachinesManagerView.axaml(.cs)`, `CollectorsSettingsView.axaml(.cs)`, `MacroPmcMapperView.axaml(.cs)`, `TransportsView.axaml(.cs)`, `LogsSettingsView.axaml(.cs)`
- Test: `fanuc-desktop.Tests/ConfigViewModelsTests.cs`

- [ ] **Step 1: Write failing `ConfigViewModelsTests.cs`**

Verify:
- `MachinesManagerViewModel`: Add, Duplicate (unique ID suffix), Delete, Enable toggle, Discard reverts draft, `CanApply` is `false` when `ConfigValidator` reports an `Error`.
- `MacroPmcMapperViewModel`: CSV round-trip for both Macro and PMC tabs; displays live readback value from `TelemetryStore`.
- `TransportsViewModel`: Switching transport kind clears irrelevant validation errors and seeds expanded Scriban defaults from `SystemTemplates`.
- `LogsSettingsViewModel`: Level filter (`DEBUG`/`INFO`/`WARN`/`ERROR`) and search filter `Logs` ring buffer accurately.

- [ ] **Step 2: Run test to verify failure**

Run: `dotnet test fanuc-desktop.Tests --filter ConfigViewModelsTests`
Expected: FAIL.

- [ ] **Step 3: Implement all 5 views and view models**

- `MachinesManagerView` (Option B — Master–Detail Split): left machine list with search, health dot, enabled toggle, `+ New`, `Duplicate`, `Delete`, unsaved dot; right tabbed pane hosting `CollectorsSettingsView`, `TransportsView`, `MacroPmcMapperView`, and `YAML Preview`; bottom `Save Draft` / `Discard` / `Apply & Restart` bar with validation banner.
- `CollectorsSettingsView` (Option B — Sub-Nav Workbench): mini nav for `General & Timing`, `Collectors` (all 12 standard + 3 dump collectors, inline options for `Alarms.stateful`, `Messages.stateful`, `ProductionData.unsupported`, `GCodeData.block_counter`/`buffer_length`), `Path/Axis Exclusions`, `Handler Filters`, `External Subprograms`, and `YAML Preview`.
- `MacroPmcMapperView` (Option A — Tabbed Spreadsheet Grid): `PMC Registers` | `Macro Variables` tabs with inline validation, `Live Value` column, `Add Row`, `Delete`, `Import CSV`, `Export CSV`.
- `TransportsView` (Option A — Selector Cards + Form): 5 selectable cards (`Null`, `MQTT`, `SparkplugB`, `InfluxLP`, `SHDR`), masked password/token inputs (`PasswordChar='•'`), `Test Connection` button, collapsible `Advanced Scriban Templates` editor seeded from `config.system.yml` and serialized expanded.
- `LogsSettingsView` (Option A — Unified Diagnostics Tabs): permanent top sidecar control bar (status, PID, arch, IPC state, uptime, `Start`/`Stop`/`Restart`) + tabs `Live Console`, `Log Archives`, `Runtime & Arch` (`Auto`/`win-x86`/`win-x64` selector on Windows, `Simulate / Mock Mode`, `Minimize to Tray`, Theme), `Config Files & Backup` (open dir, export redacted `.zip`, restore `.bak`, reset defaults).

- [ ] **Step 4: Build & run full test suite**

Run: `dotnet build fanuc.sln && dotnet test fanuc-desktop.Tests`
Expected: Solution builds cleanly and all tests PASS.

- [ ] **Step 5: Commit**

```bash
git add fanuc-desktop fanuc-desktop.Tests/ConfigViewModelsTests.cs
git commit -m "feat: add Machines Manager, Collectors, Macro/PMC, Transports, and Logs/Settings views"
```

---

### Task 10: Packaging Scripts, Empty Default Config & Build Docs

**Files:**
- Create: `defaults/config.machines.yml`
- Create: `scripts/build-release.sh`
- Create: `scripts/build-release.ps1`
- Create: `installer/fanuc-driver-studio.iss`
- Create: `docs/BUILD.md`

- [ ] **Step 1: Create `defaults/config.machines.yml`**

```yaml
machines: []
```

- [ ] **Step 2: Create `scripts/build-release.sh` (Linux x64)**

Publishes self-contained `linux-x64` builds:
- `dotnet test fanuc-desktop.Tests -c Release`
- `dotnet publish fanuc/fanuc.csproj -c Release -r linux-x64 --self-contained true -p:DefineConstants=LINUX64 -o "$STAGE/drivers/linux-x64"`
- `dotnet publish fanuc-desktop/fanuc-desktop.csproj -c Release -r linux-x64 --self-contained true -o "$STAGE"`
- Copies `examples/windows/{config.system.yml,config.user.yml}` and `defaults/config.machines.yml` into `$STAGE/defaults/`.
- Copies `examples/windows/nlog.config` into `$STAGE/defaults/nlog.config` and normalizes `.\logs\` → `logs/` using `sed`.
- Prints explicit reminder about the open Fanuc FOCAS DLL redistribution gate (`libfwlib32-linux-x64.so.1.0.5`).
- Emits `.tar.gz` (and builds `.AppImage` / `.deb` when `appimagetool` / `dpkg-deb` are available on the build host).

- [ ] **Step 3: Create `scripts/build-release.ps1` (Windows x64 UI + x86/x64 sidecars) and `installer/fanuc-driver-studio.iss`**

Publishes:
- `dotnet test fanuc-desktop.Tests -c Release`
- `dotnet publish fanuc/fanuc.csproj -c Release -r win-x86 --self-contained true -o "$Stage\drivers\win-x86"` (default `FWLIB32.dll` — no `WIN64`/`LINUX64` define)
- `dotnet publish fanuc/fanuc.csproj -c Release -r win-x64 --self-contained true -p:DefineConstants=WIN64 -o "$Stage\drivers\win-x64"`
- `dotnet publish fanuc-desktop/fanuc-desktop.csproj -c Release -r win-x64 --self-contained true -o "$Stage"`
- Populates `$Stage\defaults\` with normalized `nlog.config`, `config.system.yml`, `config.user.yml`, and empty `config.machines.yml` (`machines: []`).
- Packages portable `.zip` and invokes Inno Setup (`iscc installer\fanuc-driver-studio.iss`) if installed.
- Prints explicit reminder about the open Fanuc FOCAS DLL redistribution gate (`Fwlib*.dll`).

- [ ] **Step 4: Create `docs/BUILD.md` documenting prerequisites (`base-driver` fork submodule, .NET 9 SDK, `WIN64`/`LINUX64` defines, Simulate Mode dev run, pre-installer FOCAS DLL redistribution gate, and manual smoke checklist from spec §6)**

- [ ] **Step 5: Verify shell script syntax & run full suite**

Run: `bash -n scripts/build-release.sh && dotnet test fanuc-desktop.Tests`
Expected: Exit 0, zero syntax errors, all tests green.

- [ ] **Step 6: Commit**

```bash
git add defaults scripts installer docs/BUILD.md
git commit -m "chore: add Windows/Linux release build scripts, empty defaults, and build docs"
```
