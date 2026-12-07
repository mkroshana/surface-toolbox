using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using SurfaceToolbox.Core.Models;
using SurfaceToolbox.Core.Profiles;

namespace SurfaceToolbox.Core.Hardware
{
    public class SurfacePowerManager : IDisposable
    {
        /// <summary>How far the measured fan speed may sit from the requested RPM and still count as applied.</summary>
        public const int FanTargetToleranceRpm = 350;

        // Worst case from a stopped or full-speed fan: ~4.5 s firmware start delay plus ramp/descent.
        private const long FanTargetSettleMs = 35000;

        // Thermal guardrail: if a manual acoustic ceiling (CID 0x0C, or 0x15 in sones) is holding the
        // fans down while temperatures climb near thermal throttling, release the ceiling until the
        // device cools.
        private const double ThermalSafetyReleaseCelsius = 85.0;
        private const double ThermalSafetyThrottleReleaseCelsius = 82.0;
        private const double ThermalSafetyReengageCelsius = 78.0;

        private Guid _activeSchemeGuid;
        private StockSettingsBackup _stockBackup = new();
        private SessionBaseline? _sessionBaseline;
        private long _targetSetTickMs;
        private readonly string _backupFilePath;
        private readonly string _sessionBaselinePath;
        private readonly SurfaceSamClient _samClient;
        private readonly object _fanLock = new();
        private volatile ushort _activeTargetRpm;
        private volatile byte _activeSamFanProfile = 2;
        private volatile bool _keepAliveRpmActive;
        private volatile bool _thermalSafetyCeilingReleased;
        private bool _hasSurfaceOverlaySetting = true;
        private bool _samModified;
        private bool _pendingRecoveryCeilingClear;
        private bool _powerModified;
        private bool _disposed;

        /// <summary>Raised after a power mode is applied, with the power source it was applied to.</summary>
        public event Action<CoolingProfile, PowerSource>? ProfileApplied;

        public SurfacePowerManager()
            : this(new SurfaceSamClient())
        {
        }

        /// <summary>
        /// Uses the given SAM client, which this manager then owns and disposes, and keeps its
        /// files (stock backup, session baseline) in <paramref name="appDataDir"/>, or in the app's
        /// data folder when that is null.
        /// </summary>
        public SurfacePowerManager(SurfaceSamClient samClient, string? appDataDir = null)
        {
            _samClient = samClient ?? throw new ArgumentNullException(nameof(samClient));

            string appDir;
            if (string.IsNullOrWhiteSpace(appDataDir))
            {
                // Carries over the data folder from when the app was called Surface Fan Control.
                appDir = AppDataFolder.Path;
            }
            else
            {
                appDir = appDataDir;
                Directory.CreateDirectory(appDir);
            }

            _backupFilePath = Path.Combine(appDir, "stock_settings_backup.json");
            _sessionBaselinePath = Path.Combine(appDir, "session_baseline.json");

            Initialize();
            LoadPendingSessionBaseline();
        }

        public SurfaceSamClient SamClient => _samClient;

        public StockSettingsBackup StockBackup => _stockBackup;

        public ushort ActiveTargetRpm => _activeTargetRpm;

        public bool IsDirectSamAvailable => _samClient.IsDirectSamAvailable;

        /// <summary>The fans this device has and how they can be driven, probed from the hardware on first use.</summary>
        public SamFanCapabilities FanCapabilities => _samClient.GetFanCapabilities();

        /// <summary>Last probed fan capabilities without triggering a synchronous hardware probe.</summary>
        public SamFanCapabilities CachedFanCapabilities => _samClient.CachedFanCapabilities;

        /// <summary>True when the SAM can be reached and has at least one fan the app can drive.</summary>
        public bool CanControlFan => _samClient.IsDirectSamAvailable && FanCapabilities.CanControl;

        /// <summary>Cached check of whether the SAM can be reached and has a controllable fan.</summary>
        public bool CachedCanControlFan => _samClient.IsDirectSamAvailable && CachedFanCapabilities.CanControl;

        /// <summary>
        /// True when the most recent profile apply or stock restore could not switch the
        /// Windows power mode overlay.
        /// </summary>
        public bool LastOverlayFailed { get; private set; }

        /// <summary>
        /// True when the most recent profile apply or stock restore reached the SAM but its
        /// fan RPM command failed.
        /// </summary>
        public bool LastFanCommandFailed { get; private set; }

        /// <summary>True when the most recent profile apply failed to write a power-plan index.</summary>
        public bool LastPlanWriteFailed { get; private set; }

        /// <summary>True when the thermal safety guardrail has temporarily released the SAM acoustic ceiling.</summary>
        public bool IsThermalSafetyActive => _thermalSafetyCeilingReleased;

        /// <summary>
        /// Compares fan 1's measured speed with the RPM last requested from the SAM. The SAM accepts
        /// an RPM command even when its own thermal control then ignores it, so the command's result
        /// alone does not show whether the fan is following the request.
        /// </summary>
        public FanTargetState EvaluateFanTarget(int measuredRpm) => EvaluateFanTarget(measuredRpm, 1);

        /// <summary>
        /// Compares one fan's measured speed with the RPM last requested. Where the fan's acoustic
        /// ceiling had to be rounded up above the target (a sones ceiling is whole sones), the fan
        /// may settle anywhere up to that ceiling, so the upper tolerance grows by the difference.
        /// </summary>
        public FanTargetState EvaluateFanTarget(int measuredRpm, byte fanInstance)
        {
            int target = _activeTargetRpm;
            if (target <= 0)
                return FanTargetState.Auto;

            int slack = _samClient.TryGetActiveCeilingRpm(fanInstance, out int ceilingRpm) && ceilingRpm > target
                ? ceilingRpm - target
                : 0;

            if (measuredRpm >= target - FanTargetToleranceRpm && measuredRpm <= target + FanTargetToleranceRpm + slack)
                return FanTargetState.Applied;

            if (Environment.TickCount64 - Interlocked.Read(ref _targetSetTickMs) < FanTargetSettleMs)
                return FanTargetState.Settling;

            return measuredRpm > target ? FanTargetState.HeldAboveTarget : FanTargetState.NotApplied;
        }

        /// <summary>The power source the device is running on right now.</summary>
        public PowerSource CurrentPowerSource => IsOnAcPower() ? PowerSource.PluggedIn : PowerSource.Battery;

        /// <summary>
        /// The power mode Windows uses on the given source. Null when it cannot be read: on a
        /// Windows build without per-source calls, only the source in use is known.
        /// </summary>
        public Guid? GetConfiguredOverlay(PowerSource source)
        {
            if (NativePower.TryGetConfiguredPowerMode(source, out Guid mode))
                return mode;

            return source == CurrentPowerSource ? GetEffectiveOverlayGuid() : null;
        }

        // Sets one source's power mode. The source in use goes through PowerSetActiveOverlayScheme,
        // which also makes SMF pick up the change at once; the other source can only be reached
        // through the per-source call.
        private uint SetOverlay(PowerSource source, Guid overlay)
        {
            return source == CurrentPowerSource
                ? NativePower.PowerSetActiveOverlayScheme(ref overlay)
                : NativePower.SetConfiguredPowerMode(source, overlay);
        }

        public Guid GetEffectiveOverlayGuid()
        {
            if (NativePower.PowerGetEffectiveOverlayScheme(out Guid effectiveOverlay) == NativePower.ERROR_SUCCESS)
            {
                return effectiveOverlay;
            }
            return NativePower.GUID_OVERLAY_BALANCED;
        }

        public void Initialize()
        {
            RefreshActiveScheme();
            _hasSurfaceOverlaySetting = ProbeSurfaceOverlaySetting();

            if (File.Exists(_backupFilePath))
            {
                try
                {
                    string json = File.ReadAllText(_backupFilePath);
                    var loaded = JsonSerializer.Deserialize<StockSettingsBackup>(json);
                    if (loaded != null)
                    {
                        _stockBackup = loaded;
                        return;
                    }
                }
                catch
                {
                    // Fall back to capturing current
                }
            }

            // Capture initial baseline
            CaptureCurrentAsStockBackup();
        }

        public void RefreshActiveScheme()
        {
            uint ret = NativePower.PowerGetActiveScheme(IntPtr.Zero, out IntPtr pGuid);
            if (ret == NativePower.ERROR_SUCCESS && pGuid != IntPtr.Zero)
            {
                try
                {
                    _activeSchemeGuid = Marshal.PtrToStructure<Guid>(pGuid);
                }
                finally
                {
                    NativePower.LocalFree(pGuid);
                }
            }
            else
            {
                // Fallback to standard Balanced scheme GUID
                _activeSchemeGuid = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");
            }
        }

        // Not every Surface has the legacy Surface overlay power setting; where it is missing,
        // writing it can only fail, so it is left out rather than reported as a failed write.
        private bool ProbeSurfaceOverlaySetting()
        {
            Guid scheme = _activeSchemeGuid;
            Guid overlaySubgroup = NativePower.GUID_SURFACE_OVERLAY_SUBGROUP;
            Guid overlaySetting = NativePower.GUID_SURFACE_OVERLAY_SETTING;
            return NativePower.PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref overlaySubgroup, ref overlaySetting, out _) == NativePower.ERROR_SUCCESS;
        }

        public void CaptureCurrentAsStockBackup()
        {
            RefreshActiveScheme();
            Guid scheme = _activeSchemeGuid;
            Guid overlaySubgroup = NativePower.GUID_SURFACE_OVERLAY_SUBGROUP;
            Guid overlaySetting = NativePower.GUID_SURFACE_OVERLAY_SETTING;
            Guid procSubgroup = NativePower.GUID_PROCESSOR_SUBGROUP;
            Guid procThrottleMax = NativePower.GUID_PROCTHROTTLEMAX;
            Guid procThrottleMin = NativePower.GUID_PROCTHROTTLEMIN;

            var backup = new StockSettingsBackup
            {
                BackupTimestamp = DateTime.UtcNow,
                ActiveSchemeGuid = scheme.ToString()
            };

            if (NativePower.PowerGetEffectiveOverlayScheme(out Guid effectiveOverlay) == NativePower.ERROR_SUCCESS)
            {
                backup.EffectiveOverlayGuid = effectiveOverlay.ToString();
            }
            if (GetConfiguredOverlay(PowerSource.PluggedIn) is Guid acOverlay)
            {
                backup.AcOverlayGuid = acOverlay.ToString();
            }
            if (GetConfiguredOverlay(PowerSource.Battery) is Guid dcOverlay)
            {
                backup.DcOverlayGuid = dcOverlay.ToString();
            }

            if (NativePower.PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref overlaySubgroup, ref overlaySetting, out uint overlayAc) == NativePower.ERROR_SUCCESS)
            {
                backup.SurfaceOverlayAcIndex = overlayAc;
            }
            if (NativePower.PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref overlaySubgroup, ref overlaySetting, out uint overlayDc) == NativePower.ERROR_SUCCESS)
            {
                backup.SurfaceOverlayDcIndex = overlayDc;
            }

            if (NativePower.PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref procSubgroup, ref procThrottleMax, out uint procMaxAc) == NativePower.ERROR_SUCCESS)
            {
                backup.ProcThrottleMaxAc = procMaxAc;
            }
            if (NativePower.PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref procSubgroup, ref procThrottleMax, out uint procMaxDc) == NativePower.ERROR_SUCCESS)
            {
                backup.ProcThrottleMaxDc = procMaxDc;
            }

            if (NativePower.PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref procSubgroup, ref procThrottleMin, out uint procMinAc) == NativePower.ERROR_SUCCESS)
            {
                backup.ProcThrottleMinAc = procMinAc;
            }
            if (NativePower.PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref procSubgroup, ref procThrottleMin, out uint procMinDc) == NativePower.ERROR_SUCCESS)
            {
                backup.ProcThrottleMinDc = procMinDc;
            }

            _stockBackup = backup;
            WriteJsonAtomic(_backupFilePath, _stockBackup);
        }

        /// <summary>Applies a power mode to the power source in use.</summary>
        public bool ApplyProfile(CoolingProfile profile)
        {
            return ApplyProfile(profile, CurrentPowerSource);
        }

        /// <summary>
        /// Applies a power mode to one power source only: that source's power-plan values and its
        /// Windows power mode. The other source and the fan speed target are left alone.
        /// </summary>
        public bool ApplyProfile(CoolingProfile profile, PowerSource source)
        {
            lock (_fanLock)
            {
                if (_disposed)
                    return false;
            }

            RefreshActiveScheme();
            Guid scheme = _activeSchemeGuid;
            Guid overlaySubgroup = NativePower.GUID_SURFACE_OVERLAY_SUBGROUP;
            Guid overlaySetting = NativePower.GUID_SURFACE_OVERLAY_SETTING;
            Guid procSubgroup = NativePower.GUID_PROCESSOR_SUBGROUP;
            Guid procThrottleMax = NativePower.GUID_PROCTHROTTLEMAX;
            bool isSourceInUse = source == CurrentPowerSource;

            // 1. Write the legacy Surface overlay value (where the device has that setting) and
            //    processor max throttle for this source
            CaptureSessionBaseline(scheme, source);
            _powerModified = true;
            uint writeOverlayResult = NativePower.ERROR_SUCCESS;
            uint writeThrottleResult;
            if (source == PowerSource.PluggedIn)
            {
                if (_hasSurfaceOverlaySetting)
                    writeOverlayResult = NativePower.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref overlaySubgroup, ref overlaySetting, profile.SurfaceOverlayAcIndex);
                writeThrottleResult = NativePower.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref procSubgroup, ref procThrottleMax, profile.ProcThrottleMaxAc);
            }
            else
            {
                if (_hasSurfaceOverlaySetting)
                    writeOverlayResult = NativePower.PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref overlaySubgroup, ref overlaySetting, profile.SurfaceOverlayDcIndex);
                writeThrottleResult = NativePower.PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref procSubgroup, ref procThrottleMax, profile.ProcThrottleMaxDc);
            }
            LastPlanWriteFailed = writeOverlayResult != NativePower.ERROR_SUCCESS || writeThrottleResult != NativePower.ERROR_SUCCESS;
            uint schemeResult = NativePower.PowerSetActiveScheme(IntPtr.Zero, ref scheme);

            // 2. Set this source's Windows power mode (for the source in use this updates SMF Core
            //    I_SLIDER, O_FAN1_PROFILE and PL1/PL2 at once)
            uint overlayResult = SetOverlay(source, profile.OverlaySchemeGuid);
            LastOverlayFailed = overlayResult != NativePower.ERROR_SUCCESS;
            LastFanCommandFailed = false;

            // 3. Keep the SAM's fan profile in step with the power mode in use, as SMF itself does.
            //    The fan speed target is a separate setting and is deliberately left alone here.
            bool profileSet = false;
            lock (_fanLock)
            {
                if (_disposed)
                    return false;

                if (isSourceInUse)
                {
                    _activeSamFanProfile = profile.SamFanProfile;
                    if (_samClient.IsDirectSamAvailable && FanCapabilities.FanCount > 0)
                    {
                        profileSet = _samClient.TrySetAllFansProfile(profile.SamFanProfile);
                        if (profileSet)
                        {
                            _samModified = true;
                        }
                    }
                }
            }

            if (overlayResult == NativePower.ERROR_SUCCESS || schemeResult == NativePower.ERROR_SUCCESS || profileSet)
            {
                ProfileApplied?.Invoke(profile, source);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Asks the SAM for a fixed speed on every fan; 0 returns the fans to automatic control.
        /// This is a fan-only setting: the power mode and power-plan values are not touched.
        /// </summary>
        public bool SetManualFanRpm(ushort targetRpm)
        {
            lock (_fanLock)
            {
                if (_disposed)
                    return false;

                LastFanCommandFailed = false;
                if (!CanControlFan)
                    return false;

                SamFanCapabilities caps = FanCapabilities;
                ushort effectiveRpm = targetRpm == 0
                    ? (ushort)0
                    : Math.Clamp(targetRpm, caps.MinManualRpm, caps.MaxManualRpm);

                bool hadTarget = _activeTargetRpm > 0;
                bool rpmSet = _samClient.TrySetAllFansTargetRpm(effectiveRpm, applyCeiling: true);
                LastFanCommandFailed = !rpmSet;
                if (!rpmSet)
                {
                    // A failed non-zero set on a new target can still leave the floor command on the EC
                    // if the ceiling failed afterwards, so mark SAM modified for exit cleanup. With
                    // several fans, also roll all fans back to automatic immediately.
                    if (effectiveRpm > 0 && !hadTarget)
                    {
                        bool rolledBack = caps.FanCount > 1 && _samClient.TrySetAllFansTargetRpm(0);
                        if (!rolledBack)
                        {
                            _samModified = true;
                            if (caps.FanCount > 1)
                                RecordFanOverrideState(true);
                        }
                    }

                    return false; // Any earlier target and its keep-alive stay as they were.
                }

                _samModified = true;
                if (effectiveRpm > 0)
                {
                    Interlocked.Exchange(ref _targetSetTickMs, Environment.TickCount64);
                    _activeTargetRpm = effectiveRpm;
                    _keepAliveRpmActive = true;
                    _thermalSafetyCeilingReleased = false;
                    RecordFanOverrideState(true);
                }
                else
                {
                    _activeTargetRpm = 0;
                    _keepAliveRpmActive = false;
                    _thermalSafetyCeilingReleased = false;
                    RecordFanOverrideState(false);
                }

                return true;
            }
        }

        // The fan profile SMF currently wants for the active power mode (on the Surface Pro 9,
        // 2 = Balanced, 3 = Better, 4 = Best; other models use more of the 1..6 range). Read live so
        // a power mode changed outside the app is respected; falls back to the profile of the last
        // power mode the app applied.
        private byte CurrentFanProfile()
        {
            if (_samClient.TryReadSmfFanProfile(out int smfProfile) &&
                smfProfile >= SurfaceSamClient.MinFanProfile && smfProfile <= SurfaceSamClient.MaxFanProfile)
            {
                return (byte)smfProfile;
            }

            return _activeSamFanProfile;
        }

        public bool ResetFanSpeedOnly()
        {
            lock (_fanLock)
            {
                if (_disposed)
                    return false;

                LastFanCommandFailed = false;
                if (!_samClient.IsDirectSamAvailable)
                    return false;

                // Stop keep-alive before clearing so a partial clear failure never re-applies the
                // old override on the next tick; keep _samModified and the disk marker set on failure.
                _keepAliveRpmActive = false;
                _activeTargetRpm = 0;
                _thermalSafetyCeilingReleased = false;

                bool rpmOk = _pendingRecoveryCeilingClear
                    ? _samClient.TryClearAllFansForRecovery()
                    : _samClient.TrySetAllFansTargetRpm(0);
                LastFanCommandFailed = !rpmOk;
                if (!rpmOk)
                {
                    _samModified = true;
                    RecordFanOverrideState(true);
                    return false;
                }

                _pendingRecoveryCeilingClear = false;
                _samClient.TrySetAllFansProfile(CurrentFanProfile());
                _samModified = true;
                RecordFanOverrideState(false);
                return true;
            }
        }

        /// <summary>
        /// Checks live temperatures against thermal safety limits and temporarily releases the SAM
        /// acoustic ceiling (CID 0x0C, or 0x15 in sones) on every fan if the device gets hot while
        /// a manual fan cap is active.
        /// </summary>
        public void UpdateThermalSafety(double peakTempCelsius, bool anyThrottling)
        {
            lock (_fanLock)
            {
                if (_disposed || !_keepAliveRpmActive || _activeTargetRpm == 0)
                {
                    _thermalSafetyCeilingReleased = false;
                    return;
                }

                if (!_thermalSafetyCeilingReleased &&
                    (peakTempCelsius >= ThermalSafetyReleaseCelsius || (anyThrottling && peakTempCelsius >= ThermalSafetyThrottleReleaseCelsius)))
                {
                    _thermalSafetyCeilingReleased = true;
                    if (_samClient.IsDirectSamAvailable)
                    {
                        _samClient.TrySetAllFansTargetRpm(_activeTargetRpm, applyCeiling: false);
                    }
                }
                else if (_thermalSafetyCeilingReleased &&
                    peakTempCelsius > 0 &&
                    peakTempCelsius <= ThermalSafetyReengageCelsius &&
                    !anyThrottling)
                {
                    _thermalSafetyCeilingReleased = false;
                    if (_samClient.IsDirectSamAvailable)
                    {
                        _samClient.TrySetAllFansTargetRpm(_activeTargetRpm, applyCeiling: true);
                    }
                }
            }
        }

        public void MaintainFanTargetIfNeeded()
        {
            lock (_fanLock)
            {
                if (_disposed)
                    return;

                if (_keepAliveRpmActive && _activeTargetRpm > 0 && _samClient.IsDirectSamAvailable)
                {
                    _samClient.TrySetAllFansTargetRpm(_activeTargetRpm, applyCeiling: !_thermalSafetyCeilingReleased);
                }
            }
        }

        public bool RestoreStockSettings()
        {
            RefreshActiveScheme();
            Guid scheme = Guid.TryParse(_stockBackup.ActiveSchemeGuid, out Guid parsedScheme) && parsedScheme != Guid.Empty
                ? parsedScheme
                : _activeSchemeGuid;
            Guid overlaySubgroup = NativePower.GUID_SURFACE_OVERLAY_SUBGROUP;
            Guid overlaySetting = NativePower.GUID_SURFACE_OVERLAY_SETTING;
            Guid procSubgroup = NativePower.GUID_PROCESSOR_SUBGROUP;
            Guid procThrottleMax = NativePower.GUID_PROCTHROTTLEMAX;
            Guid procThrottleMin = NativePower.GUID_PROCTHROTTLEMIN;

            // Restore from backup (fallback to OEM defaults: overlay 1/2, throttle 100/100, min throttle 5/1)
            uint targetOverlayAc = _stockBackup.SurfaceOverlayAcIndex > 0 ? _stockBackup.SurfaceOverlayAcIndex : 1;
            uint targetOverlayDc = _stockBackup.SurfaceOverlayDcIndex > 0 ? _stockBackup.SurfaceOverlayDcIndex : 2;
            uint targetThrottleMaxAc = _stockBackup.ProcThrottleMaxAc > 0 ? _stockBackup.ProcThrottleMaxAc : 100;
            uint targetThrottleMaxDc = _stockBackup.ProcThrottleMaxDc > 0 ? _stockBackup.ProcThrottleMaxDc : 100;
            uint targetThrottleMinAc = _stockBackup.ProcThrottleMinAc <= 100 ? _stockBackup.ProcThrottleMinAc : 5;
            uint targetThrottleMinDc = _stockBackup.ProcThrottleMinDc <= 100 ? _stockBackup.ProcThrottleMinDc : 1;

            if (_hasSurfaceOverlaySetting)
            {
                NativePower.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref overlaySubgroup, ref overlaySetting, targetOverlayAc);
                NativePower.PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref overlaySubgroup, ref overlaySetting, targetOverlayDc);
            }
            NativePower.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref procSubgroup, ref procThrottleMax, targetThrottleMaxAc);
            NativePower.PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref procSubgroup, ref procThrottleMax, targetThrottleMaxDc);
            NativePower.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref procSubgroup, ref procThrottleMin, targetThrottleMinAc);
            NativePower.PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref procSubgroup, ref procThrottleMin, targetThrottleMinDc);

            uint result = NativePower.PowerSetActiveScheme(IntPtr.Zero, ref scheme);
            if (result == NativePower.ERROR_SUCCESS)
            {
                _activeSchemeGuid = scheme;
            }

            Guid fallbackOverlay = Guid.TryParse(_stockBackup.EffectiveOverlayGuid, out Guid parsedOverlay)
                ? parsedOverlay
                : NativePower.GUID_OVERLAY_BALANCED;
            Guid stockAcOverlay = Guid.TryParse(_stockBackup.AcOverlayGuid, out Guid parsedAc) ? parsedAc : fallbackOverlay;
            Guid stockDcOverlay = Guid.TryParse(_stockBackup.DcOverlayGuid, out Guid parsedDc) ? parsedDc : fallbackOverlay;

            // Stock applies to both power sources using each source's own backed-up mode.
            PowerSource inUse = CurrentPowerSource;
            PowerSource other = inUse == PowerSource.PluggedIn ? PowerSource.Battery : PowerSource.PluggedIn;
            Guid inUseOverlay = inUse == PowerSource.PluggedIn ? stockAcOverlay : stockDcOverlay;
            Guid otherOverlay = other == PowerSource.PluggedIn ? stockAcOverlay : stockDcOverlay;
            uint overlayResult = SetOverlay(inUse, inUseOverlay);
            SetOverlay(other, otherOverlay);

            LastOverlayFailed = overlayResult != NativePower.ERROR_SUCCESS;
            LastPlanWriteFailed = false;
            LastFanCommandFailed = false;

            bool samCleared = true;
            lock (_fanLock)
            {
                _keepAliveRpmActive = false;
                _activeTargetRpm = 0;
                _thermalSafetyCeilingReleased = false;

                if (_samClient.IsDirectSamAvailable)
                {
                    samCleared = _pendingRecoveryCeilingClear
                        ? _samClient.TryClearAllFansForRecovery()
                        : _samClient.TrySetAllFansTargetRpm(0);
                    LastFanCommandFailed = !samCleared;
                    if (samCleared)
                    {
                        _pendingRecoveryCeilingClear = false;
                        _samClient.TrySetAllFansProfile(CurrentFanProfile());
                        _samModified = false;
                    }
                    else
                    {
                        _samModified = true;
                    }
                }
                else
                {
                    _samModified = false;
                }
            }

            // An explicit reset to stock replaces whatever was there before the session. Only remove
            // the baseline file once SAM is also clean; otherwise keep FanOverrideActive on disk.
            ClearSessionBaseline();
            if (!samCleared)
            {
                RecordFanOverrideState(true);
            }

            if (result == NativePower.ERROR_SUCCESS || overlayResult == NativePower.ERROR_SUCCESS)
            {
                var stockProfile = new CoolingProfile
                {
                    Type = CoolingProfileType.StockReset,
                    Name = "Stock (Restored)",
                    Description = "Original factory baseline settings and automatic SAM fan curve restored.",
                    IconKey = "Reset",
                    SurfaceOverlayAcIndex = targetOverlayAc,
                    SurfaceOverlayDcIndex = targetOverlayDc,
                    ProcThrottleMaxAc = targetThrottleMaxAc,
                    ProcThrottleMaxDc = targetThrottleMaxDc,
                    OverlaySchemeGuid = inUseOverlay,
                    SamFanProfile = CurrentFanProfile()
                };
                ProfileApplied?.Invoke(stockProfile, other);
                ProfileApplied?.Invoke(stockProfile, inUse);
                return true;
            }

            return false;
        }

        public bool GetPowerStatus(out bool isPluggedIn, out int batteryPercent)
        {
            isPluggedIn = true;
            batteryPercent = 100;

            if (NativePower.GetSystemPowerStatus(out var status))
            {
                isPluggedIn = status.ACLineStatus == 1;
                batteryPercent = status.BatteryLifePercent <= 100 ? status.BatteryLifePercent : 100;
                return true;
            }

            return false;
        }

        public void Dispose()
        {
            lock (_fanLock)
            {
                if (_disposed) return;
                _disposed = true;

                bool requireRecoveryCeilingClear = _pendingRecoveryCeilingClear;
                bool shouldResetSam = _keepAliveRpmActive || _samModified || requireRecoveryCeilingClear;
                _keepAliveRpmActive = false;
                _activeTargetRpm = 0;
                _thermalSafetyCeilingReleased = false;
                _samModified = false;
                _pendingRecoveryCeilingClear = false;

                bool samCleared = true;
                if (shouldResetSam && _samClient.IsDirectSamAvailable)
                {
                    samCleared = requireRecoveryCeilingClear
                        ? _samClient.TryClearAllFansForRecovery()
                        : _samClient.TrySetAllFansTargetRpm(0);
                    _samClient.TrySetAllFansProfile(CurrentFanProfile());
                }

                // A profile also changed the power plan and power mode (e.g. Quiet's 99% processor
                // cap). Put those back to what they were before the app touched them so they do
                // not outlive it. Done after the fan reset so SMF re-sends its own fan profile.
                if (_powerModified)
                {
                    RestoreSessionBaseline();
                }
                else if (_sessionBaseline != null)
                {
                    ClearSessionBaseline();
                }

                // If clearing the SAM override failed on exit, leave a fan-override recovery marker
                // on disk so the next launch clears it immediately on startup.
                if (!samCleared)
                {
                    WriteJsonAtomic(_sessionBaselinePath, new SessionBaseline { FanOverrideActive = true });
                }

                _samClient.Dispose();
            }
        }

        private static bool IsOnAcPower()
        {
            return !NativePower.GetSystemPowerStatus(out var status) || status.ACLineStatus == 1;
        }

        // A session baseline still on disk means the previous run changed power settings and
        // ended without putting them back (crash or forced kill). Adopt it, so this run's exit
        // restores the real earlier state rather than the leftovers of that run.
        private void LoadPendingSessionBaseline()
        {
            try
            {
                if (!File.Exists(_sessionBaselinePath))
                    return;

                var loaded = JsonSerializer.Deserialize<SessionBaseline>(File.ReadAllText(_sessionBaselinePath));
                if (loaded != null)
                {
                    _sessionBaseline = loaded;
                    bool hasPowerChanges =
                        !string.IsNullOrEmpty(loaded.SchemeGuid) ||
                        !string.IsNullOrEmpty(loaded.AcOverlayGuid) ||
                        !string.IsNullOrEmpty(loaded.DcOverlayGuid) ||
                        (loaded.PlanBaselines != null && loaded.PlanBaselines.Count > 0);
                    _powerModified = hasPowerChanges;

                    // Previous run ended uncleanly while a fan override (or power change) was active.
                    // Clear any orphaned SAM floor/ceiling override immediately on startup rather than
                    // leaving the fan capped until this run exits. Only treat the SAM as clean when the
                    // clear succeeded AND the capability probe was confirmed (not Inconclusive).
                    bool samCleared = false;
                    if (_samClient.IsDirectSamAvailable)
                    {
                        samCleared = _samClient.TryClearAllFansForRecovery() &&
                                     _samClient.CachedFanCapabilities.ProbeState == CapabilityProbeState.Confirmed;
                    }

                    if (samCleared && !hasPowerChanges)
                    {
                        _pendingRecoveryCeilingClear = false;
                        ClearSessionBaseline();
                    }
                    else
                    {
                        _pendingRecoveryCeilingClear = !samCleared;
                        _samModified = !samCleared || hasPowerChanges;
                        if (samCleared && loaded.FanOverrideActive)
                        {
                            loaded.FanOverrideActive = false;
                            WriteJsonAtomic(_sessionBaselinePath, loaded);
                        }
                    }
                }
            }
            catch
            {
                // Unreadable file: a fresh baseline is captured on the first change instead.
            }
        }

        private void RecordFanOverrideState(bool active)
        {
            if (active)
            {
                _sessionBaseline ??= new SessionBaseline();
                if (!_sessionBaseline.FanOverrideActive)
                {
                    _sessionBaseline.FanOverrideActive = true;
                    WriteJsonAtomic(_sessionBaselinePath, _sessionBaseline);
                }
                return;
            }

            if (_sessionBaseline == null)
                return;

            _sessionBaseline.FanOverrideActive = false;
            if (!_powerModified)
            {
                ClearSessionBaseline();
            }
            else
            {
                WriteJsonAtomic(_sessionBaselinePath, _sessionBaseline);
            }
        }

        // Records the settings a profile is about to overwrite, the first time each plan/source is touched.
        private void CaptureSessionBaseline(Guid scheme, PowerSource source)
        {
            bool changed = false;
            _sessionBaseline ??= new SessionBaseline();

            string schemeKey = scheme.ToString();
            _sessionBaseline.PlanBaselines ??= new System.Collections.Generic.Dictionary<string, PlanBaseline>(StringComparer.OrdinalIgnoreCase);

            if (!_sessionBaseline.PlanBaselines.ContainsKey(schemeKey))
            {
                Guid overlaySubgroup = NativePower.GUID_SURFACE_OVERLAY_SUBGROUP;
                Guid overlaySetting = NativePower.GUID_SURFACE_OVERLAY_SETTING;
                Guid procSubgroup = NativePower.GUID_PROCESSOR_SUBGROUP;
                Guid procThrottleMax = NativePower.GUID_PROCTHROTTLEMAX;

                var plan = new PlanBaseline();
                if (NativePower.PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref overlaySubgroup, ref overlaySetting, out uint overlayAc) == NativePower.ERROR_SUCCESS)
                    plan.SurfaceOverlayAcIndex = overlayAc;
                if (NativePower.PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref overlaySubgroup, ref overlaySetting, out uint overlayDc) == NativePower.ERROR_SUCCESS)
                    plan.SurfaceOverlayDcIndex = overlayDc;
                if (NativePower.PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref procSubgroup, ref procThrottleMax, out uint throttleAc) == NativePower.ERROR_SUCCESS)
                    plan.ProcThrottleMaxAc = throttleAc;
                if (NativePower.PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref procSubgroup, ref procThrottleMax, out uint throttleDc) == NativePower.ERROR_SUCCESS)
                    plan.ProcThrottleMaxDc = throttleDc;

                _sessionBaseline.PlanBaselines[schemeKey] = plan;

                // Keep legacy flat fields populated for backwards compatibility.
                if (string.IsNullOrEmpty(_sessionBaseline.SchemeGuid))
                {
                    _sessionBaseline.SchemeGuid = schemeKey;
                    _sessionBaseline.SurfaceOverlayAcIndex = plan.SurfaceOverlayAcIndex;
                    _sessionBaseline.SurfaceOverlayDcIndex = plan.SurfaceOverlayDcIndex;
                    _sessionBaseline.ProcThrottleMaxAc = plan.ProcThrottleMaxAc;
                    _sessionBaseline.ProcThrottleMaxDc = plan.ProcThrottleMaxDc;
                }
                changed = true;
            }

            // Windows keeps a power mode per power source, so the mode is recorded per source,
            // the first time the app is about to change it. If it cannot be read it stays null
            // and is left alone on restore.
            if (source == PowerSource.PluggedIn)
            {
                if (_sessionBaseline.AcOverlayGuid == null && GetConfiguredOverlay(source) is Guid acMode)
                {
                    _sessionBaseline.AcOverlayGuid = acMode.ToString();
                    changed = true;
                }
            }
            else if (_sessionBaseline.DcOverlayGuid == null && GetConfiguredOverlay(source) is Guid dcMode)
            {
                _sessionBaseline.DcOverlayGuid = dcMode.ToString();
                changed = true;
            }

            if (changed)
            {
                WriteJsonAtomic(_sessionBaselinePath, _sessionBaseline);
            }
        }

        // Puts back the power-plan values (for every touched plan) and both sources' power modes
        // as recorded before the app changed them.
        private void RestoreSessionBaseline()
        {
            SessionBaseline? baseline = _sessionBaseline;
            if (baseline == null)
            {
                _powerModified = false;
                return;
            }

            RefreshActiveScheme();
            Guid overlaySubgroup = NativePower.GUID_SURFACE_OVERLAY_SUBGROUP;
            Guid overlaySetting = NativePower.GUID_SURFACE_OVERLAY_SETTING;
            Guid procSubgroup = NativePower.GUID_PROCESSOR_SUBGROUP;
            Guid procThrottleMax = NativePower.GUID_PROCTHROTTLEMAX;

            if (baseline.PlanBaselines != null && baseline.PlanBaselines.Count > 0)
            {
                foreach (var entry in baseline.PlanBaselines)
                {
                    if (!Guid.TryParse(entry.Key, out Guid planGuid) || planGuid == Guid.Empty)
                        continue;

                    PlanBaseline plan = entry.Value;
                    if (plan.SurfaceOverlayAcIndex is uint overlayAc)
                        NativePower.PowerWriteACValueIndex(IntPtr.Zero, ref planGuid, ref overlaySubgroup, ref overlaySetting, overlayAc);
                    if (plan.SurfaceOverlayDcIndex is uint overlayDc)
                        NativePower.PowerWriteDCValueIndex(IntPtr.Zero, ref planGuid, ref overlaySubgroup, ref overlaySetting, overlayDc);
                    if (plan.ProcThrottleMaxAc is uint throttleAc)
                        NativePower.PowerWriteACValueIndex(IntPtr.Zero, ref planGuid, ref procSubgroup, ref procThrottleMax, throttleAc);
                    if (plan.ProcThrottleMaxDc is uint throttleDc)
                        NativePower.PowerWriteDCValueIndex(IntPtr.Zero, ref planGuid, ref procSubgroup, ref procThrottleMax, throttleDc);
                }
            }
            else
            {
                Guid scheme = Guid.TryParse(baseline.SchemeGuid, out Guid parsedScheme) && parsedScheme != Guid.Empty
                    ? parsedScheme
                    : _activeSchemeGuid;
                if (baseline.SurfaceOverlayAcIndex is uint overlayAc)
                    NativePower.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref overlaySubgroup, ref overlaySetting, overlayAc);
                if (baseline.SurfaceOverlayDcIndex is uint overlayDc)
                    NativePower.PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref overlaySubgroup, ref overlaySetting, overlayDc);
                if (baseline.ProcThrottleMaxAc is uint throttleAc)
                    NativePower.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref procSubgroup, ref procThrottleMax, throttleAc);
                if (baseline.ProcThrottleMaxDc is uint throttleDc)
                    NativePower.PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref procSubgroup, ref procThrottleMax, throttleDc);
            }

            // Re-activate the scheme that is active now so the values take effect, without
            // switching the user back to a different plan.
            Guid active = _activeSchemeGuid;
            NativePower.PowerSetActiveScheme(IntPtr.Zero, ref active);

            if (Guid.TryParse(baseline.AcOverlayGuid, out Guid acOverlay))
            {
                SetOverlay(PowerSource.PluggedIn, acOverlay);
            }
            if (Guid.TryParse(baseline.DcOverlayGuid, out Guid dcOverlay))
            {
                SetOverlay(PowerSource.Battery, dcOverlay);
            }

            ClearSessionBaseline();
        }

        private static void WriteJsonAtomic<T>(string path, T value)
        {
            string tempPath = path + ".tmp";
            try
            {
                string json = JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, path, overwrite: true);
            }
            catch
            {
                try { File.Delete(tempPath); } catch { }
            }
        }

        private void ClearSessionBaseline()
        {
            _sessionBaseline = null;
            _powerModified = false;
            try
            {
                File.Delete(_sessionBaselinePath);
            }
            catch { }
        }
    }
}
