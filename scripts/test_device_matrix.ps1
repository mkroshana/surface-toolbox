<#
.SYNOPSIS
    Checks the multi-device fan, capability and battery logic against simulated Surface hardware.
.DESCRIPTION
    Loads the built SurfaceToolbox.Core assembly and drives it through a fake SAM/SMF transport
    that records every request byte and answers as a given Surface model would. Nothing is sent
    to this device's own SAM or SMF and no fan setting is changed. The power manager only reads
    the power plan, and keeps its files in temporary folders that are removed at the end.

      1. Surface Pro 9: the exact bytes sent (one fan, linear SPL curve)
      2. Surface Laptop Studio 2: two fans, quadratic curve, fan profile 6
      3. Surface Pro 11 / Laptop 7: sones ceiling; and a sones-only device with only a linear curve
      4. A fanless SAM device (fan count 0)
      5. A device with neither SAM nor SMF (legacy EC)
      6. Two-battery aggregation
      7. Calibration and ceiling arithmetic, transport choice, multi-fan CSV

    Run from PowerShell 7 (pwsh) after building Release. Needs no administrator rights.
.PARAMETER CoreDll
    A SurfaceToolbox.Core.dll to test instead of the Release build.
.EXAMPLE
    pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\test_device_matrix.ps1
#>
[CmdletBinding()]
param([string]$CoreDll)

$ErrorActionPreference = "Stop"
if ($PSVersionTable.PSVersion.Major -lt 7) {
    Write-Host "[ERROR] PowerShell 7 (pwsh) is required to load the .NET 8 assemblies." -ForegroundColor Red
    exit 1
}

$rootDir = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
if (-not $CoreDll) {
    # Prefer the UI output directory, which includes System.Management.dll and the other runtime dependencies.
    $uiCoreDll = Join-Path $rootDir "src\SurfaceToolbox.UI\bin\Release\net8.0-windows\SurfaceToolbox.Core.dll"
    $fallbackCoreDll = Join-Path $rootDir "src\SurfaceToolbox.Core\bin\Release\net8.0-windows\SurfaceToolbox.Core.dll"
    $CoreDll = if (Test-Path $uiCoreDll) { $uiCoreDll } else { $fallbackCoreDll }
}
if (-not (Test-Path $CoreDll)) {
    Write-Host "[ERROR] Not built: $CoreDll. Run build.ps1 first." -ForegroundColor Red
    exit 1
}
$CoreDll = (Resolve-Path $CoreDll).Path
[System.Reflection.Assembly]::LoadFrom($CoreDll) | Out-Null

# The fake transport, calibration blocks, and the single-fan build's ceiling formula, for comparison.
$fakeSource = @'
using System;
using System.Collections.Generic;
using System.Linq;
using SurfaceToolbox.Core.Hardware;

public sealed class FakeSamTransport : ISamTransport
{
    private readonly object _lock = new object();
    private readonly List<byte[]> _frames = new List<byte[]>();
    private readonly List<byte[]> _allFrames = new List<byte[]>();
    private readonly Dictionary<string, long> _smf = new Dictionary<string, long>();
    private readonly Dictionary<string, int> _failWrites = new Dictionary<string, int>();
    private int _smfRequests;

    public bool SshAvailable = true;
    public bool SmfAvailable = true;

    // CID 0x03 answer; negative = the request fails.
    public int FanCountAnswer = -1;

    // Instances 1..TachFans answer CID 0x01 (others fail, as a missing instance does).
    public int TachFans;
    public readonly Dictionary<int, int> TachRpm = new Dictionary<int, int>();
    public readonly Dictionary<int, byte[]> Calibration = new Dictionary<int, byte[]>();
    // 64-byte refusal tests the legacy 26-byte CID 0x06 retry fallback.
    public bool RejectOversizedCalibration;
    public int SshAttemptsWhileUnavailable;
    public int DisposeCount;

    public bool IsSshAvailable { get { lock (_lock) return SshAvailable; } }
    public bool IsSmfAvailable { get { lock (_lock) return SmfAvailable; } }

    public void SetSmf(Guid guid, uint channel, int subCommand, long value)
    {
        lock (_lock) _smf[Key(guid, channel, subCommand)] = value;
    }

    // A write (CID 0x0B/0x0C/0x0E/0x15) to an instance fails this many times; negative = always.
    public void FailWrite(int cid, int instance, int times)
    {
        lock (_lock) _failWrites[cid + "|" + instance] = times;
    }

    public void ClearFailures()
    {
        lock (_lock) _failWrites.Clear();
    }

    public bool SshRequest(byte[] request, byte[] response, out uint bytesReturned)
    {
        lock (_lock)
        {
            bytesReturned = 0;
            if (!SshAvailable)
            {
                SshAttemptsWhileUnavailable++;
                return false;
            }

            _frames.Add((byte[])request.Clone());
            _allFrames.Add((byte[])request.Clone());
            int instance = request[2];
            int cid = request[4];
            switch (cid)
            {
                case 0x03:
                    if (FanCountAnswer < 0 || response == null || response.Length < 1) return false;
                    response[0] = (byte)FanCountAnswer;
                    bytesReturned = 1;
                    return true;
                case 0x01:
                    if (instance < 1 || instance > TachFans || response == null || response.Length < 2) return false;
                    int rpm = TachRpm.ContainsKey(instance) ? TachRpm[instance] : 0;
                    response[0] = (byte)(rpm & 0xFF);
                    response[1] = (byte)((rpm >> 8) & 0xFF);
                    bytesReturned = 2;
                    return true;
                case 0x06:
                    byte[] blob;
                    if (!Calibration.TryGetValue(instance, out blob) || response == null || response.Length < blob.Length) return false;
                    if (RejectOversizedCalibration && response.Length > 26) return false;
                    Buffer.BlockCopy(blob, 0, response, 0, blob.Length);
                    bytesReturned = (uint)blob.Length;
                    return true;
                case 0x0B:
                case 0x0C:
                case 0x0E:
                case 0x15:
                    int remaining;
                    string key = cid + "|" + instance;
                    if (_failWrites.TryGetValue(key, out remaining) && remaining != 0)
                    {
                        if (remaining > 0) _failWrites[key] = remaining - 1;
                        return false;
                    }
                    return true;
                default:
                    return false;
            }
        }
    }

    public bool SmfRequest(byte[] request, byte[] response, out uint bytesReturned)
    {
        lock (_lock)
        {
            bytesReturned = 0;
            if (!SmfAvailable) return false;
            _smfRequests++;
            byte[] guidBytes = new byte[16];
            Buffer.BlockCopy(request, 0, guidBytes, 0, 16);
            uint channel = BitConverter.ToUInt32(request, 16);
            int subCommand = BitConverter.ToInt32(request, 24);
            long value;
            if (!_smf.TryGetValue(Key(new Guid(guidBytes), channel, subCommand), out value) || response.Length < 8) return false;
            BitConverter.GetBytes(value).CopyTo(response, 0);
            bytesReturned = 8;
            return true;
        }
    }

    // Frames sent since the last Clear().
    public string[] Frames() { lock (_lock) return _frames.Select(Hex).ToArray(); }

    // Commands (no response expected) sent since the last Clear().
    public string[] Writes() { lock (_lock) return _frames.Where(f => f[3] == 0).Select(Hex).ToArray(); }

    // Over the whole run, Clear() or not.
    public int TotalCid(int cid) { lock (_lock) return _allFrames.Count(f => f[4] == cid); }
    public int TotalIid(int instance) { lock (_lock) return _allFrames.Count(f => f[2] == instance); }
    public int TotalWrites() { lock (_lock) return _allFrames.Count(f => f[4] == 0x0B || f[4] == 0x0C || f[4] == 0x0E || f[4] == 0x15); }
    public int TotalFrames() { lock (_lock) return _allFrames.Count; }
    public int SmfRequests { get { lock (_lock) return _smfRequests; } }

    public void Clear() { lock (_lock) _frames.Clear(); }

    public void Dispose() { lock (_lock) DisposeCount++; }

    public static string Hex(byte[] frame) { return BitConverter.ToString(frame).Replace("-", " "); }

    private static string Key(Guid guid, uint channel, int subCommand) { return guid.ToString("D") + "|" + channel + "|" + subCommand; }
}

public static class CalibrationBlob
{
    // 26 bytes, as the Surface Pro 9 answers CID 0x06.
    public static byte[] Linear(ushort minRpm, ushort maxRpm, float slope, float intercept)
    {
        byte[] blob = new byte[26];
        Header(blob, minRpm, maxRpm, slope, intercept);
        return blob;
    }

    // 38 bytes with the quadratic curve (RPM = a*t^2 + b*t + c); slope 0 leaves the linear curve unusable.
    public static byte[] Quadratic(ushort minRpm, ushort maxRpm, float a, float b, float c, float slope, float intercept)
    {
        byte[] blob = new byte[38];
        Header(blob, minRpm, maxRpm, slope, intercept);
        BitConverter.GetBytes(b).CopyTo(blob, 0x1A);
        BitConverter.GetBytes(c).CopyTo(blob, 0x1E);
        BitConverter.GetBytes(a).CopyTo(blob, 0x22);
        return blob;
    }

    private static void Header(byte[] blob, ushort minRpm, ushort maxRpm, float slope, float intercept)
    {
        BitConverter.GetBytes(minRpm).CopyTo(blob, 0x04);
        BitConverter.GetBytes(maxRpm).CopyTo(blob, 0x06);
        BitConverter.GetBytes(slope).CopyTo(blob, 0x0E);
        BitConverter.GetBytes(intercept).CopyTo(blob, 0x12);
    }
}

public static class LegacyPro9Formula
{
    // The CID 0x0C frame the single-fan build sent for a target, computed exactly as it did.
    public static string SplFrame(ushort targetRpm, float slope, float intercept)
    {
        ushort effectiveRpm = Math.Clamp(targetRpm, (ushort)2200, (ushort)6000);
        float computedSpl = (effectiveRpm - intercept) / slope;
        float targetSpl = Math.Max(computedSpl, 14.0f);
        byte[] splBytes = BitConverter.GetBytes(targetSpl);
        byte[] inBuf = { 0x05, 0x01, 0x01, 0x00, 0x0C, 0x04, 0x00, splBytes[0], splBytes[1], splBytes[2], splBytes[3] };
        return FakeSamTransport.Hex(inBuf);
    }
}
'@

if (-not ("FakeSamTransport" -as [type])) {
    # Naming any reference drops Add-Type's default framework set, so it is passed as well.
    $references = @($CoreDll)
    $refDir = Join-Path $PSHOME "ref"
    if (Test-Path $refDir) { $references += @(Get-ChildItem $refDir -Filter *.dll | ForEach-Object FullName) }
    Add-Type -TypeDefinition $fakeSource -ReferencedAssemblies $references -IgnoreWarnings
}

$SamClient     = [SurfaceToolbox.Core.Hardware.SurfaceSamClient]
$PowerManager  = [SurfaceToolbox.Core.Hardware.SurfacePowerManager]
$Caps          = [SurfaceToolbox.Core.Hardware.SamFanCapabilities]
$Calibration   = [SurfaceToolbox.Core.Hardware.FanCalibration]
$Transport     = [SurfaceToolbox.Core.Hardware.FanCeilingTransport]
$Presence      = [SurfaceToolbox.Core.Hardware.SmfChannelPresence]
$BatteryClient = [SurfaceToolbox.Core.Hardware.SurfaceBatteryClient]
$FanGuid       = $SamClient::GUID_SMF_FAN_INTERFACE
$PowerGuid     = $SamClient::GUID_SMF_POWER_LIMITS

$script:fails = 0
$script:passes = 0
function Check([string]$what, $actual, $expected) {
    if ("$actual" -ceq "$expected") { $script:passes++; Write-Host "  [OK]   $what = $actual" -ForegroundColor Green }
    else { $script:fails++; Write-Host "  [FAIL] $what = $actual (expected $expected)" -ForegroundColor Red }
}
function CheckFrames([string]$what, [string[]]$actual, [string[]]$expected) {
    $got = @($actual) -join " | "
    $want = @($expected) -join " | "
    if ($got -ceq $want) { $script:passes++; Write-Host "  [OK]   $what ($(@($actual).Count) frames)" -ForegroundColor Green }
    else {
        $script:fails++
        Write-Host "  [FAIL] $what" -ForegroundColor Red
        Write-Host "         got:      $got" -ForegroundColor Red
        Write-Host "         expected: $want" -ForegroundColor Red
    }
}
function Invoke-Scenario([string]$title, [scriptblock]$body) {
    Write-Host ""
    Write-Host "--- $title ---" -ForegroundColor Yellow
    try { & $body }
    catch {
        $script:fails++
        Write-Host "  [FAIL] threw $($_.Exception.GetType().Name): $($_.Exception.Message)" -ForegroundColor Red
        Write-Host "         $($_.InvocationInfo.PositionMessage)" -ForegroundColor DarkGray
    }
}

$script:tempDirs = [System.Collections.Generic.List[string]]::new()
function New-TempDir {
    $dir = Join-Path ([System.IO.Path]::GetTempPath()) ("sfc-device-matrix-" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    $script:tempDirs.Add($dir)
    $dir
}

# A power manager over a fake transport, with its files in a fresh temporary folder.
function New-Manager($fake, [string]$dir) {
    if (-not $dir) { $dir = New-TempDir }
    $PowerManager::new($SamClient::new($fake), $dir)
}

# The Surface Pro 9 as measured: CID 0x03 = 1, 26-byte linear calibration, SMF SPL channel
# present, sones channel absent. SMF reports fan profile 3 so a restore is told apart from the
# app's own default (2).
function New-Pro9Fake {
    $fake = [FakeSamTransport]::new()
    $fake.FanCountAnswer = 1
    $fake.TachFans = 1
    $fake.TachRpm[1] = 2950
    # Verbatim 26-byte CID 0x06 response captured live on Surface Pro 9 (Min=3000, Max=11000, Slope=181.67, Intercept=-586.45).
    $fake.Calibration[1] = [byte[]](0x33,0x33,0xFF,0xFF,0xB8,0x0B,0xF8,0x2A,0xFF,0x3F,0xF4,0x01,0x64,0x00,0x85,0xAB,0x35,0x43,0xCD,0x9C,0x12,0xC4,0x00,0x00,0x00,0x00)
    $fake.SetSmf($FanGuid, 0x6F, 0, 30)
    $fake.SetSmf($FanGuid, 0x6F, 2, 1)
    $fake.SetSmf($FanGuid, 0x72, 2, 0)
    $fake.SetSmf($FanGuid, 0xC9, 0, 3)
    $fake.SetSmf($FanGuid, 0x65, 0, 2950)
    $fake.SetSmf($PowerGuid, 0x01, 0, 28000)
    $fake.SetSmf($PowerGuid, 0x02, 0, 13000)
    $fake
}

# Expected Surface Pro 9 frames. The ceiling payloads are what the single-fan build sent.
$P9_FLOOR_0     = "05 01 01 00 0B 02 00 00 00"
$P9_FLOOR_3000  = "05 01 01 00 0B 02 00 B8 0B"
$P9_CEIL_3000   = "05 01 01 00 0C 04 00 B9 EE 9D 41"
$P9_CEIL_CLEAR  = "05 01 01 00 0C 04 00 00 00 00 00"
$P9_PROFILE_3   = "05 01 01 00 0E 01 00 03"

function Get-SplFrame([int]$instance, [float]$spl) {
    $bytes = [byte[]](0x05, 0x01, $instance, 0x00, 0x0C, 0x04, 0x00) + [BitConverter]::GetBytes($spl)
    [FakeSamTransport]::Hex($bytes)
}
function Get-FloorFrame([int]$instance, [int]$rpm) {
    [FakeSamTransport]::Hex([byte[]](0x05, 0x01, $instance, 0x00, 0x0B, 0x02, 0x00, ($rpm -band 0xFF), (($rpm -shr 8) -band 0xFF)))
}
function Get-SonesFrame([int]$instance, [int]$sones) {
    [FakeSamTransport]::Hex([byte[]](0x05, 0x01, $instance, 0x00, 0x15, 0x01, 0x00, $sones))
}
function Get-ProfileFrame([int]$instance, [int]$profile) {
    [FakeSamTransport]::Hex([byte[]](0x05, 0x01, $instance, 0x00, 0x0E, 0x01, 0x00, $profile))
}

# The rising-side root of a*t^2 + b*t + c = rpm, worked out here independently of the app.
function Get-QuadraticRoot([double]$a, [double]$b, [double]$c, [double]$rpm) {
    $sqrtDisc = [Math]::Sqrt($b * $b - 4.0 * $a * ($c - $rpm))
    2.0 * ($rpm - $c) / ($b + $sqrtDisc)
}

Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host "   Surface Toolbox - Device Matrix (simulated hardware)   " -ForegroundColor White
Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host "Core: $CoreDll"

try {

# 1. Surface Pro 9 ------------------------------------------------------------------------------------
Invoke-Scenario "1. Surface Pro 9: golden byte trace (one fan, linear SPL curve)" {
    Check "single-fan build's 3000 RPM ceiling" ([LegacyPro9Formula]::SplFrame(3000, 181.67, -586.45)) $P9_CEIL_3000

    $fake = New-Pro9Fake
    $pm = New-Manager $fake
    try {
        Check "nothing sent to the SAM while starting" ($fake.TotalFrames()) 0

        Check "set 3000 RPM" ($pm.SetManualFanRpm(3000)) $true
        CheckFrames "first set: CID 0x03, then CID 0x01, calibration, floor, ceiling" ($fake.Frames()) @(
            "05 01 01 01 03 00 00", "05 01 01 01 01 00 00", "05 01 01 01 06 00 00", $P9_FLOOR_3000, $P9_CEIL_3000)

        $caps = $pm.FanCapabilities
        Check "fan count" $caps.FanCount 1
        Check "probe state" $caps.ProbeState "Confirmed"
        Check "cooling" $caps.Cooling "SamFan"
        Check "control" $caps.Control "FloorAndCeiling"
        Check "ceiling transport" $caps.PrimaryCeilingTransport "Spl"
        Check "SMF SPL / sones channels" "$($caps.SplChannel)/$($caps.SonesChannel)" "Present/Absent"
        Check "manual range" "$($caps.MinManualRpm)-$($caps.MaxManualRpm)" "2200-6000"
        $cal = $caps.PrimaryCalibration
        Check "calibration" "$($cal.Kind) $($cal.BlobLength)B $($cal.MinRpm)-$($cal.MaxRpm)" "Linear 26B 3000-11000"
        Check "the same capabilities object each time" ([object]::ReferenceEquals($caps, $pm.FanCapabilities)) $true
        Check "can control" $pm.CanControlFan $true

        # Every whole RPM in the manual range gets the exact ceiling bytes the single-fan build sent.
        $mismatches = 0
        foreach ($rpm in 2200..6000) {
            $plan = $caps.PlanCeiling($rpm)
            if ((Get-SplFrame 1 ([float]$plan.RawValue)) -cne [LegacyPro9Formula]::SplFrame($rpm, 181.67, -586.45)) { $mismatches++ }
        }
        Check "ceiling bytes identical for 2200..6000 RPM" $mismatches 0

        $ceiling = 0
        Check "ceiling RPM known" ($pm.SamClient.TryGetActiveCeilingRpm(1, [ref]$ceiling)) $true
        Check "  equals the target (no slack)" $ceiling 3000
        Check "3350 RPM measured: applied" ($pm.EvaluateFanTarget(3350, 1)) "Applied"
        Check "3351 RPM measured: outside tolerance" ($pm.EvaluateFanTarget(3351, 1)) "Settling"
        Check "2650 RPM measured (single-fan overload): applied" ($pm.EvaluateFanTarget(2650)) "Applied"

        $fake.Clear(); $pm.MaintainFanTargetIfNeeded()
        CheckFrames "keep-alive: floor and ceiling only" ($fake.Frames()) @($P9_FLOOR_3000, $P9_CEIL_3000)

        $fake.Clear(); $pm.UpdateThermalSafety(86, $false)
        CheckFrames "86 C releases the ceiling, keeps the floor" ($fake.Frames()) @($P9_FLOOR_3000, $P9_CEIL_CLEAR)
        Check "  thermal safety active" $pm.IsThermalSafetyActive $true

        $fake.Clear(); $pm.MaintainFanTargetIfNeeded()
        CheckFrames "keep-alive while released keeps it clear" ($fake.Frames()) @($P9_FLOOR_3000, $P9_CEIL_CLEAR)

        $fake.Clear(); $pm.UpdateThermalSafety(75, $false)
        CheckFrames "75 C re-engages the ceiling" ($fake.Frames()) @($P9_FLOOR_3000, $P9_CEIL_3000)
        Check "  thermal safety inactive" $pm.IsThermalSafetyActive $false

        $fake.Clear()
        Check "set 1000 RPM" ($pm.SetManualFanRpm(1000)) $true
        Check "  raised to the 2200 RPM floor" $pm.ActiveTargetRpm 2200
        CheckFrames "  frames" ($fake.Frames()) @((Get-FloorFrame 1 2200), [LegacyPro9Formula]::SplFrame(2200, 181.67, -586.45))

        $fake.Clear()
        Check "set 9000 RPM" ($pm.SetManualFanRpm(9000)) $true
        Check "  capped at 6000 RPM" $pm.ActiveTargetRpm 6000
        CheckFrames "  frames" ($fake.Frames()) @((Get-FloorFrame 1 6000), [LegacyPro9Formula]::SplFrame(6000, 181.67, -586.45))

        $fake.Clear()
        Check "reset fan" ($pm.ResetFanSpeedOnly()) $true
        CheckFrames "reset: floor 0, ceiling 0, SMF's profile" ($fake.Frames()) @($P9_FLOOR_0, $P9_CEIL_CLEAR, $P9_PROFILE_3)

        $readings = $null
        Check "fan read" ($pm.SamClient.TryReadAllFanRpm([ref]$readings)) $true
        Check "  reading" (@($readings | ForEach-Object { "$($_.Instance):$($_.Rpm):$($_.IsDirectSam)" }) -join ",") "1:2950:True"

        $slope = [float]0; $intercept = [float]0
        $legacyOk = $pm.SamClient.TryReadFanCalibration([ref]$slope, [ref]$intercept, 1)
        Check "legacy TryReadFanCalibration" "$legacyOk $slope $intercept" "True 181.67 -586.45"

        $fake.Clear(); $pm.Dispose(); $pm = $null
        CheckFrames "exit clears the fan and restores the profile" ($fake.Frames()) @($P9_FLOOR_0, $P9_CEIL_CLEAR, $P9_PROFILE_3)
        Check "transport disposed" $fake.DisposeCount 1
        Check "CID 0x15 frames sent" ($fake.TotalCid(0x15)) 0
        Check "IID 2 frames sent" ($fake.TotalIid(2)) 0
        Check "CID 0x03 sent once" ($fake.TotalCid(0x03)) 1
    } finally {
        if ($pm) { $pm.Dispose() }
    }

    # An override left behind by a run that ended without cleaning up is cleared on the next start.
    $dir = New-TempDir
    '{ "FanOverrideActive": true }' | Set-Content -Path (Join-Path $dir "session_baseline.json")
    $fake = New-Pro9Fake
    $pm = New-Manager $fake $dir
    try {
        CheckFrames "startup recovery clears the left-over override" ($fake.Writes()) @($P9_FLOOR_0, $P9_CEIL_CLEAR)
        Check "  and removes the marker" (Test-Path (Join-Path $dir "session_baseline.json")) $false
    } finally {
        $pm.Dispose()
    }

    # 26-byte calibration retry fallback when driver rejects a 64-byte CID 0x06 output buffer.
    $fake26 = New-Pro9Fake
    $fake26.RejectOversizedCalibration = $true
    $sam26 = $SamClient::new($fake26)
    try {
        $caps26 = $sam26.GetFanCapabilities()
        Check "26-byte fallback succeeds" "$($caps26.ProbeState) $($caps26.PrimaryCeilingTransport) $($caps26.PrimaryCalibration.MaxRpm)" "Confirmed Spl 11000"
        Check "  64-byte attempt + 26-byte retry emitted" ($fake26.TotalCid(0x06)) 2
    } finally {
        $sam26.Dispose()
    }
}

# 2. Surface Laptop Studio 2 --------------------------------------------------------------------------
Invoke-Scenario "2. Surface Laptop Studio 2: two fans, quadratic SPL curve, profile 6" {
    # RPM = 2 t^2 + 60 t + 500 over t in dB(A); fan 2 tops out at 5500 RPM.
    $a = 2.0; $b = 60.0; $c = 500.0
    $fake = [FakeSamTransport]::new()
    $fake.FanCountAnswer = 2
    $fake.TachFans = 2
    $fake.TachRpm[1] = 3010
    $fake.TachRpm[2] = 2990
    $fake.Calibration[1] = [CalibrationBlob]::Quadratic(2000, 7000, $a, $b, $c, 0, 0)
    $fake.Calibration[2] = [CalibrationBlob]::Quadratic(2000, 5500, $a, $b, $c, 0, 0)
    $fake.SetSmf($FanGuid, 0x6F, 0, 30)
    $fake.SetSmf($FanGuid, 0x72, 2, 0)
    $fake.SetSmf($FanGuid, 0xC9, 0, 6)
    $fake.SetSmf($FanGuid, 0x65, 0, 3010)
    $dir = New-TempDir
    $marker = Join-Path $dir "session_baseline.json"
    $pm = New-Manager $fake $dir
    try {
        $caps = $pm.FanCapabilities
        Check "fan count" $caps.FanCount 2
        Check "probe" "$($caps.ProbeState) $($caps.Cooling) $($caps.Control)" "Confirmed SamFan FloorAndCeiling"
        Check "per-fan transport" (@($caps.Fans | ForEach-Object { "$($_.Instance):$($_.CeilingTransport):$($_.Calibration.Kind)" }) -join ",") "1:Spl:Quadratic,2:Spl:Quadratic"
        Check "manual range (fan 2's limit)" "$($caps.MinManualRpm)-$($caps.MaxManualRpm)" "2200-5500"
        CheckFrames "probe frames: count, both tachs, both calibrations" ($fake.Frames()) @(
            "05 01 01 01 03 00 00", "05 01 01 01 01 00 00", "05 01 02 01 01 00 00", "05 01 01 01 06 00 00", "05 01 02 01 06 00 00")

        $t = Get-QuadraticRoot $a $b $c 3000
        $splFrame1 = Get-SplFrame 1 ([float][Math]::Max($t, 14.0))
        $splFrame2 = Get-SplFrame 2 ([float][Math]::Max($t, 14.0))
        $setFrames = @((Get-FloorFrame 1 3000), $splFrame1, (Get-FloorFrame 2 3000), $splFrame2)

        $fake.Clear()
        Check "set 3000 RPM" ($pm.SetManualFanRpm(3000)) $true
        CheckFrames "both fans get floor and ceiling" ($fake.Frames()) $setFrames
        $plan = $caps.PlanCeiling(3000)
        Check "ceiling SPL near the analytic root 23.406" ([Math]::Round($plan.RawValue, 3)) 23.406
        Check "ceiling RPM on the curve" $plan.ExpectedCeilingRpm 3000

        $readings = $null
        Check "both fans read" ($pm.SamClient.TryReadAllFanRpm([ref]$readings)) $true
        Check "  readings" (@($readings | ForEach-Object { "$($_.Instance):$($_.Rpm):$($_.IsDirectSam)" }) -join ",") "1:3010:True,2:2990:True"

        $fake.Clear(); $pm.MaintainFanTargetIfNeeded()
        CheckFrames "keep-alive covers both fans" ($fake.Frames()) $setFrames

        $fake.Clear(); $pm.UpdateThermalSafety(86, $false)
        CheckFrames "86 C releases both ceilings" ($fake.Frames()) @(
            (Get-FloorFrame 1 3000), (Get-SplFrame 1 0), (Get-FloorFrame 2 3000), (Get-SplFrame 2 0))

        $fake.Clear(); $pm.UpdateThermalSafety(75, $false)
        CheckFrames "75 C re-engages both" ($fake.Frames()) $setFrames

        $fake.Clear()
        Check "set 6000 RPM" ($pm.SetManualFanRpm(6000)) $true
        Check "  capped at the slower fan's 5500" $pm.ActiveTargetRpm 5500
        Check "  floors" (@($fake.Frames() | Where-Object { $_.Split(' ')[4] -eq '0B' }) -join ",") "$(Get-FloorFrame 1 5500),$(Get-FloorFrame 2 5500)"

        $fake.Clear()
        Check "reset fan" ($pm.ResetFanSpeedOnly()) $true
        CheckFrames "reset clears both and keeps profile 6" ($fake.Frames()) @(
            (Get-FloorFrame 1 0), (Get-SplFrame 1 0), (Get-FloorFrame 2 0), (Get-SplFrame 2 0), (Get-ProfileFrame 1 6), (Get-ProfileFrame 2 6))
        Check "no target" $pm.ActiveTargetRpm 0

        # Fan 2 refuses its floor once: the set fails and both fans are put back to automatic.
        $fake.FailWrite(0x0B, 2, 1)
        $fake.Clear()
        Check "set with fan 2 failing once" ($pm.SetManualFanRpm(3000)) $false
        Check "  failure reported" $pm.LastFanCommandFailed $true
        Check "  no target recorded" $pm.ActiveTargetRpm 0
        Check "  rolled back (last four frames)" ((@($fake.Frames()) | Select-Object -Last 4) -join ",") "$(Get-FloorFrame 1 0),$(Get-SplFrame 1 0),$(Get-FloorFrame 2 0),$(Get-SplFrame 2 0)"
        Check "  no override marker left" (Test-Path $marker) $false

        # Fan 2 refuses every floor: the roll-back fails too, so the override is recorded for exit and the next start.
        $fake.FailWrite(0x0B, 2, -1)
        Check "set with fan 2 always failing" ($pm.SetManualFanRpm(3000)) $false
        Check "  override marker written" ((Test-Path $marker) -and ((Get-Content $marker -Raw | ConvertFrom-Json).FanOverrideActive)) $true
        $fake.ClearFailures()
        Check "reset once fan 2 answers again" ($pm.ResetFanSpeedOnly()) $true
        Check "  marker removed" (Test-Path $marker) $false

        Check "CID 0x15 frames sent" ($fake.TotalCid(0x15)) 0
    } finally {
        $pm.Dispose()
    }
}

# 3. Sones devices ------------------------------------------------------------------------------------
Invoke-Scenario "3a. Surface Pro 11 / Laptop 7: sones ceiling" {
    # RPM = 20 s^2 + 300 s + 500; 3100 RPM needs 6.15 sones, so the ceiling is 7 sones (3580 RPM).
    $fake = [FakeSamTransport]::new()
    $fake.FanCountAnswer = 1
    $fake.TachFans = 1
    $fake.TachRpm[1] = 3150
    $fake.Calibration[1] = [CalibrationBlob]::Quadratic(2000, 7000, 20, 300, 500, 0, 0)
    $fake.SetSmf($FanGuid, 0x6F, 2, 0)
    $fake.SetSmf($FanGuid, 0x72, 0, 5)
    $fake.SetSmf($FanGuid, 0xC9, 0, 2)
    $pm = New-Manager $fake
    try {
        $caps = $pm.FanCapabilities
        Check "SMF SPL / sones channels" "$($caps.SplChannel)/$($caps.SonesChannel)" "Absent/Present"
        Check "ceiling transport" $caps.PrimaryCeilingTransport "Sones"
        Check "control" $caps.Control "FloorAndCeiling"
        $plan = $caps.PlanCeiling(3100)
        Check "plan for 3100 RPM" "$($plan.Transport) $($plan.RawValue) $($plan.ExpectedCeilingRpm)" "Sones 7 3580"

        $fake.Clear()
        Check "set 3100 RPM" ($pm.SetManualFanRpm(3100)) $true
        CheckFrames "floor and sones ceiling (rounded up)" ($fake.Frames()) @((Get-FloorFrame 1 3100), (Get-SonesFrame 1 7))
        $ceiling = 0
        $null = $pm.SamClient.TryGetActiveCeilingRpm(1, [ref]$ceiling)
        Check "ceiling RPM" $ceiling 3580
        Check "3930 RPM (target + tolerance + 480 slack): applied" ($pm.EvaluateFanTarget(3930, 1)) "Applied"
        Check "3931 RPM: outside" ($pm.EvaluateFanTarget(3931, 1)) "Settling"
        Check "2750 RPM: applied" ($pm.EvaluateFanTarget(2750, 1)) "Applied"

        $fake.Clear(); $pm.UpdateThermalSafety(86, $false)
        CheckFrames "86 C clears only the sones ceiling" ($fake.Frames()) @((Get-FloorFrame 1 3100), (Get-SonesFrame 1 0))
        $fake.Clear(); $pm.UpdateThermalSafety(75, $false)
        CheckFrames "75 C re-engages it" ($fake.Frames()) @((Get-FloorFrame 1 3100), (Get-SonesFrame 1 7))

        $fake.Clear()
        Check "reset fan" ($pm.ResetFanSpeedOnly()) $true
        CheckFrames "reset" ($fake.Frames()) @((Get-FloorFrame 1 0), (Get-SonesFrame 1 0), (Get-ProfileFrame 1 2))

        $fake.Clear(); $pm.Dispose(); $pm = $null
        CheckFrames "exit" ($fake.Frames()) @((Get-FloorFrame 1 0), (Get-SonesFrame 1 0), (Get-ProfileFrame 1 2))
        Check "CID 0x0C frames sent" ($fake.TotalCid(0x0C)) 0
    } finally {
        if ($pm) { $pm.Dispose() }
    }
}

Invoke-Scenario "3b. Sones-only device with only a linear curve: floor only, no ceiling writes" {
    $fake = [FakeSamTransport]::new()
    $fake.FanCountAnswer = 1
    $fake.TachFans = 1
    $fake.TachRpm[1] = 3000
    $fake.Calibration[1] = [CalibrationBlob]::Linear(3000, 11000, 181.67, -586.45)
    $fake.SetSmf($FanGuid, 0x6F, 2, 0)
    $fake.SetSmf($FanGuid, 0x72, 0, 5)
    $fake.SetSmf($FanGuid, 0xC9, 0, 2)
    $pm = New-Manager $fake
    try {
        $caps = $pm.FanCapabilities
        Check "ceiling transport" $caps.PrimaryCeilingTransport "None"
        Check "control" $caps.Control "FloorOnly"
        Check "can control" $pm.CanControlFan $true

        $fake.Clear()
        Check "set 3000 RPM" ($pm.SetManualFanRpm(3000)) $true
        CheckFrames "floor only" ($fake.Frames()) @($P9_FLOOR_3000)
        $fake.Clear(); $pm.MaintainFanTargetIfNeeded()
        CheckFrames "keep-alive" ($fake.Frames()) @($P9_FLOOR_3000)
        $fake.Clear(); $pm.UpdateThermalSafety(86, $false)
        CheckFrames "86 C: nothing to release" ($fake.Frames()) @($P9_FLOOR_3000)
        $fake.Clear()
        Check "reset fan" ($pm.ResetFanSpeedOnly()) $true
        CheckFrames "reset" ($fake.Frames()) @($P9_FLOOR_0, (Get-ProfileFrame 1 2))
        Check "CID 0x0C frames sent" ($fake.TotalCid(0x0C)) 0
        Check "CID 0x15 frames sent" ($fake.TotalCid(0x15)) 0
    } finally {
        $pm.Dispose()
    }

    # M3: Sones-only crash recovery when calibration failed must STILL send CID 0x15=0 (never 0x0C)
    # and keep the marker if CID 0x15=0 fails.
    $dirSones = New-TempDir
    $sonesMarker = Join-Path $dirSones "session_baseline.json"
    '{ "FanOverrideActive": true }' | Set-Content -Path $sonesMarker
    $fakeFailRec = [FakeSamTransport]::new()
    $fakeFailRec.FanCountAnswer = 1
    $fakeFailRec.TachFans = 1
    $fakeFailRec.SetSmf($FanGuid, 0x6F, 2, 0)
    $fakeFailRec.SetSmf($FanGuid, 0x72, 0, 5)
    $fakeFailRec.FailWrite(0x15, 1, 1)
    $pmRec = New-Manager $fakeFailRec $dirSones
    try {
        Check "sones-only recovery with failed 0x15 keeps marker" ((Test-Path $sonesMarker) -and ((Get-Content $sonesMarker -Raw | ConvertFrom-Json).FanOverrideActive)) $true
        CheckFrames "  sent 0x0B=0 and 0x15=0 (no 0x0C)" ($fakeFailRec.Writes()) @((Get-FloorFrame 1 0), (Get-SonesFrame 1 0))
        Check "  CID 0x0C never sent" ($fakeFailRec.TotalCid(0x0C)) 0
        $fakeFailRec.Clear()
        Check "  subsequent reset clears marker cleanly" ($pmRec.ResetFanSpeedOnly()) $true
        Check "  marker removed" (Test-Path $sonesMarker) $false
    } finally {
        $pmRec.Dispose()
    }
}

# 4. Fanless --------------------------------------------------------------------------------------------
Invoke-Scenario "4. Fanless SAM device (fan count 0)" {
    $fake = [FakeSamTransport]::new()
    $fake.FanCountAnswer = 0
    $fake.TachFans = 0
    $dir = New-TempDir
    $marker = Join-Path $dir "session_baseline.json"
    '{ "FanOverrideActive": true }' | Set-Content -Path $marker
    $pm = New-Manager $fake $dir
    try {
        Check "startup recovery completes without writes" (Test-Path $marker) $false
        $caps = $pm.FanCapabilities
        Check "capabilities" "$($caps.FanCount) $($caps.ProbeState) $($caps.Cooling) $($caps.Control) $($caps.CanControl)" "0 Confirmed Passive None False"
        Check "can control" $pm.CanControlFan $false

        Check "set 3000 RPM refused" ($pm.SetManualFanRpm(3000)) $false
        Check "  not reported as a failed command" $pm.LastFanCommandFailed $false
        Check "  no target" $pm.ActiveTargetRpm 0
        Check "reset fan" ($pm.ResetFanSpeedOnly()) $true
        $pm.MaintainFanTargetIfNeeded()
        $pm.UpdateThermalSafety(95, $true)
        $readings = $null
        Check "no fan reading" ($pm.SamClient.TryReadAllFanRpm([ref]$readings)) $false
        Check "target state" ($pm.EvaluateFanTarget(1234)) "Auto"
        Check "all-fan clear succeeds with nothing to send" ($pm.SamClient.TrySetAllFansTargetRpm(0)) $true
        Check "all-fan profile succeeds with nothing to send" ($pm.SamClient.TrySetAllFansProfile(2)) $true
        $dummyRpm = 0
        Check "legacy TryReadFanRpm skips confirmed fanless device" ($pm.SamClient.TryReadFanRpm([ref]$dummyRpm)) $false
        $pm.Dispose(); $pm = $null

        Check "CID 0x01 frames sent" ($fake.TotalCid(0x01)) 0
        Check "fan writes (0x0B/0x0C/0x0E/0x15) sent" ($fake.TotalWrites()) 0
        Check "CID 0x03 sent once" ($fake.TotalCid(0x03)) 1
        Check "  still zero CID 0x01 frames" ($fake.TotalCid(0x01)) 0
    } finally {
        if ($pm) { $pm.Dispose() }
    }

    # H1 + M1: Inconclusive startup probe must keep the crash-recovery marker intact and stay Inconclusive across 4+ retries.
    $dirInc = New-TempDir
    $incMarker = Join-Path $dirInc "session_baseline.json"
    '{ "FanOverrideActive": true }' | Set-Content -Path $incMarker
    $fakeInc = [FakeSamTransport]::new()
    $fakeInc.FanCountAnswer = -1
    $fakeInc.TachFans = 0
    $pmInc = New-Manager $fakeInc $dirInc
    try {
        $c1 = $pmInc.FanCapabilities
        Check "inconclusive startup keeps marker" ((Test-Path $incMarker) -and ((Get-Content $incMarker -Raw | ConvertFrom-Json).FanOverrideActive)) $true
        Check "  probe stays Inconclusive (not Passive)" "$($c1.ProbeState) $($c1.Cooling)" "Inconclusive Unknown"
        Check "  zero fan writes emitted" ($fakeInc.TotalWrites()) 0
        for ($try = 1; $try -le 4; $try++) {
            $cRetry = $pmInc.SamClient.GetFanCapabilities($true)
            Check "  retry $try still Inconclusive" $cRetry.ProbeState "Inconclusive"
        }
        $fakeInc.FanCountAnswer = 1
        $fakeInc.TachFans = 1
        $fakeInc.TachRpm[1] = 2800
        $cRecovered = $pmInc.SamClient.GetFanCapabilities($true)
        Check "  recovers once SAM answers" "$($cRecovered.ProbeState) $($cRecovered.FanCount) $($cRecovered.Cooling)" "Confirmed 1 SamFan"
    } finally {
        $pmInc.Dispose()
    }
}

# 5. No SAM, no SMF -------------------------------------------------------------------------------------
Invoke-Scenario "5. Legacy EC device: no SAM, no SMF" {
    $fake = [FakeSamTransport]::new()
    $fake.SshAvailable = $false
    $fake.SmfAvailable = $false
    $pm = New-Manager $fake
    $monitor = $null
    try {
        $caps = $pm.FanCapabilities
        Check "capabilities" "$($caps.FanCount) $($caps.ProbeState) $($caps.Control) $($caps.CanControl)" "0 NotProbed None False"
        Check "can control" $pm.CanControlFan $false
        Check "direct SAM" $pm.IsDirectSamAvailable $false
        Check "set 3000 RPM refused" ($pm.SetManualFanRpm(3000)) $false
        Check "reset fan without SAM" ($pm.ResetFanSpeedOnly()) $false
        $pl1 = 0.0; $pl2 = 0.0
        Check "no power limits" ($pm.SamClient.TryReadPowerLimits([ref]$pl1, [ref]$pl2)) $false

        $info = [SurfaceToolbox.Core.Hardware.SurfaceDeviceInfo]::new()
        $info.Model = "Surface Laptop 3"
        $monitor = [SurfaceToolbox.Core.Hardware.SurfaceThermalMonitor]::new($pm, 600000, $info)
        $snapshot = $monitor.CaptureSnapshot()
        Check "snapshot power limits" "$($snapshot.HasPowerLimits) $($snapshot.Pl1Watts) $($snapshot.Pl2Watts)" "False 0 0"
        Check "snapshot SMF / SAM" "$($snapshot.IsSmfAvailable) $($snapshot.IsDirectSamAvailable)" "False False"
        Check "snapshot fans" "$($snapshot.FanCount) $($snapshot.Fans.Count) $($snapshot.FanRpm) $($snapshot.FanTargetState)" "0 0 0 Auto"
        Check "zones use generic names off the Surface Pro 9" (@($snapshot.Zones | Where-Object { -not $_.DisplayName.StartsWith("Thermal Zone ") }).Count) 0
        $monitor.Dispose(); $monitor = $null

        $tz01 = @($snapshot.Zones | Where-Object { $_.Id -ieq "\_SB.TZ01" })
        if ($tz01.Count -gt 0) {
            $info.Model = "Surface Pro 9"
            $monitor = [SurfaceToolbox.Core.Hardware.SurfaceThermalMonitor]::new($pm, 600000, $info)
            $pro9Zone = @($monitor.CaptureSnapshot().Zones | Where-Object { $_.Id -ieq "\_SB.TZ01" })[0]
            Check "Surface Pro 9 keeps its zone names" $pro9Zone.DisplayName "SoC / Package Core"
            $monitor.Dispose(); $monitor = $null
        } else {
            Write-Host "  [SKIP] This machine has no \_SB.TZ01 zone to check the Surface Pro 9 names against." -ForegroundColor Yellow
        }

        $pm.Dispose(); $pm = $null
        Check "SAM requests attempted" ($fake.SshAttemptsWhileUnavailable + $fake.TotalFrames()) 0
    } finally {
        if ($monitor) { $monitor.Dispose() }
        if ($pm) { $pm.Dispose() }
    }
}

# 6. Batteries ------------------------------------------------------------------------------------------
Invoke-Scenario "6. Battery aggregation" {
    function New-Unit {
        param($Remaining, $Full, $Design, $Rate, [bool]$Charging, [bool]$Discharging, [bool]$OnAc,
              $Cycles = $null, $Temperature = $null, $Voltage = $null, [string]$Chemistry = "LION")
        $unit = [SurfaceToolbox.Core.Models.BatteryUnitSnapshot]::new()
        $unit.RemainingWh = $Remaining; $unit.FullChargeWh = $Full; $unit.DesignWh = $Design; $unit.RateW = $Rate
        $unit.IsCharging = $Charging; $unit.IsDischarging = $Discharging; $unit.IsOnAcPower = $OnAc
        $unit.CycleCount = $Cycles; $unit.TemperatureCelsius = $Temperature; $unit.VoltageV = $Voltage; $unit.Chemistry = $Chemistry
        $unit
    }
    function Units { , [SurfaceToolbox.Core.Models.BatteryUnitSnapshot[]]@($args) }
    function Fields($s) { "$($s.RemainingWh)|$($s.FullChargeWh)|$($s.DesignWh)|$($s.RateW)|$($s.IsCharging)|$($s.IsDischarging)|$($s.IsOnAcPower)|$($s.CycleCount)|$($s.TemperatureCelsius)|$($s.VoltageV)|$($s.Chemistry)|$($s.EstimatedRuntime)" }

    $one = New-Unit 30 40 45 -6.5 $false $true $false -Cycles 120 -Temperature 31.5 -Voltage 7.71
    $one.EstimatedRuntime = [TimeSpan]::FromMinutes(277)
    $single = $BatteryClient::Aggregate((Units $one), 1, $null)
    Check "one battery passes through unchanged" (Fields $single) (Fields $one)
    Check "  units / slots / system percent" "$($single.BatteryCount) $($single.DetectedSlotCount) [$($single.SystemChargePercent)]" "1 1 []"
    Check "  charge percent" $single.ChargePercent 75

    $base = New-Unit 20 50 55 -3.5 $false $true $false -Cycles 300 -Temperature 33 -Voltage 11.4 -Chemistry "LiP"
    $two = $BatteryClient::Aggregate((Units $one $base), 2, $null)
    Check "two batteries summed" "$($two.RemainingWh) $($two.FullChargeWh) $($two.DesignWh) $($two.RateW)" "50 90 100 -10"
    Check "  state" "$($two.IsCharging) $($two.IsDischarging) $($two.IsOnAcPower)" "False True False"
    Check "  highest cycles and temperature, first voltage" "$($two.CycleCount) $($two.TemperatureCelsius) $($two.VoltageV)" "300 33 7.71"
    Check "  chemistry" $two.Chemistry "LION/LiP"
    Check "  charge and health" "$([Math]::Round($two.ChargePercent, 2)) $([Math]::Round($two.HealthPercent, 1))" "55.56 90"
    Check "  runtime without Windows' estimate" "[$($two.EstimatedRuntime)]" "[]"

    $noDesign = New-Unit 20 50 $null -3.5 $false $true $false
    $partial = $BatteryClient::Aggregate((Units $one $noDesign), 2, $null)
    Check "an unknown design capacity makes the total unknown" "[$($partial.DesignWh)] [$($partial.HealthPercent)] $($partial.FullChargeWh)" "[] [] 90"

    $idle = New-Unit 20 50 55 $null $false $false $true
    Check "an idle battery without a rate adds nothing" ($BatteryClient::Aggregate((Units $one $idle), 2, $null)).RateW -6.5
    $activeNoRate = New-Unit 20 50 55 $null $false $true $false
    Check "a discharging battery without a rate makes it unknown" "[$(($BatteryClient::Aggregate((Units $one $activeNoRate), 2, $null)).RateW)]" "[]"

    $charger = New-Unit 20 50 55 10 $true $false $true
    $net = $BatteryClient::Aggregate((Units $one $charger), 2, $null)
    Check "one charging the other, net +3.5 W: charging" "$($net.IsCharging) $($net.IsDischarging) $($net.RateW)" "True False 3.5"
    $weakCharger = New-Unit 20 50 55 2 $true $false $true
    $net = $BatteryClient::Aggregate((Units $one $weakCharger), 2, $null)
    Check "net -4.5 W: discharging" "$($net.IsCharging) $($net.IsDischarging)" "False True"
    $unknownRate = New-Unit 20 50 55 $null $true $false $true
    $net = $BatteryClient::Aggregate((Units $one $unknownRate), 2, $null)
    Check "net unknown, on AC: charging" "$($net.IsCharging) $($net.IsDischarging)" "True False"

    $detached = $BatteryClient::Aggregate((Units $one), 2, $null)
    Check "detached base: two slots, one battery" "$($detached.DetectedSlotCount) $($detached.BatteryCount)" "2 1"

    $status = [SurfaceToolbox.Core.Hardware.NativePower+SYSTEM_POWER_STATUS]::new()
    $status.BatteryLifePercent = 61
    $status.BatteryLifeTime = 5400
    $relative = New-Unit $null $null $null $null $false $true $false
    $relative.IsRelativeCapacity = $true
    $relative.RawCapacity = 57
    $relative.RawFullChargedCapacity = 100
    Check "relative capacity: the battery's own percent" $relative.ChargePercent 57
    $relSnap = $BatteryClient::Aggregate((Units $relative), 1, $status)
    Check "  the combined reading falls back to Windows' percent" "$($relSnap.ChargePercent) $($relSnap.SystemChargePercent)" "61 61"
    Check "  and nothing without it" "[$(($BatteryClient::Aggregate((Units $relative), 1, $null)).ChargePercent)]" "[]"
    $status.BatteryLifePercent = 255
    Check "  Windows' 255 (unknown) is ignored" "[$(($BatteryClient::Aggregate((Units $relative), 1, $status)).SystemChargePercent)]" "[]"

    $status.BatteryLifePercent = 80
    Check "two batteries discharging: Windows' runtime" ($BatteryClient::Aggregate((Units $one $base), 2, $status)).EstimatedRuntime "01:30:00"
    $status.BatteryLifeTime = -1
    Check "  none when Windows has none" "[$(($BatteryClient::Aggregate((Units $one $base), 2, $status)).EstimatedRuntime)]" "[]"
    $mixed = $BatteryClient::Aggregate((Units $one $relative), 2, $status)
    Check "mixed absolute + relative: totals null, SystemChargePercent fallback" "[$($mixed.DesignWh)] [$($mixed.FullChargeWh)] [$($mixed.RemainingWh)] $($mixed.ChargePercent)" "[] [] [] 80"
    Check "no batteries: no reading" ($null -eq $BatteryClient::Aggregate((Units), 0, $null)) $true

    # Read-only check of this machine's own batteries: it must not throw.
    $live = $BatteryClient::new().Read()
    if ($null -eq $live) { Write-Host "  [INFO] No battery on this machine." -ForegroundColor Gray }
    else { Check "this machine: slots >= batteries >= 1" ($live.DetectedSlotCount -ge $live.BatteryCount -and $live.BatteryCount -ge 1) $true }
}

# 7. Arithmetic and CSV ---------------------------------------------------------------------------------
Invoke-Scenario "7. Calibration, ceiling plans, transport choice and multi-fan CSV" {
    $parsed = $null
    Check "too short a block" ($Calibration::TryParse([byte[]]::new(21), [ref]$parsed)) $false
    Check "a block without a usable curve" "$($Calibration::TryParse([byte[]]::new(26), [ref]$parsed)) [$parsed]" "False []"
    $both = [CalibrationBlob]::Quadratic(2000, 7000, 2, 60, 500, 181.67, -586.45)
    $null = $Calibration::TryParse($both, [ref]$parsed)
    Check "both curves" $parsed.Kind "Both"
    $copy = $parsed.Blob; $copy[4] = 0xFF
    Check "Blob is a copy" $parsed.Blob[4] 0xD0
    Check "a length beyond the buffer is refused" ($Calibration::TryParse($both, 39, [ref]$parsed)) $false

    $q = [SurfaceToolbox.Core.Hardware.FanCurveQuadratic]::new(2, 60, 500)
    $root = 0.0
    Check "quadratic inverse" "$($Calibration::TryInvert($q, 3000, 0, 45, [ref]$root)) $([Math]::Round($root, 4))" "True 23.4057"
    Check "  outside the range" ($Calibration::TryInvert($q, 9000, 0, 45, [ref]$root)) $false
    # -2 t^2 + 60 t + 500 reaches 900 RPM at t = 10 (rising) and t = 20 (falling).
    $hump = [SurfaceToolbox.Core.Hardware.FanCurveQuadratic]::new(-2, 60, 500)
    Check "  a downward curve: its rising side" "$($Calibration::TryInvert($hump, 900, 0, 45, [ref]$root)) $([Math]::Round($root, 4))" "True 10"
    Check "  only the falling side in range: refused" ($Calibration::TryInvert($hump, 900, 15, 45, [ref]$root)) $false
    Check "  a curve that never reaches the RPM" ($Calibration::TryInvert($hump, 2000, 0, 45, [ref]$root)) $false

    # A steep curve where 6000 RPM needs 60 dB(A): cleared, never clamped below the floor.
    $null = $Calibration::TryParse([CalibrationBlob]::Linear(2000, 9000, 100, 0), [ref]$parsed)
    $plan = $Caps::ComputeCeilingPlan(6000, $parsed, $Transport::Spl)
    Check "unreachable SPL ceiling is cleared" "$($plan.IsCleared) $($plan.HasCeiling) [$($plan.ExpectedCeilingRpm)]" "True False []"
    Check "a low target is held at 14 dB(A)" ($Caps::ComputeCeilingPlan(1000, $parsed, $Transport::Spl)).RawValue 14
    Check "0 RPM is a clear" ($Caps::ComputeCeilingPlan(0, $parsed, $Transport::Spl)).IsCleared $true

    # Low 1 & Low 2: concave quadratic curve stepping past peak clears; low rising quadratic target clamps to 1 sone / 14 dB(A).
    $null = $Calibration::TryParse([CalibrationBlob]::Quadratic(2000, 7000, -50, 950, 0, 0, 0), [ref]$parsed)
    $concave = $Caps::ComputeCeilingPlan(4508, $parsed, $Transport::Sones)
    Check "concave sones ceiling below floor is cleared" "$($concave.IsCleared) $($concave.HasCeiling)" "True False"
    $null = $Calibration::TryParse([CalibrationBlob]::Quadratic(2000, 7000, 20, 300, 1800, 0, 0), [ref]$parsed)
    Check "low quadratic sones target clamps to 1 sone" ($Caps::ComputeCeilingPlan(2000, $parsed, $Transport::Sones)).RawValue 1
    $null = $Calibration::TryParse([CalibrationBlob]::Quadratic(2000, 7000, 1, 100, 500, 0, 0), [ref]$parsed)
    Check "low quadratic SPL target clamps to 14 dB(A)" ($Caps::ComputeCeilingPlan(1000, $parsed, $Transport::Spl)).RawValue 14

    $null = $Calibration::TryParse([CalibrationBlob]::Linear(3000, 11000, 181.67, -586.45), [ref]$parsed)
    $linearOnly = $parsed
    $null = $Calibration::TryParse([CalibrationBlob]::Quadratic(2000, 7000, 20, 300, 500, 0, 0), [ref]$parsed)
    $quadOnly = $parsed
    $P = $Presence
    Check "transport: linear, SPL present" ($Caps::ResolveCeilingTransport($linearOnly, $P::Present, $P::Absent)) "Spl"
    Check "transport: linear, SMF unknown" ($Caps::ResolveCeilingTransport($linearOnly, $P::Unknown, $P::Unknown)) "Spl"
    Check "transport: linear, sones only" ($Caps::ResolveCeilingTransport($linearOnly, $P::Absent, $P::Present)) "None"
    Check "transport: quadratic, sones only" ($Caps::ResolveCeilingTransport($quadOnly, $P::Absent, $P::Present)) "Sones"
    Check "transport: quadratic, SPL present" ($Caps::ResolveCeilingTransport($quadOnly, $P::Present, $P::Absent)) "Spl"
    Check "transport: quadratic, both present" ($Caps::ResolveCeilingTransport($quadOnly, $P::Present, $P::Present)) "Spl"
    Check "transport: quadratic, SMF unknown" ($Caps::ResolveCeilingTransport($quadOnly, $P::Unknown, $P::Unknown)) "None"
    Check "transport: no calibration" ($Caps::ResolveCeilingTransport($null, $P::Present, $P::Absent)) "None"

    $H = [SurfaceToolbox.Core.Models.TelemetryHistory]
    $t0 = [DateTime]::new(2026, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)
    function New-Snapshot([int]$second, [int[]]$instances, [int[]]$rpms) {
        $snap = [SurfaceToolbox.Core.Models.SystemThermalSnapshot]::new()
        $snap.Timestamp = $t0.AddSeconds($second); $snap.PeakTemperatureCelsius = 40; $snap.AverageTemperatureCelsius = 35
        $snap.CpuPerformancePercent = 10; $snap.CpuFrequencyMhz = 2000; $snap.IsPluggedIn = $true; $snap.BatteryPercentage = 80
        for ($i = 0; $i -lt $instances.Count; $i++) {
            $fan = [SurfaceToolbox.Core.Models.FanReading]::new(); $fan.Instance = $instances[$i]; $fan.Rpm = $rpms[$i]
            $snap.Fans.Add($fan)
        }
        $idx1 = [Array]::IndexOf($instances, 1)
        if ($idx1 -ge 0) { $snap.FanRpm = $rpms[$idx1] }
        $snap
    }
    function Csv($history) { $w = [System.IO.StringWriter]::new(); $null = $history.WriteCsv($w); $w.ToString().TrimEnd() -split "`r?`n" }

    $history = $H::new(10)
    $history.Add((New-Snapshot 0 @(1, 2) @(3000, 2900)))
    $history.Add((New-Snapshot 1 @(2) @(2950)))
    Check "snapshot RPM list" ((New-Snapshot 0 @(2, 1) @(2900, 3000)).FanRpms -join ",") "3000,2900"
    Check "snapshot slot-based missed fan 1" (((New-Snapshot 1 @(2) @(2950)).FanRpms -join ",") + " FanRpm=" + (New-Snapshot 1 @(2) @(2950)).FanRpm) "-1,2950 FanRpm=0"
    $history.FanCount = 2
    $lines = Csv $history
    Check "two-fan header" $lines[0] "time_utc,peak_temp_c,average_temp_c,fan_rpm,cpu_load_percent,cpu_mhz,plugged_in,battery_percent,fan2_rpm"
    Check "two-fan row" $lines[1] "2026-01-01T00:00:00Z,40.0,35.0,3000,10,2000,1,80,2900"
    Check "fan 1 missed: empty, fan 2 kept in its column" $lines[2] "2026-01-01T00:00:01Z,40.0,35.0,,10,2000,1,80,2950"
    $history.FanCount = 0
    $lines = Csv $history
    Check "fanless header unchanged" $lines[0] "time_utc,peak_temp_c,average_temp_c,fan_rpm,cpu_load_percent,cpu_mhz,plugged_in,battery_percent"
    Check "fanless row: empty fan column" $lines[1] "2026-01-01T00:00:00Z,40.0,35.0,,10,2000,1,80"
    $history.FanCount = -3
    Check "fan count never below 0" $history.FanCount 0
    $history.FanCount = 1
    Check "one fan: the original row" (Csv $history)[1] "2026-01-01T00:00:00Z,40.0,35.0,3000,10,2000,1,80"
}

} finally {
    foreach ($dir in $script:tempDirs) {
        if (Test-Path $dir) { Remove-Item -Path $dir -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

Write-Host ""
Write-Host "==========================================================" -ForegroundColor Cyan
if ($script:fails -eq 0) {
    Write-Host "   All $($script:passes) device matrix checks passed.               " -ForegroundColor Green
} else {
    Write-Host "   $($script:fails) of $($script:passes + $script:fails) device matrix checks FAILED.        " -ForegroundColor Red
}
Write-Host "==========================================================" -ForegroundColor Cyan
exit $(if ($script:fails -eq 0) { 0 } else { 1 })
