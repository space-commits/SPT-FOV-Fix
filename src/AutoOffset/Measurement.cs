using System;
using System.Collections.Generic;
using System.Globalization;

namespace FOVFix.AutoOffset
{
    internal readonly struct Reading
    {
        internal readonly float Offset, White, Red, Orange, Gap;
        internal bool Valid => White > 6 && White < 10000 && Red > 0 && !float.IsInfinity(Red)
            && Gap >= 0 && !float.IsInfinity(Gap);
        internal float Ratio => White > 0 ? Red / White : 0;
        internal float OrangeRatio => White > 0 ? Orange / White : 0;
        // Extending past the detected lens rim cannot reveal more of the picture.
        internal float Coverage => Math.Min(1f, Ratio);
        // Keep the mean absolute gap across all rays so opposite offsets cannot cancel.
        internal float RelativeGap => White > 0 ? Gap / White : float.PositiveInfinity;
        internal Reading(float offset, float white, float red, float orange, float gap)
        { Offset = offset; White = white; Red = red; Orange = orange; Gap = gap; }
        public override string ToString() => string.Format(CultureInfo.InvariantCulture,
            "offset {0:F4} | red/white {1:F2}% gap/white {2:F2}% | white {3:F1} red {4:F1} orange {5:F1} gap {6:F2} px",
            Offset, 100 * Ratio, 100 * RelativeGap, White, Red, Orange, Gap);
    }

    internal static class Measurement
    {
        internal const int Rays = 32;

        // Moving closer scales both circles. Only compare fractions of the white rim.
        internal static Reading Best(List<Reading> samples, float start, float tolerance) =>
            Best(samples, start, tolerance, out _, out _);

        internal static Reading Best(List<Reading> samples, float start, float tolerance,
            out Reading peak, out float minimum, int first = 0, int count = int.MaxValue)
        {
            // Keep the uncapped peak so we can distinguish the two slopes of a
            // curve crossing the rim twice. Coverage is still capped for ranking.
            peak = default;
            int end = first + Math.Min(samples.Count - first, count);
            for (int i = first; i < end; ++i)
            {
                var s = samples[i];
                if (s.Valid && s.Ratio > peak.Ratio) peak = s;
            }
            minimum = peak.Coverage * (1 - tolerance);
            Reading best = default;
            for (int i = first; i < end; ++i)
            {
                var s = samples[i];
                if (!s.Valid || s.Coverage < minimum) continue;
                if (!best.Valid || s.RelativeGap < best.RelativeGap ||
                    (s.RelativeGap == best.RelativeGap && Math.Abs(s.Offset - start) < Math.Abs(best.Offset - start))) best = s;
            }
            return best;
        }

    }
}
