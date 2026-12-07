using System;
using System.Buffers.Binary;

namespace SurfaceToolbox.Core.Hardware
{
    /// <summary>Which acoustic curves a fan calibration block carries.</summary>
    public enum FanCalibrationKind
    {
        None = 0,
        Linear = 1,
        Quadratic = 2,
        Both = 3
    }

    /// <summary>RPM = Slope * SPL + Intercept (SPL in dB(A)).</summary>
    public readonly record struct FanCurveLinear(float Slope, float Intercept);

    /// <summary>RPM = A * t^2 + B * t + C, where t is the acoustic level (dB(A) SPL or sones).</summary>
    public readonly record struct FanCurveQuadratic(float A, float B, float C);

    /// <summary>
    /// A fan's calibration block as read with SAM CID 0x06. Little-endian layout:
    /// MinRpm u16 @0x04, MaxRpm u16 @0x06, linear Slope f32 @0x0E and Intercept f32 @0x12
    /// (26-byte block, Surface Pro 9); longer blocks (38 bytes) add a quadratic curve with
    /// B f32 @0x1A, C f32 @0x1E and A f32 @0x22.
    /// </summary>
    public sealed class FanCalibration
    {
        private const int MinimumLength = 22;
        private const int QuadraticLength = 38;

        private readonly byte[] _blob;

        private FanCalibration(byte[] blob, ushort minRpm, ushort maxRpm, FanCurveLinear? linear, FanCurveQuadratic? quadratic)
        {
            _blob = blob;
            MinRpm = minRpm;
            MaxRpm = maxRpm;
            Linear = linear;
            Quadratic = quadratic;
            Kind = linear != null && quadratic != null
                ? FanCalibrationKind.Both
                : linear != null
                    ? FanCalibrationKind.Linear
                    : quadratic != null ? FanCalibrationKind.Quadratic : FanCalibrationKind.None;
        }

        /// <summary>How many bytes of the block were parsed.</summary>
        public int BlobLength => _blob.Length;

        /// <summary>A copy of the parsed bytes.</summary>
        public byte[] Blob => (byte[])_blob.Clone();

        public ushort MinRpm { get; }
        public ushort MaxRpm { get; }
        public FanCurveLinear? Linear { get; }
        public FanCurveQuadratic? Quadratic { get; }
        public FanCalibrationKind Kind { get; }
        public bool HasUsableCurve => Linear != null || Quadratic != null;

        public static bool TryParse(byte[]? blob, out FanCalibration? calibration)
            => TryParse(blob, blob?.Length ?? 0, out calibration);

        /// <summary>
        /// Parses the first <paramref name="length"/> bytes of <paramref name="blob"/>. False (and
        /// null) when the block is too short or carries no usable curve.
        /// </summary>
        public static bool TryParse(byte[]? blob, int length, out FanCalibration? calibration)
        {
            calibration = null;
            if (blob == null || length < MinimumLength || length > blob.Length)
                return false;

            ReadOnlySpan<byte> data = blob.AsSpan(0, length);
            ushort minRpm = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(0x04));
            ushort maxRpm = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(0x06));

            FanCurveLinear? linear = null;
            float slope = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(0x0E));
            float intercept = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(0x12));
            if (float.IsFinite(slope) && float.IsFinite(intercept) && slope > 1.0f)
                linear = new FanCurveLinear(slope, intercept);

            FanCurveQuadratic? quadratic = null;
            if (length >= QuadraticLength)
            {
                float b = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(0x1A));
                float c = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(0x1E));
                float a = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(0x22));
                if (float.IsFinite(a) && float.IsFinite(b) && float.IsFinite(c) &&
                    (Math.Abs(a) > 1e-9 || Math.Abs(b) > 1e-6))
                {
                    quadratic = new FanCurveQuadratic(a, b, c);
                }
            }

            if (linear == null && quadratic == null)
                return false;

            calibration = new FanCalibration(data.ToArray(), minRpm, maxRpm, linear, quadratic);
            return true;
        }

        public static double Evaluate(FanCurveLinear linear, double spl) => linear.Slope * spl + linear.Intercept;

        public static double Evaluate(FanCurveQuadratic q, double t) => (q.A * t + q.B) * t + q.C;

        /// <summary>The SPL at which the linear curve reaches <paramref name="rpm"/>.</summary>
        public static bool TryInvert(FanCurveLinear linear, double rpm, out double spl)
        {
            spl = 0;
            double slope = linear.Slope;
            double intercept = linear.Intercept;
            if (!double.IsFinite(rpm) || !double.IsFinite(slope) || !double.IsFinite(intercept) || slope <= 1.0)
                return false;

            double result = (rpm - intercept) / slope;
            if (!double.IsFinite(result))
                return false;

            spl = result;
            return true;
        }

        /// <summary>
        /// The level t in [<paramref name="tMin"/>, <paramref name="tMax"/>] at which the quadratic
        /// curve reaches <paramref name="rpm"/> on its rising side. False when there is no such
        /// root, or the root does not reproduce the RPM within 1 RPM.
        /// </summary>
        public static bool TryInvert(FanCurveQuadratic q, double rpm, double tMin, double tMax, out double t)
        {
            t = 0;
            double a = q.A;
            double b = q.B;
            double c = q.C;
            if (!double.IsFinite(rpm) || !double.IsFinite(tMin) || !double.IsFinite(tMax) ||
                !double.IsFinite(a) || !double.IsFinite(b) || !double.IsFinite(c) || tMin > tMax)
            {
                return false;
            }

            double root;
            if (Math.Abs(a) <= 1e-9)
            {
                if (Math.Abs(b) <= 1e-6)
                    return false;
                root = (rpm - c) / b;
            }
            else
            {
                double disc = b * b - 4.0 * a * (c - rpm);
                if (!double.IsFinite(disc) || disc < 0)
                    return false;

                // The rising-side root, in the form that avoids cancellation when b dominates.
                double sqrtDisc = Math.Sqrt(disc);
                double den = b + sqrtDisc;
                root = Math.Abs(den) > 1e-12
                    ? 2.0 * (rpm - c) / den
                    : (-b + sqrtDisc) / (2.0 * a);
            }

            if (!double.IsFinite(root) || root < tMin || root > tMax ||
                !(2.0 * a * root + b > 0.0) ||
                Math.Abs(Evaluate(q, root) - rpm) > 1.0)
            {
                return false;
            }

            t = root;
            return true;
        }

        // Same bytes as another calibration; used to tell whether a re-read changed anything.
        internal bool ContentEquals(FanCalibration? other)
            => other != null && (ReferenceEquals(this, other) || _blob.AsSpan().SequenceEqual(other._blob));
    }
}
