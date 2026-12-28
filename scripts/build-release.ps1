[CmdletBinding()]
param(
    [string]$Version = "",
    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

function Invoke-Checked {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(Mandatory = $true)][string[]]$Arguments
    )
    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Command failed with exit code ${LASTEXITCODE}: $FilePath $($Arguments -join ' ')"
    }
}

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$fanucProj = Get-Content (Join-Path $RepoRoot "fanuc\fanuc.csproj")
    $versionNode = $fanucProj.SelectSingleNode("/Project/PropertyGroup/Version")
    $Version = if ($versionNode -and -not [string]::IsNullOrWhiteSpace($versionNode.InnerText)) { $versionNode.InnerText.Trim() } else { "1.2.0" }
}

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $RepoRoot "artifacts"
}

$PkgName = "fanuc-driver-studio-$Version-win-x64"
$Stage = Join-Path $OutputDir "stage\$PkgName"

Write-Host "=== Fanuc Driver Studio Windows x64 Release Build ($Version) ==="
Write-Host "Repo root : $RepoRoot"
Write-Host "Stage dir : $Stage"
Write-Host "Output dir: $OutputDir"

# 1. Verify prerequisites and base-driver fork submodule.
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "'dotnet' SDK not found on PATH. Install the .NET 9 SDK."
}

$BootstrapCs = Join-Path $RepoRoot "base-driver\base\Bootstrap.cs"
$StatusRegistryCs = Join-Path $RepoRoot "base-driver\base\MachineStatusRegistry.cs"
if (-not (Test-Path $BootstrapCs) -or -not (Test-Path $StatusRegistryCs)) {
    throw "'base-driver' submodule is missing or does not contain the fork's MachineStatusRegistry.cs. Run: git submodule update --init --recursive"
}

$DesktopProj = Join-Path $RepoRoot "fanuc-desktop\fanuc-desktop.csproj"
if (-not (Test-Path $DesktopProj)) {
    throw "'$DesktopProj' not found."
}

# 2. Run test suite.
Write-Host "--> Running tests..."
$PrevRollForward = [Environment]::GetEnvironmentVariable("DOTNET_ROLL_FORWARD")
try {
    if ([string]::IsNullOrWhiteSpace($PrevRollForward)) {
        [Environment]::SetEnvironmentVariable("DOTNET_ROLL_FORWARD", "Major")
    }
    Invoke-Checked -FilePath "dotnet" -Arguments @("test", (Join-Path $RepoRoot "fanuc-desktop.Tests"), "-c", "Release")
}
finally {
    [Environment]::SetEnvironmentVariable("DOTNET_ROLL_FORWARD", $PrevRollForward)
}

# 3. Clean stage directory and publish self-contained binaries.
if (Test-Path $Stage) {
    Remove-Item -Path $Stage -Recurse -Force
}
New-Item -ItemType Directory -Path (Join-Path $Stage "drivers\win-x86") -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $Stage "drivers\win-x64") -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $Stage "defaults") -Force | Out-Null
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

$FanucProjPath = Join-Path $RepoRoot "fanuc\fanuc.csproj"

Write-Host "--> Publishing fanuc-desktop (win-x64, self-contained)..."
Invoke-Checked -FilePath "dotnet" -Arguments @(
    "publish", $DesktopProj,
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", "true",
    "-o", $Stage
)

Write-Host "--> Publishing fanuc sidecar (win-x86, self-contained, default FWLIB32.dll — no WIN64/LINUX64 define)..."
Invoke-Checked -FilePath "dotnet" -Arguments @(
    "publish", $FanucProjPath,
    "-c", "Release",
    "-r", "win-x86",
    "--self-contained", "true",
    "-o", (Join-Path $Stage "drivers\win-x86")
)

Write-Host "--> Publishing fanuc sidecar (win-x64, self-contained, WIN64)..."
Invoke-Checked -FilePath "dotnet" -Arguments @(
    "publish", $FanucProjPath,
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", "true",
    "-p:DefineConstants=WIN64",
    "-o", (Join-Path $Stage "drivers\win-x64")
)

# 4. Populate defaults/ and normalize nlog.config log paths to forward slashes.
Write-Host "--> Populating defaults/ and normalizing nlog.config..."
$DefaultsStage = Join-Path $Stage "defaults"
Copy-Item (Join-Path $RepoRoot "examples\windows\config.system.yml") (Join-Path $DefaultsStage "config.system.yml") -Force
Copy-Item (Join-Path $RepoRoot "examples\windows\config.user.yml") (Join-Path $DefaultsStage "config.user.yml") -Force
Copy-Item (Join-Path $RepoRoot "defaults\config.machines.yml") (Join-Path $DefaultsStage "config.machines.yml") -Force

$NlogSource = Get-Content (Join-Path $RepoRoot "examples\windows\nlog.config") -Raw
$NlogNormalized = $NlogSource.Replace(".\logs\", "logs/")
if ($NlogNormalized.Contains("\logs\")) {
    throw "Failed to normalize backslash log paths in nlog.config."
}
$Utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$NormalizedNlogPath = Join-Path $DefaultsStage "nlog.config"
[System.IO.File]::WriteAllText($NormalizedNlogPath, $NlogNormalized, $Utf8NoBom)

# Overwrite example config.machines.yml and backslash nlog.config copied by fanuc.csproj.
foreach ($ArchDir in @("drivers\win-x86", "drivers\win-x64")) {
    $TargetDir = Join-Path $Stage $ArchDir
    Copy-Item (Join-Path $DefaultsStage "config.machines.yml") (Join-Path $TargetDir "config.machines.yml") -Force
    Copy-Item $NormalizedNlogPath (Join-Path $TargetDir "nlog.config") -Force
}

# 5. Open legal/licensing gate banner.
Write-Host ""
Write-Host "================================================================================" -ForegroundColor Yellow
Write-Host "WARNING: OPEN FANUC FOCAS REDISTRIBUTION GATE" -ForegroundColor Yellow
Write-Host "--------------------------------------------------------------------------------" -ForegroundColor Yellow
Write-Host "This staged build includes Fanuc's proprietary native libraries (Fwlib*.dll and" -ForegroundColor Yellow
Write-Host "any other native FOCAS binaries marked CopyToOutputDirectory=Always in" -ForegroundColor Yellow
Write-Host "fanuc/fanuc.csproj)." -ForegroundColor Yellow
Write-Host ""
Write-Host "DO NOT distribute this .zip or Inno Setup .exe installer to clients or publicly" -ForegroundColor Yellow
Write-Host "until legal redistribution rights for Fanuc FOCAS DLLs are confirmed. If" -ForegroundColor Yellow
Write-Host "redistribution is not permitted, switch to a bring-your-own-FOCAS drop-in flow" -ForegroundColor Yellow
Write-Host "where customers supply licensed binaries into drivers\win-x86\ and drivers\win-x64\." -ForegroundColor Yellow
Write-Host "================================================================================" -ForegroundColor Yellow
Write-Host ""

# 6. Emit portable .zip archive.
$ZipPath = Join-Path $OutputDir "$PkgName.zip"
Write-Host "--> Creating $ZipPath..."
Compress-Archive -Path $Stage -DestinationPath $ZipPath -Force

# 7. Run Inno Setup compiler when available.
$IssPath = Join-Path $RepoRoot "installer\fanuc-driver-studio.iss"
$IsccCmd = Get-Command iscc -ErrorAction SilentlyContinue
$IsccPath = $null
if ($IsccCmd) {
    $IsccPath = $IsccCmd.Source
}
else {
    $Candidates = @()
    foreach ($EnvVar in @("ProgramFiles(x86)", "ProgramFiles")) {
        $BaseDir = [Environment]::GetEnvironmentVariable($EnvVar)
        if (-not [string]::IsNullOrWhiteSpace($BaseDir)) {
            $Candidates += Join-Path $BaseDir "Inno Setup 6\ISCC.exe"
        }
    }
    foreach ($Candidate in $Candidates) {
        if (Test-Path $Candidate) {
            $IsccPath = $Candidate
            break
        }
    }
}

if ($IsccPath) {
    Write-Host "--> Compiling Inno Setup installer via $IsccPath..."
    Invoke-Checked -FilePath $IsccPath -Arguments @(
        "/DMyAppVersion=$Version",
        "/DStageDir=$Stage",
        "/DOutputDir=$OutputDir",
        $IssPath
    )
}
else {
    Write-Host "--> Skipping Inno Setup installer ('iscc' / Inno Setup 6 not found)."
}

Write-Host "=== Done. Artifacts written under $OutputDir ==="
