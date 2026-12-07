<#
.SYNOPSIS
    Checks the toolbox pages' data sources against Windows' own figures.
.DESCRIPTION
    Loads the built Core and UI assemblies and compares what they report with what Windows
    reports through its own tools (powercfg, WMI, Task Scheduler), then runs the deterministic
    unit checks (fan calibration, ceiling plans, SAM frames, the fan presentation, history fan
    columns, battery aggregation and the Battery page's texts).

    By default nothing on the device is changed: the checks are read-only or work on
    in-memory data and a temporary file.

    -UnitOnly runs only the deterministic checks, which need no Surface hardware: the live
    battery, device and power mode sections (and -IncludeWrites) are skipped.

    -IncludeWrites also exercises per-source power modes and the sign-in task. Those change
    real settings while they run and put every one of them back at the end. They are skipped
    if the app is running or the sign-in task already exists.

    Run from PowerShell 7 (pwsh), elevated, on a Surface, after building Release.
.PARAMETER BinDir
    A folder holding SurfaceToolbox.Core.dll and SurfaceToolbox.dll to test instead of the
    Release build.
.EXAMPLE
    pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\test_toolbox.ps1
.EXAMPLE
    pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\test_toolbox.ps1 -UnitOnly
.EXAMPLE
    pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\test_toolbox.ps1 -IncludeWrites
#>
[CmdletBinding()]
param([switch]$IncludeWrites, [switch]$UnitOnly, [string]$BinDir)

$ErrorActionPreference = "Stop"
if ($PSVersionTable.PSVersion.Major -lt 7) {
    Write-Host "[ERROR] PowerShell 7 (pwsh) is required to load the .NET 8 assemblies." -ForegroundColor Red
    exit 1
}

$rootDir = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$bin = if ($BinDir) { (Resolve-Path $BinDir).Path } else { Join-Path $rootDir "src\SurfaceToolbox.UI\bin\Release\net8.0-windows" }
foreach ($dll in "SurfaceToolbox.Core.dll", "SurfaceToolbox.dll") {
    $path = Join-Path $bin $dll
    if (-not (Test-Path $path)) { Write-Host "[ERROR] Not built: $path. Run build.ps1 first." -ForegroundColor Red; exit 1 }
    [System.Reflection.Assembly]::LoadFrom($path) | Out-Null
}

$script:fails = 0
$script:passes = 0
function Check([string]$what, $actual, $expected) {
    if ("$actual" -eq "$expected") { $script:passes++; Write-Host "  [OK]   $what = $actual" -ForegroundColor Green }
    else { $script:fails++; Write-Host "  [FAIL] $what = $actual (expected $expected)" -ForegroundColor Red }
}
function Section([string]$title) { Write-Host ""; Write-Host "--- $title ---" -ForegroundColor Yellow }

$NP  = [SurfaceToolbox.Core.Hardware.NativePower]
$SRC = [SurfaceToolbox.Core.Hardware.PowerSource]
$modeNames = @{ "961cc777-2547-4f9d-8174-7d86181b8a7a" = "BestEfficiency"; "00000000-0000-0000-0000-000000000000" = "Recommended"
                "3af9b8d9-7c97-431d-ad78-34a8bfea439f" = "BetterPerf"; "ded574b5-45a0-4f42-8737-46345c09c238" = "BestPerf" }
function ModeName($g) { $k = "$g".ToLower(); if ($modeNames.ContainsKey($k)) { $modeNames[$k] } else { $k } }
function ModeOf($source) { $g = [Guid]::Empty; $null = $NP::TryGetConfiguredPowerMode($source, [ref]$g); ModeName $g }
function Caps {
    $m = powercfg /query SCHEME_CURRENT SUB_PROCESSOR PROCTHROTTLEMAX | Select-String 'Current (AC|DC) Power Setting Index: (0x[0-9a-fA-F]+)'
    ($m | ForEach-Object { [Convert]::ToInt32($_.Matches[0].Groups[2].Value, 16) }) -join '/'
}

# Helpers for the unit sections.
function Hex([byte[]]$bytes) { ($bytes | ForEach-Object { $_.ToString("X2") }) -join " " }

# A CID 0x06 calibration block as the SAM answers it: the RPM limits and the linear curve in the
# first 26 bytes, and in a 38-byte block the quadratic curve (B @0x1A, C @0x1E, A @0x22) too.
function New-CalibrationBlob([int]$Length, [uint16]$MinRpm, [uint16]$MaxRpm, [single]$Slope, [single]$Intercept,
                             [single]$A = 0, [single]$B = 0, [single]$C = 0) {
    $blob = [byte[]]::new($Length)
    $fields = @(
        @(0x04, [BitConverter]::GetBytes($MinRpm)), @(0x06, [BitConverter]::GetBytes($MaxRpm)),
        @(0x0E, [BitConverter]::GetBytes($Slope)), @(0x12, [BitConverter]::GetBytes($Intercept)),
        @(0x1A, [BitConverter]::GetBytes($B)), @(0x1E, [BitConverter]::GetBytes($C)), @(0x22, [BitConverter]::GetBytes($A)))
    foreach ($field in $fields) {
        [byte[]]$bytes = $field[1]
        if ($field[0] + $bytes.Length -le $Length) { [Array]::Copy($bytes, 0, $blob, $field[0], $bytes.Length) }
    }
    , $blob
}

# Text the app shows that is not plain ASCII, spelled out so this file stays ASCII.
$enDash = [char]0x2013; $emDash = [char]0x2014; $approx = [char]0x2248; $bullet = [char]0x2022; $degree = [char]0x00B0

Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host "   Surface Toolbox - Toolbox Checks                   " -ForegroundColor White
Write-Host "==========================================================" -ForegroundColor Cyan
if ($UnitOnly) {
    Write-Host "(Unit checks only: the live battery, device and power mode sections are skipped.)" -ForegroundColor Gray
}

if (-not $UnitOnly) {
    # 1. Battery -------------------------------------------------------------------------------------
    Section "Battery: the reader against Windows' battery report"
    $battery = [SurfaceToolbox.Core.Hardware.SurfaceBatteryClient]::new().Read()
    if ($null -eq $battery) {
        Check "battery found" $false $true
    } else {
        $xmlPath = Join-Path $env:TEMP "sfc-toolbox-battery-$PID.xml"
        $null = & powercfg /batteryreport /xml /output $xmlPath 2>&1
        [xml]$report = Get-Content $xmlPath -Raw; Remove-Item $xmlPath -Force
        # Every installed battery: with two (a Surface Book's keyboard base) the reader's combined
        # figures are compared with their totals. One battery compares exactly as before.
        $reportBatteries = @($report.BatteryReport.Batteries.Battery)
        $statuses = @(Get-CimInstance -Namespace root\WMI -ClassName BatteryStatus)
        $designMwh = ($reportBatteries | ForEach-Object { [double]$_.DesignCapacity } | Measure-Object -Sum).Sum
        $fullMwh = ($reportBatteries | ForEach-Object { [double]$_.FullChargeCapacity } | Measure-Object -Sum).Sum
        $remainingMwh = ($statuses | ForEach-Object { [double]$_.RemainingCapacity } | Measure-Object -Sum).Sum
        Check "batteries read" $battery.BatteryCount $reportBatteries.Count
        Check "design capacity Wh" $battery.DesignWh ($designMwh / 1000.0)
        Check "full charge capacity Wh" $battery.FullChargeWh ($fullMwh / 1000.0)
        Check "cycle count" ((@($battery.Units | ForEach-Object { if ($null -eq $_.CycleCount) { 0 } else { [int]$_.CycleCount } }) | Sort-Object) -join ",") ((@($reportBatteries | ForEach-Object { [int]$_.CycleCount }) | Sort-Object) -join ",")
        Check "remaining Wh within 0.3" ([math]::Abs($battery.RemainingWh - $remainingMwh / 1000.0) -le 0.3) $true
        $unitVolts = @($battery.Units | Where-Object { $null -ne $_.VoltageV } | ForEach-Object { [double]$_.VoltageV } | Sort-Object)
        $wmiVolts = @($statuses | Where-Object { $_.Voltage -gt 0 -and $_.Voltage -ne 0xFFFFFFFF } | ForEach-Object { $_.Voltage / 1000.0 } | Sort-Object)
        if ($wmiVolts.Count -eq $unitVolts.Count) {
            $voltsClose = $unitVolts.Count -gt 0
            for ($i = 0; $voltsClose -and $i -lt $unitVolts.Count; $i++) {
                if ([math]::Abs($unitVolts[$i] - $wmiVolts[$i]) -gt 0.2) { $voltsClose = $false }
            }
            Check "voltage V within 0.2" $voltsClose $true
        } else {
            Write-Host "  [SKIP] WMI BatteryStatus count ($($wmiVolts.Count)) differs from battery unit count ($($unitVolts.Count)); skipping voltage match." -ForegroundColor Yellow
        }
        Check "on AC" $battery.IsOnAcPower (@($statuses | Where-Object { $_.PowerOnline }).Count -gt 0)
        if ($designMwh -gt 0) {
            Check "health percent" ([math]::Round($battery.HealthPercent, 1)) ([math]::Round(100.0 * $fullMwh / $designMwh, 1))
        } else {
            Write-Host "  [SKIP] Design capacity is 0 in battery report; skipping health percent." -ForegroundColor Yellow
        }
    }

    # 2. Device --------------------------------------------------------------------------------------
    Section "Device: the report against WMI and the storage cmdlets"
    $device = [SurfaceToolbox.Core.Hardware.SurfaceDeviceReportReader]::new().Read()
    $cs = Get-CimInstance Win32_ComputerSystem; $os = Get-CimInstance Win32_OperatingSystem; $bios = Get-CimInstance Win32_BIOS
    Check "model" $device.Model $cs.Model
    Check "memory GB" $device.MemoryGb ([math]::Round($cs.TotalPhysicalMemory / 1GB, 1))
    Check "Windows build" $device.WindowsBuild $os.BuildNumber
    Check "UEFI version" $device.UefiVersion $bios.SMBIOSBIOSVersion
    $fw = @(Get-CimInstance Win32_PnPSignedDriver -Filter "DeviceClass='FIRMWARE'" | Where-Object { $_.DeviceName -and $_.DriverVersion })
    Check "firmware component count" $device.Firmware.Count $fw.Count
    $disk = Get-PhysicalDisk | Select-Object -First 1
    if ($disk -and $device.Drives.Count -gt 0) {
        $counter = $disk | Get-StorageReliabilityCounter
        Check "drive model" $device.Drives[0].Model $disk.FriendlyName
        Check "drive kind" $device.Drives[0].Kind "$($disk.BusType) $($disk.MediaType)"
        Check "drive health" $device.Drives[0].Health $disk.HealthStatus
        Check "drive life used" $device.Drives[0].WearPercent $counter.Wear
    } else { Check "a drive was reported" ($device.Drives.Count -gt 0) $true }
}

# 3. History -----------------------------------------------------------------------------------------
Section "History: buffer, downsampling and CSV"
$H = [SurfaceToolbox.Core.Models.TelemetryHistory]; $S = [SurfaceToolbox.Core.Models.TelemetrySample]
$t0 = [DateTime]::new(2026, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)
$history = $H::new(10)
0..24 | ForEach-Object { $history.Add($S::new($t0.AddSeconds($_), 40 + $_ * 0.1, 35.0, 3000 + $_, [double]($_ % 100), 2000.0, ($_ % 2 -eq 0), 80)) }
Check "count is capped at capacity" $history.Count 10
Check "oldest overwritten, order kept" (($history.Snapshot() | ForEach-Object FanRpm) -join ',') "3015,3016,3017,3018,3019,3020,3021,3022,3023,3024"
Check "window of 4 s" (($history.Snapshot([TimeSpan]::FromSeconds(4)) | ForEach-Object FanRpm) -join ',') "3020,3021,3022,3023,3024"
Check "12 values into 4 buckets" (($H::Downsample([double[]](1..12), 4)) -join ',') "2,5,8,11"
$small = $H::new(5); 0..1 | ForEach-Object { $small.Add($S::new($t0.AddSeconds($_), 40 + $_ * 0.1, 35.0, 3000 + $_, [double]$_, 2000.0, $true, 80)) }
$writer = [System.IO.StringWriter]::new(); $null = $small.WriteCsv($writer); $csvLines = $writer.ToString().TrimEnd() -split "`r?`n"
Check "CSV header" $csvLines[0] "time_utc,peak_temp_c,average_temp_c,fan_rpm,cpu_load_percent,cpu_mhz,plugged_in,battery_percent"
Check "CSV row" $csvLines[2] "2026-01-01T00:00:01Z,40.1,35.0,3001,1,2000,1,80"
$previousCulture = [System.Threading.Thread]::CurrentThread.CurrentCulture
[System.Threading.Thread]::CurrentThread.CurrentCulture = [System.Globalization.CultureInfo]::GetCultureInfo("de-DE")
$writer2 = [System.IO.StringWriter]::new(); $null = $small.WriteCsv($writer2)
[System.Threading.Thread]::CurrentThread.CurrentCulture = $previousCulture
Check "CSV is the same under a comma-decimal culture" ($writer2.ToString() -eq $writer.ToString()) $true

$historyVm = [SurfaceToolbox.UI.ViewModels.HistoryViewModel]::new(); $historyVm.SetVisible($true)
$start = [DateTime]::UtcNow.AddMinutes(-10)
0..599 | ForEach-Object {
    $snap = [SurfaceToolbox.Core.Models.SystemThermalSnapshot]::new()
    $snap.Timestamp = $start.AddSeconds($_); $snap.PeakTemperatureCelsius = 40 + $_ * 0.01; $snap.FanRpm = $(if ($_ -lt 300) { 0 } else { 3000 }); $snap.CpuPerformancePercent = 25
    $historyVm.Record($snap)
}
Check "5 minute window" $historyVm.CoverageText "5 min 00 s recorded of the last 5 min, 301 readings"
$historyVm.IsWindow15 = $true
Check "15 minute window" $historyVm.CoverageText "9 min 59 s recorded of the last 15 min, 600 readings"
Check "600 readings drawn as 400 points" $historyVm.TemperatureValues.Count 400
$exportPath = Join-Path $env:TEMP "sfc-toolbox-history-$PID.csv"
Check "export to file" $historyVm.ExportCsv($exportPath) $true
Check "exported lines" @(Get-Content $exportPath).Count 601
Remove-Item $exportPath -Force

# 4. History fan columns -----------------------------------------------------------------------------
Section "History: the fan count sets the fan chart and the CSV's fan columns"
$HVM = [SurfaceToolbox.UI.ViewModels.HistoryViewModel]
function New-FanSnapshot([int]$second, [int[]]$instances, [int[]]$rpms) {
    $snap = [SurfaceToolbox.Core.Models.SystemThermalSnapshot]::new()
    $snap.Timestamp = $t0.AddSeconds($second); $snap.PeakTemperatureCelsius = 40; $snap.AverageTemperatureCelsius = 35
    $snap.CpuPerformancePercent = 10; $snap.CpuFrequencyMhz = 2000; $snap.IsPluggedIn = $true; $snap.BatteryPercentage = 80
    for ($i = 0; $i -lt $instances.Count; $i++) {
        $fan = [SurfaceToolbox.Core.Models.FanReading]::new(); $fan.Instance = $instances[$i]; $fan.Rpm = $rpms[$i]
        $snap.Fans.Add($fan)
    }
    # As the monitor does: fan 1's speed, or 0 if fan 1 was missed (never fan 2's RPM).
    $idx1 = [Array]::IndexOf($instances, 1)
    if ($idx1 -ge 0) { $snap.FanRpm = $rpms[$idx1] }
    $snap
}
function Export-Lines($vm) {
    $path = Join-Path $env:TEMP "sfc-toolbox-fans-$PID.csv"
    try { $null = $vm.ExportCsv($path); @(Get-Content $path) } finally { Remove-Item $path -Force -ErrorAction SilentlyContinue }
}
$csvHeader = "time_utc,peak_temp_c,average_temp_c,fan_rpm,cpu_load_percent,cpu_mhz,plugged_in,battery_percent"
$previousCulture = [System.Threading.Thread]::CurrentThread.CurrentCulture
[System.Threading.Thread]::CurrentThread.CurrentCulture = [System.Globalization.CultureInfo]::InvariantCulture
try {
    $defaultVm = $HVM::new()
    Check "default (one fan): chart shown, one series" "$($defaultVm.ShowFanChart) $($defaultVm.IsMultiFan)" "True False"

    $noFanVm = $HVM::new(); $noFanVm.Configure(0); $noFanVm.SetVisible($true)
    $noFanVm.Record((New-FanSnapshot 0 @() @()))
    $noFanVm.Record((New-FanSnapshot 1 @() @()))
    Check "no fan: chart hidden" "$($noFanVm.ShowFanChart) $($noFanVm.IsMultiFan)" "False False"
    $lines = Export-Lines $noFanVm
    Check "no fan: CSV header unchanged" $lines[0] $csvHeader
    Check "no fan: fan_rpm left empty" $lines[1] "2026-01-01T00:00:00Z,40.0,35.0,,10,2000,1,80"
    $noFanVm.Configure(-3)
    Check "a negative fan count counts as none" $noFanVm.ShowFanChart $false

    $twoFanVm = $HVM::new(); $twoFanVm.Configure(2); $twoFanVm.SetVisible($true)
    $twoFanVm.Record((New-FanSnapshot 0 @(1, 2) @(3000, 2900)))
    $twoFanVm.Record((New-FanSnapshot 1 @(2) @(2950)))
    $twoFanVm.Record((New-FanSnapshot 2 @(1, 3) @(3050, 2800)))
    $twoFanVm.Record((New-FanSnapshot 3 @(1, 2) @(3100, 3050)))
    Check "two fans: chart shown with fan 2" "$($twoFanVm.ShowFanChart) $($twoFanVm.IsMultiFan)" "True True"
    Check "  fan 2 series (fan 2 missed, marked -1, counts as 0)" ($twoFanVm.Fan2Values -join ",") "2900,2950,0,3050"
    Check "  fan stats" $twoFanVm.FanStats "Fan 1 Now 3100   Fan 2 Now 3050 RPM   High 3100"
    $lines = Export-Lines $twoFanVm
    Check "  CSV header" $lines[0] "$csvHeader,fan2_rpm"
    Check "  both fans read" $lines[1] "2026-01-01T00:00:00Z,40.0,35.0,3000,10,2000,1,80,2900"
    Check "  fan 1 missed: empty, fan 2 kept in its column" $lines[2] "2026-01-01T00:00:01Z,40.0,35.0,,10,2000,1,80,2950"
    Check "  fan 2 missed (-1): empty" $lines[3] "2026-01-01T00:00:02Z,40.0,35.0,3050,10,2000,1,80,"

    $twoFanVm.Configure(1)
    Check "back to one fan: fan 2 series cleared" "$($twoFanVm.IsMultiFan) $($twoFanVm.Fan2Values.Count) $($twoFanVm.FanStats)" "False 0 Now 3100 RPM   Low 0   High 3100"
} finally {
    [System.Threading.Thread]::CurrentThread.CurrentCulture = $previousCulture
}

if (-not $UnitOnly) {
    # 5. Power modes (read-only) ---------------------------------------------------------------------
    Section "Power modes: per-source values against the registry"
    $reg = Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes'
    Check "plugged-in mode" (ModeOf $SRC::PluggedIn) (ModeName $reg.ActiveOverlayAcPowerScheme)
    Check "on-battery mode" (ModeOf $SRC::Battery) (ModeName $reg.ActiveOverlayDcPowerScheme)
}

# 6. Sign-in task definition (not registered) --------------------------------------------------------
Section "Sign-in task: the definition the app would register"
$Autostart = [SurfaceToolbox.UI.Services.AutostartService]
$definition = $Autostart::BuildDefinition("C:\Some Folder\SurfaceToolbox.exe")
$ns = "http://schemas.microsoft.com/windows/2004/02/mit/task"
function TaskValue([string[]]$path) { $e = $definition.Root; foreach ($p in $path) { $e = $e.Element([System.Xml.Linq.XName]::Get($p, $ns)) }; $e.Value }
Check "starts on battery" (TaskValue "Settings", "DisallowStartIfOnBatteries") "false"
Check "keeps running on battery" (TaskValue "Settings", "StopIfGoingOnBatteries") "false"
Check "no time limit" (TaskValue "Settings", "ExecutionTimeLimit") "PT0S"
Check "highest privileges" (TaskValue "Principals", "Principal", "RunLevel") "HighestAvailable"
Check "program is quoted" (TaskValue "Actions", "Exec", "Command") '"C:\Some Folder\SurfaceToolbox.exe"'
Check "starts in the tray" (TaskValue "Actions", "Exec", "Arguments") "--tray"

# 7. Fan calibration: linear -------------------------------------------------------------------------
Section "Fan calibration: the linear curve (Surface Pro 9 coefficients 181.67 / -586.45)"
$Cal = [SurfaceToolbox.Core.Hardware.FanCalibration]
$parsed = $null
$pro9Blob = New-CalibrationBlob 26 3000 11000 181.67 -586.45
Check "26-byte block parses" ($Cal::TryParse($pro9Blob, [ref]$parsed)) $true
$pro9Cal = $parsed
Check "  kind and RPM limits" "$($pro9Cal.Kind) $($pro9Cal.BlobLength)B $($pro9Cal.MinRpm)-$($pro9Cal.MaxRpm)" "Linear 26B 3000-11000"
$lin = $pro9Cal.Linear
Check "  slope and intercept" "$($lin.Slope) $($lin.Intercept)" "181.67 -586.45"
$spl = 0.0
Check "3000 RPM is 19.74 dB(A)" "$($Cal::TryInvert($lin, 3000.0, [ref]$spl)) $([Math]::Round($spl, 2))" "True 19.74"
$refused = 0; $worstInverse = 0.0; $worstRoundTrip = 0.0
foreach ($rpm in 2200..6000) {
    if (-not $Cal::TryInvert($lin, [double]$rpm, [ref]$spl)) { $refused++; continue }
    $worstInverse = [Math]::Max($worstInverse, [Math]::Abs($spl - ($rpm - [double]$lin.Intercept) / [double]$lin.Slope))
    $worstRoundTrip = [Math]::Max($worstRoundTrip, [Math]::Abs($Cal::Evaluate($lin, $spl) - $rpm))
}
Check "inverse for every RPM 2200..6000 is (rpm - intercept) / slope" "$refused $($worstInverse -lt 1e-9)" "0 True"
Check "forward of the inverse gives the RPM back (within 1e-6)" ($worstRoundTrip -lt 1e-6) $true
Check "NaN slope: no usable curve" "$($Cal::TryParse((New-CalibrationBlob 26 3000 11000 ([single]::NaN) -586.45), [ref]$parsed)) [$parsed]" "False []"
Check "NaN RPM: refused" ($Cal::TryInvert($lin, [double]::NaN, [ref]$spl)) $false
Check "slope 1.0: no usable curve" ($Cal::TryParse((New-CalibrationBlob 26 3000 11000 1.0 0), [ref]$parsed)) $false
Check "falling slope: no usable curve" ($Cal::TryParse((New-CalibrationBlob 26 3000 11000 -181.67 -586.45), [ref]$parsed)) $false
Check "inverse with slope 1.0: refused" ($Cal::TryInvert([SurfaceToolbox.Core.Hardware.FanCurveLinear]::new(1.0, 0.0), 3000.0, [ref]$spl)) $false
Check "21-byte buffer: refused" ($Cal::TryParse([byte[]]::new(21), [ref]$parsed)) $false
Check "block cut to 21 bytes: refused" ($Cal::TryParse($pro9Blob, 21, [ref]$parsed)) $false
Check "22 bytes hold the whole linear curve" "$($Cal::TryParse($pro9Blob, 22, [ref]$parsed)) $($parsed.Kind)" "True Linear"

# 8. Fan calibration: quadratic ----------------------------------------------------------------------
Section "Fan calibration: the quadratic curve (rpm = 2t^2 + 100t + 1000)"
$quadBlob = New-CalibrationBlob 38 2000 7000 0 0 2 100 1000
Check "38-byte block parses" "$($Cal::TryParse($quadBlob, [ref]$parsed)) $($parsed.Kind)" "True Quadratic"
$q = $parsed.Quadratic
Check "  coefficients" "$($q.A) $($q.B) $($q.C)" "2 100 1000"
Check "forward: t = 10 is 2200 RPM, t = 20 is 3800 RPM" "$($Cal::Evaluate($q, 10.0)) $($Cal::Evaluate($q, 20.0))" "2200 3800"
$t = 0.0
Check "inverse: 3800 RPM is t = 20" "$($Cal::TryInvert($q, 3800.0, 0.0, 100.0, [ref]$t)) $([Math]::Round($t, 9))" "True 20"
$refused = 0; $worstInverse = 0.0; $worstRoundTrip = 0.0
foreach ($rpm in 2200..6000) {
    if (-not $Cal::TryInvert($q, [double]$rpm, 0.0, 100.0, [ref]$t)) { $refused++; continue }
    $analytic = (-100.0 + [Math]::Sqrt(10000.0 - 8.0 * (1000.0 - $rpm))) / 4.0
    $worstInverse = [Math]::Max($worstInverse, [Math]::Abs($t - $analytic))
    $worstRoundTrip = [Math]::Max($worstRoundTrip, [Math]::Abs($Cal::Evaluate($q, $t) - $rpm))
}
Check "inverse for every RPM 2200..6000 matches the analytic root" "$refused $($worstInverse -lt 1e-9)" "0 True"
Check "forward of the inverse gives the RPM back (within 1e-6)" ($worstRoundTrip -lt 1e-6) $true
# The curve's lowest point is -250 RPM at t = -25: nothing below it has a root.
$t = 12345.0
Check "below the vertex (-1000 RPM): refused" ($Cal::TryInvert($q, -1000.0, -100.0, 100.0, [ref]$t)) $false
Check "  and no NaN comes out" "$([double]::IsNaN($t)) $t" "False 0"
Check "a root below the allowed range (500 RPM, t >= 0): refused" ($Cal::TryInvert($q, 500.0, 0.0, 100.0, [ref]$t)) $false
# With a = 0 the quadratic is the linear curve: the same answers, exactly.
$q0 = [SurfaceToolbox.Core.Hardware.FanCurveQuadratic]::new(0.0, 181.67, -586.45)
$mismatches = 0
foreach ($rpm in 2200..6000) {
    $tq = 0.0; $tl = 0.0
    $okQ = $Cal::TryInvert($q0, [double]$rpm, 0.0, 100.0, [ref]$tq)
    $okL = $Cal::TryInvert($lin, [double]$rpm, [ref]$tl)
    if (-not ($okQ -and $okL) -or $tq -ne $tl -or $Cal::Evaluate($q0, $tq) -ne $Cal::Evaluate($lin, $tl)) { $mismatches++ }
}
Check "a = 0 matches the linear curve for every RPM 2200..6000" $mismatches 0

# 9. Ceiling plans and SAM frames --------------------------------------------------------------------
Section "Ceiling plans and the SAM fan frames"
$Caps = [SurfaceToolbox.Core.Hardware.SamFanCapabilities]
$Transport = [SurfaceToolbox.Core.Hardware.FanCeilingTransport]
$Frames = [SurfaceToolbox.Core.Hardware.SamFanFrames]
$plan = $Caps::ComputeCeilingPlan(4000, $pro9Cal, $Transport::Spl)
Check "4000 RPM: about 25.2 dB(A), the ceiling on the curve" "$($plan.Transport) $([Math]::Round($plan.RawValue, 1)) $($plan.HasCeiling) $($plan.ExpectedCeilingRpm)" "Spl 25.2 True 4000"
$plan = $Caps::ComputeCeilingPlan(1500, $pro9Cal, $Transport::Spl)
Check "1500 RPM: held at the 14.0 dB(A) minimum" "$($plan.RawValue) $($plan.IsCleared) $($plan.ExpectedCeilingRpm)" "14 False 1957"
$plan = $Caps::ComputeCeilingPlan(8000, $pro9Cal, $Transport::Spl)
Check "8000 RPM (over 45 dB(A)): cleared, never clamped below the floor" "$($plan.IsCleared) $($plan.HasCeiling) [$($plan.ExpectedCeilingRpm)]" "True False []"
Check "no transport: cleared" ($Caps::ComputeCeilingPlan(3000, $pro9Cal, $Transport::None)).IsCleared $true

$null = $Cal::TryParse((New-CalibrationBlob 38 2000 7000 0 0 20 300 500), [ref]$parsed)
$sonesCal = $parsed
$plan = $Caps::ComputeCeilingPlan(3100, $sonesCal, $Transport::Sones)
Check "sones curve, 3100 RPM: whole sones, ceiling at or above the floor" "$($plan.Transport) $($plan.RawValue) $($plan.ExpectedCeilingRpm)" "Sones 7 3580"
$below = 0
foreach ($rpm in (2200..6000 | Where-Object { $_ % 100 -eq 0 })) {
    $p = $Caps::ComputeCeilingPlan($rpm, $sonesCal, $Transport::Sones)
    if ($p.IsCleared -or $p.Transport -ne $Transport::Sones -or $p.ExpectedCeilingRpm -lt $rpm -or $p.RawValue -ne [Math]::Floor($p.RawValue)) { $below++ }
}
Check "every sones ceiling for 2200..6000 RPM is whole and at or above its floor" $below 0

$plan3000 = $Caps::ComputeCeilingPlan(3000, $pro9Cal, $Transport::Spl)
Check "SetMinRpm(1, 3000)" (Hex ($Frames::SetMinRpm(1, 3000))) "05 01 01 00 0B 02 00 B8 0B"
Check "SetMinRpm(2, 0): clears fan 2's floor" (Hex ($Frames::SetMinRpm(2, 0))) "05 01 02 00 0B 02 00 00 00"
Check "SetMaxSpl(1, 3000 RPM's ceiling): the Surface Pro 9's bytes" (Hex ($Frames::SetMaxSpl(1, [single]$plan3000.RawValue))) "05 01 01 00 0C 04 00 B9 EE 9D 41"
Check "SetMaxSpl(1, 0): clears the ceiling" (Hex ($Frames::SetMaxSpl(1, 0))) "05 01 01 00 0C 04 00 00 00 00 00"
Check "SetMaxSones(2, 7)" (Hex ($Frames::SetMaxSones(2, 7))) "05 01 02 00 15 01 00 07"
Check "GetFanCount()" (Hex ($Frames::GetFanCount(1))) "05 01 01 01 03 00 00"

# 10. Fan presentation -------------------------------------------------------------------------------
Section "Fan presentation: what the Thermal & Power page shows for each kind of device"
$FP = [SurfaceToolbox.UI.ViewModels.FanPresentation]
$Cooling = [SurfaceToolbox.Core.Hardware.CoolingArchitecture]
$noRpms = [int[]]@()
$legacyTicks = "0," + ((0..19 | ForEach-Object { 2200 + 200 * $_ }) -join ",")
$previousCulture = [System.Threading.Thread]::CurrentThread.CurrentCulture
[System.Threading.Thread]::CurrentThread.CurrentCulture = [System.Globalization.CultureInfo]::InvariantCulture
try {
    $p = $FP::new(0, $false, $Cooling::Passive, 0, 0, $Transport::None)
    Check "fanless: flags (has fan, multi, single layout, can control)" "$($p.HasFan) $($p.IsMultiFan) $($p.IsSingleFanLayout) $($p.CanControl)" "False False True False"
    Check "  headline" ($p.Headline($noRpms)) "Fanless"
    Check "  summary (tray) is empty" "[$($p.Summary($noRpms))]" "[]"
    Check "  card title" $p.FanCardTitle "Fan Tachometer"
    Check "  in place of the slider" $p.ControlUnavailableText "No fan the app can read or control. Cooling is passive or managed by firmware; Power Mode is the only cooling control."
    Check "  stock reset leaves out the fan curve" $p.StockResetDescription "Restore Surface power overlays and processor limits back to factory defaults."
    Check "  power mode hint" $p.PowerModeHintText " $bullet One mode per power source. The only cooling control on this device."
    Check "  a 0..0 range falls back to the app-wide one" "$($p.EffectiveMinRpm)-$($p.EffectiveMaxRpm) $((@($p.SliderTicks)) -join ',')" "2200-6000 $legacyTicks"
    Check "  can control is false even if passed true" ($FP::new(0, $true, $Cooling::Passive, 0, 0, $Transport::None)).CanControl $false

    $p = $FP::new(0, $false, $Cooling::FirmwareManaged, 0, 0, $Transport::None)
    Check "firmware-managed, no fan read: headline" ($p.Headline($noRpms)) "N/A"
    Check "nothing probed yet: headline" ($FP::From($Caps::Empty).Headline($noRpms)) "N/A"

    $p = $FP::new(1, $true, $Cooling::SamFan, 2200, 6000, $Transport::Spl)
    Check "Surface Pro 9: flags" "$($p.HasFan) $($p.IsMultiFan) $($p.IsSingleFanLayout) $($p.CanControl)" "True False True True"
    Check "  the 21 slider stops it always had" "$(@($p.SliderTicks).Count): $((@($p.SliderTicks)) -join ',')" "21: $legacyTicks"
    Check "  range text" $p.RangeText "Fan only: Auto or 2200$($enDash)6000 RPM"
    Check "  tooltip uses the probed floor, not a Pro 9-only figure" ($p.RangeToolTip.Contains("2200 RPM") -and -not $p.RangeToolTip.Contains("2170")) $true
    Check "  headline and summary" "$($p.Headline([int[]]@(2950))) | $($p.Summary([int[]]@(2950)))" "2950 RPM | 2950 RPM"
    Check "  before the first reading" "$($p.Headline($noRpms)) | $($p.Summary($noRpms))" "0 RPM | 0 RPM"
    Check "  slider 0, 40, 60, 2350, 6400, -50" ((@(0, 40, 60, 2350, 6400, -50) | ForEach-Object { $p.NormalizeSliderRpm($_) }) -join ",") "0,0,2200,2400,6000,0"
    $plan3000 = $Caps::ComputeCeilingPlan(3000, $pro9Cal, $Transport::Spl)
    Check "  ceiling text at 3000 RPM" ($p.CeilingText(3000, $plan3000)) "$approx 19.7 dB(A) Cap"
    Check "  ceiling text at Auto" "[$($p.CeilingText(0, $plan3000))]" "[]"
    Check "  ceiling text for a cleared plan" ($p.CeilingText(6000, $Caps::ComputeCeilingPlan(8000, $pro9Cal, $Transport::Spl))) "No Cap (Floor Only)"
    Check "  ceiling text for a sones plan" ($p.CeilingText(3100, $Caps::ComputeCeilingPlan(3100, $sonesCal, $Transport::Sones))) "$approx 7 Sones Cap"
    Check "  power mode hint" $p.PowerModeHintText " $bullet Power only, one mode per power source. Fan speed is set below."
    Check "  stock reset" $p.StockResetDescription "Restore Surface power overlays, processor limits, and automatic SAM fan curve back to factory defaults."
    Check "  badge: SAM and SMF / SMF only / neither" "$($p.BadgeText($true, $true)) | $($p.BadgeText($false, $true)) | $($p.BadgeText($false, $false))" "SAM Direct + SMF | SMF Overlay Only | Power Overlay Only"

    $Presence = [SurfaceToolbox.Core.Hardware.SmfChannelPresence]
    $fan1 = [SurfaceToolbox.Core.Hardware.FanCapabilities]::new(1, $pro9Cal, $Transport::Spl, 2200, 6000)
    $pro9Caps = $Caps::new([SurfaceToolbox.Core.Hardware.CapabilityProbeState]::Confirmed, [SurfaceToolbox.Core.Hardware.FanCapabilities[]]@($fan1),
        $Presence::Present, $Presence::Absent, [SurfaceToolbox.Core.Hardware.FanControlSupport]::FloorAndCeiling, $Cooling::SamFan, 2200, 6000)
    $p = $FP::From($pro9Caps)
    Check "From(Surface Pro 9 capabilities)" "$($p.FanCount) $($p.CanControl) $($p.EffectiveMinRpm)-$($p.EffectiveMaxRpm) $($p.CeilingTransport)" "1 True 2200-6000 Spl"
    Check "  with the SAM out of reach: not controllable" ($FP::From($pro9Caps, $false, 0)).CanControl $false
    Check "  an inconclusive probe still shows a fan being read" ($FP::From($Caps::Empty, $false, 1)).HasFan $true

    $p = $FP::new(1, $false, $Cooling::FirmwareManaged, 2200, 6000, $Transport::None)
    Check "read-only fan: flags" "$($p.HasFan) $($p.CanControl)" "True False"
    Check "  in place of the slider" ($p.ControlUnavailableText.StartsWith("Fan speed is shown but cannot be set here") -and $p.ControlUnavailableText.Contains("administrator")) $true
    Check "  power mode hint" $p.PowerModeHintText " $bullet One mode per power source. The firmware sets the fan speed from it."

    $p = $FP::new(2, $true, $Cooling::SamFan, 2200, 5500, $Transport::Spl)
    Check "two fans: flags" "$($p.HasFan) $($p.IsMultiFan) $($p.IsSingleFanLayout)" "True True False"
    Check "  card title" $p.FanCardTitle "Fan Tachometers (2)"
    Check "  summary" ($p.Summary([int[]]@(5950, 5948))) "5950 / 5948 RPM"
    Check "  headline is fan 1" ($p.Headline([int[]]@(5950, 5948))) "5950 RPM"
    Check "  slot-based unread fan 1 (-1): headline and summary keep slot order" "$($p.Headline([int[]]@(-1, 2950))) | $($p.Summary([int[]]@(-1, 2950)))" "$emDash | $emDash / 2950 RPM"
    Check "  all fans unread (-1): summary" ($p.Summary([int[]]@(-1, -1))) $emDash
    Check "  range text" $p.RangeText "All 2 fans: Auto or 2200$($enDash)5500 RPM"
    Check "  the last stops end at the slower fan's limit" ((@($p.SliderTicks) | Select-Object -Last 3) -join ",") "5200,5400,5500"
    Check "  6000 on the slider becomes 5500" $p.NormalizeSliderRpm(6000) 5500
    Check "  tooltip says every fan gets the target" ($p.RangeToolTip.StartsWith("The same target goes to all 2 fans.")) $true

    Check "power limits 13 / 28 W" ($FP::FormatPowerLimits(13, 28)) "13W / 28W"
    Check "no power limits" ($FP::FormatPowerLimits(0, 0)) "N/A"

    $item = [SurfaceToolbox.UI.ViewModels.FanDisplayItem]::new("Fan 2", 0)
    $raised = [System.Collections.Generic.List[string]]::new()
    $item.add_PropertyChanged({ param($source, $e) $raised.Add($e.PropertyName) }.GetNewClosure())
    $item.Rpm = 5948
    $item.Rpm = 5948
    Check "a fan entry updates in place (once per change)" "$($item.Label): $($item.RpmText) [$($raised -join ',')]" "Fan 2: 5948 RPM [Rpm,RpmText,RpmNumberText,RpmUnitText]"
    $item.Rpm = -1
    Check "an unread fan entry renders as a dash" "$($item.RpmText)|$($item.RpmNumberText)|$($item.RpmUnitText)" "$emDash|$emDash|"
} finally {
    [System.Threading.Thread]::CurrentThread.CurrentCulture = $previousCulture
}

# 11. Battery aggregation and the Battery page -------------------------------------------------------
Section "Battery: combining batteries and what the Battery page shows"
$BatteryClient = [SurfaceToolbox.Core.Hardware.SurfaceBatteryClient]
function New-Unit {
    param($Remaining, $Full, $Design, $Rate, [switch]$Charging, [switch]$Discharging, [switch]$OnAc,
          $Cycles = $null, $Temperature = $null, $Voltage = $null, [string]$Chemistry = "LION")
    $unit = [SurfaceToolbox.Core.Models.BatteryUnitSnapshot]::new()
    $unit.RemainingWh = $Remaining; $unit.FullChargeWh = $Full; $unit.DesignWh = $Design; $unit.RateW = $Rate
    $unit.IsCharging = $Charging.IsPresent; $unit.IsDischarging = $Discharging.IsPresent; $unit.IsOnAcPower = $OnAc.IsPresent
    $unit.CycleCount = $Cycles; $unit.TemperatureCelsius = $Temperature; $unit.VoltageV = $Voltage; $unit.Chemistry = $Chemistry
    $unit
}
function Units { , [SurfaceToolbox.Core.Models.BatteryUnitSnapshot[]]@($args) }
function Rows($item) { ($item.Rows | ForEach-Object { "$($_.Label)=$($_.Value)" }) -join "; " }
$previousCulture = [System.Threading.Thread]::CurrentThread.CurrentCulture
[System.Threading.Thread]::CurrentThread.CurrentCulture = [System.Globalization.CultureInfo]::InvariantCulture
try {
    $batteryVm = [SurfaceToolbox.UI.ViewModels.BatteryViewModel]::new()
    Check "before the first reading" "$($batteryVm.StateText) | $($batteryVm.HasMultipleBatteries) | $($batteryVm.Batteries.Count)" "Reading battery... | False | 0"

    $one = New-Unit -Remaining 30 -Full 40 -Design 45 -Rate -6.5 -Discharging -Cycles 100 -Temperature 31.5 -Voltage 7.60
    $single = $BatteryClient::Aggregate((Units $one), 1, $null)
    Check "one battery: passed through as is" "$($single.RemainingWh) $($single.FullChargeWh) $($single.DesignWh) $($single.RateW) $($single.CycleCount) $($single.VoltageV) $($single.Chemistry)" "30 40 45 -6.5 100 7.6 LION"
    $batteryVm.Apply($single)
    Check "  charge and state" "$($batteryVm.ChargePercentText) | $($batteryVm.StateText)" "75% | On battery, drawing 6.5 W"
    Check "  cycles, voltage, temperature, chemistry" "$($batteryVm.CycleCountText) | $($batteryVm.VoltageText) | $($batteryVm.TemperatureText) | $($batteryVm.ChemistryText)" "100 | 7.60 V | 31.5 $($degree)C | Lithium-ion"
    Check "  health and capacity" "$($batteryVm.HealthText) | $($batteryVm.RemainingText) | $($batteryVm.FullChargeText) | $($batteryVm.DesignText) | $($batteryVm.CapacityLostText)" "88.9% | 30.00 Wh | 40.00 Wh | 45.00 Wh | 5.00 Wh"
    Check "  captions" "$($batteryVm.ChargeCaption) | $($batteryVm.CapacityTitle) | $($batteryVm.CycleCountCaption) | $($batteryVm.VoltageCaption)" "Charge | Capacity | Full Charge Cycles | Battery Terminal"
    Check "  no per-battery cards" "$($batteryVm.HasMultipleBatteries) $($batteryVm.Batteries.Count)" "False 0"

    $base = New-Unit -Remaining 20 -Full 50 -Design 55 -Rate -3.5 -Discharging -Cycles 250 -Temperature 33 -Voltage 7.50 -Chemistry "LiP"
    $two = $BatteryClient::Aggregate((Units $one $base), 2, $null)
    Check "two batteries: energy and flow summed" "$($two.RemainingWh) $($two.FullChargeWh) $($two.DesignWh) $($two.RateW)" "50 90 100 -10"
    $batteryVm.Apply($two)
    Check "  per-battery cards" "$($batteryVm.HasMultipleBatteries) $($batteryVm.Batteries.Count)" "True 2"
    Check "  cycle counts, in order" $batteryVm.CycleCountText "100 / 250"
    Check "  voltages, in order" $batteryVm.VoltageText "7.60 / 7.50 V"
    Check "  temperatures" $batteryVm.TemperatureText "31.5 / 33.0 $($degree)C"
    Check "  chemistry" $batteryVm.ChemistryText "Lithium-ion / Lithium polymer"
    Check "  captions" "$($batteryVm.ChargeCaption) | $($batteryVm.CapacityTitle) | $($batteryVm.CycleCountCaption) | $($batteryVm.VoltageCaption)" "Combined Charge | Combined Capacity | Battery 1 / Battery 2 | Battery 1 / Battery 2"
    Check "  combined charge and health" "$($batteryVm.ChargePercentText) | $($batteryVm.HealthText) | $($batteryVm.RemainingText)" "56% | 90.0% | 50.00 Wh"
    $card = $batteryVm.Batteries[1]
    Check "  battery 2's card" "$($card.Title) | $($card.Subtitle) | $($card.ChargeText) | $($card.StateText)" "Battery 2 | Lithium polymer | 40% | Discharging at 3.5 W"
    Check "  battery 2's figures" (Rows $card) "Remaining=20.00 Wh; Full Charge=50.00 Wh; Design=55.00 Wh; Health=90.9%; Cycle Count=250; Voltage=7.50 V"

    $noDesign = New-Unit -Remaining 20 -Full 50 -Design $null -Rate -3.5 -Discharging
    $partial = $BatteryClient::Aggregate((Units $one $noDesign), 2, $null)
    $batteryVm.Apply($partial)
    Check "a battery without a design capacity: the total is unknown" "[$($partial.DesignWh)] [$($partial.HealthPercent)] $($partial.FullChargeWh)" "[] [] 90"
    Check "  and shown as not reported" "$($batteryVm.DesignText) | $($batteryVm.HealthText) | $($batteryVm.CapacityLostText) | $($batteryVm.HealthDetailText)" "Not reported | Not reported | Not reported | Design capacity not reported"
    Check "  its card" (Rows $batteryVm.Batteries[1]) "Remaining=20.00 Wh; Full Charge=50.00 Wh; Design=Not reported; Health=Not reported; Cycle Count=Not reported; Voltage=Not reported"
    Check "  a value only one battery reports" "$($batteryVm.CycleCountText) | $($batteryVm.VoltageText) | $($batteryVm.TemperatureText)" "100 / $emDash | 7.60 / $emDash V | 31.5 / $emDash $($degree)C"

    $batteryVm.Apply($null)
    Check "no battery" "$($batteryVm.StateText) | $($batteryVm.ChargePercentText) | $($batteryVm.HasMultipleBatteries) | $($batteryVm.Batteries.Count)" "No battery found | Not reported | False | 0"
} finally {
    [System.Threading.Thread]::CurrentThread.CurrentCulture = $previousCulture
}

# 12. Checks that change settings and put them back --------------------------------------------------
if ($IncludeWrites -and -not $UnitOnly) {
    $appRunning = [bool](Get-Process -Name "SurfaceToolbox" -ErrorAction SilentlyContinue)
    $taskName = $Autostart::TaskName
    $taskExists = [bool](Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue)

    Section "Per-source power modes (changes settings, then restores them)"
    if ($appRunning) {
        Write-Host "  [SKIP] The app is running; close it first." -ForegroundColor Yellow
    } else {
        $CP = [SurfaceToolbox.Core.Profiles.CoolingProfile]
        $sessionFile = "$env:LOCALAPPDATA\SurfaceToolbox\session_baseline.json"
        $origAc = [Guid]"$($reg.ActiveOverlayAcPowerScheme)"; $origDc = [Guid]"$($reg.ActiveOverlayDcPowerScheme)"; $origCaps = Caps
        $manager = [SurfaceToolbox.Core.Hardware.SurfacePowerManager]::new()
        try {
            $inUse = $manager.CurrentPowerSource
            $other = if ($inUse -eq $SRC::PluggedIn) { $SRC::Battery } else { $SRC::PluggedIn }
            $inUseBefore = ModeOf $inUse
            Check "apply Quiet to the source not in use ($other)" ($manager.ApplyProfile($CP::CreateQuiet(), $other)) $true
            Check "  its mode" (ModeOf $other) "BestEfficiency"
            Check "  the source in use is untouched" (ModeOf $inUse) $inUseBefore
            Check "apply Better Performance to the source in use ($inUse)" ($manager.ApplyProfile($CP::CreateBetterPerformance(), $inUse)) $true
            Check "  its mode" (ModeOf $inUse) "BetterPerf"
            Check "  the other source is untouched" (ModeOf $other) "BestEfficiency"
            if ($manager.CanControlFan) {
                Check "a fan speed leaves the power mode alone" "$($manager.SetManualFanRpm(3000)) $(ModeOf $inUse)" "True BetterPerf"
                Check "a power mode leaves the fan target alone" "$($manager.ApplyProfile($CP::CreateBalanced(), $inUse)) $($manager.ActiveTargetRpm)" "True 3000"
            } else {
                Write-Host "  [SKIP] No controllable fan on this device (or not elevated); skipping live fan/power independence check." -ForegroundColor Yellow
            }
            $manager.Dispose(); $manager = $null
            Check "exit restores the plugged-in mode" (ModeOf $SRC::PluggedIn) (ModeName $origAc)
            Check "exit restores the on-battery mode" (ModeOf $SRC::Battery) (ModeName $origDc)
            Check "exit restores the processor caps" (Caps) $origCaps
            Check "no baseline file left behind" (Test-Path $sessionFile) $false
        } finally {
            if ($manager) { $manager.Dispose() }
            Remove-Item $sessionFile -ErrorAction SilentlyContinue
            $null = $NP::SetConfiguredPowerMode($SRC::PluggedIn, $origAc); $null = $NP::SetConfiguredPowerMode($SRC::Battery, $origDc)
        }
    }

    Section "Sign-in task (registers it, checks it, removes it)"
    if ($taskExists) {
        Write-Host "  [SKIP] '$taskName' already exists on this device; leaving it alone." -ForegroundColor Yellow
    } else {
        $service = $Autostart::new(); $exe = Join-Path $bin "SurfaceToolbox.exe"; $err = ""
        try {
            Check "Enable" $service.Enable($exe, [ref]$err) $true
            $task = Get-ScheduledTask -TaskName $taskName
            Check "registered program" $task.Actions[0].Execute.Trim('"') $exe
            Check "registered to start on battery" $task.Settings.DisallowStartIfOnBatteries $false
            Check "read back by the app" $service.GetRegisteredCommand() $exe
            Check "Disable" $service.Disable([ref]$err) $true
            Check "task removed" ([bool](Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue)) $false
        } finally {
            if (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue) { Unregister-ScheduledTask -TaskName $taskName -Confirm:$false }
        }
    }
} elseif ($IncludeWrites) {
    Write-Host ""
    Write-Host "(-IncludeWrites was ignored: -UnitOnly runs no checks that change settings.)" -ForegroundColor Gray
} else {
    Write-Host ""
    Write-Host "(Skipped the checks that change settings. Add -IncludeWrites to run them; they restore everything.)" -ForegroundColor Gray
}

Write-Host ""
Write-Host "==========================================================" -ForegroundColor Cyan
if ($script:fails -eq 0) {
    Write-Host "   All $($script:passes) toolbox checks passed.                       " -ForegroundColor Green
} else {
    Write-Host "   $($script:fails) of $($script:passes + $script:fails) toolbox checks FAILED.            " -ForegroundColor Red
}
Write-Host "==========================================================" -ForegroundColor Cyan
exit $(if ($script:fails -eq 0) { 0 } else { 1 })
