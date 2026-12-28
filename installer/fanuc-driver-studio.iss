; Fanuc Driver Studio — Inno Setup 6 installer script
;
; IMPORTANT — OPEN FANUC FOCAS REDISTRIBUTION GATE:
; Do NOT ship built installers publicly or to clients until legal redistribution
; rights for Fanuc's proprietary Fwlib*.dll binaries are confirmed. If
; redistribution is not permitted, remove the proprietary DLLs from the stage
; folder and switch to a bring-your-own-FOCAS drop-in flow.

#ifndef MyAppVersion
  #define MyAppVersion "1.2.0"
#endif

#ifndef StageDir
  #define StageDir "..\artifacts\stage\fanuc-driver-studio-" + MyAppVersion + "-win-x64"
#endif

#ifndef OutputDir
  #define OutputDir "..\artifacts"
#endif

#define MyAppName "Fanuc Driver Studio"
#define MyAppPublisher "MRIIOT LLC"
#define MyAppURL "https://mriiot.com"
#define MyAppExeName "fanuc-desktop.exe"

[Setup]
AppId={{7A9E2B41-3C6D-4F8A-9E12-5B8C4D7E1A30}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog
OutputDir={#OutputDir}
OutputBaseFilename=fanuc-driver-studio-{#MyAppVersion}-win-x64-setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
UninstallDisplayIcon={app}\{#MyAppExeName}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; Desktop UI (win-x64 self-contained)
Source: "{#StageDir}\*"; DestDir: "{app}"; Excludes: "drivers\*,defaults\*"; Flags: ignoreversion recursesubdirs createallsubdirs
; Bundled 32-bit driver sidecar (default FWLIB32.dll)
Source: "{#StageDir}\drivers\win-x86\*"; DestDir: "{app}\drivers\win-x86"; Flags: ignoreversion recursesubdirs createallsubdirs
; Bundled 64-bit driver sidecar (WIN64 / FWLIB64.dll)
Source: "{#StageDir}\drivers\win-x64\*"; DestDir: "{app}\drivers\win-x64"; Flags: ignoreversion recursesubdirs createallsubdirs
; Baseline defaults copied to %LOCALAPPDATA%\FanucDriverStudio\ on first launch
Source: "{#StageDir}\defaults\*"; DestDir: "{app}\defaults"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: dirifempty; Name: "{app}\drivers\win-x86"
Type: dirifempty; Name: "{app}\drivers\win-x64"
Type: dirifempty; Name: "{app}\drivers"
Type: dirifempty; Name: "{app}\defaults"
; User configs in %LOCALAPPDATA%\FanucDriverStudio\ are intentionally preserved across uninstall/upgrades.
