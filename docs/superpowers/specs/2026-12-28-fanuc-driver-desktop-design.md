# Fanuc Driver Studio — Desktop Application Design Spec

**Date:** 2026-12-28  
**Status:** Draft (pending final user review)  
**Target Repository:** `/Users/eklavya/git-personal/fanuc-driver`

---

## 1. Purpose & Scope

Fanuc Driver Studio is a native cross-platform desktop application that gives clients a unified GUI to configure `fanuc-driver` machines, manage the local collector lifecycle, and monitor live CNC telemetry on a dashboard — without editing YAML files or running headless CLI scripts.

### Confirmed Decisions
- **Target OSes:** Windows (x64 UI bundling both `win-x86` and `win-x64` driver sidecars) and Linux (`linux-x64` UI + sidecar). Native macOS FOCAS is out of scope because Fanuc does not ship macOS FOCAS libraries; `--simulate` mode allows full UI/IPC development and QA on macOS, Linux, and Windows without physical CNC hardware.
- **Deployment model:** Single bundled desktop install that runs and controls the local `fanuc-driver` process directly as a managed child sidecar.
- **v1 scope:** Full machine configuration (connection, polling, collectors, path/axis/spindle exclusions, Macro/PMC maps, handler filters, external subprogram extraction, and optional output transports) plus live telemetry dashboard for all active machines.
- **Scale & window behavior:** Typical fleet of 1–25 machines per client PC. Closing the window minimizes to the system tray and keeps collecting; quitting from the tray (or menu) shuts down the sidecar cleanly.
- **UI framework:** Avalonia UI (`.NET 9`) + `CommunityToolkit.Mvvm` — single language/toolchain across the solution, offline-safe (no WebView2/WebKitGTK dependency), low RAM overhead, native `TrayIcon`, and crisp rendering on Windows and Linux.

### Out of Scope for v1
- Remote multi-host fleet management (controlling `fanuc-driver` running on separate servers).
- Local historical time-series database (SQLite/Influx embedded) or shift OEE reporting.
- Editing raw `config.system.yml` Scriban generator templates visually beyond a collapsible text editor for transport overrides.
- macOS native FOCAS support or ARMv7/ARM64 edge packaging.

---

## 2. Solution Architecture & Project Boundaries

`fanuc.sln` keeps the existing `fanuc/` executable intact and adds three projects:

```text
fanuc.sln
├── fanuc/                     # Existing .NET 9 collector (minimal surgical hooks)
├── fanuc-contracts/           # Shared .NET 9 class library (config models, validation, IPC DTOs)
├── fanuc-desktop/             # Avalonia UI (.NET 9, 64-bit) desktop application
└── fanuc-desktop.Tests/       # xUnit unit & integration tests
```

### 2.1 `fanuc-contracts` (`net9.0` class library)
Zero UI dependencies and zero native FOCAS dependencies. Shared directly by `fanuc/` and `fanuc-desktop/`.
- **Config models:** `AppConfig`, `MachineConfig`, `FanucEndpointConfig`, `StrategyConfig`, `HandlerConfig`, `CollectorSettings` (`Alarms`, `Messages`, `ProductionData`, `GCodeData`, `ProductionDataExternalSubprogramDetails`, `MacroMapEntry`, `PmcMapEntry`), and transport configs (`NullTransportConfig`, `MqttTransportConfig`, `SparkplugBTransportConfig`, `InfluxLpTransportConfig`, `ShdrTransportConfig`).
- **YAML serializer/loader:** Built on `YamlDotNet`, reads/writes `config.machines.yml` in `fanuc-driver`'s long form. The writer emits `!!bool` and `!!int` on typed scalars, matching the examples. `config.machines.yml` contains fully expanded machine blocks with **no cross-file aliases** (default SHDR/Influx transformers and model generator blocks are expanded inline from `config.system.yml` defaults when a machine is created or edited).
- **Validator (`ConfigValidator`):** Returns structured `ValidationIssue(machineId, fieldPath, severity, message)` objects used before saving/applying configs.
- **IPC DTOs & serialization:** `TelemetryEnvelope`, `SweepPayload`, `ObservationMeta`, `HealthResponse`, `IpcEnvelope`, `DriverArchitecture` (`Auto`, `X86`, `X64`), shared `VeneerNames` constants (matching `Strategy.Apply` names in `fanuc/collectors/*.cs`: `machine`, `state`, `production`, `tool`, `alarms`, `messages`, `gcode`, `axis`, `spindle`, `macro`, `pmc`, `focas_perf`, `program_upload`), and `IpcJson` (`Newtonsoft.Json` 13.0.3 with `SanitizingFloatConverter` serializing `NaN`/`Infinity`/`-Infinity` to JSON `null`).

### 2.2 `fanuc/` (Minimal Surgical Changes)
Existing standalone CLI / Windows Service behavior MUST remain unchanged when launched without the new flags.
- **CLI flags** parsed in `Program.cs`:
  - `--config-dir <path>`: Sets `Directory.SetCurrentDirectory(path)` (defaults to `AppDomain.CurrentDomain.BaseDirectory` when omitted). Required because `C:\Program Files\...` and Linux AppImage/`/opt/...` are read-only.
  - `--ipc-port <port>`: Enables the loopback-only HTTP/WebSocket IPC server on `127.0.0.1:<port>`. No secret is passed on the command line or via environment variables; the bearer token is delivered over the stdin pipe (see §4.4).
  - `--simulate`: Runs `SimulatedMachineRunner` instead of native FOCAS calls. It reads the **configured enabled machines** from `config.machines.yml` and generates deterministic synthetic telemetry matching each machine's enabled collectors, `sweep_ms`, `path`/`exclusions`, `Macro.map`, and `Pmc.map` entries, flowing through the exact same `TelemetryTap` → WebSocket pipeline.
- **Telemetry tap (`TelemetryTap`):**
  - Static/singleton bounded `Channel<TelemetryEnvelope>` (capacity 2,048, `BoundedChannelFullMode.DropOldest`) — disabled (no-op) when `--ipc-port` is not set.
  - Hooked in `FanucOne.cs` at **two places only** (zero duplicate emissions):
    1. Inside `OnDataArrivalAsync`, **before** any early returns (`change_only` / `skip_internal`), publishing `veneer.LastArrivedValue` when non-null.
    2. Inside `AfterSweepCompleteAsync`, publishing `SWEEP_END` (`online`, `healthy`, `uptime_ms`).
  - Transport publishing behavior (`AfterDataArrivalAsync` / `AfterDataChangeAsync`) remains 100% unchanged.
- **Offline CNC startup & cancellation:** `FanucExtendedStrategy.InitializeAsync` currently loops `while (!Machine.VeneersApplied)` without observing cancellation or reporting connection progress. Update `InitializeAsync(CancellationToken)` to observe the host `CancellationToken` (exiting cleanly on shutdown/restart even when a CNC is offline), emit `initializing` or `offline` (`$"FOCAS rc={connect.rc}"`) while retrying, and on unexpected exceptions set `Machine.HasInitFailure = true` + `Failed` so the machine never stays stuck in `Initializing` or enters sweeping.
- **Empty machine list shutdown guard:** When `config.machines.yml` has zero enabled machines, `machines.RunAsync(stoppingToken)` returns immediately. In IPC mode, `Program.cs` MUST `await Task.Delay(Timeout.Infinite, stoppingToken)` (catching `OperationCanceledException`) before calling `Bootstrap.Stop()` so Kestrel IPC, `/health`, `/ws`, and NLog remain alive until `POST /shutdown` or stdin EOF cancels `stoppingToken`.
- **Machine initialization & component failure reporting (`base-driver` change):**
  - `base-driver`'s `Machines._machines` is private and `Machine.Add*Async` catches transport, strategy, and handler failures internally, so reflection or NLog scraping from `Program.cs` cannot reliably detect broken entries (a machine with an invalid transport still exists in `_machines`).
  - Make a small targeted change in `base-driver` (via a fork such as `Eklavya-San/base-driver` pointed to by the `base-driver` submodule) that records every machine initialization and `Add*Async` component failure (`machineId`, `stage`, exception message) in a public thread-safe status registry / event read by `fanuc/`.
  - `fanuc/` exposes that per-machine status dictionary (`initializing` | `offline` | `ok` | `failed` + error) in `GET /health` **and sends a full snapshot of every configured machine's status whenever a WebSocket client connects** (status state is stored separately from the bounded `Channel<TelemetryEnvelope>` so `DropOldest` can never discard status updates). Live status transitions are also pushed as `STATUS` frames. The UI displays failed entries as red **`Failed to Load`** cards on the Live Dashboard with links to **Machines Manager** and **Logs**.
- **Targeted upstream collector bug fixes (in scope):**
  - `fanuc/collectors/Pmc.cs`: `case "byte":` currently leaves `s_number = 0` instead of parsing `ushort.Parse(address.Substring(1))`. Fix this so `byte` PMC mappings read the requested address.
  - `fanuc/collectors/Pmc.cs`: `case "float64":` currently passes `nr.response.pmc_rdpmcrng.buf.ldata[0]` (32-bit int) to `BitConverter.Int64BitsToDouble`. Fix to combine the two 32-bit words (`ldata[0]` and `ldata[1]`) into a 64-bit integer matching Fanuc PMC byte order, covered by a unit test on the helper.
- **Prerequisite:** Initialize the `base-driver` git submodule (`git submodule update --init --recursive`) and point it at the fork containing the small failure-recording hook before building `fanuc/`.

### 2.3 `fanuc-desktop` (`net9.0` Avalonia UI, 64-bit)
- **Libraries:** `Avalonia` + `Avalonia.Desktop`, `FluentAvaloniaUI` (for crisp Windows/Linux native consistency), `CommunityToolkit.Mvvm`, `LiveChartsCore.SkiaSharpView.Avalonia` (for rolling charts on Diagnostics/Detail), `YamlDotNet` (via `fanuc-contracts`).
- **Core services:**
  - `ConfigRepository`: Loads/saves YAML files in the user-writable config dir with atomic writes and `.bak` backups; manages `studio-settings.json`.
  - `SidecarProcessManager`: Selects sidecar binary (`drivers/win-x86/fanuc.exe`, `drivers/win-x64/fanuc.exe`, or `drivers/linux-x64/fanuc`), generates a per-launch 32-byte random token, spawns the child with `--config-dir <path> --ipc-port 0` (plus `--simulate` when enabled) and redirected stdin/stdout/stderr, writes `{"token":"<hex>"}\n` over stdin immediately (holding stdin open), attaches Windows Job Object (`KILL_ON_JOB_CLOSE`) on Windows, captures stdout/stderr to an in-memory ring buffer (5,000 lines), waits for `IPC_READY {"port":...}` on stdout, polls `/health`, calls `POST /shutdown` on stop/quit, and implements crash backoff.
  - `TelemetryClient`: `ClientWebSocket` connecting to `ws://127.0.0.1:<port>/ws` with `Authorization: Bearer <token>`, deserializing envelopes into `TelemetryStore`.
  - `TelemetryStore`: Thread-safe concurrent store keyed by `(machineId, pathNumber, veneerName, sliceKey)` plus latest `SweepState`, `MachineStatus` (`initializing` | `offline` | `ok` | `failed`), smoothed observed sweep interval, and machine-level `FocasPerf`. Tracks per-entry `LastArrivedAtUtc` and marks readings **Stale** or **Unavailable** from age and `online` state (see §5.1). Batches UI notifications at 10 Hz (`DispatcherTimer`, 100 ms interval) so high-frequency sweeps never freeze the UI thread.
  - `ConnectionTester`: Pre-apply diagnostic checks — TCP port probe for FOCAS endpoints (`ip:port`), MQTT broker TCP/WS connect check, InfluxDB `/health` HTTP check, and SHDR local port bind check.
  - `TrayService`: Avalonia `TrayIcon` with menu items (`Open Studio`, `Start Collector` / `Stop Collector`, `Restart Collector`, `Quit`). Closing the main window hides it instead of exiting while minimizing to tray is enabled.

### 2.4 `fanuc-desktop.Tests` (xUnit)
Covers shared contract logic, YAML compatibility, validation, `TelemetryStore`, IPC auth, and sidecar lifecycle (using `--simulate` or lightweight test host stubs).

---

## 3. UI Screens & Navigation

Single persistent left navigation rail (`72px` compact icon+label rail) with a slim top status strip showing overall collector state (`Running` / `Stopped` / `Faulted`), online machine count, and an `Apply & Restart` badge whenever draft config changes exist.

All 7 screens follow the approved recommended layouts:

| # | Screen | Layout | Key Elements & Interactions |
|---|---|---|---|
| 1 | **Live Dashboard** | **Status Cards Grid (A)** | Summary pills (`Running`, `Hold`, `Alarm`, `Failed/Offline`), search box, status filter dropdown, `+ Machine` shortcut. Responsive card grid per enabled machine showing mode/execution badge, CNC model & endpoint, active program, spindle RPM/load bar, parts progress bar, F/R/S overrides, sweep latency (ms), staleness indicator, and active alarm or `Failed to Load` banner. Empty state when `machines: []` offers **Add Machine** and **Seed 4 Demo Machines** (credential-free, `Null` transport). Clicking a card opens **Machine Live Detail**. |
| 2 | **Machine Live Detail** | **Tabbed Telemetry Console (A)** | Sticky header (`Machine ID`, model, path selector, mode, execution, E-stop, active tool, sweep ms). Tabs: **Overview** (state, overrides, timers, production KPIs, active program), **Axes & Spindles** (DRO table for abs/mach/dist/rel + servo/coder temps + loads; spindle cards), **Alarms & Messages** (active/cleared stateful lists with timestamps), **G-Code** (current executing block buffer), **Macro & PMC** (live table of mapped entries), **Diagnostics** (`FocasPerf` sweep history chart + failed methods + raw latest JSON snapshot). |
| 3 | **Machines Manager** | **Master–Detail Split Configurator (B)** | Left list of all configured machines with search, health dot, enabled toggle, `+ New`, `Duplicate`, and `Delete`, plus unsaved-change dot per machine. Right pane hosts tabbed editing (`Connection`, `Collectors`, `Output`, `Macro & PMC`, `YAML Preview`) and bottom `Save Draft` / `Discard` / `Apply & Restart` bar. |
| 4 | **Collectors & Connection** | **Sub-Nav Settings Workbench (B)** | Integrated into the Machines Manager right pane (and deep-linkable). Left mini-nav switches between: **General & Timing** (`ip`, `port`, `timeout_s`, `sweep_ms`, `stay_connected`), **Collectors** (checklist for all standard + dump collectors with inline options: `Alarms.stateful`, `Messages.stateful`, `ProductionData.unsupported`, `GCodeData.block_counter` & `buffer_length`), **Path/Axis Exclusions** (per-path skip list / `%` whole path), **Handler Filters** (`change_only`, `iso8601`, `skip_internal`), **External Subprograms** (`ProductionDataExternalSubprogramDetails` file map, line count/show/keep, regex properties), and **YAML Preview**. |
| 5 | **Macro & PMC Mapper** | **Tabbed Spreadsheet Grid (A)** | `PMC Registers` tab and `Macro Variables` tab. Inline editable grid with instant validation (duplicate IDs, valid address regex, supported types `bit`/`byte`/`word`/`long`/`float32`/`float64`, valid path array or `%` wildcard). Displays a live **Current Value** column pulled from `TelemetryStore` when the machine is running. Supports `Add Row`, `Delete`, `Import CSV`, and `Export CSV`. |
| 6 | **Output Transports** | **Selector Cards + Form (A)** | Five selectable transport cards: **Null (Local Only)**, **MQTT JSON** (tcp/ws, host, port, anonymous/user/password, `publish_model`, topic template), **SparkplugB** (overrides `scada_id`/`group_id`/`node_id`/`device_id`, broker, auth, `reconnect_s`), **InfluxDB LP** (host, org, bucket, masked token), and **MTConnect SHDR** (`device_key`, `device_name`, port, `heartbeat_ms`, `filter_duplicates`). Includes **Test Connection** button and a collapsible **Advanced Scriban Templates** editor (seeded from `config.system.yml` defaults and written expanded into `config.machines.yml` with no cross-file aliases). |
| 7 | **Logs, Runtime & App Settings** | **Unified Diagnostics Tabs (A)** | Permanent top sidecar control bar (status dot, PID, active arch `win-x86`/`win-x64`/`linux-x64`, IPC state, uptime, `Start` / `Stop` / `Restart`). Tabs: **Live Console** (level filter `DEBUG/INFO/WARN/ERROR`, search, follow-tail, copy/clear), **Log Archives** (lists `logs/driver.*.log`, view/open folder/export redacted `.zip`), **Runtime & Arch** (Windows driver arch selector: `Auto`, `win-x86`, `win-x64`; Linux `linux-x64`; `Simulate / Mock Mode` toggle; minimize-to-tray toggle; theme light/dark/system), **Config Files & Backup** (shows active config dir, open folder, export YAML bundle, restore from `.bak`, reset to defaults). |

---

## 4. Config Persistence, Validation & IPC Protocol

### 4.1 User-Writable Config Directory
Created automatically on first launch by copying baseline files from bundled `defaults/`:
- **Windows:** `%LOCALAPPDATA%\FanucDriverStudio\`
- **Linux:** `$XDG_CONFIG_HOME/fanuc-driver-studio/` (fallback `~/.config/fanuc-driver-studio/`)

Files stored:
- `config.system.yml` — shipped defaults with standard anchors (`default-influx-transformers`, `default-shdr-model-genny`, `default-shdr-transformers`, base transport/machine anchors).
- `config.user.yml` — kept valid for `fanuc-driver` compatibility (minimal valid YAML section).
- `config.machines.yml` — shipped **empty** (`machines: []`) with zero sample machines, credentials, or enabled dummy entries; machines added by the user are written as fully expanded **long-form** blocks (`enabled`, `type`, `strategy`, `handler`, `transport`, and per-component sections including expanded transformer/generator templates) with **no cross-file aliases**, using `!!bool` and `!!int` tags on typed scalars. (`examples/windows/config.machines.yml` is kept strictly for documentation and test fixtures.)
- `nlog.config` — writes rotating logs to `<config-dir>/logs/driver.${shortdate}.log` and stdout.
- `studio-settings.json` — desktop-only settings (`driverArch`: `Auto | X86 | X64`, `simulateMode`: `bool`, `minimizeToTray`: `bool`, `theme`: `System | Light | Dark`, `lastSelectedMachineId`).
- `backups/` — keeps the last 10 timestamped `config.machines.<yyyyMMdd-HHmmss>.yml.bak` files.

### 4.2 Atomic Writes & Apply Flow
1. User edits draft config in memory (`ConfigDraft`).
2. `ConfigValidator` runs continuously and displays field-level errors and a summary banner. **Apply & Restart** is blocked when any `Error`-severity issue exists (`Warning` issues allow apply after confirmation).
3. On **Apply & Restart**:
   - Copy current `config.machines.yml` into `backups/` (on Linux, create both the `.tmp` file and every `.bak` file with `UnixFileMode.UserRead | UnixFileMode.UserWrite` / `0600` at creation time inside a `0700` `backups/` directory — never create world-readable and `chmod` afterward).
   - Serialize new YAML to `config.machines.yml.tmp` (with `0600` creation mode on Linux), flush (`FileStream.Flush(flushToDisk: true)`), then atomically replace via `File.Move(tmp, target, overwrite: true)`.
   - Restart the sidecar cleanly (`POST /shutdown` with 5s grace → kill fallback → spawn new sidecar → send token via stdin → wait for `IPC_READY` and `/health` within 10s → reconnect `/ws`).

### 4.3 Validation Rules
- **Machine ID:** required, unique, matches `^[A-Za-z0-9_-]{1,64}$`.
- **Fanuc endpoint:** valid IPv4/IPv6/hostname, port `1..65535`, `timeout_s > 0` (`1..60`), `sweep_ms >= 50`.
- **Collectors:** at least one collector recommended (empty list produces warning). `GCodeData.buffer_length >= 64`.
- **Macro map:** unique `id` per machine; `address` integer in **`0..32767`** (matches the `(short)` cast in `fanuc/collectors/Macro.cs` and prevents signed `Int16` overflow); `path` non-empty list of positive path integers or `"%"` (warns if empty because `Macro.cs` skips empty paths).
- **PMC map:** unique `id` per machine; `type` in `{bit, byte, word, long, float32, float64}`; `address` matches `^[GFYXARTKCDMNEZ]\d+\.[0-7]$` for `bit` and `^[GFYXARTKCDMNEZ]\d+$` for all other types (matching all 14 `f_adr_type` prefixes in `fanuc/collectors/Pmc.cs`).
- **Transports:**
  - `MQTT`: `net.type` in `{tcp, ws}`, valid `ip`, port `1..65535`, non-empty `topic`; when `anonymous: false`, non-empty `user`.
  - `SpB`: valid `ip`, port `1..65535`, `reconnect_s >= 1`; when `anonymous: false`, non-empty `user`.
  - `InfluxLP`: valid HTTP/HTTPS `host` URI, non-empty `org`, `bucket`, and `token`.
  - `SHDR`: valid `device_name`, port `1..65535`, `heartbeat_ms >= 1000`. Two enabled machines MUST NOT share the same SHDR listening port (validator error).

### 4.4 Loopback IPC Contract & Stdin Token Handshake
The sidecar runs **loopback-only ASP.NET Core Kestrel** (`<FrameworkReference Include="Microsoft.AspNetCore.App" />` in `fanuc/fanuc.csproj`) bound to `IPAddress.Loopback` (`127.0.0.1`) — zero extra NuGet packages, native ephemeral port binding (`options.Listen(IPAddress.Loopback, 0)`), and consistent non-admin behavior across Windows (`win-x86`/`win-x64`) and Linux (`linux-x64`) without URL reservations.

**Startup handshake (no secret on command line):**
1. Parent spawns sidecar with `--ipc-port 0` (plus `--config-dir <path>` and optional `--simulate`) and redirected `stdin`/`stdout`/`stderr`.
2. Parent writes one UTF-8 line to `stdin`: `{"token":"<64-hex-chars>"}\n` and keeps `stdin` open for the child's lifetime.
3. Sidecar reads the first line from `stdin` (5s timeout; exits non-zero if missing/malformed), starts Kestrel on `127.0.0.1:0`, reads the assigned port from `IServerAddressesFeature`, and prints `IPC_READY {"port":51842}\n` to `stdout` before starting machine collection.
4. Thereafter, `stdin` EOF acts as a cross-platform parent-death trigger causing the sidecar to initiate clean shutdown.

Endpoints (all require `Authorization: Bearer <token>`, returning `401 Unauthorized` otherwise):
- `GET /health` → `200 application/json`:
  `{ "pid": 14820, "version": "1.2.0", "arch": "x64", "simulate": false, "uptimeMs": 12450, "machines": [{ "machineId": "Mill-01", "status": "ok", "stage": null, "error": null }, { "machineId": "Bad-02", "status": "failed", "stage": "transport", "error": "Invalid transport config: ..." }] }`
- `GET /ws` → WebSocket stream of UTF-8 JSON frames:
  - On `/ws`, **subscribe to `MachineStatusRegistry.StatusChanged` BEFORE calling `Snapshot()`**, send one `STATUS` snapshot frame for every configured machine (`initializing` | `offline` | `ok` | `failed`) directly from the authoritative status registry (bypassing the bounded `Channel<TelemetryEnvelope>` so status is never missed or dropped by `DropOldest`), and deduplicate live transitions by `(machineId, sequence)`. A single background broadcaster continuously drains `TelemetryTap.Reader` even with zero clients connected (fanning out to per-client bounded queues) so late clients never receive stale buffered readings as fresh.
  - `STATUS`: `{ "kind": "status", "machineId": "Bad-02", "status": "failed", "stage": "transport", "error": "...", "timestampMs": 1735404000000 }` (`status`: `"initializing"` | `"offline"` | `"ok"` | `"failed"`)
  - `SWEEP_END`: `{ "kind": "sweep", "machineId": "Mill-01", "timestampMs": 1735404000000, "online": true, "healthy": true, "uptimeMs": 42000 }`
  - `DATA`: `{ "kind": "data", "machineId": "Mill-01", "veneer": "state_data", "path": 1, "sliceKey": null, "timestampMs": 1735404000000, "deltaMs": 112.4, "data": { ... } }`
- `POST /shutdown` → `202 Accepted`, then triggers `IHostApplicationLifetime.StopApplication()`.

---

## 5. Error Handling, Resilience & Security

### 5.1 Failure Modes & Recovery
| Failure | Behavior |
|---|---|
| Native FOCAS crash / sidecar unexpected exit | `SidecarProcessManager` catches `Exited`, flips all machines to `Sidecar Offline`, surfaces exit code + last 20 log lines in a non-blocking banner. Auto-restarts with backoff (`1s → 2s → 5s → 10s`); after 3 crashes in 60s, pauses auto-restart and offers `Open Logs`, `Retry`, and (on Windows) `Switch to win-x86/x64`. |
| Machine or component fails during init (`CreateMachines` / `Add*Async`) | `base-driver`'s failure registry records `(machineId, stage, exception)` directly. Sidecar publishes `STATUS` (`status: "failed"`, `stage`, `error`) in both `/health` and the WebSocket connect snapshot. Dashboard displays a red **`Failed to Load`** card with stage/error summary and links to edit or inspect logs. |
| Single CNC offline at startup or unreachable / stale readings | During startup retries, `InitializeAsync` emits `initializing` or `offline` status and honors cancellation cleanly. `FocasPerf.invocation.failed_methods` reports native FOCAS method names (which cannot identify individual macro/PMC items), so it is displayed solely as a **machine-level diagnostic** on the **Diagnostics** tab — never used to flag specific readings. Per-entry expiration relies on **age and `online` state**: let `observedSweepMs` be the smoothed rolling average gap between recent `SWEEP_END` events (falling back to configured `sweep_ms` until 2 sweeps complete). Each entry turns **`Stale`** (dimmed value + age badge, e.g. `stale · 14s ago`) when `age > max(3 × observedSweepMs, 5,000 ms)` or when `online == false`. After `max(10 × observedSweepMs, 30,000 ms)` offline (or on sidecar exit), live motion metrics (`RPM`, `Load`, `Feed`, `Overrides`) clear to `—` / `Unavailable` while static `SysInfo` stays dimmed with last-seen timestamp. |
| Sidecar hang (unresponsive `/health`) | After 3 consecutive missed `/health` checks (3 × 3s), marks sidecar `Unresponsive` in the top bar and enables `Force Restart`. |
| Parent UI forcibly terminated | Windows Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) terminates child sidecar immediately; Linux sidecar monitors stdin EOF (parent pipe closed) as a reliable cross-distro parent-death trigger and shuts down cleanly. |
| Corrupt `config.machines.yml` on startup | Shows error dialog/banner naming the YAML line and column, leaves the corrupt file untouched, and offers **Restore Latest Backup**, **Open Config Folder**, or **Reset to Defaults**. |
| Linux desktop lacks tray (`StatusNotifierItem`) | `TrayService` detects unsupported tray gracefully and falls back to normal window close behavior (prompts to minimize or quit, stopping sidecar cleanly on quit). |

### 5.2 Security & Secret Hygiene
- Loopback binding only (`127.0.0.1`); no network ports opened by IPC.
- Random 32-byte (`RandomNumberGenerator.GetBytes(32)`) Bearer token delivered exclusively over the parent→child `stdin` pipe (never on the command line, in environment variables, logs, or disk).
- Secrets (`MQTT.password`, `SpB.password`, `InfluxLP.token`) are masked in UI inputs (`PasswordChar`), redacted to `***REDACTED***` in logs, and excluded from diagnostics `.zip` exports (raw `config.machines.yml` and `backups/` are never included in exported bundles — only redacted copies).
- File permissions: on Linux, `<config-dir>` and `<config-dir>/backups/` are created `0700`, and `config.machines.yml`, `config.machines.yml.tmp`, and every `.bak` backup file are created `0600` (`FileStreamOptions.UnixCreateMode`). On Windows, both live config and `backups/` reside under user-scoped `%LOCALAPPDATA%\FanucDriverStudio\`.
- `win-x86` auto-selection rule: Windows `driverArch: Auto` chooses `win-x86` if bundled `drivers/win-x86/fanuc.exe` exists (maximum Fanuc controller compatibility, supporting both legacy 32-bit DLLs like `Fwlib0i/150/160/pm` and modern 30i/0i-D/F controllers via their 32-bit DLLs). Users can explicitly switch to `win-x64` in **Logs & Settings → Runtime & Arch**.

---

## 6. Testing Strategy

### Automated Tests (`fanuc-desktop.Tests`, xUnit)
1. **YAML Round-Trip & Bootstrap Parser Compatibility:** Deserialize and re-serialize all 4 machine definitions from `examples/windows/config.machines.yml` (`MQTT`, `SHDR`, `SpB`, `InfluxLP`) into expanded long form with `!!bool` / `!!int` tags and zero cross-file aliases; assert no dropped fields and load the concatenated `config.system.yml` + `config.user.yml` + serialized `config.machines.yml` directly through `Bootstrap`'s parser.
2. **Validation:** Test valid/invalid machine IDs, IPs, ports (including duplicate SHDR port conflict), `timeout_s <= 0`, `sweep_ms < 50`, Macro address bounds (`0` and `32767` pass; `-1` and `32768` fail), Macro path wildcard/empty warning, PMC address regex for all 14 prefixes and all 6 types, and transport credential requirements.
3. **PMC Collector Helpers:** Unit-test `byte` address parsing and `float64` 64-bit word assembly added to `Pmc.cs`.
4. **Telemetry Store & Staleness:** Multi-threaded ingestion of `STATUS`, `SWEEP_END`, and `DATA` envelopes, keying by `(machineId, path, veneer, sliceKey)`, stale transitions based on **observed `SWEEP_END` gap** (`max(3 × observedSweepMs, 5,000 ms)`, verifying a slow machine sweeping at 4s does not flicker stale when configured `sweep_ms` is 1s), `online == false` expiration, offline readout clearing (`max(10 × observedSweepMs, 30,000 ms)`), failed-init card state, and 10 Hz batching behavior.
5. **IPC Server & Security:** Start Kestrel IPC server in-process on `127.0.0.1:0` with token sent over pipe/stream, confirm `IPC_READY`, confirm `401` on missing/wrong Bearer token for `/health`, `/ws`, and `/shutdown`, confirm a late-connecting WebSocket client receives the full `STATUS` snapshot for every machine even after telemetry channel pressure (`DropOldest`), confirm `0600` permissions on Linux for both live config and `.bak` backups, and confirm clean shutdown.
6. **Sidecar Lifecycle, Empty List & Config-Driven Simulate:** Spawn `fanuc --simulate --ipc-port 0 --config-dir <tmp>` writing the token via stdin; verify startup, verify **no token appears in child process args**, verify `/health`, verify synthetic telemetry matches the exact machines/collectors/Macro/PMC entries in `<tmp>/config.machines.yml`, verify an **empty** `machines: []` list keeps IPC, `/health`, `/ws`, and NLog alive until `/shutdown` (does not invoke `Bootstrap.Stop()` prematurely), verify `STATUS` (`status: "failed"`, `stage`) is reported for a deliberately broken transport/machine config, verify offline CNC `InitializeAsync` exits promptly on cancellation, and verify graceful `/shutdown` exit code 0. Verify crash-backoff state machine stops retrying after 3 failures within 60s.

### Manual Packaging Smoke Checks
- **Windows x64 (non-admin account):** Verify Kestrel binds `127.0.0.1:0` under a standard non-admin user; verify installer bundles `drivers/win-x86/` and `drivers/win-x64/`; verify tray icon hide/restore; verify switching arch restarts sidecar cleanly; verify killing UI terminates sidecar via Job Object.
- **Linux x64:** Verify `.AppImage` and `.deb` run from read-only mount with writable `~/.config/fanuc-driver-studio/`, `0700` dir / `0600` permissions on both live YAML and `.bak` files, stdin-EOF shutdown on parent kill, and tray fallback behavior.
- **Dev (macOS / Linux / Windows):** Run `fanuc-desktop` with `Simulate / Mock Mode` enabled — start from empty `machines: []`, click **Seed 4 Demo Machines**, add/edit a PMC & Macro entry, apply, and verify all 7 screens reflect the configured machines live.

---

## 7. Packaging & Build Outputs

> [!IMPORTANT]
> **Open pre-installer gate — Fanuc FOCAS DLL redistribution:** Before building or shipping public/client installers, confirm legal redistribution rights for Fanuc's proprietary native libraries (`Fwlib*.dll` and `libfwlib32-linux-*.so`). If redistribution is not permitted, switch the installer to a bring-your-own-FOCAS drop-in flow (customer supplies their licensed binaries into `drivers/<arch>/`) and validate presence/checksum on startup.

- **Build script** (`scripts/build-release.ps1` and `scripts/build-release.sh`):
  1. Verifies/initializes `base-driver` submodule (pointing to the fork with failure-recording support).
  2. Runs `dotnet test`.
  3. Publishes self-contained single-folder artifacts:
     - **Preprocessor defines (selects the native FOCAS library in `fanuc/fwlib.cs`):** Publish with `-p:DefineConstants=WIN64` for `win-x64` and `-p:DefineConstants=LINUX64` for `linux-x64`; `win-x86` uses the default (`FWLIB32.dll`).
     - **Windows:** `fanuc-desktop` (`win-x64`) + `fanuc` (`win-x86` → `drivers/win-x86/`, `win-x64` → `drivers/win-x64/`). Packages Inno Setup `.exe` installer and portable `.zip`.
     - **Linux:** `fanuc-desktop` (`linux-x64`) + `fanuc` (`linux-x64` → `drivers/linux-x64/`). Packages `.AppImage` and `.deb`.
  4. Copies baseline `examples/windows/{config.system.yml,config.user.yml,nlog.config}` into `defaults/` inside each bundle — normalizing log paths in `defaults/nlog.config` to forward slashes (`logs/driver.${shortdate}.log` and `logs/driver-internal.log`) — and writes an **empty** `defaults/config.machines.yml` (`machines: []`) so shipped builds contain no sample machines, enabled dummy entries, or example credentials.
