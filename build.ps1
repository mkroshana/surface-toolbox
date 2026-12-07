[CmdletBinding()]
param(
    [switch]$Run,
    [switch]$RestoreStock,
    [switch]$Pull,
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path

function Resolve-DotNet {
    # A dotnet.exe can have runtimes only (no SDK), so the first one that lists an SDK is used:
    # the user-local install, then Program Files, then whatever is on the PATH.
    $candidates = @()
    foreach ($path in @(
            (Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"),
            (Join-Path $env:ProgramFiles "dotnet\dotnet.exe"))) {
        if ((Test-Path $path) -and ($candidates -notcontains $path)) { $candidates += $path }
    }
    $onPath = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($onPath -and ($candidates -notcontains $onPath.Source)) { $candidates += $onPath.Source }

    foreach ($candidate in $candidates) {
        # dotnet writes to the error stream when it has no SDK, which must not stop this script.
        $ErrorActionPreference = "Continue"
        $sdks = @(& $candidate --list-sdks 2>$null | Where-Object { "$_".Trim() })
        $listExitCode = $LASTEXITCODE
        $ErrorActionPreference = "Stop"

        if ($listExitCode -eq 0 -and $sdks.Count -gt 0) {
            $dotnetDir = Split-Path -Parent $candidate
            $env:DOTNET_ROOT = $dotnetDir
            if ($env:PATH -notlike "*$dotnetDir*") {
                $env:PATH = "$dotnetDir;$env:PATH"
            }
            return $candidate
        }
        Write-Host "[*] Skipping $candidate (no .NET SDK installed there)." -ForegroundColor Gray
    }

    return $null
}

# The architecture of Windows itself, read from the registry so that an emulated (x64 on ARM64)
# PowerShell still sees the real one.
function Get-OsArchitecture {
    try {
        $value = (Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Environment" -Name PROCESSOR_ARCHITECTURE -ErrorAction Stop).PROCESSOR_ARCHITECTURE
        if ($value) { return "$value".Trim() }
    } catch { }
    return "$env:PROCESSOR_ARCHITECTURE"
}

# The runtime identifier the SDK builds for (win-x64, win-arm64), from dotnet --info.
function Get-SdkRid([string]$dotnetExe) {
    $ErrorActionPreference = "Continue"
    $info = & $dotnetExe --info 2>$null
    $ErrorActionPreference = "Stop"
    foreach ($line in @($info)) {
        if ("$line" -match '^\s*RID:\s*(\S+)') { return $Matches[1] }
    }
    return $null
}

function Stop-RunningSurfaceToolbox {
    $running = Get-Process -Name "SurfaceToolbox" -ErrorAction SilentlyContinue
    if (-not $running) { return }

    $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)

    Write-Host "[*] Stopping running SurfaceToolbox instance..." -ForegroundColor Yellow
    try {
        Stop-Process -Name "SurfaceToolbox" -Force -ErrorAction Stop
        Start-Sleep -Milliseconds 300
    } catch {
        if (-not $isAdmin) {
            Write-Error "SurfaceToolbox.exe is running with Administrator privileges and could not be stopped from a non-elevated shell. Close Surface Toolbox from the tray (or run this script as Administrator) and try again."
        } else {
            Write-Error "Could not stop running SurfaceToolbox.exe: $($_.Exception.Message)"
        }
        exit 1
    }
}

if ($RestoreStock) {
    Stop-RunningSurfaceToolbox
    Write-Host "[*] Executing stock settings restore script..." -ForegroundColor Cyan
    & "$scriptDir\scripts\restore_stock_settings.ps1"
    exit 0
}

Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host "         Surface Toolbox - Build Script               " -ForegroundColor White
Write-Host "==========================================================" -ForegroundColor Cyan

if ($Pull) {
    # Get the latest changes before building. A pull that fails stops here, so a running copy of the app is left alone.
    if (-not (Get-Command git -ErrorAction SilentlyContinue)) {
        Write-Error "-Pull needs git, and git was not found on the PATH."
        exit 1
    }

    $scriptHashBefore = (Get-FileHash -LiteralPath $PSCommandPath).Hash
    Write-Host "[*] Getting the latest changes (git pull)..." -ForegroundColor Cyan

    # git reports its progress on the error stream, which must not count as a failure: only its exit code does.
    $ErrorActionPreference = "Continue"
    & git -C $scriptDir pull --ff-only
    $pullExitCode = $LASTEXITCODE
    $ErrorActionPreference = "Stop"

    if ($pullExitCode -ne 0) {
        Write-Error "git pull failed with exit code $pullExitCode. Nothing was built."
        exit $pullExitCode
    }

    if ((Get-FileHash -LiteralPath $PSCommandPath).Hash -ne $scriptHashBefore) {
        # The pull replaced this script while its old copy is still the one running: hand over to the new copy.
        Write-Host "[*] The build script itself was updated. Restarting it..." -ForegroundColor Yellow
        & $PSCommandPath -Run:$Run -Configuration $Configuration
        exit $LASTEXITCODE
    }
}

if (Get-Process -Name "SurfaceToolbox" -ErrorAction SilentlyContinue) {
    Stop-RunningSurfaceToolbox
    # Because Stop-Process skips OnExit, clear any active SAM fan floor and ceiling right away, on
    # every fan the device reports. Loaded only now, after -Pull, so it is the pulled copy.
    try {
        . (Join-Path $scriptDir "scripts\sam_fan_reset.ps1")
        $samReset = [SurfaceSamFanReset]::ClearAllFans($false)
        Write-Host "[*] SAM fan overrides: $samReset" -ForegroundColor Gray
    } catch {
        Write-Host "[WARN] Could not clear SAM fan overrides: $($_.Exception.Message)" -ForegroundColor Yellow
    }
}

# Locate a dotnet CLI that has an SDK
$dotnetExe = Resolve-DotNet
if (-not $dotnetExe) {
    Write-Error "No .NET SDK was found (checked $env:LOCALAPPDATA\Microsoft\dotnet, $env:ProgramFiles\dotnet and the PATH; a dotnet with runtimes only cannot build). Install the .NET 8 SDK for this device's architecture (Arm64 on Snapdragon Surfaces) and run this script again."
    exit 1
}

Write-Host "[*] Using dotnet: $dotnetExe" -ForegroundColor Gray
& $dotnetExe --version

# An x64 SDK on ARM64 Windows still builds, but the app then runs under x64 emulation.
$osArch = Get-OsArchitecture
$sdkRid = Get-SdkRid $dotnetExe
Write-Host "[*] Windows architecture: $osArch; SDK runtime identifier: $(if ($sdkRid) { $sdkRid } else { 'unknown' })" -ForegroundColor Gray
if ($osArch -eq "ARM64" -and $sdkRid -and $sdkRid -notlike "*arm64*") {
    Write-Warning "This is ARM64 Windows but the .NET SDK in use builds for $sdkRid, so SurfaceToolbox.exe will run under x64 emulation. Install the Arm64 .NET 8 SDK for a native ARM64 build."
}

$slnPath = Join-Path $scriptDir "src\SurfaceToolbox.sln"
Write-Host "[*] Building Solution ($Configuration): $slnPath..." -ForegroundColor Cyan
& $dotnetExe build $slnPath -c $Configuration -p:Platform="Any CPU"

if ($LASTEXITCODE -ne 0) {
    Write-Error "Build failed with exit code $LASTEXITCODE."
    exit $LASTEXITCODE
}

Write-Host "[OK] Build completed successfully!" -ForegroundColor Green

if ($Run) {
    $exePath = Join-Path $scriptDir "src\SurfaceToolbox.UI\bin\$Configuration\net8.0-windows\SurfaceToolbox.exe"
    if (Test-Path $exePath) {
        Write-Host "[*] Launching Surface Toolbox: $exePath..." -ForegroundColor Green
        Start-Process -FilePath $exePath
    } else {
        Write-Error "Could not find built executable at: $exePath"
    }
}
