# Surface Toolbox

A native Windows 11 toolbox for Microsoft Surface devices (engineered and verified on **Surface Pro 9**): fan and power control, battery, display, history, device information and diagnostics. The fan and power side combines direct **Surface System Aggregator Module (SAM)** serial hub commands (`TC_FAN = 0x05`), **Surface System Management Framework (SMF Core)** real-time channel queries, and **Windows 11 Modern Standby Power Overlays**.

Formerly **Surface Fan Control**. The first time this version runs it moves its data folder from `%LOCALAPPDATA%\SurfaceFanControl` to `%LOCALAPPDATA%\SurfaceToolbox`, so the stock settings backup is kept, and it re-registers a sign-in task left under the old name.

Each sidebar entry is one page:

| Page | What It Does | Changes Anything? |
| :--- | :--- | :--- |
| **Thermal & Power** | Live temperatures, fan speed and power limits; power mode per power source (plugged in / on battery); fan speed request; reset to stock | Yes: power mode and fan speed |
| **Battery** | Charge, health against design capacity, cycle count, power flow, time estimate | No |
| **Display** | Refresh rate and brightness of the built-in display | Yes: refresh rate and brightness |
| **History** | Charts of peak temperature, fan speed and CPU load for the last 5, 15 or 60 minutes; CSV export. Kept in memory only | No |
| **Device** | Model, Windows build, UEFI and firmware component versions, SSD health. No serial numbers | No |
| **Diagnostics** | Creates and opens Windows' own battery report and sleep study | No |
| **Settings** | Start with Windows, in the tray, through a Task Scheduler task | Yes: the sign-in task |

---

## Hardware Architecture & Reverse-Engineered Protocols

Unlike standard PCs with SuperI/O PWM registers, modern Intel Surface devices (such as the Surface Pro 9) manage cooling and power limits across three layers in the OEM driver stack:

1. **`SurfaceSerialHubDriver.sys` (`ACPI\MSHW0084`)** — The low-level serial transport to the physical SAM microcontroller (`TC_FAN = 0x05`). Requires Administrator privileges to open from user mode.
2. **`SurfaceSystemManagementFramework.sys` (`SMF Core`)** — The kernel thermal/power state machine that computes fan curves (`O_FAN1_PROFILE`, `O_FAN1_ACTIVE_RPM`) and CPU package power limits (`PL1` / `PL2`). Accessible from user mode without Administrator privileges.
3. **`SurfaceSmfClient.sys` (`SurfaceSmfFanClient` & `SurfaceSmfSystemClient`)** — Listens to Windows `PO_NOTIFY_EFFECTIVE_POWER_MODE` (`powrprof.dll!PowerSetActiveOverlayScheme`), feeds the slider state (`I_SLIDER`) into `SMF Core`, and forwards `SMF Core` fan output channels to `MSHW0084`.

> **Why Legacy Power Plan Writes Fail on Surface Pro 9:** Writing classic power plan indices (`PowerWriteACValueIndex` / `PowerSetActiveScheme`) does not trigger `PO_NOTIFY_EFFECTIVE_POWER_MODE` on Modern Standby (`S0ix`) systems. `SurfaceSmfClient.sys` (`RVA 0x4C210`) only updates the SMF slider when the Windows Effective Power Overlay (`PowerSetActiveOverlayScheme`) changes.

---

### 1. Direct SAM Fan Protocol (`SurfaceSerialHubDriver` / `MSHW0084`)

- **Device Interface GUID:** `{99bbc337-05d6-4819-b648-39589febb93e}`
- **Device Path (Surface Pro 9):** `\\?\ACPI#MSHW0084#2&daba3ff&0#{99bbc337-05d6-4819-b648-39589febb93e}`
- **Access Requirements:** `GENERIC_READ | GENERIC_WRITE`, `FILE_SHARE_READ | FILE_SHARE_WRITE`, Administrator (`requireAdministrator`)
- **IOCTL Code:** `IOCTL_SSH_SEND_COMMAND_TO_TARGET = 0x04001C48`

#### 7-Byte SSH Command Header (`lpInBuffer`)

| Byte Offset | Type | Field | Fan Value | Description |
| :--- | :--- | :--- | :--- | :--- |
| `0` | `uint8` | `TargetCategory` (`TC`) | `0x05` | `TC_FAN` |
| `1` | `uint8` | `TargetID` (`TID`) | `0x01` | SAM primary MCU |
| `2` | `uint8` | `InstanceID` (`IID`) | `0x01` | Fan index (`0x01` = Fan 1, `0x02` = Fan 2, `0x03` = Fan 3) |
| `3` | `uint8` | `HasResponse` | `0x00` or `0x01` | `0x01` if expecting response bytes in `lpOutBuffer`; `0x00` for write-only commands |
| `4` | `uint8` | `CommandID` (`CID`) | See below | Fan command selector |
| `5..6` | `uint16` | `PayloadLength` | `0..4` | Little-endian byte length of payload immediately following byte `6` |
| `7..N` | `byte[]` | `Payload` | Variable | Command payload bytes |

#### Verified `TC_FAN` (`0x05`) Commands

| `CID` | Operation | `HasResponse` | Input Bytes (`Hex`) | Output Buffer | Driver Reference |
| :--- | :--- | :--- | :--- | :--- | :--- |
| `0x01` | **Read Live Tachometer RPM** | `0x01` | `05 01 01 01 01 00 00` (7B) | `2 bytes` (`uint16` live rotor RPM) | `SurfaceSystemTelemetryDriver.sys` (`RVA 0x8FD4`) |
| `0x0B` | **Set Min Fan RPM (Floor)** | `0x00` | `05 01 01 00 0B 02 00 <lo> <hi>` (9B, `uint16` RPM; `0` = Auto) | `null` (`0B`) | `SurfaceSmfClient.sys` (`RVA 0x389D0`) |
| `0x0C` | **Set Max Fan SPL (Ceiling, dB(A))** | `0x00` | `05 01 01 00 0C 04 00 <float32>` (11B; `0.0f` = clear ceiling) | `null` (`0B`) | `SurfaceSmfClient.sys` (`RVA 0x38720`) |
| `0x0E` | **Set Fan Profile** | `0x00` | `05 01 01 00 0E 01 00 <uint8>` (8B; `2`=Balanced, `3`=Better, `4`=Best) | `null` (`0B`) | `SurfaceSmfClient.sys` (`RVA 0x38C74`) |
| `0x0F` | **Set CS Fan Request** | `0x00` | `05 01 01 00 0F 01 00 <uint8>` (8B) | `null` (`0B`) | `SurfaceSmfClient.sys` (`RVA 0x384A8`) |

> **Hardware Behavior Note:** Manual fan targets (`2200–6000 RPM`) drive both the minimum RPM floor (`CID = 0x0B`) and the acoustic ceiling (`CID = 0x0C`, mapped via the EC's linear SPL-to-RPM calibration from `CID = 0x06`), refreshed every second on a dedicated keep-alive timer. `CID = 0x0C` caps the fan downward on both AC and battery down to the EC's `20%` PWM floor (`~2170 RPM`), and is automatically released (`0.0f`) by the thermal safety guardrail if peak temperature reaches `85 °C` (or `82 °C` while throttling). Both `0x0B = 0` and `0x0C = 0.0f` are cleared on fan reset, stock restore, app exit, session ending, or crash recovery.
>
> **Measured on Surface Pro 9:** from a dead stop (`0 RPM`, `< 39 °C`), `CID = 0x0B` spins the fan up after a ~4.5-second delay. Once the EC's own thermal control loop is active (`≥ 39 °C`), the firmware ignores upward `CID = 0x0B` requests while still honoring downward `CID = 0x0C` ceilings. The app compares the live tachometer with the requested RPM and reports when the EC is holding the fan under its own curve.

---

### 2. SMF Core Channel Query Protocol (`SurfaceSystemManagementFramework`)

- **Device Interface GUID:** `{b98aea2e-7ee8-403c-8232-f0d48d5dd338}`
  - *Note:* Three Surface drivers register this interface GUID (`SurfaceSystemTelemetryDriver`, `SurfacePowerStateDriver`, and `SurfaceSystemManagementFramework`). Always filter the `CM_Get_Device_Interface_ListW` multi-SZ list for `"SurfaceSystemManagementFramework"`.
- **Device Path (Surface Pro 9):** `\\?\{16C280BF-D438-43C1-BBF3-688CA0D43E2F}#SurfaceSystemManagementFramework#3&1e75d51e&0&SID_DEVICE_01#{b98aea2e-7ee8-403c-8232-f0d48d5dd338}`
- **Access Requirements:** Opens with `GENERIC_READ | GENERIC_WRITE` **without Administrator privileges**.
- **IOCTL Code:** `IOCTL_SMF_CHANNEL_ACTION = 0x1FAA000C` (`SmfCore_SptActions` at `RVA 0x54D08`)
  - **Input Buffer (`40 bytes`):** `Guid InterfaceGuid (16B)` + `uint32 ChannelId (4B)` + `uint32 ActionCmd (4B, 0 = Read)` + `int32 SubCmd (4B, 0 = DataGet, 1 = OnlineStatusGet, 2 = DomainExistGet, 3 = ConfiguredGet)` + `12 bytes zero padding`.
  - **Output Buffer (`16 bytes`):** `int64 Value` at offset `0`.
  - *Note:* Override write actions (`ActionCmd = 1` `ForceValueWrite`, `ActionCmd = 4` `ForcedModeSet`) return `ERROR_REQUEST_ABORTED (1235)` / `STATUS_REQUEST_ABORTED (0xC0000240)` on retail drivers because `[r14+1] == 0`.

#### Verified SMF Core Channels

| Interface Name | Interface GUID | Channel ID | Meaning / Units |
| :--- | :--- | :--- | :--- |
| **Fan Interface** | `b620798f-6fb0-42ef-b9b3-d2370402e089` | `0x65` (`101`) | `O_FAN1_ACTIVE_RPM` (SMF computed target RPM) |
| **Fan Interface** | `b620798f-6fb0-42ef-b9b3-d2370402e089` | `0x6F` (`111`) | `O_FAN1_MAX_SPL` (Acoustic limit) |
| **Fan Interface** | `b620798f-6fb0-42ef-b9b3-d2370402e089` | `0xC9` (`201`) | `O_FAN1_PROFILE` (`2` = Balanced/Quiet, `3` = Better Perf, `4` = Best Perf) |
| **Fan Interface** | `b620798f-6fb0-42ef-b9b3-d2370402e089` | `0x12D` (`301`) | `O_FAN_CS_REQUEST` (`1` = Normal) |
| **Power Limits** | `fb805e77-616e-4ea8-bac1-6859a6c2d4b1` | `0x01`, `0x02` | CPU `PL2` (`0x01`) and `PL1` (`0x02`) in milliwatts (`mW`) |
| **Processor Power** | `049e36f2-906d-47f2-aca4-610552bfb1fa` | `0x01` | Live CPU Package Power (`0x01`) in milliwatts (`mW`, on-demand helper via `TryReadPackagePower`) |
| **System Slider** | `87008365-ea3a-461c-b83d-6ac6e8db2f8a` | `0x01` | `I_SLIDER` state |

---

### 3. Windows 11 Modern Standby Power Overlays (`powrprof.dll`)

Calling `PowerSetActiveOverlayScheme(ref Guid overlayGuid)` immediately transitions `SMF Core` and updates both the SAM fan profile and CPU power limits:

| Mode | Overlay Scheme GUID | SMF `O_FAN1_PROFILE` | SMF `PL1 / PL2` |
| :--- | :--- | :---: | :---: |
| **Quiet** | `961cc777-2547-4f9d-8174-7d86181b8a7a` (*Best Power Efficiency* + `99% max processor state`) | `2` | `13 W / 28 W` |
| **Balanced** | `00000000-0000-0000-0000-000000000000` (*Recommended*) | `2` | `13 W–21 W / 28 W` |
| **Better Performance** | `3af9b8d9-7c97-431d-ad78-34a8bfea439f` (*Better Performance*) | `3` | `23 W–28 W / 28 W–30 W` (measured) |
| **Best Performance** | `ded574b5-45a0-4f42-8737-46345c09c238` (*Best Performance*) | `4` | `35 W / 35 W` (measured) |

**Power mode and fan speed are separate settings in the app.** Choosing a power mode sets the overlay (and Quiet's 99% processor cap) and leaves any fan speed target alone; setting a fan speed sends only the SAM RPM command and leaves the power mode alone. The fan's automatic behaviour still follows the power mode, because `SMF Core` selects the fan profile from the overlay. Windows keeps one power mode for "plugged in" and one for "on battery" and switches between them itself. `PowerSetActiveOverlayScheme` changes only the mode of the source in use; the app sets the other source through `PowerSetUserConfiguredACPowerMode` / `PowerSetUserConfiguredDCPowerMode` (exports of `powrprof.dll`, not in the public SDK headers, verified on Windows 11 build 26300). The dashboard has a selector for which source the Power Mode cards edit, Quiet's 99% processor cap is written for that source only, and on exit both sources are put back to what they were before the app changed them.

---

## Project Structure

- `src/SurfaceToolbox.Core/Hardware/SurfaceSamClient.cs` — Direct `MSHW0084` (`0x04001C48`) fan RPM/profile control and `SMF Core` (`0x1FAA000C`) telemetry client.
- `src/SurfaceToolbox.Core/Hardware/NativePower.cs` — `powrprof.dll` P/Invoke declarations (`PowerGetEffectiveOverlayScheme`, `PowerSetActiveOverlayScheme`, legacy scheme APIs).
- `src/SurfaceToolbox.Core/Hardware/SurfacePowerManager.cs` — Coordinates overlay switching, direct SAM fan commands, periodic RPM keep-alive, baseline backup (`%LOCALAPPDATA%\SurfaceToolbox\stock_settings_backup.json`), and, on disposal, restoration of the power settings as they were before the app changed them (`session_baseline.json` in the same folder, kept only while changes are outstanding) and `0 RPM` automatic fan control.
- `src/SurfaceToolbox.Core/Hardware/SurfaceThermalMonitor.cs` — 1-second hardware polling loop reading ACPI thermal zones (`\_SB.TZ01`..`\_SB.TZ0B`), live SAM tachometer RPM, SMF fan profile, and `PL1`/`PL2` wattages.
- `src/SurfaceToolbox.Core/Hardware/SurfaceBatteryClient.cs` — Battery readings through the standard Windows battery driver interface (`IOCTL_BATTERY_QUERY_*`). Used instead of the `root\WMI` battery classes because `BatteryStaticData`, the only WMI source of design capacity, fails on the Surface Pro 9.
- `src/SurfaceToolbox.Core/Hardware/SurfaceDisplayClient.cs` — Refresh rate (`EnumDisplaySettings` / `ChangeDisplaySettingsEx`) and brightness (`root\WMI` `WmiMonitorBrightness`).
- `src/SurfaceToolbox.Core/Hardware/SurfaceDeviceReportReader.cs` — Device, firmware version and storage health report from standard WMI classes.
- `src/SurfaceToolbox.Core/Hardware/PowerReportGenerator.cs` — Runs `powercfg /batteryreport` and `powercfg /sleepstudy`.
- `src/SurfaceToolbox.Core/Models/TelemetryHistory.cs` — One-hour in-memory ring buffer of readings, downsampling for charts, CSV writer.
- `src/SurfaceToolbox.UI/` — WPF app, configured with `requireAdministrator` in `app.manifest`. `MainWindow.xaml` is the shell (header, sidebar, status bar); each page is a `UserControl` under `Views/` with its view model under `ViewModels/`. `Controls/LineChart.cs` draws the history charts. `Services/ShellLauncher.cs` opens files and links through the desktop shell so they do not inherit administrator rights; `Services/AutostartService.cs` manages the sign-in task. `Tray/TrayIconManager.cs` is the tray icon and menu.

---

## Researched and Not Implemented

- **Battery charge limit (stop at 80%).** No interface for it was found on the Surface Pro 9: nothing in the registry, the power plan, or `root\WMI`, and the Linux `surface_battery` driver, which speaks the same SAM battery protocol, has no charge-limit command either (it reads status and sets only a low-battery trip point). Microsoft documents automatic Smart Charging and a 50% Battery Limit Mode in UEFI for this model; a user-selectable 80% is described for the Surface app on some devices and firmware. Adding it here would mean reverse-engineering the Surface app's own channel on a device that offers the option.
- **Surface Pen battery level.** Windows exposes a Bluetooth device's battery through a PnP property, but no device on the test Surface reported one and no pen was paired, so nothing could be verified.

---

## Build, Run & Verification

### Compiled Executable Location
```text
src\SurfaceToolbox.UI\bin\Release\net8.0-windows\SurfaceToolbox.exe
```

### Commands
```powershell
# Build Release binaries (closes a running copy of the app first; run from an elevated prompt for that to work)
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1

# Get the latest changes, then build (runs git pull first; if the pull fails nothing is built and the app is left running)
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Pull

# Build and launch the WPF application (prompts UAC for direct SAM access)
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Run

# Run the automated hardware verification suite (requires PowerShell 7 / pwsh for .NET 8 assembly loading)
pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\test_verification.ps1

# Check the toolbox pages' data against Windows' own figures (read-only by default)
pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\test_toolbox.ps1
# Add -IncludeWrites to also exercise per-source power modes and the sign-in task; everything is put back

# Restore OEM stock power overlay and reset SAM fan to 0 RPM (Auto)
# Note: Administrator privileges are required to reset a direct SAM fan speed override (MSHW0084)
pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\restore_stock_settings.ps1
# (or: .\build.ps1 -RestoreStock)
```
