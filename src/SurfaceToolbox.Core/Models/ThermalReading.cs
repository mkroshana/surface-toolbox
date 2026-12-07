using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;

namespace SurfaceToolbox.Core.Models
{
    public class ThermalZoneInfo : INotifyPropertyChanged
    {
        private double _temperatureCelsius;
        private double _throttleReasons;

        public string Id { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;

        public double TemperatureCelsius
        {
            get => _temperatureCelsius;
            set
            {
                if (Math.Abs(_temperatureCelsius - value) > 0.01)
                {
                    _temperatureCelsius = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(FormattedTemperature));
                }
            }
        }

        public double HighPrecisionRaw { get; set; }

        public double ThrottleReasons
        {
            get => _throttleReasons;
            set
            {
                if (Math.Abs(_throttleReasons - value) > 0.01)
                {
                    _throttleReasons = value;
                    OnPropertyChanged();
                }
            }
        }

        public string FormattedTemperature => $"{TemperatureCelsius:F1} °C";

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    /// <summary>How the measured fan speed relates to the RPM the app asked the SAM for.</summary>
    public enum FanTargetState
    {
        /// <summary>No RPM requested; the firmware's automatic curve is in charge.</summary>
        Auto,

        /// <summary>An RPM was requested recently and the fan may still be ramping.</summary>
        Settling,

        /// <summary>The fan is running at the requested RPM.</summary>
        Applied,

        /// <summary>The firmware is holding the fan faster than the requested RPM.</summary>
        HeldAboveTarget,

        /// <summary>The fan has not moved to the requested RPM; the firmware is ignoring it.</summary>
        NotApplied
    }

    /// <summary>One fan's speed in a snapshot, and how it compares with the requested RPM.</summary>
    public class FanReading
    {
        /// <summary>The SAM fan instance, 1-based.</summary>
        public byte Instance { get; set; }

        public int Rpm { get; set; }

        /// <summary>True when read from the fan's tachometer through the SAM; false when it came from SMF telemetry.</summary>
        public bool IsDirectSam { get; set; }

        public int TargetRpm { get; set; }
        public FanTargetState TargetState { get; set; }
    }

    public class SystemThermalSnapshot
    {
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
        public List<ThermalZoneInfo> Zones { get; set; } = new();
        public double PeakTemperatureCelsius { get; set; }
        public double AverageTemperatureCelsius { get; set; }
        public double CpuPerformancePercent { get; set; }
        public double CpuFrequencyMhz { get; set; }
        public bool IsPluggedIn { get; set; }
        public int BatteryPercentage { get; set; }

        /// <summary>Fan 1's speed (0 if fan 1 could not be read).</summary>
        public int FanRpm { get; set; }

        public int TargetFanRpm { get; set; }

        /// <summary>The least favourable target state across the fans that were read.</summary>
        public FanTargetState FanTargetState { get; set; }

        public int SmfFanProfile { get; set; } = 2;
        public double Pl1Watts { get; set; }
        public double Pl2Watts { get; set; }

        /// <summary>False when SMF reported no power limits (PL1/PL2 are then 0).</summary>
        public bool HasPowerLimits { get; set; }

        public bool IsDirectSamAvailable { get; set; }
        public bool IsSmfAvailable { get; set; }

        /// <summary>Every fan that could be read, in instance order.</summary>
        public List<FanReading> Fans { get; set; } = new();

        /// <summary>How many fans the device has (0 on a fanless device).</summary>
        public int FanCount { get; set; }

        /// <summary>
        /// Every fan's speed in 0-based instance order (index 0 = fan 1); -1 marks a fan slot that
        /// could not be read in this snapshot.
        /// </summary>
        public IReadOnlyList<int> FanRpms
        {
            get
            {
                if (Fans == null || Fans.Count == 0)
                    return FanCount > 0 ? new[] { FanRpm } : Array.Empty<int>();

                int slots = FanCount;
                foreach (FanReading fan in Fans)
                {
                    if (fan.Instance > slots)
                        slots = fan.Instance;
                }
                if (slots <= 0)
                    return Array.Empty<int>();

                int[] rpms = new int[slots];
                Array.Fill(rpms, -1);
                foreach (FanReading fan in Fans)
                {
                    if (fan.Instance >= 1 && fan.Instance <= slots)
                        rpms[fan.Instance - 1] = fan.Rpm;
                }
                return rpms;
            }
        }
    }
}
