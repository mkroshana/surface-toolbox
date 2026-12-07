using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;
using SurfaceToolbox.Core.Hardware;
using SurfaceToolbox.Core.Models;
using SurfaceToolbox.Core.Profiles;

namespace SurfaceToolbox.UI.ViewModels
{
    public class MainViewModel : INotifyPropertyChanged, IDisposable
    {
        // Everything that follows from the fan presentation, raised together when it is rebuilt.
        private static readonly string[] FanPresentationProperties =
        {
            nameof(FanCount), nameof(HasFan), nameof(IsMultiFan), nameof(IsSingleFanLayout),
            nameof(IsFanControlAvailable), nameof(IsFanControlUnavailable), nameof(FanCardTitle),
            nameof(FanRpmSummary), nameof(CurrentFanRpmFormatted), nameof(FanStateSubtitle),
            nameof(FanSliderMaximumRpm), nameof(FanSliderTicks), nameof(FanRangeText), nameof(FanRangeToolTip),
            nameof(ManualSliderCeilingText), nameof(FanControlUnavailableText), nameof(PowerModeHintText),
            nameof(StockResetDescription), nameof(HardwareModeBadgeText)
        };

        private readonly SurfacePowerManager _powerManager;
        private readonly SurfaceThermalMonitor _thermalMonitor;
        private readonly ProfileManager _profileManager;
        private readonly SurfaceDeviceInfo _deviceInfo;

        private double _currentPeakTemp = 36.5;
        private double _currentAvgTemp = 35.8;
        private double _cpuFrequency = 2200;
        private double _cpuPerformance = 15;
        private int _currentFanRpm;
        private int _targetFanRpm;
        private int _manualSliderRpm;
        private int _smfFanProfile = 2;
        private FanTargetState _fanTargetState;

        // 0 (shown as N/A) until SMF reports power limits; not every Surface does.
        private double _pl1Watts;
        private double _pl2Watts;
        private bool _hasPowerLimits;

        private bool _isDirectSamAvailable;
        private bool _isSmfAvailable;
        private bool _isFanControlAvailable;
        private SamFanCapabilities _capabilities;
        private FanPresentation _presentation;
        private int _maxObservedFanCount;
        private System.Windows.Media.DoubleCollection _fanSliderTicks;
        private IReadOnlyList<int> _latestFanRpms = Array.Empty<int>();
        private string _powerSourceText = "Detecting...";
        private string _statusMessage;
        private CoolingProfile _activeProfile;
        private PowerSource _sourceInUse;
        private PowerSource _editingSource;
        private bool _isStockRestored;
        private volatile bool _disposed;

        public event PropertyChangedEventHandler? PropertyChanged;

        public MainViewModel(SurfaceDeviceInfo? deviceInfo = null)
        {
            Zones = new ObservableCollection<ThermalZoneInfo>();
            Fans = new ObservableCollection<FanDisplayItem>();

            _powerManager = new SurfacePowerManager();
            _profileManager = new ProfileManager(_powerManager);
            _deviceInfo = deviceInfo ?? SurfaceDeviceDetector.Detect();

            _sourceInUse = _powerManager.CurrentPowerSource;
            _editingSource = _sourceInUse;
            _activeProfile = _profileManager.ActiveProfile;
            _isDirectSamAvailable = _powerManager.IsDirectSamAvailable;
            _isSmfAvailable = _powerManager.SamClient.IsSmfTelemetryAvailable;
            _targetFanRpm = _powerManager.ActiveTargetRpm;

            // Read cached capabilities without blocking the UI thread; the monitor's first background
            // tick (at 50 ms) performs the hardware SAM probe and refreshes the UI once ready.
            _capabilities = _powerManager.CachedFanCapabilities;
            _isFanControlAvailable = _powerManager.CachedCanControlFan;
            _maxObservedFanCount = _capabilities.FanCount;
            _presentation = FanPresentation.From(_capabilities, _isFanControlAvailable, _maxObservedFanCount);
            _fanSliderTicks = BuildSliderTicks(_presentation);
            SyncFanItems();
            History.Configure(_presentation.FanCount);

            // Read once now as well, so the first frame shows real limits (or N/A), not placeholders.
            if (_powerManager.SamClient.TryReadPowerLimits(out double pl1, out double pl2))
            {
                _pl1Watts = pl1;
                _pl2Watts = pl2;
                _hasPowerLimits = true;
            }

            _statusMessage = _capabilities.ProbeState == CapabilityProbeState.NotProbed && _isDirectSamAvailable
                ? "Direct SAM Hardware Fan Control Active"
                : DescribeControlMode();

            SelectQuietCommand = new RelayCommand(_ => SetProfile(CoolingProfileType.Quiet, _editingSource));
            SelectBalancedCommand = new RelayCommand(_ => SetProfile(CoolingProfileType.Balanced, _editingSource));
            SelectBetterPerformanceCommand = new RelayCommand(_ => SetProfile(CoolingProfileType.BetterPerformance, _editingSource));
            SelectBestPerformanceCommand = new RelayCommand(_ => SetProfile(CoolingProfileType.BestPerformance, _editingSource));
            ApplyManualRpmCommand = new RelayCommand(_ => ApplyManualRpm());
            ResetFanOnlyCommand = new RelayCommand(_ => ResetFanOnly());
            RestoreStockCommand = new RelayCommand(_ => RestoreStock());
            OpenGitHubCommand = new RelayCommand(_ => OpenExternalLink("https://github.com/mkroshana"));
            OpenEmailCommand = new RelayCommand(_ => OpenExternalLink("mailto:mkroshana@gmail.com"));

            _profileManager.ActiveProfileChanged += OnProfileChanged;
            _thermalMonitor = new SurfaceThermalMonitor(_powerManager, 1000, _deviceInfo);
            _thermalMonitor.SnapshotUpdated += OnSnapshotUpdated;
        }

        public string DeviceName => string.IsNullOrWhiteSpace(_deviceInfo.Model) ? "Surface" : _deviceInfo.Model;
        public string ProcessorName => string.IsNullOrWhiteSpace(_deviceInfo.ProcessorName) ? string.Empty : _deviceInfo.ProcessorName;

        public double CurrentPeakTemp
        {
            get => _currentPeakTemp;
            set { if (SetField(ref _currentPeakTemp, value)) OnPropertyChanged(nameof(CurrentPeakTempFormatted)); }
        }

        public string CurrentPeakTempFormatted => $"{_currentPeakTemp:F1} °C";

        public double CurrentAvgTemp
        {
            get => _currentAvgTemp;
            set { if (SetField(ref _currentAvgTemp, value)) OnPropertyChanged(nameof(CurrentAvgTempFormatted)); }
        }

        public string CurrentAvgTempFormatted => $"{_currentAvgTemp:F1} °C";

        public int CurrentFanRpm
        {
            get => _currentFanRpm;
            set
            {
                if (SetField(ref _currentFanRpm, value))
                {
                    OnPropertyChanged(nameof(CurrentFanRpmFormatted));
                    OnPropertyChanged(nameof(FanStateSubtitle));
                }
            }
        }

        /// <summary>The fan card's large reading: fan 1's speed, "Fanless" or "N/A".</summary>
        public string CurrentFanRpmFormatted => _presentation.Headline(_latestFanRpms);

        public int TargetFanRpm
        {
            get => _targetFanRpm;
            set
            {
                if (SetField(ref _targetFanRpm, value))
                {
                    OnPropertyChanged(nameof(FanStateSubtitle));
                }
            }
        }

        public int SmfFanProfile
        {
            get => _smfFanProfile;
            set
            {
                if (SetField(ref _smfFanProfile, value))
                {
                    OnPropertyChanged(nameof(FanStateSubtitle));
                }
            }
        }

        public string FanStateSubtitle
        {
            get
            {
                if (!_isFanControlAvailable)
                {
                    return _presentation.HasFan
                        ? "Firmware-Managed Fan"
                        : _presentation.Cooling == CoolingArchitecture.Passive ? "Passive Cooling" : "Passive or Firmware-Managed Cooling";
                }

                return _isDirectSamAvailable && _targetFanRpm > 0
                    ? (_powerManager.IsThermalSafetyActive
                        ? $"Target {_targetFanRpm} RPM (Thermal Safety)"
                        : _fanTargetState switch
                        {
                            FanTargetState.HeldAboveTarget => $"Target {_targetFanRpm} RPM (EC Thermal Floor)",
                            FanTargetState.NotApplied => $"Target {_targetFanRpm} RPM (EC Controlled)",
                            _ => $"Target {_targetFanRpm} RPM (SAM Direct)"
                        })
                    : $"Auto Curve (SMF Profile {_smfFanProfile})";
            }
        }

        public int ManualSliderRpm
        {
            get => _manualSliderRpm;
            set
            {
                int normalized = _presentation.NormalizeSliderRpm(value);
                if (SetField(ref _manualSliderRpm, normalized))
                {
                    OnPropertyChanged(nameof(ManualSliderRpmFormatted));
                    OnPropertyChanged(nameof(ManualSliderCeilingText));
                }
            }
        }

        public string ManualSliderRpmFormatted => _manualSliderRpm > 0 ? $"{_manualSliderRpm} RPM" : "Auto (0 RPM)";

        /// <summary>The acoustic cap the slider's position would send with it; empty for Auto.</summary>
        public string ManualSliderCeilingText
        {
            get
            {
                if (_manualSliderRpm <= 0)
                    return string.Empty;

                ushort rpm = (ushort)Math.Min(_manualSliderRpm, ushort.MaxValue);
                return _presentation.CeilingText(_manualSliderRpm, _capabilities.PlanCeiling(rpm));
            }
        }

        public double Pl1Watts
        {
            get => _pl1Watts;
            set { if (SetField(ref _pl1Watts, value)) OnPropertyChanged(nameof(PowerLimitsFormatted)); }
        }

        public double Pl2Watts
        {
            get => _pl2Watts;
            set { if (SetField(ref _pl2Watts, value)) OnPropertyChanged(nameof(PowerLimitsFormatted)); }
        }

        public string PowerLimitsFormatted => FanPresentation.FormatPowerLimits(_pl1Watts, _pl2Watts);

        /// <summary>True once SMF has reported power limits on this device.</summary>
        public bool HasPowerLimits => _hasPowerLimits;

        public string PowerLimitsCaption => _hasPowerLimits ? "SMF PL1 / PL2" : "Not Reported on This Device";

        public double CpuFrequency
        {
            get => _cpuFrequency;
            set { if (SetField(ref _cpuFrequency, value)) OnPropertyChanged(nameof(CpuFrequencyFormatted)); }
        }

        public string CpuFrequencyFormatted => $"{_cpuFrequency:F0} MHz";

        public double CpuPerformance
        {
            get => _cpuPerformance;
            set { if (SetField(ref _cpuPerformance, value)) OnPropertyChanged(nameof(CpuPerformanceFormatted)); }
        }

        public string CpuPerformanceFormatted => $"{_cpuPerformance:F0}%";

        public string PowerSourceText
        {
            get => _powerSourceText;
            set => SetField(ref _powerSourceText, value);
        }

        public string StatusMessage
        {
            get => _statusMessage;
            set => SetField(ref _statusMessage, value);
        }

        public bool IsDirectSamAvailable
        {
            get => _isDirectSamAvailable;
            set
            {
                if (SetField(ref _isDirectSamAvailable, value))
                {
                    OnPropertyChanged(nameof(HardwareModeBadgeText));
                    OnPropertyChanged(nameof(FanStateSubtitle));
                }
            }
        }

        public string HardwareModeBadgeText => _presentation.BadgeText(_isDirectSamAvailable, _isSmfAvailable);

        // The fans as probed: how many, whether the app can drive them, and what the page shows for them.
        public int FanCount => _presentation.FanCount;
        public bool HasFan => _presentation.HasFan;
        public bool IsMultiFan => _presentation.IsMultiFan;
        public bool IsSingleFanLayout => _presentation.IsSingleFanLayout;

        /// <summary>True when the SAM can be reached and has a fan the app can drive.</summary>
        public bool IsFanControlAvailable => _isFanControlAvailable;
        public bool IsFanControlUnavailable => !_isFanControlAvailable;

        /// <summary>One entry per fan, updated in place; shown on devices with more than one fan.</summary>
        public ObservableCollection<FanDisplayItem> Fans { get; }

        public string FanCardTitle => _presentation.FanCardTitle;

        /// <summary>Every fan's speed on one line ("5950 / 5948 RPM"); empty on a device without a fan.</summary>
        public string FanRpmSummary => _presentation.Summary(_latestFanRpms);

        public double FanSliderMaximumRpm => _presentation.EffectiveMaxRpm;
        public System.Windows.Media.DoubleCollection FanSliderTicks => _fanSliderTicks;
        public string FanRangeText => _presentation.RangeText;
        public string FanRangeToolTip => _presentation.RangeToolTip;
        public string FanControlUnavailableText => _presentation.ControlUnavailableText;
        public string PowerModeHintText => _presentation.PowerModeHintText;
        public string StockResetDescription => _presentation.StockResetDescription;

        /// <summary>The power mode of the power source in use; shown in the header badge and tray.</summary>
        public CoolingProfile ActiveProfile
        {
            get => _activeProfile;
            set => SetField(ref _activeProfile, value);
        }

        // Windows keeps one power mode for "plugged in" and one for "on battery". The Power Mode
        // cards show and change the mode of whichever source is selected here.
        public bool IsEditingPluggedIn
        {
            get => _editingSource == PowerSource.PluggedIn;
            set { if (value) SetEditingSource(PowerSource.PluggedIn); }
        }

        public bool IsEditingBattery
        {
            get => _editingSource == PowerSource.Battery;
            set { if (value) SetEditingSource(PowerSource.Battery); }
        }

        public string PluggedInSourceLabel => _sourceInUse == PowerSource.PluggedIn ? "Plugged In (In Use)" : "Plugged In";
        public string BatterySourceLabel => _sourceInUse == PowerSource.Battery ? "On Battery (In Use)" : "On Battery";

        private CoolingProfile EditingProfile => _profileManager.GetActiveProfile(_editingSource);

        public bool IsQuietActive => EditingProfile.Type == CoolingProfileType.Quiet;
        public bool IsBalancedActive => EditingProfile.Type == CoolingProfileType.Balanced || EditingProfile.Type == CoolingProfileType.StockReset;
        public bool IsBetterPerformanceActive => EditingProfile.Type == CoolingProfileType.BetterPerformance;
        public bool IsBestPerformanceActive => EditingProfile.Type == CoolingProfileType.BestPerformance;

        private void SetEditingSource(PowerSource source)
        {
            if (_editingSource == source) return;
            _editingSource = source;
            OnPropertyChanged(nameof(IsEditingPluggedIn));
            OnPropertyChanged(nameof(IsEditingBattery));
            RaiseModeFlagsChanged();
        }

        private void RaiseModeFlagsChanged()
        {
            OnPropertyChanged(nameof(IsQuietActive));
            OnPropertyChanged(nameof(IsBalancedActive));
            OnPropertyChanged(nameof(IsBetterPerformanceActive));
            OnPropertyChanged(nameof(IsBestPerformanceActive));
        }

        // Called on every reading. When the device is plugged in or unplugged, Windows switches
        // to the other source's power mode by itself; follow it in the header and the selector.
        private void UpdateSourceInUse(PowerSource source)
        {
            if (_sourceInUse == source) return;
            _sourceInUse = source;
            _profileManager.RefreshActiveProfiles();
            OnPropertyChanged(nameof(PluggedInSourceLabel));
            OnPropertyChanged(nameof(BatterySourceLabel));
            ActiveProfile = _profileManager.GetActiveProfile(source);
            SetEditingSource(source);
            RaiseModeFlagsChanged();
        }

        private static string DescribeSource(PowerSource source) => source == PowerSource.PluggedIn ? "Plugged In" : "On Battery";

        public bool IsStockRestored
        {
            get => _isStockRestored;
            set => SetField(ref _isStockRestored, value);
        }

        public ObservableCollection<ThermalZoneInfo> Zones { get; }

        /// <summary>Backs the Battery page; it only polls while that page is on screen.</summary>
        public BatteryViewModel Battery { get; } = new BatteryViewModel();

        /// <summary>Backs the Display page; it only polls while that page is on screen.</summary>
        public DisplayViewModel Display { get; } = new DisplayViewModel();

        /// <summary>Backs the History page; every monitor reading is recorded into it.</summary>
        public HistoryViewModel History { get; } = new HistoryViewModel();

        /// <summary>Backs the Device page; the report is read when that page is first opened.</summary>
        public DeviceViewModel Device { get; } = new DeviceViewModel();

        /// <summary>Backs the Diagnostics page.</summary>
        public DiagnosticsViewModel Diagnostics { get; } = new DiagnosticsViewModel();

        /// <summary>Backs the Settings page.</summary>
        public SettingsViewModel Settings { get; } = new SettingsViewModel();

        public ICommand SelectQuietCommand { get; }
        public ICommand SelectBalancedCommand { get; }
        public ICommand SelectBetterPerformanceCommand { get; }
        public ICommand SelectBestPerformanceCommand { get; }
        public ICommand ApplyManualRpmCommand { get; }
        public ICommand ResetFanOnlyCommand { get; }
        public ICommand RestoreStockCommand { get; }
        public ICommand OpenGitHubCommand { get; }
        public ICommand OpenEmailCommand { get; }

        public ProfileManager ProfileManager => _profileManager;

        // Changes the power mode of the power source in use (tray menu).
        public void SetProfile(CoolingProfileType type)
        {
            SetProfile(type, _powerManager.CurrentPowerSource);
        }

        // Changes the power mode of one power source only. The other source's mode and any fan
        // speed the user has set are left as they are.
        public void SetProfile(CoolingProfileType type, PowerSource source)
        {
            bool ok = _profileManager.SetProfile(type, source);
            if (ok)
            {
                var applied = _profileManager.GetActiveProfile(source);
                string? failure = DescribeLastFailure();
                StatusMessage = failure != null
                    ? $"{applied.Name} only partly applied: {failure}."
                    : $"{DescribeSource(source)} Power Mode Set to {applied.Name} (fan speed unchanged)";
                IsStockRestored = false;
            }
            else
            {
                StatusMessage = "Failed to switch power mode.";
            }
        }

        // Changes the fan speed only. The power mode is left as it is.
        public void ApplyManualRpm()
        {
            if (!_isFanControlAvailable)
            {
                StatusMessage = DescribeFanControlUnavailable();
                return;
            }

            // Within the range the presentation and probed fans allow; 0 stays 0 (automatic control).
            ushort target = _manualSliderRpm <= 0
                ? (ushort)0
                : (ushort)Math.Clamp(_manualSliderRpm, _presentation.EffectiveMinRpm, _presentation.EffectiveMaxRpm);
            bool ok = _profileManager.SetManualRpm(target);
            if (ok)
            {
                ushort effectiveRpm = _powerManager.ActiveTargetRpm;
                ManualSliderRpm = effectiveRpm;
                TargetFanRpm = effectiveRpm;
                StatusMessage = effectiveRpm > 0
                    ? $"Fan Speed Set to {effectiveRpm} RPM (power mode unchanged)"
                    : "Fan Returned to Automatic Control (power mode unchanged)";
                IsStockRestored = false;
            }
            else
            {
                StatusMessage = "Failed to apply fan speed.";
            }
        }

        public void ResetFanOnly()
        {
            if (!_isFanControlAvailable)
            {
                StatusMessage = DescribeFanControlUnavailable();
                return;
            }

            bool ok = _profileManager.ResetFanSpeedOnly();
            if (ok)
            {
                ManualSliderRpm = 0;
                TargetFanRpm = 0;
                StatusMessage = _powerManager.IsDirectSamAvailable
                    ? "Fan speed reset to automatic SAM control (0 RPM override; power limits unchanged)"
                    : "Fan target reset (Admin required for direct SAM command; power limits unchanged)";
            }
            else
            {
                StatusMessage = "Failed to reset fan speed.";
            }
        }

        // Why a fan request was refused: no fan to drive, or no direct SAM access.
        private string DescribeFanControlUnavailable()
        {
            if (_presentation.FanCount == 0)
                return "This device has no controllable fan.";
            if (!_powerManager.IsDirectSamAvailable)
                return "Administrator privileges required for direct SAM RPM override.";
            return "This device's fan does not accept speed commands from the app.";
        }

        // The status line at start-up: what the app can control on this device.
        private string DescribeControlMode()
        {
            if (_isFanControlAvailable)
                return "Direct SAM Hardware Fan Control Active";

            // A Serial Hub that is there but could not be opened needs administrator rights.
            if (!_isDirectSamAvailable && _deviceInfo.IsSerialHubPresent)
                return "SMF Overlay Control Active (Run as Administrator for Direct RPM Control)";

            return "Power Mode Control Active (no controllable fan on this device)";
        }

        public void OpenExternalLink(string uri)
        {
            try
            {
                // Through the desktop shell, so the browser or mail app does not inherit this
                // app's administrator rights.
                Services.ShellLauncher.OpenUnelevated(uri);
            }
            catch (Exception ex)
            {
                StatusMessage = $"Could not open link: {ex.Message}";
            }
        }

        public void RestoreStock()
        {
            bool ok = _profileManager.RestoreStock();
            if (ok)
            {
                TargetFanRpm = _powerManager.ActiveTargetRpm;
                ManualSliderRpm = _powerManager.ActiveTargetRpm;
                string? failure = DescribeLastFailure();
                StatusMessage = failure != null
                    ? $"Stock restore only partly applied: {failure}."
                    : _isFanControlAvailable
                        ? "OEM Stock Settings & Automatic SAM Fan Curve Restored"
                        : "OEM Stock Settings Restored";
                IsStockRestored = true;
            }
            else
            {
                StatusMessage = "Failed to restore stock settings.";
            }
        }

        // Says what the last profile apply or stock restore could not do, or null when every
        // step succeeded, so the status line never reports a clean success after a failure.
        private string? DescribeLastFailure()
        {
            var failures = new System.Collections.Generic.List<string>(3);
            if (_powerManager.LastOverlayFailed)
                failures.Add("Windows power mode could not be changed");
            if (_powerManager.LastPlanWriteFailed)
                failures.Add("power plan settings could not be written");
            if (_powerManager.LastFanCommandFailed)
                failures.Add("the SAM fan command failed");
            return failures.Count > 0 ? string.Join("; ", failures) : null;
        }

        // The SAM accepts an RPM command even when its own thermal control then ignores it, so the
        // measured speed is what shows whether a target took. Say so once when it did not, rather
        // than leaving the earlier "set to N RPM" message standing.
        private void UpdateFanTargetState(FanTargetState state)
        {
            if (state == _fanTargetState) return;

            _fanTargetState = state;
            OnPropertyChanged(nameof(FanStateSubtitle));

            if (state == FanTargetState.NotApplied)
            {
                StatusMessage = _currentFanRpm < _targetFanRpm
                    ? $"EC firmware is holding the fan at {_currentFanRpm} RPM (cannot force higher than the active thermal curve)."
                    : $"Firmware is not applying the {_targetFanRpm} RPM target; the fan is at {_currentFanRpm} RPM under its own control.";
            }
            else if (state == FanTargetState.HeldAboveTarget)
            {
                StatusMessage = $"Firmware is holding the fan at {_currentFanRpm} RPM, above the {_targetFanRpm} RPM target.";
            }
        }

        // Rebuilds the fan presentation when the probe's answer, the fan count read, or whether the
        // fans can be driven right now has changed. Latches the highest fan count observed during the
        // session so transient SMF hiccups never flicker the UI. Runs on the UI thread.
        private void UpdateFanCapabilities(SamFanCapabilities capabilities, bool canControlFan, int readFanCount)
        {
            int observed = Math.Max(capabilities.FanCount, readFanCount);
            if (observed > _maxObservedFanCount)
                _maxObservedFanCount = observed;

            int fanCount = Math.Max(capabilities.FanCount, _maxObservedFanCount);
            if (ReferenceEquals(capabilities, _capabilities) &&
                canControlFan == _isFanControlAvailable &&
                fanCount == _presentation.FanCount)
            {
                return;
            }

            bool wasNotProbed = _capabilities.ProbeState == CapabilityProbeState.NotProbed;
            _capabilities = capabilities;
            _isFanControlAvailable = canControlFan;
            _presentation = FanPresentation.From(capabilities, canControlFan, _maxObservedFanCount);
            _fanSliderTicks = BuildSliderTicks(_presentation);
            SyncFanItems();
            History.Configure(_presentation.FanCount);

            foreach (string propertyName in FanPresentationProperties)
                OnPropertyChanged(propertyName);

            if (wasNotProbed && capabilities.ProbeState != CapabilityProbeState.NotProbed && _targetFanRpm == 0)
            {
                StatusMessage = DescribeControlMode();
            }

            // A narrower range can leave the slider's position outside it.
            ManualSliderRpm = _manualSliderRpm;
        }

        // Keeps one entry per fan, numbered from 1, without replacing the ones already shown.
        private void SyncFanItems()
        {
            int count = _presentation.FanCount;
            while (Fans.Count > count)
                Fans.RemoveAt(Fans.Count - 1);
            while (Fans.Count < count)
                Fans.Add(new FanDisplayItem($"Fan {Fans.Count + 1}"));
        }

        // Slot-based fan readings: missed fans show as "—" (-1) rather than shifting Fan 2 into Fan 1.
        private void UpdateFanReadings(SystemThermalSnapshot snapshot)
        {
            IReadOnlyList<int> rpms = snapshot.FanRpms;
            for (int i = 0; i < Fans.Count; i++)
            {
                if (i < rpms.Count)
                    Fans[i].Rpm = rpms[i];
            }

            if (SameReadings(rpms, _latestFanRpms))
                return;

            _latestFanRpms = rpms;
            OnPropertyChanged(nameof(FanRpmSummary));
            OnPropertyChanged(nameof(CurrentFanRpmFormatted));
        }

        private static bool SameReadings(IReadOnlyList<int> a, IReadOnlyList<int> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }

        // A missed read keeps the last limits on screen; once SMF has reported limits the tile
        // keeps saying where they come from.
        private void UpdatePowerLimits(SystemThermalSnapshot snapshot)
        {
            if (!snapshot.HasPowerLimits)
                return;

            if (!_hasPowerLimits)
            {
                _hasPowerLimits = true;
                OnPropertyChanged(nameof(HasPowerLimits));
                OnPropertyChanged(nameof(PowerLimitsCaption));
            }

            Pl1Watts = snapshot.Pl1Watts;
            Pl2Watts = snapshot.Pl2Watts;
        }

        private void UpdateSmfAvailable(bool isSmfAvailable)
        {
            if (_isSmfAvailable == isSmfAvailable) return;
            _isSmfAvailable = isSmfAvailable;
            OnPropertyChanged(nameof(HardwareModeBadgeText));
        }

        private static System.Windows.Media.DoubleCollection BuildSliderTicks(FanPresentation presentation)
        {
            var ticks = new System.Windows.Media.DoubleCollection(presentation.SliderTicks);
            ticks.Freeze();
            return ticks;
        }

        private void OnSnapshotUpdated(SystemThermalSnapshot snapshot)
        {
            if (_disposed) return;

            // Read here, on the monitor's thread: both can wait on the SAM, which must not hold up the UI.
            SamFanCapabilities capabilities = _powerManager.FanCapabilities;
            bool canControlFan = _powerManager.CanControlFan;

            System.Windows.Application.Current?.Dispatcher?.InvokeAsync(() =>
            {
                if (_disposed) return;

                UpdateFanCapabilities(capabilities, canControlFan, snapshot.FanCount);
                UpdateFanReadings(snapshot);

                CurrentPeakTemp = snapshot.PeakTemperatureCelsius;
                CurrentAvgTemp = snapshot.AverageTemperatureCelsius;
                CpuFrequency = snapshot.CpuFrequencyMhz;
                CpuPerformance = snapshot.CpuPerformancePercent;
                CurrentFanRpm = snapshot.FanRpm;
                TargetFanRpm = snapshot.TargetFanRpm;
                UpdateFanTargetState(snapshot.FanTargetState);
                SmfFanProfile = snapshot.SmfFanProfile;
                UpdatePowerLimits(snapshot);
                IsDirectSamAvailable = snapshot.IsDirectSamAvailable;
                UpdateSmfAvailable(snapshot.IsSmfAvailable);
                History.Record(snapshot);

                UpdateSourceInUse(snapshot.IsPluggedIn ? PowerSource.PluggedIn : PowerSource.Battery);

                PowerSourceText = snapshot.IsPluggedIn
                    ? $"Plugged In (AC) • {snapshot.BatteryPercentage}%"
                    : $"On Battery (DC) • {snapshot.BatteryPercentage}%";

                if (Zones.Count != snapshot.Zones.Count)
                {
                    Zones.Clear();
                    foreach (var z in snapshot.Zones)
                    {
                        Zones.Add(z);
                    }
                }
                else
                {
                    for (int i = 0; i < Zones.Count; i++)
                    {
                        Zones[i].TemperatureCelsius = snapshot.Zones[i].TemperatureCelsius;
                        Zones[i].ThrottleReasons = snapshot.Zones[i].ThrottleReasons;
                    }
                }
            }, DispatcherPriority.Background);
        }

        private void OnProfileChanged(CoolingProfile profile, PowerSource source)
        {
            void Apply()
            {
                if (_disposed) return;
                if (source == _powerManager.CurrentPowerSource)
                {
                    ActiveProfile = profile;
                }
                RaiseModeFlagsChanged();
            }

            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                dispatcher.InvokeAsync(Apply);
            }
            else
            {
                Apply();
            }
        }

        protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (Equals(field, value)) return false;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            return true;
        }

        protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _thermalMonitor.SnapshotUpdated -= OnSnapshotUpdated;
            _profileManager.ActiveProfileChanged -= OnProfileChanged;
            Battery.Dispose();
            Display.Dispose();
            _thermalMonitor.Dispose();
            _powerManager.Dispose();
        }
    }

    public class RelayCommand : ICommand
    {
        private readonly Action<object?> _execute;
        private readonly Predicate<object?>? _canExecute;

        public RelayCommand(Action<object?> execute, Predicate<object?>? canExecute = null)
        {
            _execute = execute ?? throw new ArgumentNullException(nameof(execute));
            _canExecute = canExecute;
        }

        public bool CanExecute(object? parameter) => _canExecute == null || _canExecute(parameter);
        public void Execute(object? parameter) => _execute(parameter);
        public event EventHandler? CanExecuteChanged
        {
            add => CommandManager.RequerySuggested += value;
            remove => CommandManager.RequerySuggested -= value;
        }
    }
}
