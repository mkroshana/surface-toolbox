<#
.SYNOPSIS
    Restores Microsoft Surface power, overlay, and SAM fan settings to factory OEM defaults.
.DESCRIPTION
    This script reads any saved baseline backup created by Surface Toolbox, or applies
    the standard Microsoft Surface defaults:
      - Windows 11 Power Slider Overlay: Recommended / Balanced (00000000-0000-0000-0000-000000000000)
      - Direct SAM fan overrides: cleared on every fan the device reports, and profile 2
        (when running as Administrator; a device without fans is sent nothing)
      - Surface Overlay Power Setting: 1 (Balanced AC), 2 (Balanced DC), on devices that have it
      - Processor Max Throttle: 100% (AC & DC)
#>

# Run independently of any caller's ErrorActionPreference (e.g., build.ps1 sets Stop) so
# powercfg 2>&1 probing does not abort the restore under Windows PowerShell 5.1.
$ErrorActionPreference = 'Continue'

Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host "   Surface Toolbox - Stock Settings Restore Utility   " -ForegroundColor White
Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host ""

$subgroup = "bfeba2e4-fdcc-41d9-93f4-3f6991c1f730"
$setting  = "a4a0ab02-11f1-4584-bc52-cbb98eabdb0b"
$procSub  = "54533251-82be-4824-96c1-47b60b740d00"
$procMax  = "bc5038f7-23e0-4960-96da-33abaf5935ec"
$procMin  = "893dee8e-2bef-41e0-89c6-b55d0929964c"

$runningApp = Get-Process -Name "SurfaceToolbox" -ErrorAction SilentlyContinue
if ($null -ne $runningApp) {
    Write-Host "[*] Stopping running SurfaceToolbox instance to prevent keep-alive override..." -ForegroundColor Yellow
    try {
        Stop-Process -Name "SurfaceToolbox" -Force -ErrorAction Stop
        Start-Sleep -Milliseconds 300
        Write-Host "[+] Stopped running SurfaceToolbox process." -ForegroundColor Green
    } catch {
        Write-Host "[WARN] Could not stop running SurfaceToolbox process (it may be running as Administrator). Run this script as Administrator to stop it." -ForegroundColor Yellow
    }
}

$backupFile = "$env:LOCALAPPDATA\SurfaceToolbox\stock_settings_backup.json"
if (-not (Test-Path $backupFile)) {
    # The app was called Surface Fan Control before; its backup stays in the old folder until the renamed app has run once.
    $legacyBackup = Join-Path $env:LOCALAPPDATA ("Surface" + "FanControl\stock_settings_backup.json")
    if (Test-Path $legacyBackup) { $backupFile = $legacyBackup }
}
$activeSchemeGuid = "SCHEME_CURRENT"
$overlayAc = 1
$overlayDc = 2
$throttleAc = 100
$throttleDc = 100
$throttleMinAc = $null
$throttleMinDc = $null
$effectiveOverlayGuid = "00000000-0000-0000-0000-000000000000"
$acOverlayGuid = $null
$dcOverlayGuid = $null

if (Test-Path $backupFile) {
    try {
        $json = Get-Content $backupFile -Raw | ConvertFrom-Json
        if ($json.ActiveSchemeGuid) {
            $parsedScheme = [Guid]::Empty
            if ([Guid]::TryParse([string]$json.ActiveSchemeGuid, [ref]$parsedScheme) -and $parsedScheme -ne [Guid]::Empty) {
                $activeSchemeGuid = $parsedScheme.ToString()
            }
        }
        if ($null -ne $json.SurfaceOverlayAcIndex -and $json.SurfaceOverlayAcIndex -gt 0) { $overlayAc = $json.SurfaceOverlayAcIndex }
        if ($null -ne $json.SurfaceOverlayDcIndex -and $json.SurfaceOverlayDcIndex -gt 0) { $overlayDc = $json.SurfaceOverlayDcIndex }
        if ($null -ne $json.ProcThrottleMaxAc -and $json.ProcThrottleMaxAc -gt 0)         { $throttleAc = $json.ProcThrottleMaxAc }
        if ($null -ne $json.ProcThrottleMaxDc -and $json.ProcThrottleMaxDc -gt 0)         { $throttleDc = $json.ProcThrottleMaxDc }
        if ($null -ne $json.ProcThrottleMinAc -and $json.ProcThrottleMinAc -ge 0)         { $throttleMinAc = $json.ProcThrottleMinAc }
        if ($null -ne $json.ProcThrottleMinDc -and $json.ProcThrottleMinDc -ge 0)         { $throttleMinDc = $json.ProcThrottleMinDc }
        if ($json.EffectiveOverlayGuid)                                                   { $effectiveOverlayGuid = [string]$json.EffectiveOverlayGuid }
        if ($json.AcOverlayGuid)                                                          { $acOverlayGuid = [string]$json.AcOverlayGuid }
        if ($json.DcOverlayGuid)                                                          { $dcOverlayGuid = [string]$json.DcOverlayGuid }
        Write-Host "[+] Loaded initial baseline backup from: $backupFile" -ForegroundColor Green
    } catch {
        Write-Host "[-] Warning: Could not read backup file, using standard Surface OEM defaults." -ForegroundColor Yellow
    }
} else {
    Write-Host "[*] No custom backup file found; applying standard Surface OEM factory defaults." -ForegroundColor Yellow
}

$nativeCode = @"
using System;
using System.Runtime.InteropServices;

public static class SurfaceNativeRestore
{
    [DllImport("powrprof.dll", EntryPoint = "PowerSetActiveOverlayScheme", SetLastError = true)]
    private static extern uint PowerSetActiveOverlaySchemeNative(ref Guid OverlaySchemeGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetUserConfiguredACPowerMode(ref Guid PowerModeGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetUserConfiguredDCPowerMode(ref Guid PowerModeGuid);

    public static uint PowerSetActiveOverlayScheme(Guid overlaySchemeGuid)
    {
        return PowerSetActiveOverlaySchemeNative(ref overlaySchemeGuid);
    }

    public static uint TrySetAcPowerMode(Guid mode)
    {
        try { return PowerSetUserConfiguredACPowerMode(ref mode); }
        catch (EntryPointNotFoundException) { return 50; }
    }

    public static uint TrySetDcPowerMode(Guid mode)
    {
        try { return PowerSetUserConfiguredDCPowerMode(ref mode); }
        catch (EntryPointNotFoundException) { return 50; }
    }
}
"@

if (-not ("SurfaceNativeRestore" -as [type])) {
    Add-Type -TypeDefinition $nativeCode
}

# Clears SAM fan overrides on every fan the device reports ([SurfaceSamFanReset]).
$samHelperLoaded = $false
try {
    . (Join-Path $PSScriptRoot "sam_fan_reset.ps1")
    $samHelperLoaded = ("SurfaceSamFanReset" -as [type]) -ne $null
} catch {
    Write-Host "[WARN] Could not compile the SAM fan reset helper ($($_.Exception.Message)); continuing with power-plan restore." -ForegroundColor Yellow
}

# Not every Surface has the legacy Surface overlay power setting; where it is missing, writing it
# would only fail, so it is skipped rather than stopping the restore.
$null = & powercfg /query $activeSchemeGuid $subgroup $setting 2>&1
if ($LASTEXITCODE -eq 0) {
    Write-Host "[*] Applying Surface Overlay Power Setting (AC: $overlayAc, DC: $overlayDc)..." -ForegroundColor Gray
    $null = & powercfg /setacvalueindex $activeSchemeGuid $subgroup $setting $overlayAc 2>&1
    $acOverlayExit = $LASTEXITCODE
    $null = & powercfg /setdcvalueindex $activeSchemeGuid $subgroup $setting $overlayDc 2>&1
    if ($acOverlayExit -ne 0 -or $LASTEXITCODE -ne 0) {
        Write-Host "[WARN] The Surface Overlay Power Setting could not be written; continuing with the rest of the restore." -ForegroundColor Yellow
    }
} else {
    Write-Host "[*] This device has no Surface Overlay Power Setting; leaving it alone." -ForegroundColor Gray
}

Write-Host "[*] Applying Processor Max Throttle (AC: $throttleAc%, DC: $throttleDc%)..." -ForegroundColor Gray
powercfg /setacvalueindex $activeSchemeGuid $procSub $procMax $throttleAc
powercfg /setdcvalueindex $activeSchemeGuid $procSub $procMax $throttleDc

if ($null -ne $throttleMinAc -and $null -ne $throttleMinDc) {
    Write-Host "[*] Applying Processor Min Throttle (AC: $throttleMinAc%, DC: $throttleMinDc%)..." -ForegroundColor Gray
    powercfg /setacvalueindex $activeSchemeGuid $procSub $procMin $throttleMinAc
    powercfg /setdcvalueindex $activeSchemeGuid $procSub $procMin $throttleMinDc
}

Write-Host "[*] Activating power scheme ($activeSchemeGuid)..." -ForegroundColor Gray
powercfg /setactive $activeSchemeGuid

$parsedGuid = [Guid]::Empty
if (-not [Guid]::TryParse($effectiveOverlayGuid, [ref]$parsedGuid)) {
    $parsedGuid = [Guid]::Empty
}
$parsedAcGuid = $parsedGuid
if ($acOverlayGuid -and [Guid]::TryParse($acOverlayGuid, [ref]$parsedAcGuid)) { } else { $parsedAcGuid = $parsedGuid }
$parsedDcGuid = $parsedGuid
if ($dcOverlayGuid -and [Guid]::TryParse($dcOverlayGuid, [ref]$parsedDcGuid)) { } else { $parsedDcGuid = $parsedGuid }

Write-Host "[*] Restoring Windows 11 Power Overlay Schemes (AC: $parsedAcGuid, DC: $parsedDcGuid)..." -ForegroundColor Gray
$acRet = [SurfaceNativeRestore]::TrySetAcPowerMode($parsedAcGuid)
$dcRet = [SurfaceNativeRestore]::TrySetDcPowerMode($parsedDcGuid)
if ($acRet -eq 50 -or $dcRet -eq 50) {
    # Older Windows build without per-source exports: fall back to the active overlay API.
    $overlayRet = [SurfaceNativeRestore]::PowerSetActiveOverlayScheme($parsedGuid)
    if ($overlayRet -eq 0) {
        Write-Host "[OK] Restored active Windows 11 Power Overlay Scheme ($parsedGuid)." -ForegroundColor Green
    } else {
        Write-Host "[WARN] PowerSetActiveOverlayScheme returned win32 code: $overlayRet" -ForegroundColor Yellow
    }
} elseif ($acRet -eq 0 -and $dcRet -eq 0) {
    Write-Host "[OK] Restored Windows 11 Power Overlay Schemes (AC: $parsedAcGuid, DC: $parsedDcGuid)." -ForegroundColor Green
} else {
    Write-Host "[WARN] Per-source overlay restore returned AC=$acRet, DC=$dcRet." -ForegroundColor Yellow
}

if ($samHelperLoaded) {
    $samReset = [SurfaceSamFanReset]::ClearAllFans($true)
    $fanCountText = if ($samReset.DetectedFanCount -ge 0) { "$($samReset.DetectedFanCount)" } else { "not reported" }
    switch ($samReset.Status) {
        "Cleared" {
            Write-Host "[OK] Reset the SAM fan overrides on $($samReset.FansCleared) of $($samReset.FansAttempted) fan(s) (fan count: $fanCountText): 0 RPM floor (Auto), matching ceiling cleared, Balanced profile." -ForegroundColor Green
        }
        "NoFans" {
            Write-Host "[OK] The SAM reports no fans on this device; there was no fan override to clear." -ForegroundColor Green
        }
        "Partial" {
            Write-Host "[WARN] Cleared the SAM fan overrides on only $($samReset.FansCleared) of $($samReset.FansAttempted) fan(s) (fan count: $fanCountText). The next elevated app start clears the rest." -ForegroundColor Yellow
        }
        "Failed" {
            Write-Host "[WARN] The SAM did not accept the fan reset on any of $($samReset.FansAttempted) fan(s) (fan count: $fanCountText). The next elevated app start clears any leftover override." -ForegroundColor Yellow
        }
        default {
            Write-Host "[WARN] Could not open the Surface SAM controller to reset fan overrides. Run this script as Administrator if a manual fan speed was active." -ForegroundColor Yellow
        }
    }

    # Remove any pending session baseline only once the SAM is clean (or has no fans); otherwise keep
    # the recovery marker so the next elevated app launch clears any leftover fan override on startup.
    if ($samReset.Status -eq "Cleared" -or $samReset.Status -eq "NoFans") {
        $sessionBaselineFile = "$env:LOCALAPPDATA\SurfaceToolbox\session_baseline.json"
        if (Test-Path $sessionBaselineFile) {
            Remove-Item $sessionBaselineFile -Force -ErrorAction SilentlyContinue
        }
    }

    Write-Host ""
    if ($samReset.Status -eq "Cleared" -or $samReset.Status -eq "NoFans") {
        Write-Host "[OK] Successfully restored Surface power and overlay settings to OEM stock defaults!" -ForegroundColor Green
    } else {
        Write-Host "[WARN] Restored Windows power settings, but SAM fan reset status was '$($samReset.Status)'." -ForegroundColor Yellow
    }
} else {
    Write-Host ""
    Write-Host "[WARN] Restored Windows power settings, but the SAM fan reset helper could not load." -ForegroundColor Yellow
}
Write-Host "==========================================================" -ForegroundColor Cyan
