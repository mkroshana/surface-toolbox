using System;
using System.Collections.Generic;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using SurfaceToolbox.Core.Models;

namespace SurfaceToolbox.Core.Hardware
{
    public class SurfaceThermalMonitor : IDisposable
    {
        private readonly Timer _timer;
        private readonly Timer _keepAliveTimer;
        private readonly SurfacePowerManager _powerManager;
        private readonly bool _useSurfacePro9ZoneLabels;
        private int _isDisposed;
        private int _isPolling;
        private int _isMaintainingFan;

        private static readonly System.Management.EnumerationOptions WmiQueryOptions = new()
        {
            Timeout = TimeSpan.FromSeconds(2),
            ReturnImmediately = true
        };

        public event Action<SystemThermalSnapshot>? SnapshotUpdated;

        // What each ACPI thermal zone measures on the Surface Pro 9. Other models number their
        // zones differently, so they keep the generic "Thermal Zone" names.
        private static readonly Dictionary<string, string> ZoneLabels = new(StringComparer.OrdinalIgnoreCase)
        {
            { "_sb.tz01", "SoC / Package Core" },
            { "_sb.tz02", "CPU Die Sensor" },
            { "_sb.tz03", "Power Delivery / VRM" },
            { "_sb.tz04", "Memory / LPDDR" },
            { "_sb.tz05", "Battery Sensor A" },
            { "_sb.tz06", "Battery Sensor B" },
            { "_sb.tz07", "Chassis Main" },
            { "_sb.tz08", "Display Ambient" },
            { "_sb.tz09", "Wireless / Wi-Fi" },
            { "_sb.tz0a", "USB-C / Retimer" },
            { "_sb.tz0b", "Ambient Sensor" }
        };

        // The original signature, kept so callers built against it (and scripts) bind unchanged.
        public SurfaceThermalMonitor(SurfacePowerManager powerManager, int pollIntervalMs)
            : this(powerManager, pollIntervalMs, null)
        {
        }

        public SurfaceThermalMonitor(SurfacePowerManager powerManager, int pollIntervalMs = 1000, SurfaceDeviceInfo? deviceInfo = null)
        {
            _powerManager = powerManager;

            string model = deviceInfo?.Model ?? string.Empty;
            if (string.IsNullOrWhiteSpace(model))
                model = SurfaceDeviceDetector.ReadModelFromRegistry();
            bool isArm64 = deviceInfo?.IsArm64 ?? (RuntimeInformation.OSArchitecture == Architecture.Arm64);
            _useSurfacePro9ZoneLabels = !isArm64 &&
                                       model.Contains("Surface Pro 9", StringComparison.OrdinalIgnoreCase) &&
                                       !model.Contains("5G", StringComparison.OrdinalIgnoreCase);

            _keepAliveTimer = new Timer(OnKeepAliveTick, null, 1000, 1000);
            _timer = new Timer(OnTimerTick, null, 50, pollIntervalMs);
        }

        private void OnKeepAliveTick(object? state)
        {
            if (Volatile.Read(ref _isDisposed) != 0 || Interlocked.CompareExchange(ref _isMaintainingFan, 1, 0) != 0)
                return;

            try
            {
                _powerManager.MaintainFanTargetIfNeeded();
            }
            catch
            {
                // Transient SAM errors are retried on the next tick.
            }
            finally
            {
                Interlocked.Exchange(ref _isMaintainingFan, 0);
            }
        }

        private void OnTimerTick(object? state)
        {
            if (Volatile.Read(ref _isDisposed) != 0 || Interlocked.CompareExchange(ref _isPolling, 1, 0) != 0)
                return;

            try
            {
                if (Volatile.Read(ref _isDisposed) != 0)
                    return;

                var snapshot = CaptureSnapshot();

                if (Volatile.Read(ref _isDisposed) != 0)
                    return;

                SnapshotUpdated?.Invoke(snapshot);
            }
            catch
            {
                // Silently handle any transient polling exceptions
            }
            finally
            {
                Interlocked.Exchange(ref _isPolling, 0);
            }
        }

        public SystemThermalSnapshot CaptureSnapshot()
        {
            var snapshot = new SystemThermalSnapshot
            {
                Timestamp = DateTime.UtcNow,
                IsDirectSamAvailable = _powerManager.IsDirectSamAvailable,
                TargetFanRpm = _powerManager.ActiveTargetRpm
            };

            double maxTemp = 0;
            double tempSum = 0;
            int count = 0;
            bool anyThrottling = false;

            // 1. Read Thermal Zones via WMI / PerfCounters
            try
            {
                using var searcher = new ManagementObjectSearcher(
                    new ManagementScope("root\\CIMV2"),
                    new ObjectQuery("SELECT Name, Temperature, PercentPassiveLimit, ThrottleReasons FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation"),
                    WmiQueryOptions);
                using ManagementObjectCollection results = searcher.Get();

                foreach (ManagementObject obj in results)
                {
                    using (obj)
                    {
                        string name = obj["Name"]?.ToString() ?? string.Empty;
                        if (string.Equals(name, "\\tpol", StringComparison.OrdinalIgnoreCase)) continue;

                        double rawVal = Convert.ToDouble(obj["Temperature"] ?? 0);
                        if (rawVal <= 0) continue;

                        double tempCelsius = rawVal > 1000 ? (rawVal / 10.0 - 273.15) : (rawVal - 273.15);
                        if (tempCelsius < 0 || tempCelsius > 125) continue;

                        string cleanKey = name.Replace("\\", "").ToLowerInvariant();
                        string friendlyName = _useSurfacePro9ZoneLabels && ZoneLabels.TryGetValue(cleanKey, out var label) ? label : $"Thermal Zone {name}";
                        double throttleReasons = Convert.ToDouble(obj["ThrottleReasons"] ?? 0);
                        if (throttleReasons > 0) anyThrottling = true;

                        var zone = new ThermalZoneInfo
                        {
                            Id = name,
                            DisplayName = friendlyName,
                            TemperatureCelsius = Math.Round(tempCelsius, 1),
                            HighPrecisionRaw = rawVal,
                            ThrottleReasons = throttleReasons
                        };

                        snapshot.Zones.Add(zone);

                        if (tempCelsius > maxTemp) maxTemp = tempCelsius;
                        tempSum += tempCelsius;
                        count++;
                    }
                }

                snapshot.Zones.Sort((a, b) => string.Compare(a.Id, b.Id, StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                // Ignore transient WMI errors
            }

            snapshot.PeakTemperatureCelsius = Math.Round(maxTemp, 1);
            snapshot.AverageTemperatureCelsius = count > 0 ? Math.Round(tempSum / count, 1) : 0;

            if (count > 0)
            {
                _powerManager.UpdateThermalSafety(snapshot.PeakTemperatureCelsius, anyThrottling);
            }

            // 3. Read live Fan RPM (every fan) & SMF Telemetry
            snapshot.IsSmfAvailable = _powerManager.SamClient.IsSmfTelemetryAvailable;
            SamFanCapabilities fanCapabilities = _powerManager.FanCapabilities;
            int maxInstance = 0;
            if (_powerManager.SamClient.TryReadAllFanRpm(out IReadOnlyList<FanRpmReading> readings))
            {
                foreach (FanRpmReading reading in readings)
                {
                    if (reading.Instance > maxInstance)
                        maxInstance = reading.Instance;

                    snapshot.Fans.Add(new FanReading
                    {
                        Instance = reading.Instance,
                        Rpm = reading.Rpm,
                        IsDirectSam = reading.IsDirectSam,
                        TargetRpm = snapshot.TargetFanRpm,
                        TargetState = reading.IsDirectSam
                            ? _powerManager.EvaluateFanTarget(reading.Rpm, reading.Instance)
                            : (snapshot.TargetFanRpm > 0 ? FanTargetState.Settling : FanTargetState.Auto)
                    });
                }
            }

            snapshot.FanCount = Math.Max(fanCapabilities.FanCount, maxInstance);
            if (snapshot.Fans.Count > 0)
            {
                FanReading? fan1 = snapshot.Fans.Find(f => f.Instance == 1);
                snapshot.FanRpm = fan1?.Rpm ?? 0;

                FanTargetState worst = snapshot.Fans[0].TargetState;
                foreach (FanReading fan in snapshot.Fans)
                {
                    if (TargetStateSeverity(fan.TargetState) > TargetStateSeverity(worst))
                        worst = fan.TargetState;
                }
                snapshot.FanTargetState = worst;
            }
            else if (snapshot.TargetFanRpm > 0)
            {
                // Without a reading there is nothing to compare the target against yet.
                snapshot.FanTargetState = FanTargetState.Settling;
            }

            if (_powerManager.SamClient.TryReadSmfFanProfile(out int smfProf))
            {
                snapshot.SmfFanProfile = smfProf;
            }

            snapshot.HasPowerLimits = _powerManager.SamClient.TryReadPowerLimits(out double pl1W, out double pl2W);
            if (snapshot.HasPowerLimits)
            {
                snapshot.Pl1Watts = pl1W;
                snapshot.Pl2Watts = pl2W;
            }
            else
            {
                snapshot.Pl1Watts = 0;
                snapshot.Pl2Watts = 0;
            }

            // 4. Read CPU stats (effective frequency = base ProcessorFrequency * PercentProcessorPerformance / 100)
            try
            {
                using var cpuSearcher = new ManagementObjectSearcher(
                    new ManagementScope("root\\CIMV2"),
                    new ObjectQuery("SELECT PercentProcessorTime, ProcessorFrequency, PercentProcessorPerformance FROM Win32_PerfFormattedData_Counters_ProcessorInformation WHERE Name='_Total'"),
                    WmiQueryOptions);
                using ManagementObjectCollection cpuResults = cpuSearcher.Get();

                foreach (ManagementObject cpu in cpuResults)
                {
                    using (cpu)
                    {
                        snapshot.CpuPerformancePercent = Math.Clamp(Convert.ToDouble(cpu["PercentProcessorTime"] ?? 0), 0, 100);
                        double baseMhz = Convert.ToDouble(cpu["ProcessorFrequency"] ?? 0);
                        double perfPct = Convert.ToDouble(cpu["PercentProcessorPerformance"] ?? 0);
                        snapshot.CpuFrequencyMhz = baseMhz > 0 && perfPct > 0
                            ? Math.Round(baseMhz * perfPct / 100.0)
                            : baseMhz;
                        break;
                    }
                }
            }
            catch { }

            // 5. Power status
            _powerManager.GetPowerStatus(out bool pluggedIn, out int battery);
            snapshot.IsPluggedIn = pluggedIn;
            snapshot.BatteryPercentage = battery;

            return snapshot;
        }

        // Which fan's state the snapshot reports when fans disagree: a fan the firmware is not
        // letting follow the target outranks one held above it, then one still settling.
        private static int TargetStateSeverity(FanTargetState state) => state switch
        {
            FanTargetState.NotApplied => 4,
            FanTargetState.HeldAboveTarget => 3,
            FanTargetState.Settling => 2,
            FanTargetState.Applied => 1,
            _ => 0
        };

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
                return;

            _keepAliveTimer.Dispose();
            _timer.Dispose();
        }
    }
}
