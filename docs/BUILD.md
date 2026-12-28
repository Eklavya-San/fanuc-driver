# Building & Packaging Fanuc Driver Studio

> [!IMPORTANT]
> **Open pre-installer gate — Fanuc FOCAS library redistribution:**
> Before shipping client or public installers (`.exe`, `.zip`, `.deb`, `.AppImage`, `.tar.gz`), confirm legal redistribution rights for Fanuc's proprietary native libraries (`Fwlib*.dll`, `fwlib*.dll`, `libfwlib32-linux-x64.so.1.0.5`, and other `libfwlib32-linux-*.so` files).
>
> `fanuc/fanuc.csproj` currently marks these native libraries `CopyToOutputDirectory=Always`, so `dotnet publish` copies them into `drivers/<rid>/`. If redistribution is not permitted, remove those `<None Update=...>` entries (or strip them during staging) and switch to a **bring-your-own-FOCAS** drop-in flow where customers supply licensed binaries into `drivers/win-x86/`, `drivers/win-x64/`, or `drivers/linux-x64/`.

## Prerequisites

- **.NET 9 SDK** (`global.json` allows `latestMajor` roll-forward; if only .NET 10+ is installed, run tests with `DOTNET_ROLL_FORWARD=Major`).
- **`base-driver` fork submodule** pointing to `https://github.com/Eklavya-San/base-driver.git` (must include `base/MachineStatusRegistry.cs` for machine/component failure reporting):
  ```bash
  git submodule update --init --recursive
  ```
- **Packaging tools (optional per format):**
  - Linux: `tar` (required for `.tar.gz`), `dpkg-deb` (optional `.deb`), `appimagetool` (optional `.AppImage`).
  - Windows: PowerShell 5.1+ / `pwsh` 7+ (required for portable `.zip`), Inno Setup 6 (`iscc`, optional `.exe` installer).

## Native FOCAS Preprocessor Defines

`fanuc/fwlib.cs` selects the native FOCAS library via compile-time defines:

| Target RID | MSBuild flag | Native library | Notes |
|---|---|---|---|
| `win-x86` | *(none — default)* | `FWLIB32.dll` | Broadest compatibility (legacy 32-bit + modern controllers). Default when `driverArch: Auto` on Windows. |
| `win-x64` | `-p:DefineConstants=WIN64` | `FWLIB64.dll` | 64-bit Windows FOCAS controllers only. |
| `linux-x64` | `-p:DefineConstants=LINUX64` | `libfwlib32-linux-x64.so.1.0.5` | Also enables `cnc_startupprocess` / `cnc_exitprocess` in `fanuc/platform/`. |

> Native macOS FOCAS libraries are not shipped by Fanuc; use Simulate Mode for local development and QA on macOS.

## Development Run & Simulate Mode

Run the test suite:

```bash
DOTNET_ROLL_FORWARD=Major dotnet test fanuc-desktop.Tests
```

Run the desktop app in **Simulate / Mock Mode** (no physical CNC or native FOCAS library required):

1. Launch `fanuc-desktop` (`dotnet run --project fanuc-desktop`).
2. Open **Logs, Runtime & App Settings → Runtime & Arch** and enable **Simulate / Mock Mode**.
3. Starting from an empty `machines: []` config, click **Seed 4 Demo Machines** on the Live Dashboard (or add your own machine in Machines Manager) and click **Apply & Restart**.

You can also invoke the collector sidecar directly in simulate mode for IPC smoke testing (token is passed **exclusively via stdin** — never via CLI flags or environment variables):

```bash
TOKEN="$(openssl rand -hex 32)"
printf '{"token":"%s"}\n' "$TOKEN" | \
  dotnet run --project fanuc -- --simulate --ipc-port 0 --config-dir /tmp/fanuc-sim-cfg
```

(The pipe must remain open for the child's lifetime because stdin EOF triggers clean shutdown; use an interactive helper or the integration tests in `fanuc-desktop.Tests` for sustained sessions.)

## Release Packaging

Both release scripts verify `base-driver/base/Bootstrap.cs` and `base-driver/base/MachineStatusRegistry.cs`, run `fanuc-desktop.Tests` in `Release`, publish self-contained binaries, populate `defaults/`, normalize `nlog.config` log paths from `.\logs\` to `logs/`, overwrite `drivers/<rid>/config.machines.yml` and `nlog.config` with the clean defaults, and print the FOCAS redistribution gate warning.

### Linux (`linux-x64`)

```bash
./scripts/build-release.sh
```

Outputs under `artifacts/` (override via `OUT_DIR` or pass version as `$1` / `VERSION`):
- `fanuc-driver-studio-<version>-linux-x64.tar.gz`
- `fanuc-driver-studio-<version>-linux-x64.deb` *(when `dpkg-deb` is installed)*
- `fanuc-driver-studio-<version>-linux-x64.AppImage` *(when `appimagetool` is installed)*

Staged layout:
```text
fanuc-driver-studio-<version>-linux-x64/
├── fanuc-desktop
├── defaults/
│   ├── config.machines.yml    # Empty: machines: []
│   ├── config.system.yml
│   ├── config.user.yml
│   └── nlog.config            # Normalized forward-slash logs/ paths
└── drivers/
    └── linux-x64/
        └── fanuc              # Built with -p:DefineConstants=LINUX64
```

### Windows (`win-x64` UI + `win-x86` & `win-x64` drivers)

```powershell
pwsh -File .\scripts\build-release.ps1
```

Outputs under `artifacts\` (override via `-Version` / `-OutputDir`):
- `fanuc-driver-studio-<version>-win-x64.zip`
- `fanuc-driver-studio-<version>-win-x64-setup.exe` *(when Inno Setup 6 `iscc` is installed; template at `installer\fanuc-driver-studio.iss`)*

Staged layout:
```text
fanuc-driver-studio-<version>-win-x64\
├── fanuc-desktop.exe
├── defaults\
│   ├── config.machines.yml    # Empty: machines: []
│   ├── config.system.yml
│   ├── config.user.yml
│   └── nlog.config            # Normalized forward-slash logs/ paths
└── drivers\
    ├── win-x86\
    │   └── fanuc.exe          # Default FWLIB32.dll (no WIN64/LINUX64 define)
    └── win-x64\
        └── fanuc.exe          # Built with -p:DefineConstants=WIN64
```

Notes:
- `defaults/config.machines.yml` is intentionally empty (`machines: []`) with leading and trailing newlines matching `Bootstrap.ReadConfig` file concatenation.
- `defaults/config.user.yml` is copied verbatim from `examples/windows/config.user.yml` for upstream anchor compatibility (review before external release: the upstream example file includes sample InfluxDB/SparkplugB anchor placeholders).
- Uninstalling on Windows removes `{app}` files while preserving `%LOCALAPPDATA%\FanucDriverStudio\` so upgrades do not erase machine configurations.

## Manual Packaging Smoke Checklist

From spec §6 — run before cutting a release:

### Windows x64 (standard non-admin account)
- [ ] Installer runs cleanly and installs `fanuc-desktop.exe`, `drivers\win-x86\`, `drivers\win-x64\`, and `defaults\`.
- [ ] Kestrel IPC binds `127.0.0.1:0` without admin privileges or URL reservations.
- [ ] Closing the window hides to the system tray; restoring brings back the live UI.
- [ ] Switching driver architecture (`win-x86` ↔ `win-x64`) in **Runtime & Arch** restarts the sidecar cleanly.
- [ ] Force-killing `fanuc-desktop.exe` terminates the child `fanuc.exe` sidecar via Windows Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`).
- [ ] Uninstall cleans `{app}` while preserving `%LOCALAPPDATA%\FanucDriverStudio\`.

### Linux x64 (`.AppImage` and `.deb`)
- [ ] Runs cleanly from a read-only mount (`.AppImage`) and from `/opt/fanuc-driver-studio/` (`.deb`).
- [ ] Creates writable `~/.config/fanuc-driver-studio/` (`$XDG_CONFIG_HOME/fanuc-driver-studio/`) with `0700` dirs and `0600` permissions on live `config.machines.yml`, `.tmp`, and `.bak` backups.
- [ ] Logs write to `<config-dir>/logs/driver.<date>.log` (forward slashes in `nlog.config`, no literal `.\logs\`).
- [ ] Force-killing the parent UI closes stdin and triggers clean sidecar shutdown via stdin EOF.
- [ ] On desktops without `StatusNotifierItem` tray support, closing the window falls back cleanly to a minimize/quit prompt and stops the sidecar on quit.

### Dev (macOS / Linux / Windows) — Simulate Mode
- [ ] Start from empty `machines: []` and verify the Live Dashboard empty state appears (no dummy machines).
- [ ] Click **Seed 4 Demo Machines** and verify all 4 machines start streaming simulated telemetry.
- [ ] Add/edit a PMC and Macro entry in **Macro & PMC Mapper**, click **Apply & Restart**, and confirm live values appear.
- [ ] Confirm all 7 screens (**Live Dashboard**, **Machine Live Detail**, **Machines Manager**, **Collectors & Connection**, **Macro & PMC Mapper**, **Output Transports**, **Logs, Runtime & App Settings**) reflect configured machines accurately.
