using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using SurfaceToolbox.Core.Hardware;

namespace SurfaceToolbox.UI.ViewModels
{
    /// <summary>
    /// How the Thermal &amp; Power page presents this device's fans: the card title, the slider's
    /// range and ticks, and every text that depends on how many fans there are and whether the app
    /// can drive them. Pure: it is built from plain values (or the probed capabilities) and touches
    /// no hardware, so each device's state can be checked from PowerShell without a window.
    /// </summary>
    public sealed class FanPresentation
    {
        private const int RoundingRpm = 100;
        private const int TickStepRpm = 200;

        public FanPresentation(int fanCount, bool canControl, CoolingArchitecture cooling, ushort minRpm, ushort maxRpm, FanCeilingTransport ceilingTransport)
        {
            FanCount = Math.Max(0, fanCount);

            // A device without a fan has nothing to drive, whatever was passed.
            CanControl = canControl && FanCount > 0;
            Cooling = cooling;
            CeilingTransport = ceilingTransport;

            // The probed range when it is known; the app-wide range when it is not (a device with
            // no fans reports 0..0) or does not make sense.
            int min = minRpm > 0 ? minRpm : SurfaceSamClient.MinManualFanRpm;
            int max = maxRpm > 0 ? maxRpm : SurfaceSamClient.MaxManualFanRpm;
            if (max < min)
            {
                min = SurfaceSamClient.MinManualFanRpm;
                max = SurfaceSamClient.MaxManualFanRpm;
            }

            EffectiveMinRpm = min;
            EffectiveMaxRpm = max;
        }

        /// <summary>The presentation for what the probe found.</summary>
        public static FanPresentation From(SamFanCapabilities caps)
        {
            ArgumentNullException.ThrowIfNull(caps);
            return new FanPresentation(caps.FanCount, caps.CanControl, caps.Cooling, caps.MinManualRpm, caps.MaxManualRpm, caps.PrimaryCeilingTransport);
        }

        /// <summary>
        /// As <see cref="From(SamFanCapabilities)"/>, for the live page: <paramref name="canControl"/>
        /// says whether the fans can be driven right now (the SAM can be out of reach even after the
        /// probe found fans), and at least <paramref name="readFanCount"/> fans are shown, so a fan
        /// the monitor is reading is not hidden while the probe is still inconclusive.
        /// </summary>
        public static FanPresentation From(SamFanCapabilities caps, bool canControl, int readFanCount)
        {
            ArgumentNullException.ThrowIfNull(caps);
            return new FanPresentation(
                Math.Max(caps.FanCount, readFanCount), canControl && caps.CanControl, caps.Cooling,
                caps.MinManualRpm, caps.MaxManualRpm, caps.PrimaryCeilingTransport);
        }

        public int FanCount { get; }
        public bool CanControl { get; }
        public CoolingArchitecture Cooling { get; }
        public FanCeilingTransport CeilingTransport { get; }

        /// <summary>The lowest manual RPM the slider offers (above Auto).</summary>
        public int EffectiveMinRpm { get; }

        /// <summary>The highest manual RPM the slider offers.</summary>
        public int EffectiveMaxRpm { get; }

        public bool HasFan => FanCount > 0;
        public bool IsMultiFan => FanCount > 1;

        /// <summary>One fan, or none: a single large reading rather than one per fan.</summary>
        public bool IsSingleFanLayout => FanCount <= 1;

        public string FanCardTitle => FanCount > 1 ? $"Fan Tachometers ({FanCount})" : "Fan Tachometer";

        /// <summary>
        /// The slider's stops: 0 (Auto), then every 200 RPM from the lowest manual RPM (rounded up to
        /// the next 100) to the highest, which is always a stop. For 2200..6000 that is the 21 stops
        /// the page has always had.
        /// </summary>
        public double[] SliderTicks
        {
            get
            {
                var ticks = new List<double> { 0 };
                int first = (EffectiveMinRpm + RoundingRpm - 1) / RoundingRpm * RoundingRpm;
                for (int rpm = first; rpm <= EffectiveMaxRpm; rpm += TickStepRpm)
                    ticks.Add(rpm);
                if (ticks[^1] != EffectiveMaxRpm)
                    ticks.Add(EffectiveMaxRpm);
                return ticks.ToArray();
            }
        }

        /// <summary>
        /// A slider position as a fan target: rounded to the nearest 100 RPM, 0 (Auto) at or below
        /// zero, otherwise kept within the manual range.
        /// </summary>
        public int NormalizeSliderRpm(int raw)
        {
            int rounded = (int)(Math.Round(raw / 100.0) * RoundingRpm);
            return rounded <= 0 ? 0 : Math.Clamp(rounded, EffectiveMinRpm, EffectiveMaxRpm);
        }

        /// <summary>The large reading on the fan card: fan 1's speed, "—", or why there is none.</summary>
        public string Headline(IReadOnlyList<int>? rpms)
        {
            if (!HasFan)
                return Cooling == CoolingArchitecture.Passive ? "Fanless" : "N/A";

            if (rpms == null || rpms.Count == 0)
                return "0 RPM";

            return rpms[0] < 0 ? "—" : $"{rpms[0]} RPM";
        }

        /// <summary>Every fan's speed on one line ("5950 / 5948 RPM"); empty without a fan.</summary>
        public string Summary(IReadOnlyList<int>? rpms)
        {
            if (!HasFan)
                return string.Empty;
            if (rpms == null || rpms.Count == 0)
                return "0 RPM";
            if (!IsMultiFan)
                return rpms[0] < 0 ? "—" : $"{rpms[0]} RPM";

            bool anyValid = false;
            var parts = new string[rpms.Count];
            for (int i = 0; i < rpms.Count; i++)
            {
                if (rpms[i] < 0)
                {
                    parts[i] = "—";
                }
                else
                {
                    parts[i] = rpms[i].ToString();
                    anyValid = true;
                }
            }

            return anyValid ? string.Join(" / ", parts) + " RPM" : "—";
        }

        /// <summary>What the acoustic ceiling sent with a slider position amounts to; empty for Auto.</summary>
        public string CeilingText(int sliderRpm, FanCeilingPlan plan)
        {
            if (sliderRpm <= 0)
                return string.Empty;
            if (plan.IsCleared || plan.Transport == FanCeilingTransport.None)
                return "No Cap (Floor Only)";

            return plan.Transport == FanCeilingTransport.Sones
                ? $"≈ {plan.RawValue:F0} Sones Cap"
                : $"≈ {plan.RawValue:F1} dB(A) Cap";
        }

        public string RangeText => IsMultiFan
            ? $"All {FanCount} fans: Auto or {EffectiveMinRpm}–{EffectiveMaxRpm} RPM"
            : $"Fan only: Auto or {EffectiveMinRpm}–{EffectiveMaxRpm} RPM";

        public string RangeToolTip
        {
            get
            {
                string scope = IsMultiFan ? $"The same target goes to all {FanCount} fans. " : string.Empty;
                return CeilingTransport != FanCeilingTransport.None
                    ? $"{scope}Lowering speed works anytime, down to {EffectiveMinRpm} RPM: an acoustic cap holds the fan at the target. " +
                      "Raising speed above the firmware's active thermal curve is limited while the device is warm."
                    : $"{scope}Sets a minimum speed only ({EffectiveMinRpm}–{EffectiveMaxRpm} RPM): this fan has no acoustic cap the app can set, " +
                      "so the firmware can still run it faster while the device is warm.";
            }
        }

        /// <summary>Shown in place of the fan speed slider when the app cannot drive the fans.</summary>
        public string ControlUnavailableText
        {
            get
            {
                if (!HasFan)
                    return "No fan the app can read or control. Cooling is passive or managed by firmware; Power Mode is the only cooling control.";

                string subject = IsMultiFan ? "Fan speeds are" : "Fan speed is";
                return $"{subject} shown but cannot be set here: direct SAM access needs administrator rights, or this device's firmware " +
                       "does not take fan commands. Power Mode still changes how the firmware cools.";
            }
        }

        public string PowerModeHintText => CanControl
            ? " • Power only, one mode per power source. Fan speed is set below."
            : HasFan
                ? " • One mode per power source. The firmware sets the fan speed from it."
                : " • One mode per power source. The only cooling control on this device.";

        public string StockResetDescription => CanControl
            ? "Restore Surface power overlays, processor limits, and automatic SAM fan curve back to factory defaults."
            : "Restore Surface power overlays and processor limits back to factory defaults.";

        /// <summary>The header badge: which hardware paths the app is using.</summary>
        public string BadgeText(bool isDirectSamAvailable, bool isSmfAvailable)
        {
            if (isDirectSamAvailable)
                return isSmfAvailable ? "SAM Direct + SMF" : "SAM Direct";

            return isSmfAvailable ? "SMF Overlay Only" : "Power Overlay Only";
        }

        /// <summary>"13W / 28W", or "N/A" when SMF reports no power limits.</summary>
        public static string FormatPowerLimits(double pl1, double pl2)
            => pl1 > 0 || pl2 > 0 ? $"{pl1:F0}W / {pl2:F0}W" : "N/A";
    }

    /// <summary>One fan's reading on a device with several fans; updated in place every second.</summary>
    public sealed class FanDisplayItem : INotifyPropertyChanged
    {
        private int _rpm;

        public FanDisplayItem(string label, int rpm = 0)
        {
            Label = label ?? string.Empty;
            _rpm = rpm;
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>"Fan 1", "Fan 2", ...</summary>
        public string Label { get; }

        public int Rpm
        {
            get => _rpm;
            set
            {
                if (_rpm == value) return;
                _rpm = value;
                Raise();
                Raise(nameof(RpmText));
                Raise(nameof(RpmNumberText));
                Raise(nameof(RpmUnitText));
            }
        }

        public string RpmNumberText => Rpm < 0 ? "—" : Rpm.ToString();
        public string RpmUnitText => Rpm < 0 ? string.Empty : " RPM";
        public string RpmText => Rpm < 0 ? "—" : $"{Rpm} RPM";

        private void Raise([CallerMemberName] string? propertyName = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
