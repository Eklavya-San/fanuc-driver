# Fanuc Driver Studio Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build Fanuc Driver Studio — a cross-platform Avalonia UI (`.NET 9`) desktop app for Windows (`win-x64` UI bundling `win-x86` and `win-x64` sidecars) and Linux (`linux-x64`) that manages a local `fanuc-driver` sidecar, configures machines into fully expanded YAML, and displays live CNC telemetry with staleness and failure reporting.

**Architecture:** `fanuc.sln` adds `fanuc-contracts` (shared config models, `VeneerNames` constants, `IpcJson` serializer, `YamlDotNet` expanded writer/loader, validator, IPC DTOs), `fanuc-desktop` (Avalonia UI + `FluentAvaloniaUI` + `CommunityToolkit.Mvvm` + `LiveChartsCore.SkiaSharpView.Avalonia`), and `fanuc-desktop.Tests` (xUnit). The existing `fanuc/` collector gains minimal surgical hooks: Kestrel loopback IPC (`127.0.0.1:0`, Bearer token over stdin, single-reader broadcaster, subscribe-before-snapshot), a two-hook `TelemetryTap` in `FanucOne`, config-driven `--simulate` matching exact upstream veneer names/payloads, cancellable `InitializeAsync`, an empty-list shutdown guard, and a small `base-driver` fork change recording init/component failures directly.

**Tech Stack:** .NET 9 (`net9.0`, C# 13), ASP.NET Core Kestrel (`Microsoft.AspNetCore.App` framework reference), Newtonsoft.Json 13.0.3 (via `IpcJson`), Avalonia UI 11, FluentAvaloniaUI, CommunityToolkit.Mvvm, LiveChartsCore.SkiaSharpView.Avalonia, YamlDotNet 16.3.0, xUnit.

**Design Spec:** [2026-12-28-fanuc-driver-desktop-design.md](../specs/2026-12-28-fanuc-driver-desktop-design.md)

## Global Constraints

- Target OSes: Windows (`win-x64` UI bundling `drivers/win-x86/` and `drivers/win-x64/`) and Linux (`linux-x64` UI bundling `drivers/linux-x64/`). Native macOS FOCAS is out of scope; `--simulate` runs on macOS/Linux/Windows.
- Preprocessor defines for `fanuc/fwlib.cs`: publish with `-p:DefineConstants=WIN64` for `win-x64` and `-p:DefineConstants=LINUX64` for `linux-x64`; `win-x86` uses the default (`FWLIB32.dll`).
- Conditional `<SelfContained Condition="'$(RuntimeIdentifier)' != ''">true</SelfContained>` in `fanuc/fanuc.csproj` so non-self-contained test builds succeed while RID-targeted publishes stay self-contained.
- Config writer emits `!!bool` and `!!int` on typed scalars, matching the examples. `config.machines.yml` contains fully expanded machine blocks with no cross-file aliases.
- Default shipped `defaults/config.machines.yml` is empty (`machines: []`) with zero sample machines, enabled dummy entries, or example credentials.
- Macro addresses MUST be integers in `0..32767` (matching `(short)` cast in `fanuc/collectors/Macro.cs`).
- PMC address regex: `^[GFYXARTKCDMNEZ]\d+\.[0-7]$` for `bit` and `^[GFYXARTKCDMNEZ]\d+$` for `byte`/`word`/`long`/`float32`/`float64`.
- Veneer names MUST come from `FanucStudio.Contracts.Models.VeneerNames` (matching `Strategy.Apply` in `fanuc/collectors/*.cs`): `machine`, `state`, `production`, `tool`, `alarms`, `messages`, `gcode`, `axis`, `spindle`, `macro`, `pmc`, `focas_perf`, `program_upload`.
- `TelemetryTap` hooks `FanucOne.OnDataArrivalAsync` (before early returns) and `FanucOne.AfterSweepCompleteAsync` only — never `AfterDataArrivalAsync` or `AfterDataChangeAsync`.
- IPC runs loopback-only ASP.NET Core Kestrel on `127.0.0.1:0` (no `HttpListener`, no URL reservations). Token (32 random bytes, 64 hex chars) is delivered exclusively over redirected stdin as `{"token":"<64-hex>"}\n` — never on command line, env vars, logs, or disk.
- IPC uses **one single-reader broadcaster** draining `TelemetryTap.Reader` continuously even with 0 clients connected (fanning out to per-client bounded queues). On `/ws` connect, **subscribe to `MachineStatusRegistry.StatusChanged` BEFORE reading `Snapshot()`**, then send snapshot and deduplicate live transitions by `(MachineId, Sequence)`.
- Veneer payloads serialize with `IpcJson` (`Newtonsoft.Json` 13.0.3 + `SanitizingFloatConverter` converting `NaN`/`Infinity`/`-Infinity` to JSON `null`, supporting `ExpandoObject` and `Dictionary<object, object>`).
- In IPC mode, with empty/finished `machines.RunAsync`, wait on `Task.Delay(Timeout.Infinite, stoppingToken)` before calling `Bootstrap.Stop()`.
- Linux file permissions: `0700` on `<config-dir>` and `<config-dir>/backups/`; `0600` created at open time (`FileStreamOptions.UnixCreateMode`) on `config.machines.yml`, `config.machines.yml.tmp`, and every `.bak` file. Raw `config.machines.yml` and `backups/` are excluded from diagnostics `.zip` exports.
- Staleness uses age + `online` state with `observedSweepMs` (smoothed rolling average of recent `SWEEP_END` gaps, fallback `sweep_ms` until 2 sweeps): **Stale** at `max(3 * observedSweepMs, 5000)` ms or `online == false`; clear motion readouts at `max(10 * observedSweepMs, 30000)` ms offline or sidecar exit. `FocasPerf.invocation.failed_methods` is machine-level diagnostic only.
- Open pre-installer gate: confirm Fanuc FOCAS library redistribution rights before shipping public/client installers (bundle vs customer-supplied drop-in).
- Existing `fanuc/` standalone CLI / Windows Service behavior MUST remain unchanged when launched without `--config-dir`, `--ipc-port`, or `--simulate`.

---

## File Structure

### `fanuc-contracts/` (`net9.0` class library)
- Create: `fanuc-contracts/fanuc-contracts.csproj`
- Create: `fanuc-contracts/Models/VeneerNames.cs` — exact veneer name constants matching `fanuc/collectors/*.cs`.
- Create: `fanuc-contracts/Models/AppConfigModels.cs` — `AppConfig`, `MachineConfig`, `FanucEndpointConfig`, `StrategyConfig`, `HandlerConfig`, collector configs, `MacroMapEntry`, `PmcMapEntry`.
- Create: `fanuc-contracts/Models/TransportModels.cs` — `TransportKind`, `TransportConfig` subclasses.
- Create: `fanuc-contracts/Models/IpcModels.cs` — `IpcEnvelope`, `HealthResponse`, `MachineStatusDto`, `DriverArchitecture`, `IpcTokenMessage`, `IpcReadyMessage`.
- Create: `fanuc-contracts/Serialization/IpcJson.cs` — `Newtonsoft.Json` settings + `SanitizingFloatConverter` (`NaN`/`Infinity` → `null`).
- Create: `fanuc-contracts/Validation/ConfigValidator.cs` — all validation rules from spec §4.3.
- Create: `fanuc-contracts/Yaml/YamlTypeTagEmitter.cs` — `YamlDotNet` emitter adding `!!bool` / `!!int` tags.
- Create: `fanuc-contracts/Yaml/ConfigYamlSerializer.cs` — expanded long-form writer/reader with zero cross-file aliases, system defaults seeding, and `SecretRedactor`.
- Create: `fanuc-contracts/Yaml/DemoMachineFactory.cs` — credential-free 4-machine demo seed (`Null` transport).

### `base-driver` Fork (`Eklavya-San/base-driver`, submodule at `base-driver/`)
- Create: `base/MachineStatusRegistry.cs` — thread-safe per-machine status (`Initializing`/`Offline`/`Ok`/`Failed`, `Stage`, `Error`, monotonic `Sequence`) + `StatusChanged` event.
- Modify: `base/Machine.cs` — guard null `type` in `AddHandlerAsync`/`AddStrategyAsync`/`AddTransportAsync`, record failures with `HasInitFailure = true`, add `InitStrategyAsync(CancellationToken)`.
- Modify: `base/Machines.cs` — record `Add` failures, update `CreateMachines` outer catch (null `Type.GetType` / thrown `type.FullName`), guard null `config["machines"]`, skip sweeping machines with `HasInitFailure || !VeneersApplied`.
- Modify: `base/Strategy.cs` — add virtual `InitializeAsync(CancellationToken)` defaulting to `InitializeAsync()`.

### `fanuc/` (minimal surgical changes)
- Modify: `fanuc/fanuc.csproj` — conditional `<SelfContained Condition="'$(RuntimeIdentifier)' != ''">true</SelfContained>`, `Microsoft.AspNetCore.App` framework reference, `ProjectReference` to `fanuc-contracts`.
- Modify: `fanuc/collectors/Pmc.cs` — extract `PmcValueHelper`, fix `byte` address parse and `float64` two-word assembly.
- Modify: `fanuc/handlers/FanucOne.cs` — two `TelemetryTap` calls (`OnDataArrivalAsync` before early returns, `AfterSweepCompleteAsync`).
- Modify: `fanuc/strategies/FanucExtendedStrategy.cs` — override `InitializeAsync(CancellationToken)`, use `$"FOCAS rc={connect.rc}"`, set `HasInitFailure = true` + `Failed` on outer catch.
- Create: `fanuc/ipc/TelemetryTap.cs`, `fanuc/ipc/IpcOptions.cs`, `fanuc/ipc/IpcServer.cs`.
- Create: `fanuc/simulation/SimulatedMachineRunner.cs`.
- Modify: `fanuc/Program.cs` — parse flags, start `IpcServer`, wire `--simulate` or `Machines.CreateMachines`, guard empty list before `Bootstrap.Stop()`.

### `fanuc-desktop/` (`net9.0` Avalonia UI, 64-bit)
- Core services: `ConfigRepository`, `WindowsJobObject`, `CrashBackoffPolicy`, `SidecarProcessManager`, `TelemetryStore`, `TelemetryClient`, `ConnectionTester`, `TrayService`, `CsvRegisterCodec`.
- Views & ViewModels for all 7 approved screens + `MainWindow`.

### `fanuc-desktop.Tests/` (`net9.0` xUnit)
- `ConfigValidatorTests`, `IpcJsonTests`, `VeneerNamesContractTests`, `MachineStatusRegistryTests`, `MachinesFailureHandlingTests`, `ConfigYamlSerializerTests`, `PmcHelperTests`, `TelemetryTapTests`, `IpcServerTests`, `SidecarSimulateIntegrationTests`, `SidecarRealStartupIntegrationTests`, `ConfigRepositoryTests`, `TelemetryStoreTests`, `CrashBackoffPolicyTests`, `DashboardViewModelTests`, `ConfigViewModelsTests`.

### Packaging & Scripts
- `defaults/config.machines.yml`, `scripts/build-release.sh`, `scripts/build-release.ps1`, `installer/fanuc-driver-studio.iss`, `docs/BUILD.md`.

---

### Task 1: Scaffold `fanuc-contracts` & `fanuc-desktop.Tests`, Verify Project Reference, Add Models, `VeneerNames`, `IpcJson`, and `ConfigValidator`

**Files:**
- Modify: `fanuc/fanuc.csproj` (make `<SelfContained>` conditional so non-RID test builds succeed)
- Create: `fanuc-contracts/fanuc-contracts.csproj`
- Create: `fanuc-contracts/Models/VeneerNames.cs`
- Create: `fanuc-contracts/Models/AppConfigModels.cs`
- Create: `fanuc-contracts/Models/TransportModels.cs`
- Create: `fanuc-contracts/Models/IpcModels.cs`
- Create: `fanuc-contracts/Serialization/IpcJson.cs`
- Create: `fanuc-contracts/Validation/ConfigValidator.cs`
- Create: `fanuc-desktop.Tests/fanuc-desktop.Tests.csproj`
- Test: `fanuc-desktop.Tests/ConfigValidatorTests.cs`
- Test: `fanuc-desktop.Tests/IpcJsonTests.cs`
- Test: `fanuc-desktop.Tests/VeneerNamesContractTests.cs`
- Modify: `fanuc.sln`

**Interfaces:**
- Produces (namespace `FanucStudio.Contracts`):
  - `VeneerNames`: `Machine = "machine"`, `State = "state"`, `Production = "production"`, `Tool = "tool"`, `Alarms = "alarms"`, `Messages = "messages"`, `GCode = "gcode"`, `Axis = "axis"`, `Spindle = "spindle"`, `Macro = "macro"`, `Pmc = "pmc"`, `FocasPerf = "focas_perf"`, `ProgramUpload = "program_upload"`
  - `IpcJson.Settings : JsonSerializerSettings`, `IpcJson.Serialize(object value) : string`, `IpcJson.Deserialize<T>(string json) : T?`
  - `AppConfig`, `MachineConfig`, `FanucEndpointConfig`, `StrategyConfig`, `HandlerConfig`, `AlarmsCollectorConfig`, `MessagesCollectorConfig`, `ProductionDataCollectorConfig`, `GCodeDataCollectorConfig`, `ExternalSubprogramConfig`, `MacroMapEntry`, `PmcMapEntry`, `PathExclusion`
  - `TransportKind { Null, Mqtt, SparkplugB, InfluxLp, Shdr }`, `TransportConfig` subclasses
  - `ValidationSeverity { Warning, Error }`, `ValidationIssue(string MachineId, string FieldPath, ValidationSeverity Severity, string Message)`
  - `ConfigValidator.Validate(AppConfig config) : IReadOnlyList<ValidationIssue>`
  - `DriverArchitecture { Auto, X86, X64 }`, `MachineStatusDto(string MachineId, string Status, string? Stage, string? Error, long Sequence, long TimestampMs)`, `HealthResponse`, `IpcEnvelope`, `IpcTokenMessage`, `IpcReadyMessage`

- [ ] **Step 1: Make `fanuc.csproj` `<SelfContained>` conditional, scaffold `fanuc-contracts` & `fanuc-desktop.Tests`, verify restore/build**

In `fanuc/fanuc.csproj`, replace `<SelfContained>true</SelfContained>` with:
```xml
<SelfContained Condition="'$(RuntimeIdentifier)' != ''">true</SelfContained>
```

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
    <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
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

Run:
```bash
dotnet sln fanuc.sln add fanuc-contracts/fanuc-contracts.csproj fanuc-desktop.Tests/fanuc-desktop.Tests.csproj
dotnet restore fanuc-desktop.Tests/fanuc-desktop.Tests.csproj
```
Expected: Restore exits 0 with **no `NETSDK1031` self-contained error**. (Note: `fanuc` compilation itself requires `base-driver` submodule initialized in Task 2; test `fanuc-desktop.Tests` referencing `fanuc-contracts` directly if `base-driver` is not yet pulled, then re-verify full `dotnet build fanuc-desktop.Tests` at the end of Task 2.)

- [ ] **Step 2: Write failing tests `ConfigValidatorTests.cs`, `IpcJsonTests.cs`, and `VeneerNamesContractTests.cs`**

`ConfigValidatorTests.cs`:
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
        Strategy = new() { StayConnected = true, Collectors = ["MachineInfo", "StateData", "ProductionData"] },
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
}
```

`IpcJsonTests.cs`:
```csharp
using System.Dynamic;
using FanucStudio.Contracts.Serialization;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FanucStudio.Tests;

public class IpcJsonTests
{
    [Fact]
    public void Non_finite_floats_and_doubles_serialize_as_null_in_strict_json()
    {
        dynamic expando = new ExpandoObject();
        expando.nanDouble = double.NaN;
        expando.infDouble = double.PositiveInfinity;
        expando.negInfFloat = float.NegativeInfinity;
        expando.ok = 42.5;
        var dict = new Dictionary<object, object> { ["macro_100"] = expando };

        var json = IpcJson.Serialize(dict);
        var parsed = JObject.Parse(json);

        Assert.Equal(JTokenType.Null, parsed["macro_100"]!["nanDouble"]!.Type);
        Assert.Equal(JTokenType.Null, parsed["macro_100"]!["infDouble"]!.Type);
        Assert.Equal(JTokenType.Null, parsed["macro_100"]!["negInfFloat"]!.Type);
        Assert.Equal(42.5, parsed["macro_100"]!["ok"]!.Value<double>());
    }
}
```

`VeneerNamesContractTests.cs`:
```csharp
using System.Text.RegularExpressions;
using FanucStudio.Contracts.Models;
using Xunit;

namespace FanucStudio.Tests;

public class VeneerNamesContractTests
{
    [Theory]
    [InlineData("MachineInfo.cs", VeneerNames.Machine)]
    [InlineData("StateData.cs", VeneerNames.State)]
    [InlineData("ProductionData.cs", VeneerNames.Production)]
    [InlineData("ToolData.cs", VeneerNames.Tool)]
    [InlineData("Alarms.cs", VeneerNames.Alarms)]
    [InlineData("Messages.cs", VeneerNames.Messages)]
    [InlineData("GCodeData.cs", VeneerNames.GCode)]
    [InlineData("AxisData.cs", VeneerNames.Axis)]
    [InlineData("SpindleData.cs", VeneerNames.Spindle)]
    [InlineData("Macro.cs", VeneerNames.Macro)]
    [InlineData("Pmc.cs", VeneerNames.Pmc)]
    public void Veneer_constant_matches_collector_strategy_apply_name(string file, string expected)
    {
        var path = Path.Combine(FindRepoRoot(), "fanuc", "collectors", file);
        var source = File.ReadAllText(path);
        var match = Regex.Match(source, @"Strategy\.Apply\([^,]+,\s*""([^""]+)""");
        Assert.True(match.Success, $"No Strategy.Apply found in {file}");
        Assert.Equal(expected, match.Groups[1].Value);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "fanuc.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("fanuc.sln not found");
    }
}
```

- [ ] **Step 3: Implement `VeneerNames.cs`, `IpcJson.cs`, models, and `ConfigValidator.cs`**

`fanuc-contracts/Models/VeneerNames.cs`:
```csharp
namespace FanucStudio.Contracts.Models;

public static class VeneerNames
{
    public const string Machine = "machine";
    public const string State = "state";
    public const string Production = "production";
    public const string Tool = "tool";
    public const string Alarms = "alarms";
    public const string Messages = "messages";
    public const string GCode = "gcode";
    public const string Axis = "axis";
    public const string Spindle = "spindle";
    public const string Macro = "macro";
    public const string Pmc = "pmc";
    public const string FocasPerf = "focas_perf";
    public const string ProgramUpload = "program_upload";
}
```

`fanuc-contracts/Serialization/IpcJson.cs`:
```csharp
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace FanucStudio.Contracts.Serialization;

public sealed class SanitizingFloatConverter : JsonConverter
{
    public override bool CanConvert(Type objectType) =>
        objectType == typeof(double) || objectType == typeof(double?) ||
        objectType == typeof(float) || objectType == typeof(float?);

    public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer)
    {
        switch (value)
        {
            case double d when double.IsFinite(d): writer.WriteValue(d); break;
            case double: writer.WriteNull(); break;
            case float f when float.IsFinite(f): writer.WriteValue(f); break;
            case float: writer.WriteNull(); break;
            default: writer.WriteNull(); break;
        }
    }

    public override object? ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer) =>
        reader.TokenType == JsonToken.Null ? null : Convert.ChangeType(reader.Value, Nullable.GetUnderlyingType(objectType) ?? objectType);
}

public static class IpcJson
{
    public static JsonSerializerSettings Settings { get; } = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver(),
        Converters = { new SanitizingFloatConverter() },
        NullValueHandling = NullValueHandling.Include,
        ReferenceLoopHandling = ReferenceLoopHandling.Ignore
    };

    public static string Serialize(object value) => JsonConvert.SerializeObject(value, Settings);
    public static T? Deserialize<T>(string json) => JsonConvert.DeserializeObject<T>(json, Settings);
}
```

Create `AppConfigModels.cs`, `TransportModels.cs`, `IpcModels.cs`, and `ConfigValidator.cs` implementing every rule in spec §4.3.

- [ ] **Step 4: Run contract tests (once Task 2 initializes `base-driver`, full test project builds)**

Run: `dotnet build fanuc-contracts/fanuc-contracts.csproj`
Expected: PASS (0 errors).

- [ ] **Step 5: Commit**

```bash
git add fanuc.sln fanuc/fanuc.csproj fanuc-contracts fanuc-desktop.Tests
git commit -m "feat: scaffold fanuc-contracts, VeneerNames, IpcJson, ConfigValidator, and test project"
```

---

### Task 2: Fork & Patch `base-driver` Submodule (TDD)

**Files:**
- Modify: `.gitmodules`
- Create (in `base-driver` fork): `base-driver/base/MachineStatusRegistry.cs`
- Modify (in `base-driver` fork): `base-driver/base/Machine.cs`, `base-driver/base/Machines.cs`, `base-driver/base/Strategy.cs`
- Test: `fanuc-desktop.Tests/MachineStatusRegistryTests.cs`
- Test: `fanuc-desktop.Tests/MachinesFailureHandlingTests.cs`

**Interfaces:**
- Produces (namespace `l99.driver.@base`):
  - `public enum MachineLifecycleState { Initializing, Offline, Ok, Failed }`
  - `public sealed record MachineStatusEntry(string MachineId, MachineLifecycleState State, string? Stage, string? Error, long Sequence, long TimestampMs);`
  - `public static class MachineStatusRegistry { public static event Action<MachineStatusEntry>? StatusChanged; public static MachineStatusEntry Set(string machineId, MachineLifecycleState state, string? stage = null, string? error = null); public static IReadOnlyList<MachineStatusEntry> Snapshot(); public static void Clear(); }`
  - `public bool HasInitFailure { get; set; }` on `Machine`
  - `public virtual Task InitStrategyAsync(CancellationToken stoppingToken)` on `Machine`
  - `public virtual Task<dynamic?> InitializeAsync(CancellationToken stoppingToken)` on `Strategy`

- [ ] **Step 1: Fork `Ladder99/base-driver` and initialize submodule**

Run:
```bash
gh repo fork Ladder99/base-driver --clone=false
git config submodule.base-driver.url github-personal:Eklavya-San/base-driver.git
git submodule update --init --recursive
```
Expected: `base-driver/base/{Bootstrap,Machine,Machines,Strategy}.cs` exist locally.

- [ ] **Step 2: Write failing tests `MachineStatusRegistryTests.cs` and `MachinesFailureHandlingTests.cs`**

`MachineStatusRegistryTests.cs`:
- Verifies `Set(...)` assigns strictly increasing `Sequence` values per call, updates `Snapshot()`, and fires `StatusChanged`.

`MachinesFailureHandlingTests.cs`:
- Calls `Machines.CreateMachines(config)` with:
  1. A machine specifying a nonexistent transport type (`"l99.driver.fanuc.transports.DoesNotExist, fanuc"`) → asserts `MachineStatusRegistry.Snapshot()` contains `State == Failed`, `Stage == "create"` or `"transport"`, non-empty `Error` mentioning `DoesNotExist`.
  2. Empty `machines: []` → asserts `CreateMachines` succeeds and `RunAsync(token)` returns immediately without throwing.
  3. Null `config["machines"]` → asserts `CreateMachines` returns an empty `Machines` without throwing.

- [ ] **Step 3: Run tests to confirm failure**

Run: `dotnet test fanuc-desktop.Tests --filter "MachineStatusRegistryTests|MachinesFailureHandlingTests"`
Expected: FAIL — `MachineStatusRegistry` does not exist yet (and confirms `fanuc-desktop.Tests` compiles cleanly against `fanuc.csproj` with conditional `<SelfContained>`!).

- [ ] **Step 4: Implement `MachineStatusRegistry.cs` and patch `Strategy.cs`, `Machine.cs`, `Machines.cs`**

`base-driver/base/MachineStatusRegistry.cs`:
```csharp
using System.Collections.Concurrent;

// ReSharper disable once CheckNamespace
namespace l99.driver.@base;

public enum MachineLifecycleState { Initializing, Offline, Ok, Failed }

public sealed record MachineStatusEntry(
    string MachineId,
    MachineLifecycleState State,
    string? Stage,
    string? Error,
    long Sequence,
    long TimestampMs);

public static class MachineStatusRegistry
{
    private static readonly ConcurrentDictionary<string, MachineStatusEntry> Entries = new(StringComparer.Ordinal);
    private static long _sequence;

    public static event Action<MachineStatusEntry>? StatusChanged;

    public static MachineStatusEntry Set(string machineId, MachineLifecycleState state, string? stage = null, string? error = null)
    {
        var seq = Interlocked.Increment(ref _sequence);
        var entry = new MachineStatusEntry(machineId, state, stage, error, seq, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Entries[machineId] = entry;
        StatusChanged?.Invoke(entry);
        return entry;
    }

    public static IReadOnlyList<MachineStatusEntry> Snapshot() =>
        Entries.Values.OrderBy(e => e.MachineId, StringComparer.Ordinal).ToArray();

    public static void Clear()
    {
        Entries.Clear();
        Interlocked.Exchange(ref _sequence, 0);
    }
}
```

In `Strategy.cs`:
```csharp
public virtual Task<dynamic?> InitializeAsync(CancellationToken stoppingToken) => InitializeAsync();
```

In `Machine.cs`:
- Add `public bool HasInitFailure { get; set; }`
- In `AddHandlerAsync(Type? type)`, `AddStrategyAsync(Type? type)`, `AddTransportAsync(Type? type)`:
  - If `type == null`, log error, set `HasInitFailure = true`, call `MachineStatusRegistry.Set(Id, MachineLifecycleState.Failed, stage, $"{stage} type could not be resolved")`, return `this` **before** accessing `type.FullName`.
  - In `catch (Exception ex)`, log `ex`, set `HasInitFailure = true`, call `MachineStatusRegistry.Set(Id, MachineLifecycleState.Failed, stage, ex.Message)`.
- Add `InitStrategyAsync(CancellationToken stoppingToken)`:
```csharp
public async Task InitStrategyAsync(CancellationToken stoppingToken)
{
    Logger.Debug($"[{Id}] Initializing strategy...");
    MachineStatusRegistry.Set(Id, MachineLifecycleState.Initializing);
    await Strategy.InitializeAsync(stoppingToken);
}
```

In `Machines.cs`:
- Guard `if (!config.ContainsKey("machines") || config["machines"] == null) return new Machines();`
- In `Add(dynamic configuration)`, record `MachineStatusRegistry.Set(id, MachineLifecycleState.Failed, "machine", e.Message);` in `catch (Exception e)` and log `e`.
- In `CreateMachines`, resolve each type explicitly with null checks naming the bad type string, AND in the outer `catch (Exception e)` block:
```csharp
catch (Exception e)
{
    logger.Error(e, $"[{machine.Id}] Failed to create machine");
    machine.HasInitFailure = true;
    MachineStatusRegistry.Set(machine.Id, MachineLifecycleState.Failed, "create", e.Message);
    machine.Disable();
}
```
- In `RunMachineAsync(Machine machine, CancellationToken stoppingToken)`:
  - Return immediately if `machine.HasInitFailure`.
  - `try { await machine.InitStrategyAsync(stoppingToken); } catch (OperationCanceledException) { return; }`
  - If `machine.HasInitFailure || !machine.VeneersApplied || stoppingToken.IsCancellationRequested`, return immediately (never sweep a failed or uninitialized machine!).

- [ ] **Step 5: Run ALL tests from Tasks 1 & 2**

Run: `dotnet test fanuc-desktop.Tests`
Expected: PASS (`ConfigValidatorTests`, `IpcJsonTests`, `VeneerNamesContractTests`, `MachineStatusRegistryTests`, `MachinesFailureHandlingTests` ALL green!).

- [ ] **Step 6: Push `base-driver` fork branch and commit submodule pointer**

```bash
git -C base-driver remote add personal github-personal:Eklavya-San/base-driver.git
git -C base-driver checkout -b feat/machine-status-registry
git -C base-driver add base/MachineStatusRegistry.cs base/Machine.cs base/Machines.cs base/Strategy.cs
git -C base-driver commit -m "feat: add MachineStatusRegistry, failure recording, and InitStrategyAsync cancellation"
git -C base-driver push -u personal feat/machine-status-registry
git add .gitmodules base-driver
git commit -m "chore: point base-driver submodule to fork with status registry and cancellation"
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
- Produces: `ConfigYamlSerializer.Load(sys, user, machines) : AppConfig`, `ConfigYamlSerializer.SerializeMachines(config, defaults) : string` (leading & trailing `\n`, `!!bool`/`!!int` tags, inline expanded SHDR/Influx defaults, zero `*` aliases, `machines: []` when empty), `SystemTemplates.LoadFromSystemYaml(string)`, `SecretRedactor.RedactYaml(string)`/`RedactLogLine(string)`, `DemoMachineFactory.CreateFourDemoMachines()`.

- [ ] **Step 1: Write failing `ConfigYamlSerializerTests.cs`**
  - Round-trips all 4 machines from `examples/windows/config.{system,user,machines}.yml` preserving every field.
  - Asserts serialized output contains `!!bool`, `!!int`, and **zero** `<<:` or `*default-` aliases.
  - Concatenates `config.system.yml` + `config.user.yml` + serialized `config.machines.yml` and loads directly through `Bootstrap.Start(new[] { "--config", $"{sys},{user},{machines}", "--nlog", nlog })`.
  - Empty `AppConfig` emits `\nmachines: []\n` and passes `Bootstrap.Start(...)`.
  - `SecretRedactor.RedactYaml` masks `password:` and `token:` values as `***REDACTED***`.
- [ ] **Step 2: Run test to verify failure** — `dotnet test fanuc-desktop.Tests --filter ConfigYamlSerializerTests` → FAIL.
- [ ] **Step 3: Implement `YamlTypeTagEmitter`, `ConfigYamlSerializer`, `SecretRedactor`, `DemoMachineFactory`.**
- [ ] **Step 4: Run test to verify pass** — `dotnet test fanuc-desktop.Tests --filter ConfigYamlSerializerTests` → PASS.
- [ ] **Step 5: Commit** — `git add fanuc-contracts/Yaml fanuc-desktop.Tests/ConfigYamlSerializerTests.cs && git commit -m "feat: add expanded YAML serializer with !!bool/!!int tags and Bootstrap compatibility"`.

---

### Task 4: `Pmc.cs` Bug Fixes, `TelemetryTap`, `FanucOne` Two-Hook Tap, and `FanucExtendedStrategy` Cancellation

**Files:**
- Modify: `fanuc/collectors/Pmc.cs`
- Create: `fanuc/ipc/TelemetryTap.cs`
- Modify: `fanuc/handlers/FanucOne.cs`
- Modify: `fanuc/strategies/FanucExtendedStrategy.cs`
- Test: `fanuc-desktop.Tests/PmcHelperTests.cs`
- Test: `fanuc-desktop.Tests/TelemetryTapTests.cs`

**Interfaces:**
- Produces:
  - `PmcValueHelper.ParseRange(string address, string type)` & `PmcValueHelper.CombineFloat64(int lowWord, int highWord) : double`
  - `TelemetryTap`: `IsEnabled`, `Reader`, `PublishData(string machineId, string veneer, int? path, string? sliceKey, double deltaMs, object data)`, `PublishSweep(string machineId, bool online, bool healthy, double uptimeMs)`

- [ ] **Step 1: Write failing `PmcHelperTests.cs` (`byte` start number + `float64` two-word assembly) and `TelemetryTapTests.cs` (disabled no-op, enabled data/sweep enqueue, `DropOldest` past 2048).**
- [ ] **Step 2: Run tests to verify failure** — `dotnet test fanuc-desktop.Tests --filter "PmcHelperTests|TelemetryTapTests"` → FAIL.
- [ ] **Step 3: Implement changes:**
  1. `Pmc.cs`: extract `PmcValueHelper`, fix `case "byte"` address parse and `case "float64"` combining `ldata[0]` + `ldata[1]`.
  2. `TelemetryTap.cs`: bounded channel (`2048`, `DropOldest`, `SingleReader = true`, `SingleWriter = false`).
  3. `FanucOne.cs`: publish inside `OnDataArrivalAsync` **before** early returns (when `TelemetryTap.IsEnabled && veneer.LastArrivedValue != null`), and inside `AfterSweepCompleteAsync`. Leave `AfterDataArrivalAsync` and `AfterDataChangeAsync` untouched.
  4. `FanucExtendedStrategy.cs`: override `InitializeAsync(CancellationToken stoppingToken)`:
     - Loop `while (!Machine.VeneersApplied && !stoppingToken.IsCancellationRequested)`.
     - On success: `MachineStatusRegistry.Set(Machine.Id, MachineLifecycleState.Ok);`.
     - On `!connect.success`: use **`$"FOCAS rc={connect.rc}"`** (NOT `connect.error`, which does not exist on `Platform.Connect()`'s return object!):
       ```csharp
       MachineStatusRegistry.Set(Machine.Id, MachineLifecycleState.Offline, "connect", $"FOCAS rc={connect.rc}");
       await Task.Delay(SweepMs, stoppingToken);
       ```
     - In `catch (OperationCanceledException)`: return cleanly without setting `Failed`.
     - In outer `catch (Exception ex)`:
       ```csharp
       Logger.Error(ex, $"[{Machine.Id}] Strategy initialization failed");
       Machine.HasInitFailure = true;
       MachineStatusRegistry.Set(Machine.Id, MachineLifecycleState.Failed, "initialize", ex.Message);
       ```
- [ ] **Step 4: Run tests to verify pass** — `dotnet test fanuc-desktop.Tests --filter "PmcHelperTests|TelemetryTapTests"` → PASS.
- [ ] **Step 5: Commit** — `git add fanuc/collectors/Pmc.cs fanuc/ipc/TelemetryTap.cs fanuc/handlers/FanucOne.cs fanuc/strategies/FanucExtendedStrategy.cs fanuc-desktop.Tests/PmcHelperTests.cs fanuc-desktop.Tests/TelemetryTapTests.cs && git commit -m "feat: fix PMC decoding, add TelemetryTap, fix Connect rc reporting and init failure state"`.

---

### Task 5: Loopback Kestrel IPC Server (Single-Reader Broadcaster, Subscribe-Before-Snapshot, Stdin Handshake, Empty-List Guard)

**Files:**
- Modify: `fanuc/fanuc.csproj` (add `<FrameworkReference Include="Microsoft.AspNetCore.App" />` and `<ProjectReference Include="..\fanuc-contracts\fanuc-contracts.csproj" />`)
- Create: `fanuc/ipc/IpcOptions.cs`
- Create: `fanuc/ipc/IpcServer.cs`
- Modify: `fanuc/Program.cs`
- Test: `fanuc-desktop.Tests/IpcServerTests.cs`

**Interfaces:**
- Produces: `IpcOptions.Parse(string[] args)`, `IpcServer` (`BoundPort`, `StartAsync`, `StopAsync`, `ReadTokenFromStdinAsync`, `StartStdinEofMonitor`).

- [ ] **Step 1: Write failing `IpcServerTests.cs`**
  1. Missing/wrong Bearer token returns `401` on `/health`, `/ws`, and `/shutdown`.
  2. Valid Bearer token returns `200` on `/health` with `MachineStatusDto[]`.
  3. **Zero-client drain:** With **0** WebSocket clients connected, publish 100 telemetry items to `TelemetryTap`, wait 200ms, then connect a client — assert those old 100 items are **NOT** delivered (broadcaster already drained them!).
  4. **Subscribe-before-snapshot (no lost transition):** Fire a `MachineStatusRegistry.Set(...)` transition concurrently during `/ws` connect and confirm client receives the latest status with no dropped state, deduplicated by `(MachineId, Sequence)`.
  5. **NaN float payload:** Publish a payload containing `double.NaN` and confirm the received WebSocket JSON frame parses strictly with `null`.
  6. `ReadTokenFromStdinAsync` parses `{"token":"<64-hex>"}\n` and rejects invalid/missing input.
  7. `POST /shutdown` returns `202` and invokes shutdown callback.
- [ ] **Step 2: Run test to verify failure** — `dotnet test fanuc-desktop.Tests --filter IpcServerTests` → FAIL.
- [ ] **Step 3: Implement `IpcOptions`, `IpcServer`, and wire `Program.cs`**
  - Single background broadcaster task started inside `IpcServer.StartAsync` continuously reads `TelemetryTap.Reader.ReadAllAsync(ct)` and writes serialized UTF-8 frames (via `IpcJson.Serialize`) to each connected client's bounded queue (`capacity: 512, DropOldest`). When 0 clients are connected, frames are discarded immediately so late clients never see stale readings.
  - On `/ws` accept:
    1. Create unbounded per-client status queue + subscribe `Action<MachineStatusEntry>` to `MachineStatusRegistry.StatusChanged` **BEFORE** calling `MachineStatusRegistry.Snapshot()`.
    2. Take `var snapshot = MachineStatusRegistry.Snapshot();` and record `Dictionary<string, long> sentSeq = snapshot.ToDictionary(e => e.MachineId, e => e.Sequence);`.
    3. Send one `status` JSON frame per snapshot entry.
    4. Drain the status queue, skipping any entry whose `Sequence <= sentSeq[entry.MachineId]` (otherwise updating `sentSeq` and sending it).
    5. Stream both live status updates and broadcaster telemetry frames concurrently until disconnect/cancel; unsubscribe in `finally`.
  - `Program.cs`: parse `IpcOptions`, set `CurrentDirectory`, read stdin token (exit code 2 if invalid), enable `TelemetryTap`, start `IpcServer`, emit `IPC_READY {"port":<port>}`, monitor stdin EOF → `lifetime.StopApplication()`. After `machines.RunAsync(stoppingToken)` returns, if `options.IpcEnabled && !stoppingToken.IsCancellationRequested`, `try { await Task.Delay(Timeout.Infinite, stoppingToken); } catch (OperationCanceledException) { }` **before** `await Bootstrap.Stop()` and `await ipc.StopAsync()`.
- [ ] **Step 4: Run test to verify pass** — `dotnet test fanuc-desktop.Tests --filter IpcServerTests` → PASS.
- [ ] **Step 5: Commit** — `git add fanuc/fanuc.csproj fanuc/ipc/IpcOptions.cs fanuc/ipc/IpcServer.cs fanuc/Program.cs fanuc-desktop.Tests/IpcServerTests.cs && git commit -m "feat: add Kestrel loopback IPC with single-reader broadcaster and race-free status snapshot"`.

---

### Task 6: Config-Driven `--simulate` Runner (Exact Upstream Veneer Names & Payload Shapes)

**Files:**
- Create: `fanuc/simulation/SimulatedMachineRunner.cs`
- Modify: `fanuc/Program.cs`
- Test: `fanuc-desktop.Tests/SidecarSimulateIntegrationTests.cs`

- [ ] **Step 1: Write failing `SidecarSimulateIntegrationTests.cs`**
  1. Empty `machines: []`: spawn `fanuc --simulate --ipc-port 0 --config-dir <tmp>`, send token over stdin, wait for `IPC_READY`, confirm token absent from child args, confirm process remains alive 1s with `/health` returning `200`, confirm `POST /shutdown` exits `0`.
  2. Configured machine (`SimMill-01` with `MachineInfo`, `StateData`, `ProductionData`, `ToolData`, `GCodeData`, `AxisData`, `SpindleData`, `Macro` `#100`/`#730`, `Pmc` `R0050`/`D0000.0`): assert WebSocket emits ONLY those veneer names using `VeneerNames.*` (`machine`, `state`, `production`, `tool`, `gcode`, `axis`, `spindle`, `macro`, `pmc`, `focas_perf`) — NO unconfigured `alarms`! Assert `macro` payload is dictionary `{ "<id>": { "address": 100, "value": ... } }` and `pmc` payload is `{ "<id>": { "address": "R0050", "type": "word", "value": ... } }`.
- [ ] **Step 2: Run test to verify failure** — `dotnet test fanuc-desktop.Tests --filter SidecarSimulateIntegrationTests` → FAIL.
- [ ] **Step 3: Implement `SimulatedMachineRunner.cs`**
  - Loads enabled machines from `config.machines.yml`, validates with `ConfigValidator` (failed entries record `MachineStatusRegistry.Set(id, Failed, "config", err)`).
  - Emits exact upstream veneer names from `VeneerNames.*` and exact payload shapes verified from `fanuc/veneers/*.cs` (`machine`: `model`, `cnc_type`, `mt_type`, `series`, `version`, `axes`, ...; `state`: `mode`, `execution`, `emergency`, `alarm`, `timers`, `override`, `modal`; `production`: `program.executing`, `program.current`, `program.selected`, `pieces`, `timers.cycle_time_ms`; `tool`: `tool`, `group`; `gcode`: `blocks`; `axis`: `number`, `name`, `feed`, `load`, `servo_temp`, `coder_temp`, `power`, `alarms`, `position`, `motion`; `spindle`: `number`, `name`, `speed`, `load`, `maxrpm`, `gearratio`, `temperature`, `power`, `status_lnk`, `error`, `warning`; `alarms`: `{ alarms: {} }`; `messages`: `{ messages: {} }`; `macro`: `dict[id] = { address, value }`; `pmc`: `dict[id] = { address, type, value }`; `focas_perf`: `{ sweep_ms, invocation: { count, max_method, max_ms, min_ms, avg_ms, sum_ms, failed_methods } }`).
- [ ] **Step 4: Build & run tests** — `dotnet build fanuc/fanuc.csproj && dotnet test fanuc-desktop.Tests --filter SidecarSimulateIntegrationTests` → PASS.
- [ ] **Step 5: Commit** — `git add fanuc/simulation/SimulatedMachineRunner.cs fanuc/Program.cs fanuc-desktop.Tests/SidecarSimulateIntegrationTests.cs && git commit -m "feat: add config-driven --simulate runner matching exact upstream veneer shapes"`.

---

### Task 7: Non-Simulated Startup Tests & Real/Emulated Controller Verification Gate (Before UI Tasks)

**Files:**
- Test: `fanuc-desktop.Tests/SidecarRealStartupIntegrationTests.cs`
- Create: `docs/CONTROLLER_VERIFY.md` (exact commands + checklist for real CNC or NCGuidePro/Focas emulator check)

- [ ] **Step 1: Write `SidecarRealStartupIntegrationTests.cs` (NO `--simulate` flag!)**
  1. **Bad transport type:** Write `config.machines.yml` with an enabled machine whose `transport` is `l99.driver.fanuc.transports.DoesNotExist, fanuc`. Spawn real `fanuc --ipc-port 0 --config-dir <tmp>` (without `--simulate`), send token over stdin, wait for `IPC_READY`, assert `/health` and WebSocket `STATUS` snapshot contain `status: "failed"`, `stage: "create"` or `"transport"`, error referencing `DoesNotExist`, and assert `POST /shutdown` exits `0`.
  2. **Unreachable IP (when native FOCAS lib loads on Linux x64 / Windows x86/x64):** Write `config.machines.yml` with `192.0.2.1:8193`, `timeout_s: 1`, `Null` transport. Spawn real `fanuc --ipc-port 0 --config-dir <tmp>` (without `--simulate`, skip only on macOS arm64 where no native FOCAS lib exists via runtime check with clear skip message). Assert machine status transitions `initializing` → `offline` with error containing `FOCAS rc=` (does **not** crash or silently vanish), and assert `POST /shutdown` exits cleanly within 5s!
- [ ] **Step 2: Run non-simulated startup tests**
  Run: `dotnet test fanuc-desktop.Tests --filter SidecarRealStartupIntegrationTests`
  Expected: Bad-transport test PASS on all OSes; unreachable-IP test PASS on Linux x64 / Windows x86/x64 (skipped on macOS with explicit note).
- [ ] **Step 3: Real or emulated controller verification gate (before starting UI tasks)**
  - Run `fanuc --ipc-port 0 --config-dir <tmp>` (no `--simulate`) against a physical Fanuc CNC or Fanuc NCGuidePro / FOCAS emulator on Windows or Linux.
  - Capture one WebSocket sample of each veneer (`machine`, `state`, `production`, `tool`, `gcode`, `axis`, `spindle`, `alarms`, `messages`, `macro`, `pmc`, `focas_perf`).
  - Confirm every field name consumed by `TelemetryStore` matches real output verbatim and all JSON parses strictly (no unescaped `NaN`/`Infinity`). Record captured verification notes in `docs/CONTROLLER_VERIFY.md`.
- [ ] **Step 4: Commit** — `git add fanuc-desktop.Tests/SidecarRealStartupIntegrationTests.cs docs/CONTROLLER_VERIFY.md && git commit -m "test: verify non-simulated startup failure paths and document controller verification"`.

---

### Task 8: `fanuc-desktop` Core Services & Unit Tests

**Files:**
- Create: `fanuc-desktop/fanuc-desktop.csproj`
- Create: `fanuc-desktop/Services/{ConfigRepository,WindowsJobObject,CrashBackoffPolicy,SidecarProcessManager,TelemetryStore,TelemetryClient,ConnectionTester,TrayService,CsvRegisterCodec}.cs`
- Test: `fanuc-desktop.Tests/{ConfigRepositoryTests,TelemetryStoreTests,CrashBackoffPolicyTests}.cs`
- Modify: `fanuc.sln`, `fanuc-desktop.Tests/fanuc-desktop.Tests.csproj`

- [ ] **Step 1: Scaffold `fanuc-desktop.csproj`** (`Avalonia`, `Avalonia.Desktop`, `FluentAvaloniaUI`, `CommunityToolkit.Mvvm`, `LiveChartsCore.SkiaSharpView.Avalonia`, ref `fanuc-contracts`) and add to `fanuc.sln` + test project.
- [ ] **Step 2: Write failing tests** for:
  - `ConfigRepositoryTests`: empty `machines: []`, Unix `0700` dirs / `0600` files for live YAML + `.tmp` + `.bak`, max 10 backups, redacted `.zip` excludes raw live YAML & `backups/`, corrupt YAML returns line/col without overwriting.
  - `TelemetryStoreTests`: consumes `VeneerNames.*` constants; slow machine sweeping at 4s stays Fresh past 5s (`observedSweepMs` EWMA); `online == false` marks Stale immediately; `max(10 * observedSweepMs, 30000)` offline clears motion readouts while keeping static `machine` (`SysInfo`); `focas_perf.invocation.failed_methods` is machine-level only; `status: "failed"` sets failed card state.
  - `CrashBackoffPolicyTests`: `1s`, `2s`, `null` on 3rd crash within 60s; resets after 60s.
- [ ] **Step 3: Run tests to verify failure** — `dotnet test fanuc-desktop.Tests --filter "ConfigRepositoryTests|TelemetryStoreTests|CrashBackoffPolicyTests"` → FAIL.
- [ ] **Step 4: Implement all services** (`ConfigRepository` with `UnixCreateMode`, `WindowsJobObject`, `CrashBackoffPolicy`, `SidecarProcessManager` with stdin token pipe + `IPC_READY` + 5,000-line redacted ring buffer + `/health` watchdog, `TelemetryStore` with 10 Hz `DispatcherTimer`, `TelemetryClient` with `Authorization: Bearer`, `ConnectionTester`, `TrayService` + Linux fallback, `CsvRegisterCodec`).
- [ ] **Step 5: Run tests to verify pass** — `dotnet test fanuc-desktop.Tests --filter "ConfigRepositoryTests|TelemetryStoreTests|CrashBackoffPolicyTests"` → PASS.
- [ ] **Step 6: Commit** — `git add fanuc.sln fanuc-desktop fanuc-desktop.Tests && git commit -m "feat: add desktop core services (config repo, sidecar manager, telemetry store, tray)"`.

---

### Task 9: Desktop Shell, Live Dashboard (A) & Machine Live Detail (A)

**Files:**
- Create: `fanuc-desktop/{Program.cs,App.axaml,App.axaml.cs}`
- Create: `fanuc-desktop/ViewModels/{MainWindowViewModel,DashboardViewModel,MachineDetailViewModel}.cs`
- Create: `fanuc-desktop/Views/{MainWindow,DashboardView,MachineDetailView}.axaml(.cs)`
- Test: `fanuc-desktop.Tests/DashboardViewModelTests.cs`

- [ ] **Step 1: Write failing `DashboardViewModelTests.cs`** (empty state + `SeedDemoMachinesCommand`, status filters + search, `Failed to Load` card with navigation links, `IsStale` + age badge).
- [ ] **Step 2: Run test to verify failure.**
- [ ] **Step 3: Implement shell & views** using `VeneerNames.*` keys exclusively (72px rail, top status strip with `Apply & Restart`, Dashboard Status Cards Grid, Machine Detail sticky header + 6 tabs including `LiveChartsCore` sweep latency plot & `focas_perf.failed_methods` on Diagnostics).
- [ ] **Step 4: Build & test** — `dotnet build fanuc-desktop/fanuc-desktop.csproj && dotnet test fanuc-desktop.Tests --filter DashboardViewModelTests` → PASS.
- [ ] **Step 5: Commit** — `git add fanuc-desktop fanuc-desktop.Tests/DashboardViewModelTests.cs && git commit -m "feat: add Avalonia shell, Live Dashboard cards, and tabbed Machine Detail view"`.

---

### Task 10: Configuration & Diagnostics Screens (Machines B, Collectors B, Macro/PMC A, Transports A, Logs A)

**Files:**
- Create: `fanuc-desktop/ViewModels/{MachinesManager,CollectorsSettings,MacroPmcMapper,Transports,LogsSettings}ViewModel.cs`
- Create: `fanuc-desktop/Views/{MachinesManager,CollectorsSettings,MacroPmcMapper,Transports,LogsSettings}View.axaml(.cs)`
- Test: `fanuc-desktop.Tests/ConfigViewModelsTests.cs`

- [ ] **Step 1: Write failing `ConfigViewModelsTests.cs`** (`Add`/`Duplicate`/`Delete`/`Discard`/`CanApply`, CSV Macro/PMC round-trip + live readback, transport switching + expanded Scriban defaults, log level/search filter).
- [ ] **Step 2: Run test to verify failure.**
- [ ] **Step 3: Implement all 5 views and view models** (Master–Detail Machines Manager, Sub-Nav Collectors Workbench, Tabbed Spreadsheet Macro/PMC Grid, 5-card Transports with masked secrets + Test Connection, Unified Diagnostics Tabs with permanent sidecar control bar, `Auto`/`win-x86`/`win-x64`, `Simulate` toggle, redacted `.zip` export, backup restore).
- [ ] **Step 4: Build & run full suite** — `dotnet build fanuc.sln && dotnet test fanuc-desktop.Tests` → PASS.
- [ ] **Step 5: Commit** — `git add fanuc-desktop fanuc-desktop.Tests/ConfigViewModelsTests.cs && git commit -m "feat: add Machines Manager, Collectors, Macro/PMC, Transports, and Logs/Settings views"`.

---

### Task 11: Packaging Scripts, Empty Default Config & Build Docs

**Files:**
- Create: `defaults/config.machines.yml` (`machines: []`)
- Create: `scripts/build-release.sh` (Linux x64: `-p:DefineConstants=LINUX64`, normalized `nlog.config` forward slashes, `.tar.gz` + `.AppImage`/`.deb` when tools present)
- Create: `scripts/build-release.ps1` (Windows x64 UI + `win-x86` default `FWLIB32.dll` + `win-x64` `-p:DefineConstants=WIN64`, portable `.zip` + Inno Setup if `iscc` present)
- Create: `installer/fanuc-driver-studio.iss`
- Create: `docs/BUILD.md` (prerequisites, `WIN64`/`LINUX64` defines, Simulate Mode dev run, **open Fanuc FOCAS DLL redistribution gate** before shipping installers, manual smoke checklist)

- [ ] **Step 1: Write `defaults/config.machines.yml`, scripts, `.iss`, and `docs/BUILD.md`.**
- [ ] **Step 2: Verify script syntax & full test suite** — `bash -n scripts/build-release.sh && dotnet test fanuc-desktop.Tests` → PASS.
- [ ] **Step 3: Commit** — `git add defaults scripts installer docs/BUILD.md && git commit -m "chore: add Windows/Linux release build scripts, empty defaults, and build docs"`.
