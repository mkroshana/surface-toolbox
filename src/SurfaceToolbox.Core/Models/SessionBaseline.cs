using System.Collections.Generic;

namespace SurfaceToolbox.Core.Models
{
    public class PlanBaseline
    {
        public uint? SurfaceOverlayAcIndex { get; set; }
        public uint? SurfaceOverlayDcIndex { get; set; }
        public uint? ProcThrottleMaxAc { get; set; }
        public uint? ProcThrottleMaxDc { get; set; }
    }

    /// <summary>
    /// The power settings and SAM fan override state as they were before the app first changed
    /// them. Written to disk when the first change is made and removed once put back, so a run
    /// that ends without a clean exit can still be undone by the next one. A null value means
    /// the setting could not be read, or the app has not changed it, and it is left alone on restore.
    /// </summary>
    public class SessionBaseline
    {
        public string SchemeGuid { get; set; } = string.Empty;
        public uint? SurfaceOverlayAcIndex { get; set; }
        public uint? SurfaceOverlayDcIndex { get; set; }
        public uint? ProcThrottleMaxAc { get; set; }
        public uint? ProcThrottleMaxDc { get; set; }

        /// <summary>Per-plan originals when more than one Windows power plan is touched in a session.</summary>
        public Dictionary<string, PlanBaseline>? PlanBaselines { get; set; }

        /// <summary>Power mode overlay while plugged in, before the app changed it.</summary>
        public string? AcOverlayGuid { get; set; }

        /// <summary>Power mode overlay while on battery, before the app changed it.</summary>
        public string? DcOverlayGuid { get; set; }

        /// <summary>True while a direct SAM fan floor/ceiling override is active.</summary>
        public bool FanOverrideActive { get; set; }
    }
}
