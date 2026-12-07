using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using SurfaceToolbox.Core.Models;

namespace SurfaceToolbox.Core.Hardware
{
    /// <summary>
    /// Reads the battery through the standard Windows battery driver interface
    /// (IOCTL_BATTERY_QUERY_*). This is read-only and needs no Surface-specific driver.
    /// It is used instead of the root\WMI battery classes because BatteryStaticData, the only
    /// WMI source of design capacity, fails with "Generic failure" on the Surface Pro 9.
    /// Every battery device is read, so a second battery (a Surface Book's keyboard base) is
    /// included and combined with the first.
    /// </summary>
    public sealed class SurfaceBatteryClient
    {
        private static readonly Guid GUID_DEVICE_BATTERY = new("72631e54-78a4-11d0-bcf7-00aa00b7b32a");

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;

        private const uint IOCTL_BATTERY_QUERY_TAG = 0x00294040;
        private const uint IOCTL_BATTERY_QUERY_INFORMATION = 0x00294044;
        private const uint IOCTL_BATTERY_QUERY_STATUS = 0x0029404C;

        // BATTERY_QUERY_INFORMATION_LEVEL
        private const int BatteryInformation = 0;
        private const int BatteryTemperature = 2;
        private const int BatteryEstimatedTime = 3;
        private const int BatteryDeviceName = 4;

        // BATTERY_STATUS.PowerState
        private const uint BATTERY_POWER_ON_LINE = 0x1;
        private const uint BATTERY_DISCHARGING = 0x2;
        private const uint BATTERY_CHARGING = 0x4;

        private const uint BATTERY_CAPACITY_RELATIVE = 0x40000000;
        private const uint BATTERY_UNKNOWN = 0xFFFFFFFF;
        private const int BATTERY_UNKNOWN_RATE = unchecked((int)0x80000000);

        private const int DeviceNameBufferBytes = 512;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
            uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode, byte[] lpInBuffer, uint nInBufferSize,
            [Out] byte[] lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        /// <summary>
        /// Takes one reading of every battery, combined. Returns null when no battery device can be
        /// opened or none has a battery in place.
        /// </summary>
        public BatterySnapshot? Read()
        {
            IReadOnlyList<BatteryUnitSnapshot> units = ReadUnits(out int detectedSlotCount);
            NativePower.SYSTEM_POWER_STATUS? system = NativePower.GetSystemPowerStatus(out var status)
                ? status
                : null;
            return Aggregate(units, detectedSlotCount, system);
        }

        /// <summary>Reads each battery on its own. Empty when there is none.</summary>
        public IReadOnlyList<BatteryUnitSnapshot> ReadUnits() => ReadUnits(out _);

        /// <summary>
        /// Reads each battery on its own. <paramref name="detectedSlotCount"/> is how many battery
        /// devices Windows lists, including any without a battery in place.
        /// </summary>
        public IReadOnlyList<BatteryUnitSnapshot> ReadUnits(out int detectedSlotCount)
        {
            string[] paths = DeviceInterfaceEnumerator.GetPresentInterfaces(GUID_DEVICE_BATTERY);
            detectedSlotCount = paths.Length;

            var units = new List<BatteryUnitSnapshot>(paths.Length);
            for (int i = 0; i < paths.Length; i++)
            {
                BatteryUnitSnapshot? unit = ReadUnit(paths[i], i);
                if (unit != null)
                    units.Add(unit);
            }

            return units;
        }

        public static BatterySnapshot? Aggregate(IReadOnlyList<BatteryUnitSnapshot> units)
            => Aggregate(units, units?.Count ?? 0, null);

        /// <summary>
        /// Combines per-battery readings into one. A single battery is passed through unchanged.
        /// With several, energy values are summed (unknown if any battery's is unknown), and so
        /// is the power flow; the charge state follows the net flow when the batteries disagree.
        /// </summary>
        public static BatterySnapshot? Aggregate(IReadOnlyList<BatteryUnitSnapshot> units, int detectedSlots, NativePower.SYSTEM_POWER_STATUS? system = null)
        {
            if (units == null || units.Count == 0)
                return null;

            BatteryUnitSnapshot[] all = units.ToArray();
            int? systemChargePercent = system is NativePower.SYSTEM_POWER_STATUS power && power.BatteryLifePercent <= 100
                ? power.BatteryLifePercent
                : null;

            if (all.Length == 1)
            {
                BatteryUnitSnapshot only = all[0];
                return new BatterySnapshot
                {
                    IsOnAcPower = only.IsOnAcPower,
                    IsCharging = only.IsCharging,
                    IsDischarging = only.IsDischarging,
                    RemainingWh = only.RemainingWh,
                    FullChargeWh = only.FullChargeWh,
                    DesignWh = only.DesignWh,
                    CycleCount = only.CycleCount,
                    VoltageV = only.VoltageV,
                    RateW = only.RateW,
                    TemperatureCelsius = only.TemperatureCelsius,
                    EstimatedRuntime = only.EstimatedRuntime,
                    Chemistry = only.Chemistry,
                    Units = all,
                    DetectedSlotCount = detectedSlots,
                    SystemChargePercent = systemChargePercent
                };
            }

            // An idle battery that reports no rate adds nothing; one that is charging or
            // discharging without a rate makes the total unknown.
            double? rate = 0.0;
            foreach (BatteryUnitSnapshot unit in all)
            {
                if (unit.RateW is double unitRate)
                {
                    rate += unitRate;
                }
                else if (unit.IsCharging || unit.IsDischarging)
                {
                    rate = null;
                    break;
                }
            }

            bool onAc = all.Any(u => u.IsOnAcPower);
            bool charging = all.Any(u => u.IsCharging);
            bool discharging = all.Any(u => u.IsDischarging);
            if (charging && discharging)
            {
                // One battery charging the other: the pack as a whole goes the way the net flow does.
                bool netCharging = rate is double net && net != 0 ? net > 0 : onAc;
                charging = netCharging;
                discharging = !netCharging;
            }

            return new BatterySnapshot
            {
                IsOnAcPower = onAc,
                IsCharging = charging,
                IsDischarging = discharging,
                RemainingWh = SumOrNull(all, u => u.RemainingWh),
                FullChargeWh = SumOrNull(all, u => u.FullChargeWh),
                DesignWh = SumOrNull(all, u => u.DesignWh),
                CycleCount = all.Max(u => u.CycleCount),
                VoltageV = all[0].VoltageV,
                RateW = rate,
                TemperatureCelsius = all.Max(u => u.TemperatureCelsius),
                EstimatedRuntime = discharging && system is NativePower.SYSTEM_POWER_STATUS status && status.BatteryLifeTime > 0
                    ? TimeSpan.FromSeconds(status.BatteryLifeTime)
                    : null,
                Chemistry = string.Join("/", all
                    .Select(u => u.Chemistry?.Trim() ?? string.Empty)
                    .Where(c => c.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)),
                Units = all,
                DetectedSlotCount = detectedSlots,
                SystemChargePercent = systemChargePercent
            };
        }

        private static double? SumOrNull(IEnumerable<BatteryUnitSnapshot> units, Func<BatteryUnitSnapshot, double?> value)
        {
            double total = 0;
            foreach (BatteryUnitSnapshot unit in units)
            {
                if (value(unit) is not double part)
                    return null;
                total += part;
            }
            return total;
        }

        // Null when this device has no battery in place (a detached base) or cannot be read.
        private static BatteryUnitSnapshot? ReadUnit(string path, int index)
        {
            IntPtr handle = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
                return null;

            try
            {
                // The tag identifies the battery currently in the slot; every other query needs it.
                byte[] wait = BitConverter.GetBytes(0u);
                byte[] tagBuffer = new byte[4];
                if (!DeviceIoControl(handle, IOCTL_BATTERY_QUERY_TAG, wait, (uint)wait.Length, tagBuffer, (uint)tagBuffer.Length, out _, IntPtr.Zero))
                    return null;

                uint tag = BitConverter.ToUInt32(tagBuffer, 0);
                if (tag == 0)
                    return null;

                var unit = new BatteryUnitSnapshot { Index = index, DevicePath = path };
                bool relativeCapacity = false;

                // BATTERY_INFORMATION: Capabilities(4) Technology(1) Reserved(3) Chemistry(4)
                // DesignedCapacity(4) FullChargedCapacity(4) DefaultAlert1(4) DefaultAlert2(4) CriticalBias(4) CycleCount(4)
                byte[] info = new byte[36];
                if (QueryInformation(handle, tag, BatteryInformation, info) >= 36)
                {
                    relativeCapacity = (BitConverter.ToUInt32(info, 0) & BATTERY_CAPACITY_RELATIVE) != 0;
                    unit.IsRelativeCapacity = relativeCapacity;
                    unit.Chemistry = Encoding.ASCII.GetString(info, 8, 4).TrimEnd('\0', ' ');

                    uint fullCharged = BitConverter.ToUInt32(info, 16);
                    if (fullCharged != BATTERY_UNKNOWN)
                        unit.RawFullChargedCapacity = fullCharged;

                    if (!relativeCapacity)
                    {
                        unit.DesignWh = ToWattHours(BitConverter.ToUInt32(info, 12));
                        unit.FullChargeWh = ToWattHours(fullCharged);
                    }

                    uint cycles = BitConverter.ToUInt32(info, 32);
                    if (cycles != 0 && cycles != BATTERY_UNKNOWN)
                        unit.CycleCount = (int)cycles;
                }

                // BATTERY_WAIT_STATUS in (tag, then zeros = answer immediately); BATTERY_STATUS out:
                // PowerState(4) Capacity(4) Voltage(4) Rate(4, signed)
                byte[] waitStatus = new byte[20];
                BitConverter.GetBytes(tag).CopyTo(waitStatus, 0);
                byte[] status = new byte[16];
                if (DeviceIoControl(handle, IOCTL_BATTERY_QUERY_STATUS, waitStatus, (uint)waitStatus.Length, status, (uint)status.Length, out uint statusBytes, IntPtr.Zero) && statusBytes >= 16)
                {
                    uint powerState = BitConverter.ToUInt32(status, 0);
                    unit.IsOnAcPower = (powerState & BATTERY_POWER_ON_LINE) != 0;
                    unit.IsCharging = (powerState & BATTERY_CHARGING) != 0;
                    unit.IsDischarging = (powerState & BATTERY_DISCHARGING) != 0;

                    uint capacity = BitConverter.ToUInt32(status, 4);
                    if (capacity != BATTERY_UNKNOWN)
                        unit.RawCapacity = capacity;

                    if (!relativeCapacity)
                        unit.RemainingWh = ToWattHours(capacity);

                    uint voltage = BitConverter.ToUInt32(status, 8);
                    if (voltage != BATTERY_UNKNOWN)
                        unit.VoltageV = voltage / 1000.0;

                    int rate = BitConverter.ToInt32(status, 12);
                    if (rate != BATTERY_UNKNOWN_RATE && !relativeCapacity)
                        unit.RateW = rate / 1000.0;
                }

                // Temperature is in tenths of a kelvin; many batteries, this one included, do not report it.
                byte[] temperature = new byte[4];
                if (QueryInformation(handle, tag, BatteryTemperature, temperature) >= 4)
                {
                    uint tenthsKelvin = BitConverter.ToUInt32(temperature, 0);
                    if (tenthsKelvin != 0 && tenthsKelvin != BATTERY_UNKNOWN)
                        unit.TemperatureCelsius = Math.Round(tenthsKelvin / 10.0 - 273.15, 1);
                }

                // Seconds of runtime at the present drain; only meaningful while discharging.
                byte[] time = new byte[4];
                if (unit.IsDischarging && QueryInformation(handle, tag, BatteryEstimatedTime, time) >= 4)
                {
                    uint seconds = BitConverter.ToUInt32(time, 0);
                    if (seconds != 0 && seconds != BATTERY_UNKNOWN)
                        unit.EstimatedRuntime = TimeSpan.FromSeconds(seconds);
                }

                // The driver's name for the battery, a UTF-16 string. Serial numbers are not read.
                byte[] name = new byte[DeviceNameBufferBytes];
                uint nameBytes = QueryInformation(handle, tag, BatteryDeviceName, name);
                if (nameBytes >= 2)
                {
                    string text = Encoding.Unicode.GetString(name, 0, (int)Math.Min(nameBytes, (uint)name.Length) & ~1);
                    int terminator = text.IndexOf('\0');
                    unit.DeviceName = (terminator >= 0 ? text[..terminator] : text).Trim();
                }

                return unit;
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        // Returns the number of bytes the driver wrote, or 0 if this information level is not supported.
        private static uint QueryInformation(IntPtr handle, uint tag, int level, byte[] output)
        {
            // BATTERY_QUERY_INFORMATION: BatteryTag(4) InformationLevel(4) AtRate(4)
            byte[] query = new byte[12];
            BitConverter.GetBytes(tag).CopyTo(query, 0);
            BitConverter.GetBytes(level).CopyTo(query, 4);

            return DeviceIoControl(handle, IOCTL_BATTERY_QUERY_INFORMATION, query, (uint)query.Length, output, (uint)output.Length, out uint written, IntPtr.Zero)
                ? written
                : 0;
        }

        private static double? ToWattHours(uint milliwattHours)
        {
            return milliwattHours == BATTERY_UNKNOWN ? null : milliwattHours / 1000.0;
        }
    }
}
