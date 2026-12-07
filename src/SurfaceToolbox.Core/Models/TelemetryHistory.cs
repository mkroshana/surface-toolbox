using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace SurfaceToolbox.Core.Models
{
    /// <summary>One recorded reading. Times are UTC.</summary>
    public readonly record struct TelemetrySample(
        DateTime TimestampUtc,
        double PeakTempC,
        double AverageTempC,
        int FanRpm,
        double CpuLoadPercent,
        double CpuMhz,
        bool PluggedIn,
        int BatteryPercent)
    {
        /// <summary>
        /// Every fan's RPM by instance (index 0 = fan 1), when the reading carried per-fan values;
        /// -1 marks a fan that could not be read that time. Null for single-value readings.
        /// </summary>
        public IReadOnlyList<int>? FanRpms { get; init; }
    }

    /// <summary>
    /// Keeps the most recent readings in memory, oldest overwritten first. Nothing is written to
    /// disk unless the user exports it, and the history is gone when the app closes.
    /// </summary>
    public sealed class TelemetryHistory
    {
        /// <summary>One hour at one reading a second.</summary>
        public const int DefaultCapacity = 3600;

        private readonly TelemetrySample[] _buffer;
        private readonly object _lock = new();
        private int _next;
        private int _count;
        private int _fanCount = 1;

        public TelemetryHistory(int capacity = DefaultCapacity)
        {
            if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
            _buffer = new TelemetrySample[capacity];
        }

        public int Capacity => _buffer.Length;

        public int Count
        {
            get { lock (_lock) { return _count; } }
        }

        /// <summary>
        /// How many fans the device has, which sets the CSV's fan columns: 1 keeps the original
        /// single fan_rpm column, 0 leaves it empty, and 2 or more add fan2_rpm onwards.
        /// </summary>
        public int FanCount
        {
            get => Volatile.Read(ref _fanCount);
            set => Volatile.Write(ref _fanCount, Math.Max(0, value));
        }

        public void Add(SystemThermalSnapshot snapshot)
        {
            var sample = new TelemetrySample(
                snapshot.Timestamp,
                snapshot.PeakTemperatureCelsius,
                snapshot.AverageTemperatureCelsius,
                snapshot.FanRpm,
                snapshot.CpuPerformancePercent,
                snapshot.CpuFrequencyMhz,
                snapshot.IsPluggedIn,
                snapshot.BatteryPercentage);

            if (snapshot.Fans is { Count: > 0 } fans)
                sample = sample with { FanRpms = FanRpmsByInstance(fans) };

            Add(sample);
        }

        // One slot per instance up to the highest one read, so a fan that was missed does not
        // shift the others into its column.
        private static int[]? FanRpmsByInstance(List<FanReading> fans)
        {
            int highest = 0;
            foreach (FanReading fan in fans)
                highest = Math.Max(highest, fan.Instance);
            if (highest == 0)
                return null;

            int[] rpms = new int[highest];
            Array.Fill(rpms, -1);
            foreach (FanReading fan in fans)
            {
                if (fan.Instance > 0)
                    rpms[fan.Instance - 1] = fan.Rpm;
            }
            return rpms;
        }

        public void Add(TelemetrySample sample)
        {
            lock (_lock)
            {
                _buffer[_next] = sample;
                _next = (_next + 1) % _buffer.Length;
                if (_count < _buffer.Length) _count++;
            }
        }

        /// <summary>All recorded readings, oldest first.</summary>
        public TelemetrySample[] Snapshot()
        {
            lock (_lock)
            {
                var result = new TelemetrySample[_count];
                int start = (_next - _count + _buffer.Length) % _buffer.Length;
                for (int i = 0; i < _count; i++)
                    result[i] = _buffer[(start + i) % _buffer.Length];
                return result;
            }
        }

        /// <summary>The readings taken within <paramref name="window"/> of the newest one, oldest first.</summary>
        public TelemetrySample[] Snapshot(TimeSpan window)
        {
            TelemetrySample[] all = Snapshot();
            if (all.Length == 0) return all;

            DateTime cutoff = all[^1].TimestampUtc - window;
            int first = 0;
            while (first < all.Length && all[first].TimestampUtc < cutoff) first++;
            return all[first..];
        }

        /// <summary>
        /// Reduces a series to at most <paramref name="maxPoints"/> values by averaging equal-sized
        /// runs, so a long history can be drawn without one point per pixel being exceeded.
        /// </summary>
        public static double[] Downsample(IReadOnlyList<double> values, int maxPoints)
        {
            if (maxPoints <= 0) throw new ArgumentOutOfRangeException(nameof(maxPoints));
            if (values.Count <= maxPoints)
            {
                var copy = new double[values.Count];
                for (int i = 0; i < copy.Length; i++) copy[i] = values[i];
                return copy;
            }

            var result = new double[maxPoints];
            for (int bucket = 0; bucket < maxPoints; bucket++)
            {
                int from = (int)((long)bucket * values.Count / maxPoints);
                int to = (int)((long)(bucket + 1) * values.Count / maxPoints);
                double sum = 0;
                for (int i = from; i < to; i++) sum += values[i];
                result[bucket] = sum / (to - from);
            }
            return result;
        }

        /// <summary>
        /// Writes every recorded reading as CSV, oldest first, with culture-independent numbers.
        /// Fan columns follow <see cref="FanCount"/>; a fan with no reading is left empty.
        /// </summary>
        public int WriteCsv(TextWriter writer)
        {
            TelemetrySample[] samples = Snapshot();
            CultureInfo inv = CultureInfo.InvariantCulture;
            int fanCount = FanCount;

            var header = new StringBuilder("time_utc,peak_temp_c,average_temp_c,fan_rpm,cpu_load_percent,cpu_mhz,plugged_in,battery_percent");
            for (int fan = 2; fan <= fanCount; fan++)
                header.Append(",fan").Append(fan.ToString(inv)).Append("_rpm");
            writer.WriteLine(header.ToString());

            foreach (TelemetrySample s in samples)
            {
                string fanRpm = fanCount switch
                {
                    0 => string.Empty,
                    1 => s.FanRpm.ToString(inv),
                    _ => FanColumn(s, 1, inv)
                };

                string row = string.Join(",",
                    s.TimestampUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", inv),
                    s.PeakTempC.ToString("0.0", inv),
                    s.AverageTempC.ToString("0.0", inv),
                    fanRpm,
                    s.CpuLoadPercent.ToString("0.#", inv),
                    s.CpuMhz.ToString("0", inv),
                    s.PluggedIn ? "1" : "0",
                    s.BatteryPercent.ToString(inv));

                if (fanCount >= 2)
                {
                    var line = new StringBuilder(row);
                    for (int fan = 2; fan <= fanCount; fan++)
                        line.Append(',').Append(FanColumn(s, fan, inv));
                    row = line.ToString();
                }

                writer.WriteLine(row);
            }
            return samples.Length;
        }

        // One fan's value for a multi-fan CSV. A reading without per-fan values only has fan 1's.
        private static string FanColumn(TelemetrySample sample, int fan, CultureInfo inv)
        {
            if (sample.FanRpms is IReadOnlyList<int> rpms)
                return fan - 1 < rpms.Count && rpms[fan - 1] >= 0 ? rpms[fan - 1].ToString(inv) : string.Empty;

            return fan == 1 ? sample.FanRpm.ToString(inv) : string.Empty;
        }
    }
}
