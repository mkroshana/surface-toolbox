using System;
using System.Collections.Generic;

namespace SurfaceToolbox.Core.Hardware
{
    /// <summary>Whether an SMF channel exists on this device.</summary>
    public enum SmfChannelPresence
    {
        /// <summary>SMF could not be asked, or did not answer either way.</summary>
        Unknown = 0,
        Absent = 1,
        Present = 2
    }

    /// <summary>How a fan's acoustic ceiling is expressed to the SAM.</summary>
    public enum FanCeilingTransport : byte
    {
        /// <summary>No ceiling can be computed for this fan; only the RPM floor is driven.</summary>
        None = 0,

        /// <summary>dB(A) SPL through CID 0x0C (Surface Pro 9 and other Intel models).</summary>
        Spl = 1,

        /// <summary>Sones through CID 0x15 (models whose SMF exposes the sones channel).</summary>
        Sones = 2
    }

    /// <summary>How far the SAM fan probe got.</summary>
    public enum CapabilityProbeState
    {
        /// <summary>The SAM could not be reached; any fan shown comes from SMF telemetry only.</summary>
        NotProbed = 0,

        /// <summary>The SAM answered but no fan could be confirmed yet; the probe is retried.</summary>
        Inconclusive = 1,

        Confirmed = 2
    }

    /// <summary>What the app can do with this device's fans.</summary>
    public enum FanControlSupport
    {
        None = 0,

        /// <summary>The fan speed can be read but not set (no direct SAM access).</summary>
        ReadOnly = 1,

        /// <summary>The RPM floor can be set, but no acoustic ceiling can be computed.</summary>
        FloorOnly = 2,

        /// <summary>Both the RPM floor and the acoustic ceiling can be set.</summary>
        FloorAndCeiling = 3
    }

    /// <summary>How the device is cooled, as far as the app can tell.</summary>
    public enum CoolingArchitecture
    {
        Unknown = 0,

        /// <summary>Fans driven by the SAM, which the app can address directly.</summary>
        SamFan = 1,

        /// <summary>Cooling run by firmware the app cannot address (only telemetry, if anything).</summary>
        FirmwareManaged = 2,

        /// <summary>No fans.</summary>
        Passive = 3
    }

    /// <summary>One fan's measured speed.</summary>
    public readonly record struct FanRpmReading(byte Instance, int Rpm, bool IsDirectSam);

    /// <summary>
    /// The acoustic ceiling to send for a requested RPM: the raw value for its transport (SPL
    /// float or sones byte) and the RPM that value corresponds to on the fan's curve. A cleared
    /// plan means the ceiling must be cleared rather than set, never clamped below the floor.
    /// </summary>
    public readonly record struct FanCeilingPlan(FanCeilingTransport Transport, double RawValue, bool IsCleared, int? ExpectedCeilingRpm)
    {
        public bool HasCeiling => !IsCleared && Transport != FanCeilingTransport.None;
    }

    /// <summary>What is known about one SAM fan instance.</summary>
    public sealed class FanCapabilities
    {
        public FanCapabilities(byte instance, FanCalibration? calibration, FanCeilingTransport ceilingTransport, ushort minManualRpm, ushort maxManualRpm)
        {
            Instance = instance;
            Calibration = calibration;
            CeilingTransport = ceilingTransport;
            MinManualRpm = minManualRpm;
            // Never a range Math.Clamp would reject.
            MaxManualRpm = Math.Max(minManualRpm, maxManualRpm);
        }

        /// <summary>The SAM instance id (IID), 1-based.</summary>
        public byte Instance { get; }

        public FanCalibration? Calibration { get; }
        public FanCeilingTransport CeilingTransport { get; }
        public ushort MinManualRpm { get; }
        public ushort MaxManualRpm { get; }

        internal bool IsEquivalentTo(FanCapabilities other)
            => Instance == other.Instance &&
               CeilingTransport == other.CeilingTransport &&
               MinManualRpm == other.MinManualRpm &&
               MaxManualRpm == other.MaxManualRpm &&
               (Calibration == null ? other.Calibration == null : Calibration.ContentEquals(other.Calibration));
    }

    /// <summary>
    /// The fan hardware found on this device, from probing the SAM and SMF rather than from the
    /// model name. Immutable: a probe that changes anything produces a new instance.
    /// </summary>
    public sealed class SamFanCapabilities
    {
        private const float MinCeilingSpl = 14.0f;
        private const float MaxCeilingSpl = 45.0f;
        private const double MinCeilingSones = 1.0;
        private const double MaxCeilingSones = 255.0;

        private static readonly IReadOnlyList<FanCapabilities> NoFans = Array.Empty<FanCapabilities>();

        /// <summary>Nothing probed and no fans: the state before the first probe, or after disposal.</summary>
        public static SamFanCapabilities Empty { get; } = new(
            CapabilityProbeState.NotProbed, NoFans, SmfChannelPresence.Unknown, SmfChannelPresence.Unknown,
            FanControlSupport.None, CoolingArchitecture.Unknown, 0, 0);

        public SamFanCapabilities(
            CapabilityProbeState probeState,
            IReadOnlyList<FanCapabilities>? fans,
            SmfChannelPresence splChannel,
            SmfChannelPresence sonesChannel,
            FanControlSupport control,
            CoolingArchitecture cooling,
            ushort minManualRpm,
            ushort maxManualRpm)
        {
            ProbeState = probeState;
            Fans = fans != null && fans.Count > 0 ? new List<FanCapabilities>(fans).AsReadOnly() : NoFans;
            SplChannel = splChannel;
            SonesChannel = sonesChannel;
            Control = control;
            Cooling = cooling;
            MinManualRpm = minManualRpm;
            MaxManualRpm = Math.Max(minManualRpm, maxManualRpm);
        }

        public CapabilityProbeState ProbeState { get; }

        /// <summary>How many fans there are; fan instances run 1..FanCount.</summary>
        public int FanCount => Fans.Count;

        public IReadOnlyList<FanCapabilities> Fans { get; }

        /// <summary>SMF channel 0x6F (fan maximum SPL).</summary>
        public SmfChannelPresence SplChannel { get; }

        /// <summary>SMF channel 0x72 (fan maximum sones).</summary>
        public SmfChannelPresence SonesChannel { get; }

        public FanControlSupport Control { get; }
        public CoolingArchitecture Cooling { get; }

        /// <summary>The lowest manual RPM every fan accepts (0 when there are no fans).</summary>
        public ushort MinManualRpm { get; }

        /// <summary>The highest manual RPM every fan accepts (0 when there are no fans).</summary>
        public ushort MaxManualRpm { get; }

        public bool CanControl => Control == FanControlSupport.FloorOnly || Control == FanControlSupport.FloorAndCeiling;

        public FanCeilingTransport PrimaryCeilingTransport => Fans.Count > 0 ? Fans[0].CeilingTransport : FanCeilingTransport.None;

        public FanCalibration? PrimaryCalibration => Fans.Count > 0 ? Fans[0].Calibration : null;

        /// <summary>True when SMF exposes the sones ceiling channel but not the SPL one.</summary>
        internal bool IsSonesOnly => SonesChannel == SmfChannelPresence.Present && SplChannel != SmfChannelPresence.Present;

        public FanCeilingPlan PlanCeiling(ushort targetRpm) => ComputeCeilingPlan(targetRpm, PrimaryCalibration, PrimaryCeilingTransport);

        /// <summary>
        /// Picks the ceiling transport for a fan. A device whose SMF exposes only the sones channel
        /// gets sones (when its calibration has the quadratic curve sones need) or nothing; a
        /// linear SPL curve means SPL; otherwise whichever channel SMF says exists and the
        /// quadratic curve can serve.
        /// </summary>
        public static FanCeilingTransport ResolveCeilingTransport(FanCalibration? calibration, SmfChannelPresence spl, SmfChannelPresence sones)
        {
            if (sones == SmfChannelPresence.Present && spl != SmfChannelPresence.Present)
                return calibration?.Quadratic != null ? FanCeilingTransport.Sones : FanCeilingTransport.None;

            if (calibration?.Linear != null)
                return FanCeilingTransport.Spl;

            if (spl == SmfChannelPresence.Present && calibration?.Quadratic != null)
                return FanCeilingTransport.Spl;

            if (sones == SmfChannelPresence.Present && calibration?.Quadratic != null)
                return FanCeilingTransport.Sones;

            return FanCeilingTransport.None;
        }

        /// <summary>
        /// The ceiling that keeps the fan at <paramref name="targetRpm"/> without going below it.
        /// When no valid ceiling exists (no curve, out of range), the plan says to clear it.
        /// </summary>
        public static FanCeilingPlan ComputeCeilingPlan(ushort targetRpm, FanCalibration? calibration, FanCeilingTransport transport)
        {
            if (targetRpm == 0 || transport == FanCeilingTransport.None || calibration == null)
                return Cleared(transport);

            if (transport == FanCeilingTransport.Spl)
            {
                if (calibration.Linear is FanCurveLinear lin)
                {
                    // Single-precision on purpose: the payload bytes must match what the Surface
                    // Pro 9 has always been sent for the same RPM.
                    float computedSpl = (targetRpm - lin.Intercept) / lin.Slope;
                    if (!float.IsFinite(computedSpl) || computedSpl > MaxCeilingSpl)
                        return Cleared(transport);

                    float targetSpl = Math.Max(computedSpl, MinCeilingSpl);
                    int expectedRpm = (int)Math.Round(lin.Slope * targetSpl + lin.Intercept);
                    return new FanCeilingPlan(FanCeilingTransport.Spl, targetSpl, false, expectedRpm);
                }

                if (calibration.Quadratic is FanCurveQuadratic quad)
                {
                    double t;
                    if (FanCalibration.TryInvert(quad, targetRpm, 0.0, MaxCeilingSpl, out double root))
                    {
                        t = root;
                    }
                    else if (targetRpm < FanCalibration.Evaluate(quad, MinCeilingSpl) &&
                             2.0 * quad.A * MinCeilingSpl + quad.B > 0.0)
                    {
                        // Targets below the curve's 14 dB(A) mark hold at 14 dB(A), matching the linear path.
                        t = MinCeilingSpl;
                    }
                    else
                    {
                        return Cleared(transport);
                    }

                    if (t > MaxCeilingSpl)
                        return Cleared(transport);

                    float targetSpl = (float)Math.Max(t, MinCeilingSpl);
                    int expectedRpm = (int)Math.Round(FanCalibration.Evaluate(quad, targetSpl));
                    return new FanCeilingPlan(FanCeilingTransport.Spl, targetSpl, false, expectedRpm);
                }

                return Cleared(transport);
            }

            if (transport == FanCeilingTransport.Sones && calibration.Quadratic is FanCurveQuadratic sonesCurve)
            {
                double ceiling;
                if (FanCalibration.TryInvert(sonesCurve, targetRpm, MinCeilingSones, MaxCeilingSones, out double t))
                {
                    // Rounded up, so the ceiling never sits below the requested floor.
                    ceiling = Math.Ceiling(t - 1e-6);
                }
                else if (targetRpm < FanCalibration.Evaluate(sonesCurve, MinCeilingSones) &&
                         2.0 * sonesCurve.A * MinCeilingSones + sonesCurve.B > 0.0)
                {
                    ceiling = MinCeilingSones;
                }
                else
                {
                    return Cleared(transport);
                }

                if (ceiling > MaxCeilingSones)
                    return Cleared(transport);

                byte sones = (byte)Math.Max(1, (int)ceiling);
                double evalRpm = FanCalibration.Evaluate(sonesCurve, sones);
                // On a concave curve (A < 0), rounding up can step past the peak onto the falling side
                // below the requested floor; clear the ceiling rather than cap below the floor.
                if (!double.IsFinite(evalRpm) || evalRpm < targetRpm - 1e-3)
                    return Cleared(transport);

                int expectedRpm = (int)Math.Round(evalRpm);
                return new FanCeilingPlan(FanCeilingTransport.Sones, sones, false, expectedRpm);
            }

            return Cleared(transport);
        }

        private static FanCeilingPlan Cleared(FanCeilingTransport transport) => new(transport, 0.0, true, null);

        internal bool IsEquivalentTo(SamFanCapabilities other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (ProbeState != other.ProbeState || Fans.Count != other.Fans.Count ||
                SplChannel != other.SplChannel || SonesChannel != other.SonesChannel ||
                Control != other.Control || Cooling != other.Cooling ||
                MinManualRpm != other.MinManualRpm || MaxManualRpm != other.MaxManualRpm)
            {
                return false;
            }

            for (int i = 0; i < Fans.Count; i++)
            {
                if (!Fans[i].IsEquivalentTo(other.Fans[i]))
                    return false;
            }

            return true;
        }
    }
}
