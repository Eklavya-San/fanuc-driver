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
- **YAML serializer/loader:** Built on `YamlDotNet`, reads/writes `config.machines.yml` in `fanuc-driver`'s long form while preserving required `config.system.yml` merge anchors (`*default-shdr-transformers`, `*default-shdr-model-genny`, `*default-influx-transformers`).
- **Validator (`ConfigValidator`):** Returns structured `ValidationIssue(machineId, fieldPath, severity, message)` objects used before saving/applying configs.
- **IPC DTOs:** `TelemetryEnvelope`, `SweepPayload`, `ObservationMeta`, `HealthResponse`, `IpcEnvelope`, and `DriverArchitecture` (`Auto`, `X86`, `X64`).

### 2.2 `fanuc/` (Minimal Surgical Changes)
Existing standalone CLI / Windows Service behavior MUST remain unchanged when launched without the new flags.
- **CLI flags** parsed in `Program.cs`:
  - `--config-dir <path>`: Sets `Directory.SetCurrentDirectory(path)` (defaults to `AppDomain.CurrentDomain.BaseDirectory` when omitted). Required because `C:\Program Files\...` and Linux AppImage/`/opt/...` are read-only.
  - `--ipc-port <port>`: Enables the loopback-only HTTP/WebSocket IPC server on `127.0.0.1:<port>`.
  - `--ipc-token <hex>`: Required whenever `--ipc-port` is specified; authenticates all IPC endpoints.
  - `--simulate`: Runs `SimulatedMachineRunner` instead of native FOCAS calls, emitting synthetic telemetry for 4 sample machines (`Mill-01` 31i-B5, `Lathe-02` 0i-TF, `VMC-03` 0i-D, `Grinder-04` 18i-MB) through the exact same `TelemetryTap` → WebSocket pipeline.
- **Telemetry tap (`TelemetryTap`):**
  - Static/singleton bounded `Channel<TelemetryEnvelope>` (capacity 2,048, `BoundedChannelFullMode.DropOldest`) — disabled (no-op) when `--ipc-port` is not set.
  - Hooked in `FanucOne.cs` at `AfterDataArrivalAsync`, `AfterDataChangeAsync`, and `AfterSweepCompleteAsync` so the desktop dashboard receives live data **even when `Null`, `InfluxLP`, `SHDR`, or `SpB` transport is configured**, and independently of `change_only`.
  - `TelemetryTap.Publish(...)` is invoked inside `OnDataArrivalAsync` (for every non-null `veneer.LastArrivedValue`, regardless of `change_only` or `skip_internal`) and `AfterSweepCompleteAsync` (for `SWEEP_END`). Transport publishing behavior remains 100% unchanged.
- **Targeted upstream collector bug fixes (in scope):**
  - `fanuc/collectors/Pmc.cs`: `case "byte":` currently leaves `s_number = 0` instead of parsing `ushort.Parse(address.Substring(1))`. Fix this so `byte` PMC mappings read the requested address.
  - `fanuc/collectors/Pmc.cs`: `case "float64":` currently passes `nr.response.pmc_rdpmcrng.buf.ldata[0]` (32-bit int) to `BitConverter.Int64BitsToDouble`. Fix to combine the two 32-bit words (`ldata[0]` and `ldata[1]`) into a 64-bit integer matching Fanuc PMC byte order, covered by a unit test on the helper.
- **Prerequisite:** Initialize the `base-driver` git submodule (`git submodule update --init --recursive`) before building `fanuc/`.

### 2.3 `fanuc-desktop` (`net9.0` Avalonia UI, 64-bit)
- **Libraries:** `Avalonia` + `Avalonia.Desktop`, `FluentAvaloniaUI` (for crisp Windows/Linux native consistency), `CommunityToolkit.Mvvm`, `LiveChartsCore.SkiaSharpView.Avalonia` (for rolling charts on Diagnostics/Detail), `YamlDotNet` (via `fanuc-contracts`).
- **Core services:**
  - `ConfigRepository`: Loads/saves YAML files in the user-writable config dir with atomic writes and `.bak` backups; manages `studio-settings.json`.
  - `SidecarProcessManager`: Selects sidecar binary (`drivers/win-x86/fanuc.exe`, `drivers/win-x64/fanuc.exe`, or `drivers/linux-x64/fanuc`), generates ephemeral loopback port + 32-byte random token, spawns child process, attaches Windows Job Object (`KILL_ON_JOB_CLOSE`) on Windows or SIGTERM/parent-exit handling on Linux, captures stdout/stderr to an in-memory ring buffer (5,000 lines), polls `/health`, calls `POST /shutdown` on stop/quit, and implements crash backoff.
  - `TelemetryClient`: `ClientWebSocket` connecting to `ws://127.0.0.1:<port>/ws` with `Authorization: Bearer <token>`, deserializing envelopes into `TelemetryStore`.
  - `TelemetryStore`: Thread-safe concurrent store keyed by `(machineId, pathNumber, veneerName, sliceKey)` plus latest `SweepState` and `FocasPerf` per machine. Batches UI notifications at 10 Hz (`DispatcherTimer`, 100 ms interval) so high-frequency sweeps never freeze the UI thread.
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
| 1 | **Live Dashboard** | **Status Cards Grid (A)** | Summary pills (`Running`, `Hold`, `Alarm`, `Offline`), search box, status filter dropdown, `+ Machine` shortcut. Responsive card grid per enabled machine showing mode/execution badge, CNC model & endpoint, active program, spindle RPM/load bar, parts progress bar, F/R/S overrides, sweep latency (ms), and active alarm banner. Clicking a card opens **Machine Live Detail**. |
| 2 | **Machine Live Detail** | **Tabbed Telemetry Console (A)** | Sticky header (`Machine ID`, model, path selector, mode, execution, E-stop, active tool, sweep ms). Tabs: **Overview** (state, overrides, timers, production KPIs, active program), **Axes & Spindles** (DRO table for abs/mach/dist/rel + servo/coder temps + loads; spindle cards), **Alarms & Messages** (active/cleared stateful lists with timestamps), **G-Code** (current executing block buffer), **Macro & PMC** (live table of mapped entries), **Diagnostics** (`FocasPerf` sweep history chart + failed methods + raw latest JSON snapshot). |
| 3 | **Machines Manager** | **Master–Detail Split Configurator (B)** | Left list of all configured machines with search, health dot, enabled toggle, `+ New`, `Duplicate`, and `Delete`, plus unsaved-change dot per machine. Right pane hosts tabbed editing (`Connection`, `Collectors`, `Output`, `Macro & PMC`, `YAML Preview`) and bottom `Save Draft` / `Discard` / `Apply & Restart` bar. |
| 4 | **Collectors & Connection** | **Sub-Nav Settings Workbench (B)** | Integrated into the Machines Manager right pane (and deep-linkable). Left mini-nav switches between: **General & Timing** (`ip`, `port`, `timeout_s`, `sweep_ms`, `stay_connected`), **Collectors** (checklist for all standard + dump collectors with inline options: `Alarms.stateful`, `Messages.stateful`, `ProductionData.unsupported`, `GCodeData.block_counter` & `buffer_length`), **Path/Axis Exclusions** (per-path skip list / `%` whole path), **Handler Filters** (`change_only`, `iso8601`, `skip_internal`), **External Subprograms** (`ProductionDataExternalSubprogramDetails` file map, line count/show/keep, regex properties), and **YAML Preview**. |
| 5 | **Macro & PMC Mapper** | **Tabbed Spreadsheet Grid (A)** | `PMC Registers` tab and `Macro Variables` tab. Inline editable grid with instant validation (duplicate IDs, valid address regex, supported types `bit`/`byte`/`word`/`long`/`float32`/`float64`, valid path array or `%` wildcard). Displays a live **Current Value** column pulled from `TelemetryStore` when the machine is running. Supports `Add Row`, `Delete`, `Import CSV`, and `Export CSV`. |
| 6 | **Output Transports** | **Selector Cards + Form (A)** | Five selectable transport cards: **Null (Local Only)**, **MQTT JSON** (tcp/ws, host, port, anonymous/user/password, `publish_model`, topic template), **SparkplugB** (overrides `scada_id`/`group_id`/`node_id`/`device_id`, broker, auth, `reconnect_s`), **InfluxDB LP** (host, org, bucket, masked token), and **MTConnect SHDR** (`device_key`, `device_name`, port, `heartbeat_ms`, `filter_duplicates`). Includes **Test Connection** button and a collapsible **Advanced Scriban Templates** section preserving `config.system.yml` anchors. |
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
- `config.machines.yml` — machines managed in **long form** (`enabled`, `type`, `strategy`, `handler`, `transport`, and per-component sections).
- `nlog.config` — writes rotating logs to `<config-dir>/logs/driver.${shortdate}.log` and stdout.
- `studio-settings.json` — desktop-only settings (`driverArch`: `Auto | X86 | X64`, `simulateMode`: `bool`, `minimizeToTray`: `bool`, `theme`: `System | Light | Dark`, `lastSelectedMachineId`).
- `backups/` — keeps the last 10 timestamped `config.machines.<yyyyMMdd-HHmmss>.yml.bak` files.

### 4.2 Atomic Writes & Apply Flow
1. User edits draft config in memory (`ConfigDraft`).
2. `ConfigValidator` runs continuously and displays field-level errors and a summary banner. **Apply & Restart** is blocked when any `Error`-severity issue exists (`Warning` issues allow apply after confirmation).
3. On **Apply & Restart**:
   - Copy current `config.machines.yml` into `backups/`.
   - Serialize new YAML to `config.machines.yml.tmp`, flush (`FileStream.Flush(flushToDisk: true)`), then atomically replace via `File.Move(tmp, target, overwrite: true)`.
   - On Linux, enforce `0600` file permissions on `config.machines.yml`.
   - Restart the sidecar cleanly (`POST /shutdown` with 5s grace → kill fallback → spawn new sidecar → wait for `/health` within 10s → reconnect `/ws`).

### 4.3 Validation Rules
- **Machine ID:** required, unique, matches `^[A-Za-z0-9_-]{1,64}$`.
- **Fanuc endpoint:** valid IPv4/IPv6/hostname, port `1..65535`, `timeout_s > 0` (`1..60`), `sweep_ms >= 50`.
- **Collectors:** at least one collector recommended (empty list produces warning). `GCodeData.buffer_length >= 64`.
- **Macro map:** unique `id` per machine; `address` integer `>= 0`; `path` non-empty list of positive path integers or `"%"` (warns if empty because `Macro.cs` skips empty paths).
- **PMC map:** unique `id` per machine; `type` in `{bit, byte, word, long, float32, float64}`; `address` matches `^[GFYXARTKCDMNEZ]\d+\.[0-7]$` for `bit` and `^[GFYXARTKCDMNEZ]\d+$` for all other types (matching all 14 `f_adr_type` prefixes in `fanuc/collectors/Pmc.cs`).
- **Transports:**
  - `MQTT`: `net.type` in `{tcp, ws}`, valid `ip`, port `1..65535`, non-empty `topic`; when `anonymous: false`, non-empty `user`.
  - `SpB`: valid `ip`, port `1..65535`, `reconnect_s >= 1`; when `anonymous: false`, non-empty `user`.
  - `InfluxLP`: valid HTTP/HTTPS `host` URI, non-empty `org`, `bucket`, and `token`.
  - `SHDR`: valid `device_name`, port `1..65535`, `heartbeat_ms >= 1000`. Two enabled machines MUST NOT share the same SHDR listening port (validator error).

### 4.4 Loopback IPC Contract
The sidecar runs an embedded **`System.Net.HttpListener`** on `http://127.0.0.1:<port>/` with built-in `HttpListenerContext.AcceptWebSocketAsync` — zero new NuGet packages, works identically on `win-x86`, `win-x64`, and `linux-x64` self-contained builds.

Endpoints (all require `Authorization: Bearer <token>`, returning `401 Unauthorized` otherwise):
- `GET /health` → `200 application/json`:
  `{ "pid": 14820, "version": "1.2.0", "arch": "x64", "simulate": false, "uptimeMs": 12450, "machines": ["Mill-01", "Lathe-02"] }`
- `GET /ws` → WebSocket stream of UTF-8 JSON frames:
  - `SWEEP_END`: `{ "kind": "sweep", "machineId": "Mill-01", "timestampMs": 1735404000000, "online": true, "healthy": true, "uptimeMs": 42000 }`
  - `DATA`: `{ "kind": "data", "machineId": "Mill-01", "veneer": "state_data", "path": 1, "sliceKey": null, "timestampMs": 1735404000000, "deltaMs": 112.4, "data": { ... } }`
- `POST /shutdown` → `202 Accepted`, then triggers `IHostApplicationLifetime.StopApplication()`.

Note: When `--ipc-port` is passed as `0`, the sidecar allocates a free loopback port via a temporary `TcpListener(IPAddress.Loopback, 0)` (closing it and binding `HttpListener`, retrying up to 5 times on port collision) and prints a single structured line to stdout: `IPC_READY {"port":51842}` before starting machine collection so the desktop parent discovers the bound port reliably.

---

## 5. Error Handling, Resilience & Security

### 5.1 Failure Modes & Recovery
| Failure | Behavior |
|---|---|
| Native FOCAS crash / sidecar unexpected exit | `SidecarProcessManager` catches `Exited`, flips all machines to `Sidecar Offline`, surfaces exit code + last 20 log lines in a non-blocking banner. Auto-restarts with backoff (`1s → 2s → 5s → 10s`); after 3 crashes in 60s, pauses auto-restart and offers `Open Logs`, `Retry`, and (on Windows) `Switch to win-x86/x64`. |
| Single CNC unreachable or FOCAS call fails | `SWEEP_END` (`online: false` / `healthy: false`) and `FocasPerf.invocation.failed_methods` update only that machine's card/detail status. Other machines continue unaffected. |
| Sidecar hang (unresponsive `/health`) | After 3 consecutive missed `/health` checks (3 × 3s), marks sidecar `Unresponsive` in the top bar and enables `Force Restart`. |
| Parent UI forcibly terminated | Windows Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) terminates child sidecar immediately; Linux sidecar monitors stdin EOF (parent pipe closed) as a reliable cross-distro parent-death trigger and shuts down cleanly. |
| Corrupt `config.machines.yml` on startup | Shows error dialog/banner naming the YAML line and column, leaves the corrupt file untouched, and offers **Restore Latest Backup**, **Open Config Folder**, or **Reset to Defaults**. |
| Linux desktop lacks tray (`StatusNotifierItem`) | `TrayService` detects unsupported tray gracefully and falls back to normal window close behavior (prompts to minimize or quit, stopping sidecar cleanly on quit). |

### 5.2 Security & Secret Hygiene
- Loopback binding only (`127.0.0.1`); no network ports opened by IPC.
- Random 32-byte (`RandomNumberGenerator.GetBytes(32)`) Bearer token passed per launch; never logged or written to disk.
- Secrets (`MQTT.password`, `SpB.password`, `InfluxLP.token`) are masked in UI inputs (`PasswordChar`), redacted to `***REDACTED***` in diagnostics `.zip` exports and logs, and stored only in the user-scoped config directory (`0600` on Linux, `%LOCALAPPDATA%` on Windows).
- `win-x86` auto-selection rule: Windows `driverArch: Auto` chooses `win-x86` if bundled `drivers/win-x86/fanuc.exe` exists (maximum Fanuc controller compatibility, supporting both legacy 32-bit DLLs like `Fwlib0i/150/160/pm` and modern 30i/0i-D/F controllers via their 32-bit DLLs). Users can explicitly switch to `win-x64` in **Logs & Settings → Runtime & Arch**.

---

## 6. Testing Strategy

### Automated Tests (`fanuc-desktop.Tests`, xUnit)
1. **YAML Round-Trip:** Deserialize and re-serialize all 4 machine definitions from `examples/windows/config.machines.yml` (`MQTT`, `SHDR`, `SpB`, `InfluxLP`) and assert no dropped fields and valid anchors.
2. **Validation:** Test valid/invalid machine IDs, IPs, ports (including duplicate SHDR port conflict), `timeout_s <= 0`, `sweep_ms < 50`, Macro path wildcard/empty warning, PMC address regex for all 14 prefixes and all 6 types, and transport credential requirements.
3. **PMC Collector Helpers:** Unit-test `byte` address parsing and `float64` 64-bit word assembly added to `Pmc.cs`.
4. **Telemetry Store:** Multi-threaded ingestion of `SWEEP_END` and `DATA` envelopes, keying by `(machineId, path, veneer, sliceKey)`, stale/offline transitions, and 10 Hz batching behavior.
5. **IPC Server & Security:** Start `HttpListener` IPC server in-process on port `0`, confirm `IPC_READY`, confirm `401` on missing/wrong Bearer token for `/health`, `/ws`, and `/shutdown`, confirm valid WebSocket frames arrive, and confirm clean shutdown.
6. **Sidecar Lifecycle:** Spawn `fanuc --simulate --ipc-port 0 --ipc-token <tok> --config-dir <tmp>` and verify startup, `/health`, receipt of synthetic telemetry for all 4 simulated machines, and graceful `/shutdown` exit code 0. Verify crash-backoff state machine stops retrying after 3 failures within 60s.

### Manual Packaging Smoke Checks
- **Windows x64:** Verify installer bundles `drivers/win-x86/` and `drivers/win-x64/`, tray icon hide/restore works, switching arch restarts sidecar cleanly, and killing UI terminates sidecar via Job Object.
- **Linux x64:** Verify `.AppImage` and `.deb` run from read-only mount with writable `~/.config/fanuc-driver-studio/`, `0600` config permissions, stdin-EOF shutdown on parent kill, and tray fallback behavior.
- **Dev (macOS / Linux / Windows):** Run `fanuc-desktop` with `Simulate / Mock Mode` enabled to verify all 7 screens render live updates cleanly.

---

## 7. Packaging & Build Outputs

- **Build script** (`scripts/build-release.ps1` and `scripts/build-release.sh`):
  1. Verifies/initializes `base-driver` submodule.
  2. Runs `dotnet test`.
  3. Publishes self-contained single-folder artifacts:
     - **Windows:** `fanuc-desktop` (`win-x64`) + `fanuc` (`win-x86` → `drivers/win-x86/`, `win-x64` → `drivers/win-x64/`). Packages Inno Setup `.exe` installer and portable `.zip`.
     - **Linux:** `fanuc-desktop` (`linux-x64`) + `fanuc` (`linux-x64` → `drivers/linux-x64/`). Packages `.AppImage` and `.deb`.
  4. Copies baseline `examples/windows/{config.system.yml,config.user.yml,config.machines.yml,nlog.config}` into `defaults/` inside each bundle, normalizing log paths in `defaults/nlog.config` to forward slashes (`logs/driver.${shortdate}.log` and `logs/driver-internal.log`) so logging works identically on Windows and Linux.
