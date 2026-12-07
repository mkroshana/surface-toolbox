using System;
using System.Collections.Generic;

namespace SurfaceToolbox.Core.Hardware
{
    public sealed class SurfaceSamClient : IDisposable
    {
        public const ushort MinManualFanRpm = 2200;
        public const ushort MaxManualFanRpm = 6000;

        /// <summary>The highest fan count (CID 0x03) that is trusted; a larger answer is treated as no answer.</summary>
        public const int MaxFanInstances = 4;

        /// <summary>The fan profile range SMF and the SAM use (the Surface Pro 9 uses 2 = Balanced to 4 = Best).</summary>
        public const byte MinFanProfile = 1;
        public const byte MaxFanProfile = 6;

        // SMF fan interface channels.
        public const uint SmfChannelFanActiveRpm = 0x65;
        public const uint SmfChannelFanMaxSpl = 0x6F;
        public const uint SmfChannelFanMaxSones = 0x72;
        public const uint SmfChannelFanProfile = 0xC9;

        public static readonly Guid GUID_DEVINTERFACE_SURFACE_SERIAL_HUB = new("99bbc337-05d6-4819-b648-39589febb93e");
        public static readonly Guid GUID_DEVINTERFACE_SMF_CORE           = new("b98aea2e-7ee8-403c-8232-f0d48d5dd338");

        public static readonly Guid GUID_SMF_FAN_INTERFACE   = new("b620798f-6fb0-42ef-b9b3-d2370402e089");
        public static readonly Guid GUID_SMF_POWER_LIMITS    = new("fb805e77-616e-4ea8-bac1-6859a6c2d4b1");
        public static readonly Guid GUID_SMF_PROCESSOR_POWER = new("049e36f2-906d-47f2-aca4-610552bfb1fa");
        public static readonly Guid GUID_SMF_SYSTEM_SLIDER   = new("2dd6960f-1a04-4d04-b894-2b740387143b");

        // An inconclusive probe retries every 30 s for the first few attempts, then backs off to
        // 5 minutes while staying Inconclusive so a transient SAM hiccup never marks a fanned device
        // permanently fanless for the whole session.
        private const long ProbeRetryIntervalMs = 30000;
        private const long ProbeBackoffIntervalMs = 300000;
        private const int MaxProbeAttempts = 3;

        // A calibration read that failed, and a fan left without a ceiling transport, are looked
        // at again no more often than this.
        private const long CalibrationRetryIntervalMs = 30000;

        // Without the SAM, the SMF fan reading that stands in for a probe is re-checked this often.
        private const long SmfFallbackRecheckMs = 5000;

        // CID 0x06 answers 26 bytes on the Surface Pro 9 and 38 on models with a quadratic curve.
        private const int CalibrationBufferLength = 64;
        private const int LegacyCalibrationBufferLength = 26;
        private const int MinCalibrationLength = 22;

        private readonly object _syncRoot = new();
        private readonly ISamTransport _transport;
        private readonly Dictionary<byte, FanCalibration> _calibrationCache = new();
        private readonly Dictionary<byte, long> _calibrationRetryAtMs = new();
        private readonly Dictionary<byte, (FanCeilingTransport Transport, int CeilingRpm)> _activeCeilings = new();
        private SamFanCapabilities? _capabilities;
        private int _failedProbeAttempts;
        private long _nextProbeAtMs;
        private long _nextFallbackCheckAtMs;
        private long _nextCapabilityRefreshAtMs;
        private bool _disposed;

        /// <summary>Opens the Surface Serial Hub and SMF Core drivers.</summary>
        public SurfaceSamClient()
            : this(new Win32SamTransport())
        {
        }

        /// <summary>Uses the given transport, which this client then owns and disposes.</summary>
        public SurfaceSamClient(ISamTransport transport)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        }

        /// <summary>
        /// The last probed fan capabilities without blocking on a fresh hardware probe. Returns
        /// <see cref="SamFanCapabilities.Empty"/> before the first probe finishes.
        /// </summary>
        public SamFanCapabilities CachedFanCapabilities
        {
            get
            {
                lock (_syncRoot)
                {
                    return _capabilities ?? SamFanCapabilities.Empty;
                }
            }
        }

        public bool IsDirectSamAvailable
        {
            get
            {
                lock (_syncRoot)
                {
                    return !_disposed && _transport.IsSshAvailable;
                }
            }
        }

        public bool IsSmfTelemetryAvailable
        {
            get
            {
                lock (_syncRoot)
                {
                    return !_disposed && _transport.IsSmfAvailable;
                }
            }
        }

        public bool TryReadFanRpm(out int rpm, byte fanInstance = 1)
            => TryReadFanRpm(out rpm, out _, fanInstance);

        public bool TryReadFanRpm(out int rpm, out bool isDirectSam, byte fanInstance = 1)
        {
            rpm = 0;
            isDirectSam = false;
            lock (_syncRoot)
            {
                if (_capabilities is { ProbeState: CapabilityProbeState.Confirmed, FanCount: 0 })
                    return false;

                if (TryReadTachRpm(fanInstance, out int tachRpm))
                {
                    rpm = tachRpm;
                    isDirectSam = true;
                    return true;
                }
            }

            // Fallback to SMF Core target RPM channel (0x65) when running unprivileged
            if (TryReadSmfChannel(GUID_SMF_FAN_INTERFACE, SmfChannelFanActiveRpm, out long smfRpm) && smfRpm >= 0)
            {
                rpm = (int)smfRpm;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Reads every fan the probe found: each one's tachometer through the SAM, or, without the
        /// SAM (or before any fan is confirmed), fan 1's speed from SMF. False when nothing was read.
        /// </summary>
        public bool TryReadAllFanRpm(out IReadOnlyList<FanRpmReading> readings)
        {
            SamFanCapabilities caps = GetFanCapabilities();
            var list = new List<FanRpmReading>(Math.Max(1, caps.FanCount));

            if (IsDirectSamAvailable && caps.ProbeState == CapabilityProbeState.Confirmed)
            {
                // Only the instances the probe confirmed are read: reading one that does not exist
                // stalls the SAM. A device the probe found fanless is not read at all.
                if (caps.FanCount > 0)
                {
                    lock (_syncRoot)
                    {
                        foreach (FanCapabilities fan in caps.Fans)
                        {
                            if (TryReadTachRpm(fan.Instance, out int rpm))
                                list.Add(new FanRpmReading(fan.Instance, rpm, true));
                        }
                    }

                    // A missed tach read on fan 1 falls back to SMF, as TryReadFanRpm does.
                    if (!list.Exists(r => r.Instance == 1) && TryReadSmfFanRpm(out int smfRpm))
                        list.Insert(0, new FanRpmReading(1, smfRpm, false));
                }
            }
            else if (TryReadSmfFanRpm(out int smfRpm))
            {
                list.Add(new FanRpmReading(1, smfRpm, false));
            }

            readings = list;
            return list.Count > 0;
        }

        public bool TrySetFanRpm(ushort targetRpm, byte fanInstance = 1)
        {
            ushort effectiveRpm = targetRpm == 0
                ? (ushort)0
                : Math.Clamp(targetRpm, MinManualFanRpm, MaxManualFanRpm);

            // TC=0x05 (Fan), TID=0x01, IID=fanInstance, HasResponse=0x00, CID=0x0B (SetMinFanRpm), PayloadLen=0x0002
            return SshRequest(SamFanFrames.SetMinRpm(fanInstance, effectiveRpm), null, out _);
        }

        /// <summary>
        /// Sets the SAM acoustic ceiling in dB(A) SPL (CID=0x0C). Pass 0 to clear the ceiling and
        /// return to firmware defaults.
        /// </summary>
        public bool TrySetMaxFanSpl(float maxSpl, byte fanInstance = 1)
            => TrySetMaxFanSplCore(maxSpl, fanInstance, null);

        /// <summary>
        /// Sets the SAM acoustic ceiling in sones (CID=0x15), on models whose SMF exposes the sones
        /// channel. Pass 0 to clear the ceiling and return to firmware defaults.
        /// </summary>
        public bool TrySetMaxFanSones(byte maxSones, byte fanInstance = 1)
            => TrySetMaxFanSonesCore(maxSones, fanInstance, null);

        /// <summary>
        /// The RPM the fan's active acoustic ceiling corresponds to, when a ceiling set by this
        /// client is in force and its RPM is known.
        /// </summary>
        public bool TryGetActiveCeilingRpm(byte fanInstance, out int ceilingRpm)
        {
            lock (_syncRoot)
            {
                if (_activeCeilings.TryGetValue(fanInstance, out var active) && active.CeilingRpm > 0)
                {
                    ceilingRpm = active.CeilingRpm;
                    return true;
                }

                ceilingRpm = 0;
                return false;
            }
        }

        /// <summary>
        /// Reads the SAM fan SPL-to-RPM linear calibration (CID=0x06): RPM = slope * SPL + intercept.
        /// </summary>
        public bool TryReadFanCalibration(out float splSlope, out float splIntercept, byte fanInstance = 1)
        {
            splSlope = 0;
            splIntercept = 0;
            if (TryGetFanCalibration(out FanCalibration? calibration, fanInstance) && calibration?.Linear is FanCurveLinear linear)
            {
                splSlope = linear.Slope;
                splIntercept = linear.Intercept;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Reads the fan's calibration block (CID=0x06): its RPM limits and acoustic curve(s). A good
        /// read is kept for the life of the client; a failed one is not retried for 30 seconds.
        /// </summary>
        public bool TryGetFanCalibration(out FanCalibration? calibration, byte fanInstance = 1)
        {
            lock (_syncRoot)
            {
                if (_calibrationCache.TryGetValue(fanInstance, out FanCalibration? cached))
                {
                    calibration = cached;
                    return true;
                }

                calibration = null;
                long now = Environment.TickCount64;
                if (_calibrationRetryAtMs.TryGetValue(fanInstance, out long retryAt) && now < retryAt)
                    return false;

                if (TryReadCalibrationBlock(fanInstance, out byte[] block, out int length) &&
                    FanCalibration.TryParse(block, length, out FanCalibration? parsed) && parsed != null)
                {
                    _calibrationCache[fanInstance] = parsed;
                    _calibrationRetryAtMs.Remove(fanInstance);
                    calibration = parsed;
                    return true;
                }

                _calibrationRetryAtMs[fanInstance] = Environment.TickCount64 + CalibrationRetryIntervalMs;
                return false;
            }
        }

        /// <summary>
        /// Reads how many fans the SAM drives (CID=0x03). False when the SAM does not answer or
        /// reports more than <see cref="MaxFanInstances"/>.
        /// </summary>
        public bool TryReadFanCount(out int fanCount)
        {
            fanCount = 0;
            byte[] outBuf = new byte[8];
            // TC=0x05 (Fan), TID=0x01, IID=0x01, HasResponse=0x01, CID=0x03, PayloadLen=0x0000
            if (SshRequest(SamFanFrames.GetFanCount(1), outBuf, out uint bytesRet) && bytesRet >= 1 && outBuf[0] <= MaxFanInstances)
            {
                fanCount = outBuf[0];
                return true;
            }

            return false;
        }

        /// <summary>
        /// What this device's fans are and how they can be driven, probed from the SAM and SMF the
        /// first time it is asked for. The same instance comes back until a later probe changes
        /// something; a fan once confirmed is never dropped unless <paramref name="forceReprobe"/>.
        /// Without the SAM the answer is only a guess from SMF telemetry and is asked again later.
        /// </summary>
        public SamFanCapabilities GetFanCapabilities(bool forceReprobe = false)
        {
            lock (_syncRoot)
            {
                if (_disposed)
                    return _capabilities ?? SamFanCapabilities.Empty;

                long now = Environment.TickCount64;
                if (forceReprobe)
                {
                    _failedProbeAttempts = 0;
                    _nextProbeAtMs = 0;
                    _nextFallbackCheckAtMs = 0;
                    _nextCapabilityRefreshAtMs = 0;
                    _calibrationRetryAtMs.Clear();
                }

                SamFanCapabilities? current = _capabilities;
                if (!forceReprobe && current != null && current.ProbeState == CapabilityProbeState.Confirmed)
                    return RefreshConfirmed(current, now);

                if (_transport.IsSshAvailable)
                {
                    if (!forceReprobe && current != null && now < _nextProbeAtMs)
                        return current;

                    return Publish(ProbeSam(), forceReprobe);
                }

                if (!forceReprobe && current != null && now < _nextFallbackCheckAtMs)
                    return current;

                _nextFallbackCheckAtMs = now + SmfFallbackRecheckMs;
                return Publish(BuildSmfFallback(), forceReprobe);
            }
        }

        /// <summary>
        /// Drives both the minimum RPM floor (CID=0x0B) and the acoustic ceiling (CID=0x0C in SPL,
        /// or CID=0x15 in sones where that is the device's channel) so the fan can be controlled
        /// both up and down, including when plugged in and charging. Passing 0 clears both
        /// overrides. When <paramref name="applyCeiling"/> is false, the acoustic ceiling is
        /// cleared while keeping the RPM floor active.
        /// </summary>
        public bool TrySetFanTargetRpm(ushort targetRpm, byte fanInstance = 1, bool applyCeiling = true)
        {
            FanCapabilities fan = GetFanForWrite(fanInstance, out SamFanCapabilities caps);
            return TrySetFanTargetRpm(fan, caps, targetRpm, applyCeiling);
        }

        /// <summary>
        /// <see cref="TrySetFanTargetRpm(ushort, byte, bool)"/> for every fan the probe confirmed,
        /// fan 1 first. Every fan is attempted even if one fails; true only if all succeeded.
        /// With confirmed zero fans nothing is sent and a clear returns true; when the probe has not
        /// confirmed zero fans (NotProbed or Inconclusive), returns false so recovery markers stay.
        /// </summary>
        public bool TrySetAllFansTargetRpm(ushort targetRpm, bool applyCeiling = true)
            => TrySetAllFansTargetRpmCore(targetRpm, applyCeiling, requireCeilingClear: false);

        /// <summary>
        /// Clears floor and ceiling overrides on all fans for crash recovery, requiring the ceiling
        /// clear command to succeed even when this process did not set the ceiling.
        /// </summary>
        internal bool TryClearAllFansForRecovery()
            => TrySetAllFansTargetRpmCore(0, applyCeiling: true, requireCeilingClear: true);

        private bool TrySetAllFansTargetRpmCore(ushort targetRpm, bool applyCeiling, bool requireCeilingClear)
        {
            SamFanCapabilities caps = GetFanCapabilities();
            if (caps.FanCount == 0)
                return targetRpm == 0 && caps.ProbeState == CapabilityProbeState.Confirmed;

            // Fans that can only be read: nothing can be set, and nothing needs clearing only when confirmed.
            if (!caps.CanControl)
                return targetRpm == 0 && caps.ProbeState == CapabilityProbeState.Confirmed;

            bool allOk = true;
            foreach (FanCapabilities fan in caps.Fans)
            {
                allOk &= TrySetFanTargetRpm(fan, caps, targetRpm, applyCeiling, requireCeilingClear);
            }

            return allOk;
        }

        public bool TrySetFanProfile(byte profile, byte fanInstance = 1)
        {
            // TC=0x05 (Fan), TID=0x01, IID=fanInstance, HasResponse=0x00, CID=0x0E, PayloadLen=0x0001
            return SshRequest(SamFanFrames.SetFanProfile(fanInstance, profile), null, out _);
        }

        /// <summary>
        /// Sets the fan profile on every fan the probe confirmed. Every fan is attempted; true only
        /// if all succeeded. With no fans nothing is sent and the result is true.
        /// </summary>
        public bool TrySetAllFansProfile(byte profile)
        {
            SamFanCapabilities caps = GetFanCapabilities();
            if (caps.FanCount == 0)
                return true;

            if (!caps.CanControl)
                return false;

            bool allOk = true;
            foreach (FanCapabilities fan in caps.Fans)
            {
                allOk &= TrySetFanProfile(profile, fan.Instance);
            }

            return allOk;
        }

        public bool TryReadSmfFanProfile(out int profile)
        {
            profile = 2;
            if (TryReadSmfChannel(GUID_SMF_FAN_INTERFACE, SmfChannelFanProfile, out long val))
            {
                profile = (int)val;
                return true;
            }
            return false;
        }

        public bool TryReadPowerLimits(out double pl1Watts, out double pl2Watts)
        {
            pl1Watts = 0;
            pl2Watts = 0;
            bool ok1 = TryReadSmfChannel(GUID_SMF_POWER_LIMITS, 0x01, out long rawCh1Mw);
            bool ok2 = TryReadSmfChannel(GUID_SMF_POWER_LIMITS, 0x02, out long rawCh2Mw);
            double w1 = (ok1 && rawCh1Mw > 0) ? Math.Round(rawCh1Mw / 1000.0, 1) : 0;
            double w2 = (ok2 && rawCh2Mw > 0) ? Math.Round(rawCh2Mw / 1000.0, 1) : 0;

            if (w1 > 0 && w2 > 0)
            {
                pl1Watts = Math.Min(w1, w2);
                pl2Watts = Math.Max(w1, w2);
            }
            else
            {
                // Channel 0x02 is sustained O_CPU_AVG (PL1); channel 0x01 is burst limit (PL2).
                pl1Watts = w2;
                pl2Watts = w1;
            }

            return w1 > 0 || w2 > 0;
        }

        public bool TryReadPackagePower(out double packageWatts)
        {
            packageWatts = 0;
            if (TryReadSmfChannel(GUID_SMF_PROCESSOR_POWER, 0x01, out long rawMw) && rawMw > 0)
            {
                packageWatts = Math.Round(rawMw / 1000.0, 1);
                return true;
            }
            return false;
        }

        public bool TryReadSmfChannel(Guid interfaceGuid, uint channelId, out long value)
            => TryQuerySmfChannel(interfaceGuid, channelId, SmfSubCommand.DataGet, out value);

        public bool TryQuerySmfChannel(Guid interfaceGuid, uint channelId, SmfSubCommand subCommand, out long value)
        {
            value = 0;
            lock (_syncRoot)
            {
                if (_disposed)
                    return false;

                byte[] outBuf = new byte[16];
                if (_transport.SmfRequest(SamFanFrames.SmfQuery(interfaceGuid, channelId, subCommand), outBuf, out uint bytesRet) && bytesRet >= 8)
                {
                    value = BitConverter.ToInt64(outBuf, 0);
                    return true;
                }

                return false;
            }
        }

        /// <summary>
        /// Whether an SMF channel exists: present if it can be read; otherwise SMF's own answer to
        /// "does this channel's domain exist"; unknown when SMF cannot be asked or does not answer.
        /// </summary>
        public SmfChannelPresence GetSmfChannelPresence(Guid interfaceGuid, uint channelId)
        {
            lock (_syncRoot)
            {
                if (_disposed || !_transport.IsSmfAvailable)
                    return SmfChannelPresence.Unknown;

                if (TryQuerySmfChannel(interfaceGuid, channelId, SmfSubCommand.DataGet, out _))
                    return SmfChannelPresence.Present;

                if (TryQuerySmfChannel(interfaceGuid, channelId, SmfSubCommand.DomainExistGet, out long exists))
                    return exists != 0 ? SmfChannelPresence.Present : SmfChannelPresence.Absent;

                return SmfChannelPresence.Unknown;
            }
        }

        private bool TrySetFanTargetRpm(FanCapabilities fan, SamFanCapabilities caps, ushort targetRpm, bool applyCeiling, bool requireCeilingClear = false)
        {
            byte fanInstance = fan.Instance;
            if (targetRpm == 0)
            {
                bool hadCeiling = HasActiveCeiling(fanInstance);
                bool floorCleared = TrySetFanRpm(0, fanInstance);
                if (fan.CeilingTransport == FanCeilingTransport.None && !hadCeiling && !requireCeilingClear)
                    return floorCleared;

                bool ceilingCleared = TryClearCeiling(fan, caps);
                return floorCleared && (ceilingCleared || (!hadCeiling && !requireCeilingClear));
            }

            ushort effectiveRpm = Math.Clamp(targetRpm, fan.MinManualRpm, fan.MaxManualRpm);
            bool floorSet = TrySetFanRpm(effectiveRpm, fanInstance);

            if (!applyCeiling)
            {
                bool hadCeiling = HasActiveCeiling(fanInstance);
                if (fan.CeilingTransport == FanCeilingTransport.None && !hadCeiling && !requireCeilingClear)
                    return floorSet;

                bool ceilingCleared = TryClearCeiling(fan, caps);
                return floorSet && (ceilingCleared || !hadCeiling);
            }

            FanCeilingPlan plan = SamFanCapabilities.ComputeCeilingPlan(effectiveRpm, fan.Calibration, fan.CeilingTransport);
            if (plan.IsCleared)
            {
                // Do not clamp the ceiling below the requested floor; clear the ceiling instead.
                // A fan with no ceiling transport and no ceiling in force has nothing to clear.
                if (fan.CeilingTransport == FanCeilingTransport.None && !HasActiveCeiling(fanInstance))
                    return floorSet;

                bool ceilingCleared = TryClearCeiling(fan, caps);
                return floorSet && ceilingCleared;
            }

            bool ceilingSet = plan.Transport == FanCeilingTransport.Sones
                ? TrySetMaxFanSonesCore((byte)plan.RawValue, fanInstance, plan.ExpectedCeilingRpm)
                : TrySetMaxFanSplCore((float)plan.RawValue, fanInstance, plan.ExpectedCeilingRpm);
            return floorSet && ceilingSet;
        }

        // Clears the fan's ceiling on the channel it was set through, else the fan's own channel.
        // A fan with no resolved ceiling transport clears sones (0x15) on sones-only devices and
        // SPL (0x0C) on all other devices, so crash recovery cleans leftover ceilings without ever
        // sending the wrong command across transports.
        private bool TryClearCeiling(FanCapabilities fan, SamFanCapabilities caps)
        {
            FanCeilingTransport transport;
            lock (_syncRoot)
            {
                transport = _activeCeilings.TryGetValue(fan.Instance, out var active)
                    ? active.Transport
                    : fan.CeilingTransport;
            }

            switch (transport)
            {
                case FanCeilingTransport.Sones:
                    return TrySetMaxFanSones(0, fan.Instance);
                case FanCeilingTransport.Spl:
                    return TrySetMaxFanSpl(0.0f, fan.Instance);
                default:
                    return caps.IsSonesOnly
                        ? TrySetMaxFanSones(0, fan.Instance)
                        : TrySetMaxFanSpl(0.0f, fan.Instance);
            }
        }

        private bool HasActiveCeiling(byte fanInstance)
        {
            lock (_syncRoot)
            {
                return _activeCeilings.ContainsKey(fanInstance);
            }
        }

        private bool TrySetMaxFanSplCore(float maxSpl, byte fanInstance, int? ceilingRpm)
        {
            lock (_syncRoot)
            {
                // TC=0x05 (Fan), TID=0x01, IID=fanInstance, HasResponse=0x00, CID=0x0C (SetMaxFanSpl), PayloadLen=0x0004
                bool ok = SshRequest(SamFanFrames.SetMaxSpl(fanInstance, maxSpl), null, out _);
                if (ok)
                {
                    if (maxSpl > 0.0f)
                        _activeCeilings[fanInstance] = (FanCeilingTransport.Spl, ceilingRpm ?? EstimateCeilingRpm(fanInstance, FanCeilingTransport.Spl, maxSpl));
                    else
                        _activeCeilings.Remove(fanInstance);
                }
                return ok;
            }
        }

        private bool TrySetMaxFanSonesCore(byte maxSones, byte fanInstance, int? ceilingRpm)
        {
            lock (_syncRoot)
            {
                // TC=0x05 (Fan), TID=0x01, IID=fanInstance, HasResponse=0x00, CID=0x15 (SetMaxFanSones), PayloadLen=0x0001
                bool ok = SshRequest(SamFanFrames.SetMaxSones(fanInstance, maxSones), null, out _);
                if (ok)
                {
                    if (maxSones > 0)
                        _activeCeilings[fanInstance] = (FanCeilingTransport.Sones, ceilingRpm ?? EstimateCeilingRpm(fanInstance, FanCeilingTransport.Sones, maxSones));
                    else
                        _activeCeilings.Remove(fanInstance);
                }
                return ok;
            }
        }

        // The RPM a ceiling set directly (not through a target) corresponds to, from a calibration
        // already read; 0 when it is not known. Never reads the SAM.
        private int EstimateCeilingRpm(byte fanInstance, FanCeilingTransport transport, double rawValue)
        {
            if (!_calibrationCache.TryGetValue(fanInstance, out FanCalibration? calibration))
                return 0;

            double rpm = transport == FanCeilingTransport.Spl && calibration.Linear is FanCurveLinear linear
                ? FanCalibration.Evaluate(linear, rawValue)
                : calibration.Quadratic is FanCurveQuadratic quadratic
                    ? FanCalibration.Evaluate(quadratic, rawValue)
                    : double.NaN;

            return double.IsFinite(rpm) && rpm > 0 && rpm < int.MaxValue ? (int)Math.Round(rpm) : 0;
        }

        // The fan a single-fan write applies to: the probe's entry for it, or, for an instance the
        // probe did not list, what is known about it. Only instance 1 is read on demand (as it
        // always was); other instances are never probed from here.
        private FanCapabilities GetFanForWrite(byte fanInstance, out SamFanCapabilities caps)
        {
            caps = GetFanCapabilities();
            foreach (FanCapabilities fan in caps.Fans)
            {
                if (fan.Instance == fanInstance)
                    return fan;
            }

            FanCalibration? calibration = null;
            if (fanInstance == 1)
            {
                TryGetFanCalibration(out calibration, 1);
            }
            else
            {
                lock (_syncRoot)
                {
                    _calibrationCache.TryGetValue(fanInstance, out calibration);
                }
            }

            return BuildFan(fanInstance, calibration, caps.SplChannel, caps.SonesChannel);
        }

        private SamFanCapabilities ProbeSam()
        {
            // CID 0x03 goes first: a tach read (CID 0x01) of an instance that does not exist stalls
            // the SAM for about ten seconds, so no instance beyond the reported count is read.
            int confirmed = 0;
            if (TryReadFanCount(out int reported))
            {
                if (reported == 0)
                {
                    _failedProbeAttempts = 0;
                    _nextProbeAtMs = long.MaxValue;
                    return PassiveCapabilities();
                }

                for (int instance = 1; instance <= reported; instance++)
                {
                    if (!TryReadTachRpm((byte)instance, out _))
                        break;
                    confirmed++;
                }
            }
            else if (TryReadTachRpm(1, out _))
            {
                // No fan count from this SAM: instance 1 is the only one it is safe to try.
                confirmed = 1;
            }

            long now = Environment.TickCount64;
            if (confirmed == 0)
            {
                _failedProbeAttempts++;
                _nextProbeAtMs = now + (_failedProbeAttempts >= MaxProbeAttempts ? ProbeBackoffIntervalMs : ProbeRetryIntervalMs);
                return new SamFanCapabilities(
                    CapabilityProbeState.Inconclusive, null, SmfChannelPresence.Unknown, SmfChannelPresence.Unknown,
                    FanControlSupport.None, CoolingArchitecture.Unknown, 0, 0);
            }

            _failedProbeAttempts = 0;
            _nextProbeAtMs = long.MaxValue;
            _nextCapabilityRefreshAtMs = now + CalibrationRetryIntervalMs;

            SmfChannelPresence spl = GetSmfChannelPresence(GUID_SMF_FAN_INTERFACE, SmfChannelFanMaxSpl);
            SmfChannelPresence sones = GetSmfChannelPresence(GUID_SMF_FAN_INTERFACE, SmfChannelFanMaxSones);
            var fans = new List<FanCapabilities>(confirmed);
            for (int instance = 1; instance <= confirmed; instance++)
            {
                TryGetFanCalibration(out FanCalibration? calibration, (byte)instance);
                fans.Add(BuildFan((byte)instance, calibration, spl, sones));
            }

            return ConfirmedCapabilities(fans, spl, sones);
        }

        // A confirmed probe is kept, but a fan left without a ceiling transport (its calibration
        // could not be read, or SMF did not answer) is looked at again now and then, so a read
        // that failed once does not leave the fan floor-only for the whole session.
        private SamFanCapabilities RefreshConfirmed(SamFanCapabilities current, long now)
        {
            if (current.FanCount == 0 || now < _nextCapabilityRefreshAtMs)
                return current;

            bool anyWithoutCeiling = false;
            foreach (FanCapabilities fan in current.Fans)
            {
                if (fan.CeilingTransport == FanCeilingTransport.None)
                {
                    anyWithoutCeiling = true;
                    break;
                }
            }

            if (!anyWithoutCeiling)
            {
                _nextCapabilityRefreshAtMs = long.MaxValue;
                return current;
            }

            _nextCapabilityRefreshAtMs = now + CalibrationRetryIntervalMs;
            if (!_transport.IsSshAvailable)
                return current;

            SmfChannelPresence spl = current.SplChannel != SmfChannelPresence.Unknown
                ? current.SplChannel
                : GetSmfChannelPresence(GUID_SMF_FAN_INTERFACE, SmfChannelFanMaxSpl);
            SmfChannelPresence sones = current.SonesChannel != SmfChannelPresence.Unknown
                ? current.SonesChannel
                : GetSmfChannelPresence(GUID_SMF_FAN_INTERFACE, SmfChannelFanMaxSones);

            var fans = new List<FanCapabilities>(current.FanCount);
            foreach (FanCapabilities fan in current.Fans)
            {
                FanCalibration? calibration = fan.Calibration;
                if (calibration == null)
                    TryGetFanCalibration(out calibration, fan.Instance);
                fans.Add(BuildFan(fan.Instance, calibration, spl, sones));
            }

            return Publish(ConfirmedCapabilities(fans, spl, sones), force: false);
        }

        // Without the SAM, an SMF fan reading shows there is a fan, but not how many or how to
        // drive them, so it is reported read-only and not kept as a probe result.
        private SamFanCapabilities BuildSmfFallback()
        {
            if (TryReadSmfFanRpm(out _))
            {
                var fan = new FanCapabilities(1, null, FanCeilingTransport.None, MinManualFanRpm, MaxManualFanRpm);
                return new SamFanCapabilities(
                    CapabilityProbeState.NotProbed, new[] { fan }, SmfChannelPresence.Unknown, SmfChannelPresence.Unknown,
                    FanControlSupport.ReadOnly, CoolingArchitecture.FirmwareManaged, MinManualFanRpm, MaxManualFanRpm);
            }

            return new SamFanCapabilities(
                CapabilityProbeState.NotProbed, null, SmfChannelPresence.Unknown, SmfChannelPresence.Unknown,
                FanControlSupport.None, CoolingArchitecture.FirmwareManaged, 0, 0);
        }

        private SamFanCapabilities Publish(SamFanCapabilities candidate, bool force)
        {
            SamFanCapabilities? current = _capabilities;
            if (current != null)
            {
                // A fan once found is not dropped by a later look that found none, unless forced.
                if (!force && current.FanCount > 0 && candidate.FanCount == 0)
                    return current;

                if (current.IsEquivalentTo(candidate))
                    return current;
            }

            _capabilities = candidate;
            return candidate;
        }

        private static SamFanCapabilities PassiveCapabilities()
            => new(CapabilityProbeState.Confirmed, null, SmfChannelPresence.Unknown, SmfChannelPresence.Unknown,
                   FanControlSupport.None, CoolingArchitecture.Passive, 0, 0);

        private static SamFanCapabilities ConfirmedCapabilities(List<FanCapabilities> fans, SmfChannelPresence spl, SmfChannelPresence sones)
        {
            ushort minRpm = 0;
            ushort maxRpm = ushort.MaxValue;
            bool anyCeiling = false;
            foreach (FanCapabilities fan in fans)
            {
                minRpm = Math.Max(minRpm, fan.MinManualRpm);
                maxRpm = Math.Min(maxRpm, fan.MaxManualRpm);
                anyCeiling |= fan.CeilingTransport != FanCeilingTransport.None;
            }

            return new SamFanCapabilities(
                CapabilityProbeState.Confirmed, fans, spl, sones,
                anyCeiling ? FanControlSupport.FloorAndCeiling : FanControlSupport.FloorOnly,
                CoolingArchitecture.SamFan, minRpm, maxRpm);
        }

        private static FanCapabilities BuildFan(byte fanInstance, FanCalibration? calibration, SmfChannelPresence spl, SmfChannelPresence sones)
        {
            FanCeilingTransport transport = SamFanCapabilities.ResolveCeilingTransport(calibration, spl, sones);
            ushort maxRpm = calibration != null && calibration.MaxRpm > MinManualFanRpm
                ? Math.Min(MaxManualFanRpm, calibration.MaxRpm)
                : MaxManualFanRpm;
            return new FanCapabilities(fanInstance, calibration, transport, MinManualFanRpm, maxRpm);
        }

        private bool TryReadTachRpm(byte fanInstance, out int rpm)
        {
            rpm = 0;
            byte[] outBuf = new byte[2];
            // TC=0x05 (Fan), TID=0x01, IID=fanInstance, HasResponse=0x01, CID=0x01, PayloadLen=0x0000
            if (SshRequest(SamFanFrames.ReadRpm(fanInstance), outBuf, out uint bytesRet) && bytesRet >= 2)
            {
                rpm = BitConverter.ToUInt16(outBuf, 0);
                return true;
            }

            return false;
        }

        private bool TryReadSmfFanRpm(out int rpm)
        {
            rpm = 0;
            if (TryReadSmfChannel(GUID_SMF_FAN_INTERFACE, SmfChannelFanActiveRpm, out long smfRpm) && smfRpm >= 0 && smfRpm <= int.MaxValue)
            {
                rpm = (int)smfRpm;
                return true;
            }

            return false;
        }

        // 64 bytes first (room for every known block); a driver that rejects a buffer that size
        // gets the 26 bytes the Surface Pro 9 has always been asked with.
        private bool TryReadCalibrationBlock(byte fanInstance, out byte[] block, out int length)
        {
            byte[] request = SamFanFrames.ReadCalibration(fanInstance);
            block = new byte[CalibrationBufferLength];
            if (!SshRequest(request, block, out uint bytesRet) || bytesRet < MinCalibrationLength)
            {
                block = new byte[LegacyCalibrationBufferLength];
                if (!SshRequest(request, block, out bytesRet) || bytesRet < MinCalibrationLength)
                {
                    length = 0;
                    return false;
                }
            }

            length = (int)Math.Min(bytesRet, (uint)block.Length);
            return true;
        }

        private bool SshRequest(byte[] request, byte[]? response, out uint bytesReturned)
        {
            lock (_syncRoot)
            {
                if (_disposed)
                {
                    bytesReturned = 0;
                    return false;
                }

                return _transport.SshRequest(request, response, out bytesReturned);
            }
        }

        public void Dispose()
        {
            lock (_syncRoot)
            {
                if (_disposed) return;
                _disposed = true;
                _transport.Dispose();
            }
        }
    }
}
