# Surface Toolbox

A native Windows 11 toolbox for Microsoft Surface devices (engineered and verified on **Surface Pro 9**): fan and power control, battery, display, history, device information and diagnostics. The fan and power side combines direct **Surface System Aggregator Module (SAM)** serial hub commands (`TC_FAN = 0x05`), **Surface System Management Framework (SMF Core)** real-time channel queries, and **Windows 11 Modern Standby Power Overlays**. What it offers on other Surface models is decided by probing their hardware, not by the model name; see the [Device Support Matrix](#device-support-matrix).

Formerly **Surface Fan Control**. The first time this version runs it moves its data folder from `%LOCALAPPDATA%\SurfaceFanControl` to `%LOCALAPPDATA%\SurfaceToolbox`, so the stock settings backup is kept, and it re-registers a sign-in task left under the old name.

Each sidebar entry is one page:

| Page | What It Does | Changes Anything? |
| :--- | :--- | :--- |
| **Thermal & Power** | Live temperatures, every fan's speed and power limits; power mode per power source (plugged in / on battery); fan speed request; reset to stock | Yes: power mode and fan speed |
| **Battery** | Charge, health against design capacity, cycle count, power flow, time estimate; each battery on its own where there are two | No |
| **Display** | Refresh rate and brightness of the built-in display | Yes: refresh rate and brightness |
| **History** | Charts of peak temperature, fan speed (both fans on two-fan models) and CPU load for the last 5, 15 or 60 minutes; CSV export. Kept in memory only | No |
| **Device** | Model, Windows build, UEFI and firmware component versions, SSD health. No serial numbers | No |
| **Diagnostics** | Creates and opens Windows' own battery report and sleep study | No |
| **Settings** | Start with Windows, in the tray, through a Task Scheduler task | Yes: the sign-in task |

---

## Device Support Matrix

Only the **Surface Pro 9** (Intel) has been tested on real hardware. Every other row describes what the capability probes (below) are built to handle based on firmware protocol assumptions; those paths are checked against simulated hardware in `scripts/test_device_matrix.ps1`, not on the devices themselves. Example model names reflect unverified architectural expectations rather than hardware tests.

| Configuration (Example Models) | What the Probes Find | Fan Speed Control | Status |
| :--- | :--- | :--- | :--- |
| **Surface Pro 9** (Intel) | 1 fan (`CID 0x03` = 1), 26-byte linear dB(A) calibration (`3000–11000` hardware bounds), SMF `0x6F` dB(A) channel | RPM floor (`CID 0x0B`) + dB(A) ceiling (`CID 0x0C`), `2200–6000 RPM` | **Verified on hardware** |
| Two-fan models (assumed e.g. Surface Laptop Studio 2) | 2 fans (`CID 0x03` >= 2), 38-byte calibration with a quadratic curve | One target sent to both fans, within the range both accept; each fan's speed shown and charted | Capability-driven; simulated only |
| Fans with an SMF sones channel (assumed e.g. Surface Pro 11 / Laptop 7) | Sones channel (`0x72`) present and no dB(A) channel (`0x6F`) | RPM floor + sones ceiling (`CID 0x15`), rounded up so it never sits below the floor | Capability-driven; simulated only |
| Fanless models (e.g. Surface Go, Surface Pro X) | SAM `CID 0x03` reports `0` | None: "Fanless" is shown, Power Mode is the only cooling control, and no fan command is ever sent | Capability-driven; simulated only |
| Surfaces without a reachable SAM or SMF | No Serial Hub, no SMF Core | None: power modes only; power limits shown as N/A | Capability-driven; simulated only |

On a device with a fan the app cannot drive (no direct SAM access, or firmware that takes no fan commands), the fan's speed is still shown, read from SMF where it reports one, and the Fan Speed bar says why there is no slider. ARM64 Surfaces need an Arm64 build to run natively; see [Prerequisites](#prerequisites).

### How the App Adapts

Four capability probes run when the app starts. A probe that found nothing conclusive is repeated, and a fan once found is never dropped for the rest of the session.

1. **Fan count.** SAM `CID 0x03`, then a tachometer read (`CID 0x01`) of each reported fan. No fan instance beyond the reported count is ever addressed, because a read of an instance that does not exist stalls the SAM for about ten seconds. A count of `0` means fanless; a SAM that gives no count gets fan 1 tried alone, and failed probes remain `Inconclusive` (retried every 30 s, backing off to 5 min) so a transient hiccup never permanently disables fan control.
2. **Fan calibration.** `CID 0x06` per fan: the fan's hardware max RPM and its acoustic curve, a linear dB(A) curve in the Surface Pro 9's 26-byte block, or a quadratic curve in a 38-byte block. The app enforces a fixed `2200 RPM` floor constant and caps the slider maximum at `min(6000, calibration.MaxRpm)` (2200–6000 RPM with 21 stops on the Surface Pro 9, or the narrowest range across all fans).
3. **Ceiling channel.** Whether SMF has the fan's dB(A) channel (`0x6F`) or sones channel (`0x72`), read directly or through SMF's "does this domain exist" query. It picks how the acoustic ceiling that holds a fan down at its target is sent: dB(A) through `CID 0x0C`, sones through `CID 0x15`, or no ceiling at all (floor only) when no channel fits the calibration.
4. **Fallbacks.** Without the SAM, fan 1's speed is read from SMF (`0x65`) and shown read-only. Without SMF too, the app is a power-mode tool. Power limits show as N/A where SMF reports none; the legacy Surface overlay power setting is written only where it exists; thermal zones get their Surface Pro 9 names only on a Surface Pro 9; and every battery device is read, with two batteries shown combined and one by one.

The fan count also sets the rest of the app: the fan card shows one reading or one per fan (or "Fanless"), the History page draws fan 2 alongside fan 1 or hides the fan chart, the CSV export gets a `fan2_rpm` column (or an empty `fan_rpm`), and the tray's "Reset Fan Speed" entry appears only where there is a fan to reset.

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
| `2` | `uint8` | `InstanceID` (`IID`) | `0x01` | Fan index (`0x01` = Fan 1, `0x02` = Fan 2, ...), never beyond the count `CID 0x03` reports |
| `3` | `uint8` | `HasResponse` | `0x00` or `0x01` | `0x01` if expecting response bytes in `lpOutBuffer`; `0x00` for write-only commands |
| `4` | `uint8` | `CommandID` (`CID`) | See below | Fan command selector |
| `5..6` | `uint16` | `PayloadLength` | `0..4` | Little-endian byte length of payload immediately following byte `6` |
| `7..N` | `byte[]` | `Payload` | Variable | Command payload bytes |

#### `TC_FAN` (`0x05`) Commands

| `CID` | Operation | `HasResponse` | Input Bytes (`Hex`) | Output Buffer | Status | Driver / Code Reference |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| `0x01` | **Read Live Tachometer RPM** | `0x01` | `05 01 01 01 01 00 00` (7B) | `2 bytes` (`uint16` live rotor RPM) | Verified on Pro 9 | `SurfaceSystemTelemetryDriver.sys` (`RVA 0x8FD4`) |
| `0x03` | **Read Fan Count** | `0x01` | `05 01 01 01 03 00 00` (7B) | `1 byte` (`uint8` number of fans; `0` = fanless; above `4` is not trusted) | Probed on Pro 9 (`ret=1, 0x01`) | Capability probe (`SamFanFrames.GetFanCount`) |
| `0x06` | **Read Fan Calibration** | `0x01` | `05 01 <IID> 01 06 00 00` (7B) | `26 bytes` linear (`MinRpm u16 @0x04`, `MaxRpm u16 @0x06`, `Slope f32 @0x0E`, `Intercept f32 @0x12`); `38 bytes` quadratic adds `B f32 @0x1A`, `C f32 @0x1E`, `A f32 @0x22` | 26B verified on Pro 9 (including 64B read buffer); 38B simulated only | Capability probe (`FanCalibration.TryParse`) |
| `0x0B` | **Set Min Fan RPM (Floor)** | `0x00` | `05 01 01 00 0B 02 00 <lo> <hi>` (9B, `uint16` RPM; `0` = Auto) | `null` (`0B`) | Verified on Pro 9 | `SurfaceSmfClient.sys` (`RVA 0x389D0`) |
| `0x0C` | **Set Max Fan SPL (Ceiling, dB(A))** | `0x00` | `05 01 01 00 0C 04 00 <float32>` (11B; `0.0f` = clear ceiling) | `null` (`0B`) | Verified on Pro 9 | `SurfaceSmfClient.sys` (`RVA 0x38720`) |
| `0x0E` | **Set Fan Profile** | `0x00` | `05 01 01 00 0E 01 00 <uint8>` (8B; `2`=Balanced, `3`=Better, `4`=Best) | `null` (`0B`) | Verified on Pro 9 | `SurfaceSmfClient.sys` (`RVA 0x38C74`) |
| `0x0F` | **Set CS Fan Request** | `0x00` | `05 01 01 00 0F 01 00 <uint8>` (8B) | `null` (`0B`) | Verified on Pro 9 | `SurfaceSmfClient.sys` (`RVA 0x384A8`) |
| `0x15` | **Set Max Fan Sones (Ceiling, sones)** | `0x00` | `05 01 01 00 15 01 00 <uint8>` (8B; `0` = clear ceiling) | `null` (`0B`) | Simulated only | Sent only when SMF reports channel `0x72` |

> **Verification status of the probe commands:** live read-only probes on **Surface Pro 9** verified `CID 0x03` (`IID=1` and `IID=0` both answered `ret=1, 0x01`), `CID 0x06` returning `26` bytes into a `64`-byte buffer (`Min=3000, Max=11000, Slope=181.67, Intercept=-586.45`), and SMF `SubCmd=2` (`DomainExistGet`) answering `val=1` on `0x6F` while `0x72` queries return failure (treated as unknown/unavailable). The `38`-byte quadratic calibration layout and `CID 0x15` (sones ceiling) have been exercised only against simulated hardware (`scripts/test_device_matrix.ps1`). Neither the app nor `scripts/sam_fan_reset.ps1` sends `CID 0x15` unless SMF reports channel `0x72`, so the Surface Pro 9 never receives `CID 0x15`.

> **Hardware Behavior Note:** Manual fan targets (`2200–6000 RPM` on the Surface Pro 9) drive both the minimum RPM floor (`CID = 0x0B`) and the acoustic ceiling (`CID = 0x0C`, mapped via the EC's linear SPL-to-RPM calibration from `CID = 0x06`; `CID = 0x15` in whole sones, rounded up, on devices with the SMF sones channel), on every fan, refreshed every second on a dedicated keep-alive timer. `CID = 0x0C` caps the fan downward on both AC and battery down to the EC's `20%` PWM floor (`~2170 RPM`), and is automatically released (`0.0f`) by the thermal safety guardrail if peak temperature reaches `85 °C` (or `82 °C` while throttling). Both `0x0B = 0` and `0x0C = 0.0f` are cleared on fan reset, stock restore, app exit, session ending, or crash recovery.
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
| **Fan Interface** | `b620798f-6fb0-42ef-b9b3-d2370402e089` | `0x6F` (`111`) | `O_FAN1_MAX_SPL` (Acoustic limit). Its presence selects the dB(A) ceiling (`CID 0x0C`) |
| **Fan Interface** | `b620798f-6fb0-42ef-b9b3-d2370402e089` | `0x72` (`114`) | Fan maximum sones (acoustic limit in sones). Probed on Surface Pro 9 where `DataGet`/`DomainExistGet` fail (treated as unavailable); where SMF exposes `0x72` without `0x6F`, the ceiling goes through `CID 0x15` |
| **Fan Interface** | `b620798f-6fb0-42ef-b9b3-d2370402e089` | `0xC9` (`201`) | `O_FAN1_PROFILE` (`2` = Balanced/Quiet, `3` = Better Perf, `4` = Best Perf) |
| **Fan Interface** | `b620798f-6fb0-42ef-b9b3-d2370402e089` | `0x12D` (`301`) | `O_FAN_CS_REQUEST` (`1` = Normal) |
| **Power Limits** | `fb805e77-616e-4ea8-bac1-6859a6c2d4b1` | `0x01`, `0x02` | CPU `PL2` (`0x01`) and `PL1` (`0x02`) in milliwatts (`mW`) |
| **Processor Power** | `049e36f2-906d-47f2-aca4-610552bfb1fa` | `0x01` | Live CPU Package Power (`0x01`) in milliwatts (`mW`, on-demand helper via `TryReadPackagePower`) |
| **System Slider** | `2dd6960f-1a04-4d04-b894-2b740387143b` | `0x01` | `I_SLIDER` state |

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

- `src/SurfaceToolbox.Core/Hardware/SurfaceSamClient.cs` — Direct `MSHW0084` (`0x04001C48`) fan RPM/profile control on every probed fan, the capability probe, and `SMF Core` (`0x1FAA000C`) telemetry client.
- `src/SurfaceToolbox.Core/Hardware/SamFanCapabilities.cs` — What the probe found: fan count, each fan's calibration and ceiling transport (dB(A), sones or none), control support and cooling type; the ceiling to send for a target RPM.
- `src/SurfaceToolbox.Core/Hardware/FanCalibration.cs` — Parses the `CID 0x06` calibration block (26-byte linear, 38-byte quadratic) and evaluates and inverts its curves.
- `src/SurfaceToolbox.Core/Hardware/ISamTransport.cs` — The SAM/SMF transport the client talks through (tests pass in a fake one), `SamFanFrames` with the exact request bytes, and the Win32 `DeviceIoControl` transport.
- `src/SurfaceToolbox.Core/Hardware/DeviceInterfaceEnumerator.cs` — `CfgMgr32` device-interface lists, shared by the SAM transport, the battery reader and device detection.
- `src/SurfaceToolbox.Core/Hardware/NativePower.cs` — `powrprof.dll` P/Invoke declarations (`PowerGetEffectiveOverlayScheme`, `PowerSetActiveOverlayScheme`, legacy scheme APIs).
- `src/SurfaceToolbox.Core/Hardware/SurfacePowerManager.cs` — Coordinates overlay switching, direct SAM fan commands, periodic RPM keep-alive, baseline backup (`%LOCALAPPDATA%\SurfaceToolbox\stock_settings_backup.json`), and, on disposal, restoration of the power settings as they were before the app changed them (`session_baseline.json` in the same folder, kept only while changes are outstanding) and `0 RPM` automatic fan control.
- `src/SurfaceToolbox.Core/Hardware/SurfaceThermalMonitor.cs` — 1-second hardware polling loop reading ACPI thermal zones (`\_SB.TZ01`..`\_SB.TZ0B`), live SAM tachometer RPM, SMF fan profile, and `PL1`/`PL2` wattages.
- `src/SurfaceToolbox.Core/Hardware/SurfaceBatteryClient.cs` — Battery readings through the standard Windows battery driver interface (`IOCTL_BATTERY_QUERY_*`), every battery device, combined where there are two. Used instead of the `root\WMI` battery classes because `BatteryStaticData`, the only WMI source of design capacity, fails on the Surface Pro 9.
- `src/SurfaceToolbox.Core/Models/BatteryUnitSnapshot.cs` — One battery's reading; `BatterySnapshot` holds the combined figures and each battery's.
- `src/SurfaceToolbox.Core/Hardware/SurfaceDisplayClient.cs` — Refresh rate (`EnumDisplaySettings` / `ChangeDisplaySettingsEx`) and brightness (`root\WMI` `WmiMonitorBrightness`).
- `src/SurfaceToolbox.Core/Hardware/SurfaceDeviceReportReader.cs` — Device, firmware version and storage health report from standard WMI classes.
- `src/SurfaceToolbox.Core/Hardware/PowerReportGenerator.cs` — Runs `powercfg /batteryreport` and `powercfg /sleepstudy`.
- `src/SurfaceToolbox.Core/Models/TelemetryHistory.cs` — One-hour in-memory ring buffer of readings (every fan's speed), downsampling for charts, CSV writer with one column per fan.
- `src/SurfaceToolbox.UI/` — WPF app, configured with `requireAdministrator` in `app.manifest`. `MainWindow.xaml` is the shell (header, sidebar, status bar); each page is a `UserControl` under `Views/` with its view model under `ViewModels/`. `ViewModels/FanPresentation.cs` turns the probed fans into what the Thermal & Power page shows (titles, slider range and stops, texts); it touches no hardware, so `test_toolbox.ps1` checks it directly. `Controls/LineChart.cs` draws the history charts, with an optional second series. `Services/ShellLauncher.cs` opens files and links through the desktop shell so they do not inherit administrator rights; `Services/AutostartService.cs` manages the sign-in task. `Tray/TrayIconManager.cs` is the tray icon and menu.
- `scripts/sam_fan_reset.ps1` — Probes `CID 0x03` and SMF `0x6F`/`0x72` and clears the SAM fan floor plus the matching ceiling (`CID 0x0C` or `CID 0x15`) on every fan reported (none on a fanless device; fan 1 only if `CID 0x03` cannot be read); used by `build.ps1` and `restore_stock_settings.ps1`. Written for C# 5, so Windows PowerShell 5.1 can compile it as well as PowerShell 7.
- `scripts/test_device_matrix.ps1` — Drives the Core library through a fake SAM/SMF transport that answers as each kind of Surface would (Surface Pro 9 byte trace, two fans, sones, fanless, no SAM or SMF, two batteries).

---

## Researched and Not Implemented

- **Battery charge limit (stop at 80%).** No interface for it was found on the Surface Pro 9: nothing in the registry, the power plan, or `root\WMI`, and the Linux `surface_battery` driver, which speaks the same SAM battery protocol, has no charge-limit command either (it reads status and sets only a low-battery trip point). Microsoft documents automatic Smart Charging and a 50% Battery Limit Mode in UEFI for this model; a user-selectable 80% is described for the Surface app on some devices and firmware. Adding it here would mean reverse-engineering the Surface app's own channel on a device that offers the option.
- **Surface Pen battery level.** Windows exposes a Bluetooth device's battery through a PnP property, but no device on the test Surface reported one and no pen was paired, so nothing could be verified.
- **A separate target for each fan.** On a device with two fans the app sends every fan the same RPM target (within the range all of them accept) and shows each fan's speed. Every SAM fan command carries the fan instance, so separate targets are possible at the protocol level, but no two-fan Surface was available to see how the firmware handles fans asked for different speeds.

---

## Build, Run & Verification

### Download (GitHub Releases)

Pre-built portable archives (requiring no `.NET 8` runtime installation) are published on [GitHub Releases](https://github.com/mkroshana/surface-toolbox/releases):

- **Intel / AMD64 Surfaces (`SurfaceToolbox-<tag>-win-x64.zip`)** — Surface Pro 8/9/10/11 (Intel), Laptop, Laptop Studio, Book, Go.
- **ARM64 / Snapdragon Surfaces (`SurfaceToolbox-<tag>-win-arm64.zip`)** — Surface Pro X, Pro 11 (Snapdragon), Laptop 7 (Snapdragon).
- **Checksums (`SHA256SUMS.txt`)** — SHA-256 hashes for verifying downloaded archives (`Get-FileHash <zip> -Algorithm SHA256`).

Extract the ZIP, run **`SurfaceToolbox.exe`**, and accept the Administrator UAC prompt (required for direct SAM hardware access). Alpha/pre-release binaries are **unsigned**, so Windows Defender SmartScreen may prompt on first run; each archive bundles `scripts\restore_stock_settings.ps1` and `scripts\sam_fan_reset.ps1` to restore OEM defaults at any time.

### Prerequisites

- **.NET 8 SDK.** `build.ps1` uses the first `dotnet` that has an SDK installed: the user-local one (`%LOCALAPPDATA%\Microsoft\dotnet`), then `%ProgramFiles%\dotnet`, then the one on the `PATH`. A `dotnet` with runtimes only is skipped, and the script stops with a clear message when none has an SDK.
- **ARM64 Surfaces (Snapdragon):** install the **Arm64** .NET 8 SDK. The projects build as AnyCPU IL with the SDK's own native app host, so an Arm64 SDK produces a native ARM64 `SurfaceToolbox.exe` and an x64 SDK an x64 one, both at the same output path. `build.ps1` prints the Windows architecture and the SDK's runtime identifier, and warns when an x64 SDK is used on ARM64 Windows (the app then runs under x64 emulation).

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

# Run only the deterministic checks (fan calibration, ceiling plans, SAM frames, fan presentation,
# history fan columns, battery aggregation): no Surface hardware is read or changed
pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\test_toolbox.ps1 -UnitOnly

# Check the multi-device fan, capability and battery logic against simulated Surface hardware
# (nothing is sent to this device's SAM or SMF; needs no administrator rights)
pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\test_device_matrix.ps1

# Restore OEM stock power overlay and clear the SAM fan overrides on every fan (0 RPM floor, Auto)
# Note: Administrator privileges are required to reset a direct SAM fan speed override (MSHW0084)
pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\restore_stock_settings.ps1
# (or: .\build.ps1 -RestoreStock)
```
