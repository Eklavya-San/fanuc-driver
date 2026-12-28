# Real / Emulated Controller Verification Guide

> **Status:** Pending execution on Linux x64 or Windows x86/x64 against a physical Fanuc CNC or Fanuc NCGuidePro / FOCAS emulator.
> macOS arm64 has no native Fanuc FOCAS library (`Fwlib*.dll` / `libfwlib32-linux-*.so`) and can only run non-FOCAS failure-path tests and `--simulate` mode.

This document is the verification gate for Task 7 Step 3: confirming that the real (non-simulated) `fanuc` sidecar connects over FOCAS, streams every `VeneerNames.*` payload over the loopback IPC WebSocket with field names matching `TelemetryStore` verbatim, emits strictly valid JSON (no unescaped `NaN` / `Infinity` / `-Infinity`), and shuts down cleanly.

---

## 1. Prerequisites

- Host OS matching a native FOCAS library:
  - **Linux x64:** build/publish with `-p:DefineConstants=LINUX64` (`libfwlib32-linux-x64.so.1.0.5`)
  - **Windows x86 (recommended for broadest CNC compatibility):** default build (`FWLIB32.dll`, no `WIN64`/`LINUX64` define)
  - **Windows x64:** build/publish with `-p:DefineConstants=WIN64` (`FWLIB64.dll`)
- Reachable Fanuc CNC controller or NCGuidePro / FOCAS emulator (default TCP port `8193`).
- .NET 9 SDK (or .NET 10 SDK with `DOTNET_ROLL_FORWARD=Major`).
- Python 3 (for the sample capture + strict JSON check script below; optional `websockets` package or standard-library snippet using `pip install websockets`).

---

## 2. Build & Automated Non-Simulated Startup Tests

Run on Linux x64 or Windows x86/x64 before the live controller check:

### Linux x64
```bash
dotnet build fanuc/fanuc.csproj -c Release -r linux-x64 -p:DefineConstants=LINUX64
DOTNET_ROLL_FORWARD=Major dotnet test fanuc-desktop.Tests --filter SidecarRealStartupIntegrationTests
```

### Windows x86 (default `FWLIB32.dll`)
```powershell
dotnet build fanuc\fanuc.csproj -c "Release 32 bit"
$env:DOTNET_ROLL_FORWARD = "Major"
dotnet test fanuc-desktop.Tests --filter SidecarRealStartupIntegrationTests
```

### Windows x64 (`FWLIB64.dll`)
```powershell
dotnet build fanuc\fanuc.csproj -c Release -r win-x64 -p:DefineConstants=WIN64
$env:DOTNET_ROLL_FORWARD = "Major"
dotnet test fanuc-desktop.Tests --filter SidecarRealStartupIntegrationTests
```

Expected:
- `Bad_transport_type_reports_failed_status_in_health_and_ws_and_shuts_down_cleanly`: **PASS**
- `Unreachable_ip_transitions_initializing_to_offline_with_focas_rc_and_shuts_down_within_5s`: **PASS** (transitions `initializing` → `offline` with `stage: "connect"` and `error` containing `FOCAS rc=`; exits `0` within 5s on `POST /shutdown`)

---

## 3. Prepare Temporary Config Directory

Create a temporary directory (e.g. `/tmp/fanuc-verify` on Linux or `$env:TEMP\fanuc-verify` on Windows) containing four files. Replace `<CNC_IP>`, `<CNC_PORT>`, and adjust `Macro`/`Pmc` addresses to registers known to exist on your controller.

### `nlog.config`
```xml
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
```

### `config.system.yml` and `config.user.yml`
Empty files (0 bytes) are valid when `config.machines.yml` uses expanded long form with no cross-file YAML anchors.

### `config.machines.yml`
```yaml
machines:
  - id: Verify-01
    enabled: !!bool true
    type: l99.driver.fanuc.FanucMachine, fanuc
    strategy: l99.driver.fanuc.strategies.FanucMultiStrategy, fanuc
    handler: l99.driver.fanuc.handlers.FanucOne, fanuc
    transport: l99.driver.fanuc.transports.Null, fanuc
    l99.driver.fanuc.FanucMachine, fanuc:
      sweep_ms: !!int 1000
      net:
        ip: <CNC_IP>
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
        - l99.driver.fanuc.collectors.Alarms, fanuc
        - l99.driver.fanuc.collectors.Messages, fanuc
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
    l99.driver.fanuc.collectors.Pmc, fanuc:
      map:
        - id: pmc_r0050_word
          address: R0050
          type: word
        - id: pmc_d0000_0_bit
          address: D0000.0
          type: bit
```

---

## 4. Launch Sidecar (No `--simulate`) & Capture One Sample per Veneer

Generate a fresh 32-byte (64 hex char) token, pass it **only** over `stdin` (`{"token":"<64-hex>"}\n`), wait for `IPC_READY {"port":<N>}`, keep `stdin` open for the duration of the run (EOF triggers clean shutdown), connect to `ws://127.0.0.1:<N>/ws` with `Authorization: Bearer <64-hex>`, capture one sample of every veneer, validate strict JSON (`parse_constant` rejects `NaN`/`Infinity`/`-Infinity`), and invoke `POST /shutdown`.

Save as `capture_verify.py` and run with:
```bash
python3 capture_verify.py ./fanuc/bin/Release/net9.0/linux-x64/fanuc /tmp/fanuc-verify ./captured-veneers.json
```
On Windows PowerShell, pass the path to `fanuc.exe` (e.g. `fanuc\bin\Release 32 bit\net9.0\win-x86\fanuc.exe`) and `$env:TEMP\fanuc-verify`.

```python
import asyncio, json, os, secrets, subprocess, sys, urllib.request
import websockets  # pip install "websockets>=14"

EXPECTED = {
    "machine", "state", "production", "tool", "gcode",
    "axis", "spindle", "alarms", "messages", "macro", "pmc", "focas_perf",
}

def strict_parse(raw: str):
    def reject_constant(tok: str):
        raise ValueError(f"Non-strict JSON constant found: {tok}")
    return json.loads(raw, parse_constant=reject_constant)

async def main():
    exe, cfg_dir, out_path = sys.argv[1], sys.argv[2], sys.argv[3]
    token = secrets.token_hex(32)
    env = os.environ.copy()
    env["DOTNET_ROLL_FORWARD"] = "Major"

    proc = subprocess.Popen(
        [exe, "--ipc-port", "0", "--config-dir", cfg_dir],
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=env,
    )
    try:
        proc.stdin.write(json.dumps({"token": token}) + "\n")
        proc.stdin.flush()

        port = None
        for line in proc.stdout:
            print(line.rstrip())
            if line.startswith("IPC_READY "):
                port = strict_parse(line[len("IPC_READY "):])["port"]
                break
        if port is None:
            raise RuntimeError(f"Did not receive IPC_READY. Stderr:\n{proc.stderr.read()}")

        headers = {"Authorization": f"Bearer {token}"}
        samples = {}
        statuses = []
        sweeps = []

        async with websockets.connect(f"ws://127.0.0.1:{port}/ws", additional_headers=headers) as ws:
            deadline = asyncio.get_running_loop().time() + 45.0
            while asyncio.get_running_loop().time() < deadline:
                raw = await asyncio.wait_for(ws.recv(), timeout=15.0)
                env_obj = strict_parse(raw)
                kind = env_obj.get("kind")
                if kind == "status":
                    statuses.append(env_obj)
                    print("STATUS:", env_obj)
                elif kind == "sweep":
                    sweeps.append(env_obj)
                elif kind == "data":
                    v = env_obj.get("veneer")
                    if v not in samples:
                        samples[v] = env_obj
                if EXPECTED.issubset(samples.keys()) and sweeps:
                    break

        with open(out_path, "w", encoding="utf-8") as f:
            json.dump({"statuses": statuses, "sweeps": sweeps[:2], "samples": samples}, f, indent=2)

        missing = sorted(EXPECTED - set(samples.keys()))
        print("Captured veneers:", sorted(samples.keys()))
        print("Missing veneers:", missing)
        print("Sweeps captured:", len(sweeps))

        req = urllib.request.Request(f"http://127.0.0.1:{port}/shutdown", method="POST", headers=headers)
        with urllib.request.urlopen(req, timeout=5) as resp:
            print("POST /shutdown HTTP:", resp.status)

        rc = proc.wait(timeout=5)
        print("Sidecar exit code:", rc)
        assert rc == 0, f"Expected exit code 0, got {rc}"
    finally:
        if proc.poll() is None:
            proc.kill()

asyncio.run(main())
```

---

## 5. Veneer Schema Verification Checklist (`VeneerNames.*`)

Check every captured envelope in `captured-veneers.json` against the exact upstream veneer definitions and confirm `TelemetryStore` reads matching property names verbatim. Confirm **all** numbers are finite JSON numbers or `null` (no `NaN` / `Infinity` / `-Infinity`).

| `VeneerNames` constant | Wire `veneer` | `path` / `sliceKey` | Expected `data` fields (from `fanuc/veneers/*.cs`) | Strict JSON & Field Match |
|---|---|---|---|---|
| `VeneerNames.Machine` | `"machine"` | `path: 1`, `sliceKey: null` | `focas_support` (4-elem string[]), `loader_control`, `i_series`, `compound_machining`, `transfer_line`, `model`, `model_code`, `max_axis`, `cnc_type`, `cnc_type_code`, `mt_type`, `mt_type_code`, `series`, `version`, `axes` | `[ ]` |
| `VeneerNames.State` | `"state"` | `path: 1`, `sliceKey: null` | `mode`, `execution`, `aut`, `run`, `motion`, `mstb`, `emergency`, `alarm`, `timers.{poweron_min,operating_min,cutting_min}`, `override.{feed,rapid,spindle}`, `modal.{m1,m2,m3,t}` | `[ ]` |
| `VeneerNames.Production` | `"production"` | `path: 1`, `sliceKey: null` | `program.executing.{name,path,sequence}`, `program.current.{name,number,size_b,comment,modified}`, `program.selected.{name,number,size_b,comment,modified}`, `pieces.{produced,produced_life,remaining}`, `timers.cycle_time_ms` | `[ ]` |
| `VeneerNames.Tool` | `"tool"` | `path: 1`, `sliceKey: null` | `tool`, `group` | `[ ]` |
| `VeneerNames.GCode` | `"gcode"` | `path: 1`, `sliceKey: null` | `blocks`: array of `{ blockNumber, blockText }` (**camelCase** via `IpcJson`, unlike Scriban's `block_number` / `block_text` in `config.system.yml`) | `[ ]` |
| `VeneerNames.Axis` | `"axis"` | `path: 1`, `sliceKey: "<axisName>"` | `number`, `name`, `feed`, `feed_eu`, `load`, `load_eu`, `servo_temp`, `servo_temp_eu`, `coder_temp`, `coder_temp_eu`, `power`, `power_eu`, `alarms.{overtravel,overheat}`, `position.{absolute,machine,relative,distance}`, `motion` | `[ ]` |
| `VeneerNames.Spindle` | `"spindle"` | `path: 1`, `sliceKey: "<spindleName>"` | `number`, `name`, `speed`, `speed_eu`, `load`, `load_eu`, `maxrpm`, `maxrpm_eu`, `gearratio`, `temperature`, `temperature_eu`, `power`, `power_eu`, `status_lnk`, `status_ssa`, `status_sca`, `status_cme`, `status_cer`, `status_sne`, `status_fre`, `status_cre`, `coder_feedback`, `loop_deviation`, `sync_error`, `position`, `position_eu`, `error`, `warning` | `[ ]` |
| `VeneerNames.Alarms` | `"alarms"` | `path: 1`, `sliceKey: null` | `alarms`: dict keyed by alarm `id` (`{ path, axis_code, axis, number, message, type_code, type, id, is_triggered }`, or `{}` when none) | `[ ]` |
| `VeneerNames.Messages` | `"messages"` | `path: 1`, `sliceKey: null` | `messages`: dict keyed by message `id` (`{ path, type, number, message, id, is_triggered }`, or `{}` when none) | `[ ]` |
| `VeneerNames.Macro` | `"macro"` | `path: 1`, `sliceKey: null` | Dict keyed by configured `id` -> `{ address, value }` | `[ ]` |
| `VeneerNames.Pmc` | `"pmc"` | `path: null`, `sliceKey: null` | Dict keyed by configured `id` -> `{ address, type, value }` (verify `bit`, `byte`, `word`, `long`, `float32`, `float64` as applicable) | `[ ]` |
| `VeneerNames.FocasPerf` | `"focas_perf"` | `path: null`, `sliceKey: null` | `sweep_ms`, `invocation.{count,max_method,max_ms,min_ms,avg_ms,sum_ms,failed_methods}` (`failed_methods`: array of `{ method, rc }`, machine-level only) | `[ ]` |
| `VeneerNames.ProgramUpload` | `"program_upload"` | *(on-demand only)* | `programNumber`, `programCode` — not emitted by periodic `FanucMultiStrategy` collectors; verify only if program upload is triggered | `[ ]` N/A / Optional |

### Additional Lifecycle & Hygiene Checks
- `[ ]` `/health` returns `simulate: false`, correct `arch` (`x86` or `x64`), and machine status `ok`.
- `[ ]` `SWEEP_END` frame arrives with `kind: "sweep"`, `online: true`, `healthy: true`, numeric `uptimeMs`.
- `[ ]` Token does not appear in process command-line args, `logs/driver.log`, or captured output.
- `[ ]` `POST /shutdown` returns HTTP `202` and process exits with code `0` within 5 seconds.
- `[ ]` Killing the parent process (closing stdin pipe) causes the sidecar to shut down cleanly without leaving orphan processes.

### Known Upstream Veneer Quirks to Confirm on Real Hardware
- **`AxisData.cs`:** `alarms.servo` is referenced in `config.system.yml` Scriban templates, but `fanuc/veneers/AxisData.cs` currently sets `alarms.overtravel` twice and omits `alarms.servo`. `TelemetryStore` must not require `alarms.servo`.
- **`GCodeBlocks.cs`:** Over IPC WebSocket, `Block` serializes via `IpcJson`'s camelCase resolver as `blockNumber` and `blockText` (not `block_number` / `block_text`).
- **`ProductionData.cs`:** `program.current.modified` / `program.selected.modified` fall back to `""` when the controller returns an invalid timestamp.
- **`Macro.cs`:** Unusual `dec_val` values can produce non-finite `double` values; verify `SanitizingFloatConverter` emits `null` rather than unescaped `NaN`/`Infinity`.

---

## 6. Captured Verification Record

Fill in once executed against hardware or NCGuidePro:

- **Date (UTC):** _TBD_
- **Operator:** _TBD_
- **Host OS & Architecture:** _TBD (e.g., Linux x64 / Windows x86 / Windows x64)_
- **Target Controller / Emulator:** _TBD (e.g., Fanuc 30i-B / 0i-F / NCGuidePro vX.Y)_
- **FOCAS Native Library Used:** _TBD (`FWLIB32.dll` / `FWLIB64.dll` / `libfwlib32-linux-x64.so.1.0.5`)_
- **Commit SHA Tested:** _TBD_
- **SidecarRealStartupIntegrationTests Result:** _TBD_
- **Strict JSON Check Result:** _TBD (pass / offending fields)_
- **Field Mismatches / Notes:** _TBD_
