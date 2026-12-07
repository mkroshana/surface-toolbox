using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Windows.Threading;
using SurfaceToolbox.Core.Hardware;
using SurfaceToolbox.Core.Models;

namespace SurfaceToolbox.UI.ViewModels
{
    /// <summary>One battery's own figures, shown as a card on a device with more than one battery.</summary>
    public sealed class BatteryUnitViewItem
    {
        public BatteryUnitViewItem(string title, string subtitle, string chargeText, string stateText, IReadOnlyList<InfoRow> rows)
        {
            Title = title;
            Subtitle = subtitle;
            ChargeText = chargeText;
            StateText = stateText;
            Rows = rows;
        }

        /// <summary>"Battery 1", "Battery 2", ... in the order Windows lists the batteries.</summary>
        public string Title { get; }

        /// <summary>The driver's name for the battery, or its cell type; empty when neither is reported.</summary>
        public string Subtitle { get; }

        public string ChargeText { get; }
        public string StateText { get; }
        public IReadOnlyList<InfoRow> Rows { get; }
    }

    /// <summary>
    /// Backs the Battery page. Read-only: it polls the battery driver while the page is open and
    /// formats what the driver reports. A value the driver does not report is shown as
    /// "Not reported" rather than estimated. On a device with two batteries the main figures are
    /// the combined pack, and each battery also gets its own card.
    /// </summary>
    public class BatteryViewModel : INotifyPropertyChanged, IDisposable
    {
        private const string NotReported = "Not reported";

        // Stands in for one battery's value in a joined list ("100 / —") when only that one is missing.
        private const string MissingValue = "—";

        private const int PollIntervalMs = 5000;

        private readonly SurfaceBatteryClient _client = new();
        private readonly object _timerLock = new();
        private System.Threading.Timer? _timer;
        private BatterySnapshot? _snapshot;
        private IReadOnlyList<BatteryUnitViewItem> _batteries = Array.Empty<BatteryUnitViewItem>();
        private bool _hasRead;
        private int _isReading;
        private volatile bool _disposed;

        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>Starts polling. Called when the page becomes visible.</summary>
        public void Start()
        {
            lock (_timerLock)
            {
                if (_disposed || _timer != null) return;
                _timer = new System.Threading.Timer(OnTick, null, 0, PollIntervalMs);
            }
        }

        /// <summary>Stops polling. Called when the page is hidden, so nothing is read in the background.</summary>
        public void Stop()
        {
            lock (_timerLock)
            {
                _timer?.Dispose();
                _timer = null;
            }
        }

        private void OnTick(object? state)
        {
            if (_disposed || Interlocked.CompareExchange(ref _isReading, 1, 0) != 0)
                return;

            try
            {
                BatterySnapshot? snapshot = _client.Read();
                System.Windows.Application.Current?.Dispatcher?.InvokeAsync(() =>
                {
                    if (_disposed) return;
                    Apply(snapshot);
                }, DispatcherPriority.Background);
            }
            catch
            {
                // A failed read leaves the last values on screen; the next tick tries again.
            }
            finally
            {
                Interlocked.Exchange(ref _isReading, 0);
            }
        }

        /// <summary>
        /// Shows one reading (null: no battery found). Called on the UI thread for every poll, and
        /// public so the formatting can be checked without a window or a battery.
        /// </summary>
        public void Apply(BatterySnapshot? snapshot)
        {
            _snapshot = snapshot;
            _hasRead = true;
            _batteries = BuildBatteryItems(snapshot);

            // Every display property derives from the snapshot, so refresh them all.
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }

        private IReadOnlyList<BatteryUnitSnapshot> Units => _snapshot?.Units ?? Array.Empty<BatteryUnitSnapshot>();

        /// <summary>True on a device with two batteries in place (a Surface Book with its keyboard base).</summary>
        public bool HasMultipleBatteries => Units.Count > 1;

        /// <summary>One card per battery when there is more than one; empty otherwise.</summary>
        public IReadOnlyList<BatteryUnitViewItem> Batteries => _batteries;

        public string ChargeCaption => HasMultipleBatteries ? "Combined Charge" : "Charge";
        public string CapacityTitle => HasMultipleBatteries ? "Combined Capacity" : "Capacity";
        public string CycleCountCaption => HasMultipleBatteries ? BatteryNames() : "Full Charge Cycles";
        public string VoltageCaption => HasMultipleBatteries ? BatteryNames() : "Battery Terminal";

        public string ChargePercentText => _snapshot?.ChargePercent is double percent ? $"{percent:F0}%" : NotReported;

        public string StateText
        {
            get
            {
                if (_snapshot == null)
                    return _hasRead ? "No battery found" : "Reading battery...";

                if (_snapshot.IsCharging)
                    return _snapshot.RateW is double chargeRate && chargeRate > 0 ? $"Charging at {chargeRate:F1} W" : "Charging";

                if (_snapshot.IsDischarging)
                    return _snapshot.RateW is double drain && drain < 0 ? $"On battery, drawing {-drain:F1} W" : "On battery";

                if (_snapshot.IsOnAcPower)
                    return _snapshot.ChargePercent is double percent && percent >= 99.5 ? "Plugged in, fully charged" : "Plugged in, not charging";

                return "Idle";
            }
        }

        public string TimeText
        {
            get
            {
                if (_snapshot?.IsDischarging == true && _snapshot.EstimatedRuntime is TimeSpan runtime)
                    return FormatDuration(runtime);
                if (_snapshot?.TimeToFull is TimeSpan toFull)
                    return FormatDuration(toFull);
                return NotReported;
            }
        }

        public string TimeCaption
        {
            get
            {
                if (_snapshot?.IsDischarging == true) return "Estimated Time Remaining";
                if (_snapshot?.IsCharging == true) return "Estimated Time Until Full";
                return "Time Estimate";
            }
        }

        public string HealthText => _snapshot?.HealthPercent is double health ? $"{health:F1}%" : NotReported;

        public string HealthDetailText =>
            _snapshot?.FullChargeWh is double full && _snapshot.DesignWh is double design
                ? $"{full:F2} of {design:F2} Wh design capacity"
                : "Design capacity not reported";

        /// <summary>The cycle count, or each battery's in order ("100 / 250") when there are several.</summary>
        public string CycleCountText
        {
            get
            {
                if (HasMultipleBatteries)
                    return JoinPerBattery(unit => unit.CycleCount is int cycles ? cycles.ToString() : null, string.Empty);

                return _snapshot?.CycleCount is int count ? count.ToString() : NotReported;
            }
        }

        public string PowerFlowText
        {
            get
            {
                if (_snapshot?.RateW is not double rate) return NotReported;
                if (rate > 0) return $"{rate:F1} W in";
                if (rate < 0) return $"{-rate:F1} W out";
                return "0.0 W";
            }
        }

        /// <summary>The terminal voltage, or each battery's in order ("7.60 / 7.50 V") when there are several.</summary>
        public string VoltageText
        {
            get
            {
                if (HasMultipleBatteries)
                    return JoinPerBattery(unit => unit.VoltageV is double volts ? $"{volts:F2}" : null, " V");

                return _snapshot?.VoltageV is double voltage ? $"{voltage:F2} V" : NotReported;
            }
        }

        public string RemainingText => FormatWattHours(_snapshot?.RemainingWh);
        public string FullChargeText => FormatWattHours(_snapshot?.FullChargeWh);
        public string DesignText => FormatWattHours(_snapshot?.DesignWh);

        public string CapacityLostText =>
            _snapshot?.FullChargeWh is double full && _snapshot.DesignWh is double design
                ? $"{Math.Max(0, design - full):F2} Wh"
                : NotReported;

        /// <summary>The battery temperature; with several batteries, each one in order (a dash where not reported).</summary>
        public string TemperatureText
        {
            get
            {
                if (HasMultipleBatteries)
                    return JoinPerBattery(unit => unit.TemperatureCelsius is double t ? $"{t:F1}" : null, " °C");

                return _snapshot?.TemperatureCelsius is double temperature ? $"{temperature:F1} °C" : NotReported;
            }
        }

        /// <summary>The cell type; with several batteries of different types, each one ("Lithium-ion / Lithium polymer").</summary>
        public string ChemistryText
        {
            get
            {
                string code = _snapshot?.Chemistry ?? string.Empty;
                if (!HasMultipleBatteries)
                    return DescribeChemistry(code);

                // The combined reading lists each distinct code once, separated by "/".
                List<string> names = code
                    .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(DescribeChemistry)
                    .ToList();
                return names.Count > 0 ? string.Join(" / ", names) : NotReported;
            }
        }

        public string LastUpdatedText => _snapshot != null ? $"Updated {_snapshot.Timestamp.ToLocalTime():HH:mm:ss}" : string.Empty;

        private static string DescribeChemistry(string code)
        {
            return code.ToUpperInvariant() switch
            {
                "" => NotReported,
                "LION" or "LI-I" => "Lithium-ion",
                "LIP" => "Lithium polymer",
                "NIMH" => "Nickel-metal hydride",
                "NICD" => "Nickel-cadmium",
                "PBAC" => "Lead-acid",
                _ => code
            };
        }

        // "Battery 1 / Battery 2": the caption under a figure that lists each battery's value.
        private string BatteryNames()
            => string.Join(" / ", Enumerable.Range(1, Units.Count).Select(number => $"Battery {number}"));

        // Each battery's value in order, a dash for a battery that does not report it, and
        // "Not reported" when none does.
        private string JoinPerBattery(Func<BatteryUnitSnapshot, string?> format, string unit)
        {
            List<string?> values = Units.Select(format).ToList();
            if (values.All(value => value == null))
                return NotReported;

            return string.Join(" / ", values.Select(value => value ?? MissingValue)) + unit;
        }

        private static IReadOnlyList<BatteryUnitViewItem> BuildBatteryItems(BatterySnapshot? snapshot)
        {
            if (snapshot == null || snapshot.Units.Count <= 1)
                return Array.Empty<BatteryUnitViewItem>();

            var items = new List<BatteryUnitViewItem>(snapshot.Units.Count);
            for (int i = 0; i < snapshot.Units.Count; i++)
            {
                BatteryUnitSnapshot unit = snapshot.Units[i];
                var rows = new List<InfoRow>
                {
                    new("Remaining", FormatWattHours(unit.RemainingWh)),
                    new("Full Charge", FormatWattHours(unit.FullChargeWh)),
                    new("Design", FormatWattHours(unit.DesignWh)),
                    new("Health", unit.HealthPercent is double health ? $"{health:F1}%" : NotReported),
                    new("Cycle Count", unit.CycleCount is int cycles ? cycles.ToString() : NotReported),
                    new("Voltage", unit.VoltageV is double voltage ? $"{voltage:F2} V" : NotReported)
                };

                items.Add(new BatteryUnitViewItem(
                    $"Battery {i + 1}",
                    DescribeUnit(unit),
                    unit.ChargePercent is double percent ? $"{percent:F0}%" : NotReported,
                    DescribeUnitState(unit),
                    rows));
            }

            return items;
        }

        private static string DescribeUnit(BatteryUnitSnapshot unit)
        {
            if (!string.IsNullOrWhiteSpace(unit.DeviceName))
                return unit.DeviceName;

            return string.IsNullOrWhiteSpace(unit.Chemistry) ? string.Empty : DescribeChemistry(unit.Chemistry.Trim());
        }

        private static string DescribeUnitState(BatteryUnitSnapshot unit)
        {
            if (unit.IsCharging)
                return unit.RateW is double rate && rate > 0 ? $"Charging at {rate:F1} W" : "Charging";

            if (unit.IsDischarging)
                return unit.RateW is double drain && drain < 0 ? $"Discharging at {-drain:F1} W" : "Discharging";

            if (unit.IsOnAcPower)
                return unit.ChargePercent is double percent && percent >= 99.5 ? "Fully charged" : "Not charging";

            return "Idle";
        }

        // Two decimals, so the figures line up with the milliwatt-hours Windows' own battery report shows.
        private static string FormatWattHours(double? wattHours) => wattHours is double value ? $"{value:F2} Wh" : NotReported;

        private static string FormatDuration(TimeSpan duration)
        {
            int hours = (int)duration.TotalHours;
            return hours > 0 ? $"{hours} h {duration.Minutes:00} min" : $"{duration.Minutes} min";
        }

        public void Dispose()
        {
            _disposed = true;
            Stop();
        }
    }
}
