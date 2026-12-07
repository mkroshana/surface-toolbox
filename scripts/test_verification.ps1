[CmdletBinding()]
param([switch]$Strict)

$ErrorActionPreference = "Stop"

if ($PSVersionTable.PSVersion.Major -lt 7) {
    Write-Host "[ERROR] PowerShell 7 (pwsh) is required to run the .NET 8 verification suite." -ForegroundColor Red
    exit 1
}

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$rootDir   = Split-Path -Parent $scriptDir

# Load compiled assembly (prefer UI output directory which includes System.Management.dll and runtime dependencies)
$uiCoreDll = Join-Path $rootDir "src\SurfaceToolbox.UI\bin\Release\net8.0-windows\SurfaceToolbox.Core.dll"
$fallbackCoreDll = Join-Path $rootDir "src\SurfaceToolbox.Core\bin\Release\net8.0-windows\SurfaceToolbox.Core.dll"
if (Test-Path $uiCoreDll) {
    $coreDll = $uiCoreDll
} else {
    $coreDll = $fallbackCoreDll
}

if (-not (Test-Path $coreDll)) {
    Write-Error "Could not find compiled core DLL at: $coreDll"
    exit 1
}

Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host "   Surface Toolbox - Automated Verification Suite     " -ForegroundColor White
Write-Host "==========================================================" -ForegroundColor Cyan

[System.Reflection.Assembly]::LoadFrom($coreDll) | Out-Null
Write-Host "[OK] Successfully loaded SurfaceToolbox.Core assembly." -ForegroundColor Green

if (Get-Process -Name "SurfaceToolbox" -ErrorAction SilentlyContinue) {
    Write-Error "SurfaceToolbox.exe is currently running and its fan keep-alive can interfere with verification. Close it from the tray first."
    exit 1
}

# 1. Test Device Detection
Write-Host ""
Write-Host "--- Test 1: Surface Device Detection ---" -ForegroundColor Yellow
$deviceInfo = [SurfaceToolbox.Core.Hardware.SurfaceDeviceDetector]::Detect()
Write-Host "  Manufacturer:               $($deviceInfo.Manufacturer)"
Write-Host "  Model:                      $($deviceInfo.Model)"
Write-Host "  Processor:                  $($deviceInfo.ProcessorName)"
Write-Host "  Is Surface Device:          $($deviceInfo.IsSurfaceDevice)"
Write-Host "  Surface Overlay Supported:  $($deviceInfo.HasSurfaceOverlaySupport)"
Write-Host "  Serial Hub / SMF Core:      $($deviceInfo.IsSerialHubPresent) / $($deviceInfo.IsSmfCorePresent)"

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
$isIntelPro9 = $deviceInfo.Model -like "*Surface Pro 9*" -and -not $deviceInfo.IsArm64 -and $deviceInfo.Model -notlike "*5G*"
$requireFullPro9Suite = $Strict -or ($isAdmin -and $isIntelPro9)
$script:skipCount = 0

function Record-Skip([string]$reason) {
    $script:skipCount++
    if ($requireFullPro9Suite) {
        Write-Error "Verification check could not run on this device/strict run: $reason"
    }
    Write-Host "  [SKIP] $reason" -ForegroundColor Yellow
}

# Not every Surface has the legacy Surface overlay power setting; the app leaves it alone where it is missing.
if ($deviceInfo.HasSurfaceOverlaySupport) {
    Write-Host "[OK] Surface Overlay power setting found." -ForegroundColor Green
} else {
    Record-Skip "No legacy Surface Overlay power setting on this device (the app uses the Windows power mode only)."
}
Write-Host "[OK] Device detection passed." -ForegroundColor Green

$powerManager = $null
$monitor = $null
$origAcMode = $null
$origDcMode = $null
$NP = [SurfaceToolbox.Core.Hardware.NativePower]
$SRC = [SurfaceToolbox.Core.Hardware.PowerSource]
$tmpAc = [Guid]::Empty; if ($NP::TryGetConfiguredPowerMode($SRC::PluggedIn, [ref]$tmpAc)) { $origAcMode = $tmpAc }
$tmpDc = [Guid]::Empty; if ($NP::TryGetConfiguredPowerMode($SRC::Battery, [ref]$tmpDc)) { $origDcMode = $tmpDc }
try {
    # 2. Test Power Manager & Baseline Backup
    Write-Host ""
    Write-Host "--- Test 2: Power Manager & Baseline Backup ---" -ForegroundColor Yellow
    $powerManager = [SurfaceToolbox.Core.Hardware.SurfacePowerManager]::new()
    $backup = $powerManager.StockBackup
    Write-Host "  Captured Baseline Scheme:   $($backup.ActiveSchemeGuid)"
    Write-Host "  Baseline Effective Overlay: $($backup.EffectiveOverlayGuid)"
    Write-Host "  Baseline Overlay AC / DC:   $($backup.SurfaceOverlayAcIndex) / $($backup.SurfaceOverlayDcIndex)"
    Write-Host "  Baseline Throttle AC / DC:  $($backup.ProcThrottleMaxAc)% / $($backup.ProcThrottleMaxDc)%"
    Write-Host "  Direct SAM Available:       $($powerManager.IsDirectSamAvailable)"
    Write-Host "  SMF Telemetry Available:    $($powerManager.SamClient.IsSmfTelemetryAvailable)"
    $fanCaps = $powerManager.FanCapabilities
    Write-Host "  Fans:                       $($fanCaps.FanCount) ($($fanCaps.ProbeState), $($fanCaps.Cooling), $($fanCaps.Control), ceiling $($fanCaps.PrimaryCeilingTransport)); can control: $($powerManager.CanControlFan)"

    if ($deviceInfo.HasSurfaceOverlaySupport) {
        if ($backup.SurfaceOverlayAcIndex -eq 0) {
            Write-Error "Failed: Invalid baseline overlay AC index (0)."
        }
    } else {
        Record-Skip "Baseline overlay index: no legacy Surface Overlay power setting on this device."
    }
    Write-Host "[OK] Baseline capture and backup passed." -ForegroundColor Green

    # The SMF fan profile (2 / 3 / 4 per power mode) is only there on a device with a fan that SMF
    # reports on; a fanless or legacy Surface has none to check.
    $checkFanProfile = $powerManager.SamClient.IsSmfTelemetryAvailable -and $fanCaps.FanCount -gt 0
    $fanProfileSkip = "SMF fan profile check: no fan on this device that SMF reports on."

    # 3. Test Power Mode Switching (Best Performance -> Quiet -> Stock Restore)
    Write-Host ""
    Write-Host "--- Test 3: Profile Switching & Live SMF Verification ---" -ForegroundColor Yellow
    $monitor = [SurfaceToolbox.Core.Hardware.SurfaceThermalMonitor]::new($powerManager, 10000)

    # Test Best Performance Mode
    Write-Host "  Applying Best Performance Power Mode..."
    $bestProfile = [SurfaceToolbox.Core.Profiles.CoolingProfile]::CreateBestPerformance()
    $okBest = $powerManager.ApplyProfile($bestProfile)
    if (-not $okBest) { Write-Error "Failed: Could not apply Best Performance power mode." }
    Start-Sleep -Milliseconds 350
    $bestSnap = $monitor.CaptureSnapshot()
    if ($checkFanProfile) {
        Write-Host "  Verified SMF State in Best Performance: FanProfile=$($bestSnap.SmfFanProfile) (Expected: 4), PL1=$($bestSnap.Pl1Watts)W, PL2=$($bestSnap.Pl2Watts)W" -ForegroundColor Green
        if ($bestSnap.SmfFanProfile -ne 4) { Write-Error "Failed: Expected SMF FanProfile 4 in Best Performance, got $($bestSnap.SmfFanProfile)" }
    } else {
        Record-Skip $fanProfileSkip
    }

    # Test Quiet Mode
    Write-Host "  Applying Quiet Profile..."
    $quietProfile = [SurfaceToolbox.Core.Profiles.CoolingProfile]::CreateQuiet()
    $okQuiet = $powerManager.ApplyProfile($quietProfile)
    if (-not $okQuiet) { Write-Error "Failed: Could not apply Quiet profile." }
    Start-Sleep -Milliseconds 350
    $quietSnap = $monitor.CaptureSnapshot()
    if ($checkFanProfile) {
        Write-Host "  Verified SMF State in Quiet: FanProfile=$($quietSnap.SmfFanProfile) (Expected: 2), PL1=$($quietSnap.Pl1Watts)W, PL2=$($quietSnap.Pl2Watts)W" -ForegroundColor Green
        if ($quietSnap.SmfFanProfile -ne 2) { Write-Host "[FAIL] Expected SMF FanProfile=2 in Quiet Mode, got $($quietSnap.SmfFanProfile)" -ForegroundColor Red; exit 1 }
    } else {
        Record-Skip $fanProfileSkip
    }

    # Test Stock Restore
    Write-Host "  Testing 1-Click Stock Defaults Restore..."
    $okRestore = $powerManager.RestoreStockSettings()
    if (-not $okRestore) { Write-Error "Failed: Could not restore stock settings." }
    Start-Sleep -Milliseconds 350
    $restoredSnap = $monitor.CaptureSnapshot()
    Write-Host "  Verified Restored SMF State: FanProfile=$($restoredSnap.SmfFanProfile), PL1=$($restoredSnap.Pl1Watts)W, PL2=$($restoredSnap.Pl2Watts)W" -ForegroundColor Green
    if ($powerManager.ActiveTargetRpm -ne 0) { Write-Host "[FAIL] Expected ActiveTargetRpm=0 after stock restore, got $($powerManager.ActiveTargetRpm)" -ForegroundColor Red; exit 1 }
    if ($checkFanProfile) {
        if ($restoredSnap.SmfFanProfile -ne 2) { Write-Host "[FAIL] Expected SMF FanProfile=2 after stock restore, got $($restoredSnap.SmfFanProfile)" -ForegroundColor Red; exit 1 }
    } else {
        Record-Skip $fanProfileSkip
    }
    Write-Host "[OK] Power mode switching and stock restore passed." -ForegroundColor Green

    # 3b. Power mode and fan speed are independent settings
    Write-Host ""
    Write-Host "--- Test 3b: Power Mode and Fan Speed Independence ---" -ForegroundColor Yellow
    if ($powerManager.CanControlFan) {
        $overlayBefore = $powerManager.GetEffectiveOverlayGuid()
        if (-not $powerManager.SetManualFanRpm(3000)) { Write-Host "[FAIL] Could not set a fan speed." -ForegroundColor Red; exit 1 }
        if ($powerManager.GetEffectiveOverlayGuid() -ne $overlayBefore) { Write-Host "[FAIL] Setting a fan speed changed the power mode." -ForegroundColor Red; exit 1 }
        $betterProfile = [SurfaceToolbox.Core.Profiles.CoolingProfile]::CreateBetterPerformance()
        if (-not $powerManager.ApplyProfile($betterProfile)) { Write-Host "[FAIL] Could not apply Better Performance power mode." -ForegroundColor Red; exit 1 }
        if ($powerManager.ActiveTargetRpm -ne 3000) { Write-Host "[FAIL] Changing the power mode dropped the fan speed target (got $($powerManager.ActiveTargetRpm))." -ForegroundColor Red; exit 1 }
        if (-not $powerManager.ResetFanSpeedOnly()) { Write-Host "[FAIL] Could not return the fan to automatic control." -ForegroundColor Red; exit 1 }
        if ($powerManager.GetEffectiveOverlayGuid() -ne $betterProfile.OverlaySchemeGuid) { Write-Host "[FAIL] Resetting the fan changed the power mode." -ForegroundColor Red; exit 1 }
        Write-Host "[OK] Fan speed and power mode change independently." -ForegroundColor Green
    } elseif (-not $powerManager.IsDirectSamAvailable) {
        Record-Skip "Direct SAM access unavailable (run as Administrator)."
    } else {
        Record-Skip "This device has no fan the app can drive."
    }

    # 4. Test Thermal & Fan Telemetry
    Write-Host ""
    Write-Host "--- Test 4: Thermal & Fan Telemetry Polling ---" -ForegroundColor Yellow
    $snapshot = $monitor.CaptureSnapshot()

    $pwrText = if ($snapshot.IsPluggedIn) { "Plugged In (AC)" } else { "Battery (DC)" }
    Write-Host "  Zones Detected:             $($snapshot.Zones.Count)"
    Write-Host "  Peak Temperature:           $($snapshot.PeakTemperatureCelsius) °C"
    Write-Host "  Average Temperature:        $($snapshot.AverageTemperatureCelsius) °C"
    Write-Host "  Live Fan RPM:               $($snapshot.FanRpm) RPM"
    Write-Host "  Fans Read:                  $($snapshot.Fans.Count) of $($snapshot.FanCount) ($(@($snapshot.FanRpms) -join ' / ') RPM)"
    Write-Host "  Active SMF Fan Profile:     $($snapshot.SmfFanProfile)"
    Write-Host "  CPU Power Limits (PL1/PL2): $($snapshot.Pl1Watts)W / $($snapshot.Pl2Watts)W"
    Write-Host "  CPU Frequency:              $($snapshot.CpuFrequencyMhz) MHz"
    Write-Host "  CPU Utilization:            $($snapshot.CpuPerformancePercent) %"
    Write-Host "  Power Source:               $pwrText ($($snapshot.BatteryPercentage)%)"

    Write-Host ""
    Write-Host "  Thermal Zone Sensors:" -ForegroundColor Cyan
    foreach ($zone in $snapshot.Zones) {
        $namePad = $zone.DisplayName.PadRight(25)
        $idPad   = $zone.Id.PadRight(10)
        Write-Host "    $namePad ($idPad): $($zone.TemperatureCelsius) °C"
    }

    if ($snapshot.Zones.Count -eq 0 -or $snapshot.PeakTemperatureCelsius -le 0) {
        Write-Error "Failed: No thermal sensors detected or invalid temperature."
    }
    Write-Host "[OK] Thermal telemetry verification passed." -ForegroundColor Green
} finally {
    if ($null -ne $monitor) { $monitor.Dispose() }
    if ($null -ne $powerManager) { $powerManager.Dispose() }
    if ($null -ne $origAcMode) { $null = $NP::SetConfiguredPowerMode($SRC::PluggedIn, $origAcMode) }
    if ($null -ne $origDcMode) { $null = $NP::SetConfiguredPowerMode($SRC::Battery, $origDcMode) }
}

Write-Host ""
Write-Host "==========================================================" -ForegroundColor Cyan
if ($script:skipCount -eq 0) {
    Write-Host "   All Automated Verification Tests PASSED Successfully!  " -ForegroundColor Green
} else {
    Write-Host "   Automated Verification PASSED ($($script:skipCount) check(s) skipped).    " -ForegroundColor Yellow
}
Write-Host "==========================================================" -ForegroundColor Cyan
