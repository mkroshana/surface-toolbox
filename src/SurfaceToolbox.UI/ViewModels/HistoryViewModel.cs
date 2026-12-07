using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows.Input;
using SurfaceToolbox.Core.Models;

namespace SurfaceToolbox.UI.ViewModels
{
    /// <summary>
    /// Backs the History page. Readings are recorded the whole time the app runs (up to an hour,
    /// in memory only); the charts are rebuilt only while the page is on screen.
    /// </summary>
    public class HistoryViewModel : INotifyPropertyChanged
    {
        // Enough points for a smooth line at the page's width without drawing one per reading.
        private const int MaxChartPoints = 400;

        private readonly TelemetryHistory _history = new();
        private int _windowMinutes = 5;
        private int _fanCount = 1;
        private bool _isVisible;
        private IReadOnlyList<double> _temperatureValues = Array.Empty<double>();
        private IReadOnlyList<double> _fanValues = Array.Empty<double>();
        private IReadOnlyList<double> _fan2Values = Array.Empty<double>();
        private IReadOnlyList<double> _cpuValues = Array.Empty<double>();
        private string _temperatureStats = string.Empty;
        private string _fanStats = string.Empty;
        private string _cpuStats = string.Empty;
        private string _coverageText = "No readings yet";
        private string _exportStatus = string.Empty;

        public event PropertyChangedEventHandler? PropertyChanged;

        public HistoryViewModel()
        {
            ExportCsvCommand = new RelayCommand(_ => ExportWithDialog());
        }

        public ICommand ExportCsvCommand { get; }

        public IReadOnlyList<double> TemperatureValues { get => _temperatureValues; private set { _temperatureValues = value; Raise(nameof(TemperatureValues)); } }
        public IReadOnlyList<double> FanValues { get => _fanValues; private set { _fanValues = value; Raise(nameof(FanValues)); } }

        /// <summary>Fan 2's series on a device with two or more fans; empty otherwise.</summary>
        public IReadOnlyList<double> Fan2Values { get => _fan2Values; private set { _fan2Values = value; Raise(nameof(Fan2Values)); } }

        public IReadOnlyList<double> CpuValues { get => _cpuValues; private set { _cpuValues = value; Raise(nameof(CpuValues)); } }

        /// <summary>False on a device without a fan, which hides the fan chart.</summary>
        public bool ShowFanChart => _fanCount > 0;

        /// <summary>True on a device with two or more fans: fan 2 is drawn on the fan chart as well.</summary>
        public bool IsMultiFan => _fanCount > 1;

        /// <summary>
        /// Sets how many fans the device has. 0 hides the fan chart and leaves the CSV's fan_rpm
        /// column empty; 1 (the default) is the single-fan page and CSV; 2 or more add fan 2 to the
        /// chart and fan2_rpm onwards to the CSV.
        /// </summary>
        public void Configure(int fanCount)
        {
            int count = Math.Max(0, fanCount);
            _history.FanCount = count;
            if (count == _fanCount) return;

            _fanCount = count;
            Raise(nameof(ShowFanChart));
            Raise(nameof(IsMultiFan));
            if (!IsMultiFan) Fan2Values = Array.Empty<double>();
            if (_isVisible) Refresh();
        }

        public string TemperatureStats { get => _temperatureStats; private set { _temperatureStats = value; Raise(nameof(TemperatureStats)); } }
        public string FanStats { get => _fanStats; private set { _fanStats = value; Raise(nameof(FanStats)); } }
        public string CpuStats { get => _cpuStats; private set { _cpuStats = value; Raise(nameof(CpuStats)); } }

        /// <summary>How much of the chosen window actually has readings behind it.</summary>
        public string CoverageText { get => _coverageText; private set { _coverageText = value; Raise(nameof(CoverageText)); } }

        public string ExportStatus { get => _exportStatus; private set { _exportStatus = value; Raise(nameof(ExportStatus)); } }

        public bool IsWindow5 { get => _windowMinutes == 5; set { if (value) SetWindow(5); } }
        public bool IsWindow15 { get => _windowMinutes == 15; set { if (value) SetWindow(15); } }
        public bool IsWindow60 { get => _windowMinutes == 60; set { if (value) SetWindow(60); } }

        private void SetWindow(int minutes)
        {
            if (_windowMinutes == minutes) return;
            _windowMinutes = minutes;
            Raise(nameof(IsWindow5));
            Raise(nameof(IsWindow15));
            Raise(nameof(IsWindow60));
            Refresh();
        }

        /// <summary>Records one reading. Called on the UI thread for every monitor snapshot.</summary>
        public void Record(SystemThermalSnapshot snapshot)
        {
            _history.Add(snapshot);
            if (_isVisible) Refresh();
        }

        /// <summary>Called when the page is shown or hidden; the charts are only rebuilt while it is shown.</summary>
        public void SetVisible(bool isVisible)
        {
            _isVisible = isVisible;
            if (isVisible) Refresh();
        }

        private void Refresh()
        {
            TelemetrySample[] samples = _history.Snapshot(TimeSpan.FromMinutes(_windowMinutes));
            if (samples.Length == 0)
            {
                TemperatureValues = Array.Empty<double>();
                FanValues = Array.Empty<double>();
                Fan2Values = Array.Empty<double>();
                CpuValues = Array.Empty<double>();
                TemperatureStats = FanStats = CpuStats = string.Empty;
                CoverageText = "No readings yet";
                return;
            }

            double[] temperature = samples.Select(s => s.PeakTempC).ToArray();
            double[] fan = samples
                .Select(s => s.FanRpms != null && s.FanRpms.Count > 0
                    ? (s.FanRpms[0] >= 0 ? (double)s.FanRpms[0] : 0.0)
                    : (double)s.FanRpm)
                .ToArray();
            double[] cpu = samples.Select(s => s.CpuLoadPercent).ToArray();

            TemperatureValues = TelemetryHistory.Downsample(temperature, MaxChartPoints);
            FanValues = TelemetryHistory.Downsample(fan, MaxChartPoints);
            CpuValues = TelemetryHistory.Downsample(cpu, MaxChartPoints);

            TemperatureStats = $"Now {temperature[^1]:F1} °C   Low {temperature.Min():F1}   High {temperature.Max():F1}";
            CpuStats = $"Now {cpu[^1]:F0}%   Low {cpu.Min():F0}   High {cpu.Max():F0}";

            if (IsMultiFan)
            {
                // A reading without fan 2 (or the -1 that marks a missed read) counts as 0, so the
                // chart's axis never goes below zero.
                double[] fan2 = samples
                    .Select(s => s.FanRpms != null && s.FanRpms.Count > 1 && s.FanRpms[1] >= 0 ? (double)s.FanRpms[1] : 0.0)
                    .ToArray();
                Fan2Values = TelemetryHistory.Downsample(fan2, MaxChartPoints);
                FanStats = $"Fan 1 Now {fan[^1]:F0}   Fan 2 Now {fan2[^1]:F0} RPM   High {Math.Max(fan.Max(), fan2.Max()):F0}";
            }
            else
            {
                Fan2Values = Array.Empty<double>();
                FanStats = $"Now {fan[^1]:F0} RPM   Low {fan.Min():F0}   High {fan.Max():F0}";
            }

            TimeSpan covered = samples[^1].TimestampUtc - samples[0].TimestampUtc;
            CoverageText = $"{FormatSpan(covered)} recorded of the last {_windowMinutes} min, {samples.Length} readings";
        }

        private static string FormatSpan(TimeSpan span)
        {
            return span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes} min {span.Seconds:00} s" : $"{span.Seconds} s";
        }

        private void ExportWithDialog()
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Export Readings",
                Filter = "CSV file (*.csv)|*.csv",
                FileName = $"surface-readings-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
                AddExtension = true,
                DefaultExt = ".csv"
            };

            if (dialog.ShowDialog() == true)
            {
                ExportCsv(dialog.FileName);
            }
        }

        /// <summary>Writes every recorded reading (the full hour, not just the chosen window) to a CSV file.</summary>
        public bool ExportCsv(string path)
        {
            try
            {
                using var writer = new StreamWriter(path, false);
                int count = _history.WriteCsv(writer);
                ExportStatus = $"Exported {count} readings to {path}";
                return true;
            }
            catch (Exception ex)
            {
                ExportStatus = $"Could not export: {ex.Message}";
                return false;
            }
        }

        private void Raise(string propertyName) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
