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
    $dotnetLocalDir = "$env:LOCALAPPDATA\Microsoft\dotnet"
    $dotnetSystemDir = "C:\Program Files\dotnet"

    if (Test-Path (Join-Path $dotnetLocalDir "dotnet.exe")) {
        $env:DOTNET_ROOT = $dotnetLocalDir
        if ($env:PATH -notlike "*$dotnetLocalDir*") {
            $env:PATH = "$dotnetLocalDir;$env:PATH"
        }
        return (Join-Path $dotnetLocalDir "dotnet.exe")
    } elseif (Test-Path (Join-Path $dotnetSystemDir "dotnet.exe")) {
        $env:DOTNET_ROOT = $dotnetSystemDir
        if ($env:PATH -notlike "*$dotnetSystemDir*") {
            $env:PATH = "$dotnetSystemDir;$env:PATH"
        }
        return (Join-Path $dotnetSystemDir "dotnet.exe")
    } else {
        return "dotnet"
    }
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
    # Because Stop-Process skips OnExit, clear any active SAM fan floor (0x0B) and SPL ceiling (0x0C) right away.
    try {
        if (-not ("BuildSamReset" -as [type])) {
            Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class BuildSamReset {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string p, uint a, uint s, IntPtr sa, uint c, uint f, IntPtr t);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr h, uint code, byte[] inB, uint inL, byte[] outB, uint outL, out uint ret, IntPtr ov);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);
    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_Interface_List_SizeW(out uint l, ref Guid g, string d, uint f);
    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_Interface_ListW(ref Guid g, string d, [Out] char[] b, uint l, uint f);
    public static void ClearFanOverrides() {
        string path = @"\\?\ACPI#MSHW0084#2&daba3ff&0#{99bbc337-05d6-4819-b648-39589febb93e}";
        Guid g = new Guid("99bbc337-05d6-4819-b648-39589febb93e");
        uint len;
        if (CM_Get_Device_Interface_List_SizeW(out len, ref g, null, 0) == 0 && len > 1) {
            char[] buf = new char[len];
            if (CM_Get_Device_Interface_ListW(ref g, null, buf, len, 0) == 0) {
                foreach (string e in new string(buf).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries)) {
                    if (e.IndexOf("MSHW0084", StringComparison.OrdinalIgnoreCase) >= 0) { path = e; break; }
                }
            }
        }
        IntPtr h = CreateFileW(path, 0xC0000000u, 3u, IntPtr.Zero, 3u, 0u, IntPtr.Zero);
        if (h == IntPtr.Zero || h == new IntPtr(-1)) return;
        try {
            uint ret;
            byte[] floor0 = { 0x05, 0x01, 0x01, 0x00, 0x0B, 0x02, 0x00, 0x00, 0x00 };
            byte[] ceil0  = { 0x05, 0x01, 0x01, 0x00, 0x0C, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00 };
            DeviceIoControl(h, 0x04001C48u, floor0, (uint)floor0.Length, null, 0u, out ret, IntPtr.Zero);
            DeviceIoControl(h, 0x04001C48u, ceil0, (uint)ceil0.Length, null, 0u, out ret, IntPtr.Zero);
        } finally { CloseHandle(h); }
    }
}
"@
        }
        [BuildSamReset]::ClearFanOverrides()
    } catch { }
}

# Locate dotnet CLI with SDK
$dotnetExe = Resolve-DotNet

Write-Host "[*] Using dotnet: $dotnetExe" -ForegroundColor Gray
& $dotnetExe --version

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
