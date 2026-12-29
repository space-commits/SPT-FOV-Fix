using System;

namespace FOVFix.AutoOffset
{
    internal static class DistanceRule
    {
        // Apply to the measured distance, before converting back into FOV Fix units.
        internal static float Offset(float measured, float reference, float units, float percent)
        {
            float factor = 1 + Math.Max(-50, Math.Min(50, percent)) / 100f;
            return Math.Max(-.2f, Math.Min(.2f, (measured * factor - reference) / units));
        }
    }

    // EFT may choose a different camera plane for the secondary view. On the
    // first transition lock the base relative to the common optic root. This
    // still follows animation of that root, and preserves independent X/Y motion.
    internal struct SharedView
    {
        internal bool Linked { get; private set; }
        bool entered, sharing;
        float relative;
        internal SharedView(bool linked) : this() { Linked = linked; }
        internal float Resolve(float z, float mountZ, bool linked)
        {
            if (entered && linked != Linked) sharing = true;
            if (!sharing) relative = z - mountZ;
            Linked = linked;
            entered = true;
            return sharing ? mountZ + relative : z;
        }
    }
}
