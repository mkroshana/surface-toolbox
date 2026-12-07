using System;

namespace SurfaceToolbox.Core.Models
{
    /// <summary>
    /// One reading of one battery, as reported by its Windows battery driver. Devices with a
    /// second battery (a Surface Book's keyboard base) report one of these per battery. A null
    /// value means the driver did not report it; nothing here is estimated or filled in.
    /// </summary>
    public class BatteryUnitSnapshot
    {
        /// <summary>Position of this battery's device among the battery devices Windows lists (0-based).</summary>
        public int Index { get; set; }

        /// <summary>The battery device's interface path.</summary>
        public string DevicePath { get; set; } = string.Empty;

        /// <summary>The name the driver gives the battery (no serial number).</summary>
        public string DeviceName { get; set; } = string.Empty;

        /// <summary>
        /// True when the driver reports capacity in relative units rather than milliwatt-hours,
        /// in which case the watt-hour values are not reported.
        /// </summary>
        public bool IsRelativeCapacity { get; set; }

        public bool IsOnAcPower { get; set; }
        public bool IsCharging { get; set; }
        public bool IsDischarging { get; set; }

        /// <summary>Energy currently stored, in watt-hours.</summary>
        public double? RemainingWh { get; set; }

        /// <summary>Energy the battery holds when full today, in watt-hours.</summary>
        public double? FullChargeWh { get; set; }

        /// <summary>Energy the battery held when new, in watt-hours.</summary>
        public double? DesignWh { get; set; }

        public int? CycleCount { get; set; }
        public double? VoltageV { get; set; }

        /// <summary>Power flowing in (positive, charging) or out (negative, discharging), in watts.</summary>
        public double? RateW { get; set; }

        public double? TemperatureCelsius { get; set; }

        /// <summary>The driver's own estimate of time left on battery; only reported while discharging.</summary>
        public TimeSpan? EstimatedRuntime { get; set; }

        public string Chemistry { get; set; } = string.Empty;

        /// <summary>BATTERY_STATUS.Capacity as the driver reported it (mWh, or relative units).</summary>
        public uint? RawCapacity { get; set; }

        /// <summary>BATTERY_INFORMATION.FullChargedCapacity as the driver reported it (mWh, or relative units).</summary>
        public uint? RawFullChargedCapacity { get; set; }

        /// <summary>
        /// Charge level as a share of full charge. Taken from the raw capacity figures, which share
        /// a unit even when it is relative, so it is known for every battery that reports them.
        /// </summary>
        public double? ChargePercent
        {
            get
            {
                if (RawCapacity is uint capacity && RawFullChargedCapacity is uint full && full > 0)
                    return Math.Clamp(capacity / (double)full * 100.0, 0, 100);

                return RemainingWh is double remaining && FullChargeWh is double fullWh && fullWh > 0
                    ? Math.Clamp(remaining / fullWh * 100.0, 0, 100)
                    : null;
            }
        }

        /// <summary>Full-charge capacity as a share of design capacity.</summary>
        public double? HealthPercent =>
            FullChargeWh is double full && DesignWh is double design && design > 0
                ? full / design * 100.0
                : null;
    }
}
