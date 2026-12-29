using Unity.Collections;
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace FOVFix.AutoOffset
{
    // All distances are virtual, sampled in a single render. The camera is still
    // following FOV Fix's normal entry animation while the readback is in flight.
    internal sealed class DistanceScan
    {
        internal const int Across = 16, Down = 8, Trials = Across * Down, Tile = 192;
        internal const int Width = 128, Unit = 120, Height = Trials * Measurement.Rays;
        internal const int Count = Width * Height;
        internal readonly float[] Distances = new float[Trials];
        internal readonly List<Reading> Samples = new List<Reading>(Trials);
        internal readonly float Reference, Scale;
        readonly float start, baseOffset;
        internal enum Selection { BestGap, Plateau, NearPair, Mask }
        internal Selection Pick { get; private set; }
        internal int ValidCount { get; private set; }
        internal double PickMs { get; private set; }
        internal float FlatMin { get; private set; }
        internal float FlatMax { get; private set; }
        internal int NativeCount { get; private set; } = Trials;
        internal const int Paired = Trials / 4, FirstPair = 2;
        internal const int ScaleNative = Trials - Paired;
        internal const float MaxWindowScale = 3.5f;
        internal int PairCount => (Trials - NativeCount) / 2;
        internal bool Scaling => NativeCount == ScaleNative;
        int pairStart = FirstPair;
        internal int PairIndex(int j) => pairStart + (Scaling ? 2 * j : j);
        internal float MaskShift { get; private set; }
        internal float MaskMultiplier { get; private set; } = 1;
        internal Reading Unmodified { get; private set; }
        internal string? MaskResult { get; private set; }

        // Give six times the sampling density to the interval where the small
        // changes in the native shadow were observed in the in-game captures.
        const float DenseStart = .05f, DenseEnd = .125f;
        static float Map(float z) => z + 5 * Math.Max(0, Math.Min(DenseEnd, z - DenseStart));
        static float Inverse(float x) => x < DenseStart ? x : x <= .8f ? DenseStart + (x - DenseStart) / 6 : x - .625f;

        internal DistanceScan(float reference, float scale, float start, float? baseOffset = null)
        {
            Reference = reference; Scale = scale; this.start = start;
            this.baseOffset = baseOffset ?? start;
            float lo = Math.Max(.025f, reference - .2f * scale), hi = reference + .2f * scale;
            float min = Map(lo), max = Map(hi);
            for (int i = 0; i < Trials - 1; i++)
                Distances[i] = Inverse(min + (max - min) * i / (Trials - 2));
            Distances[Trials - 1] = Math.Max(lo, Math.Min(hi, reference + start * scale));
        }

        // An unshifted window uses depth-dependent shifts. Keep the same tile budget
        // and a separate, ordered native grid, including the original start.
        // Paired depths are fixed across animation frames. Neither a previous
        // selection nor the user's distance slider can move the test points.
        internal bool PlanMask(float projectedEdge = 0)
        {
            float lo = Distances[0], hi = Distances[Trials - 2];
            float from = DenseStart, to = DenseEnd, span = DenseEnd - DenseStart;
            if (projectedEdge > lo && projectedEdge < hi)
            {
                // A projected image can fill the aperture outside the native
                // near interval. Move the same pairs around its estimated edge.
                from = Math.Max(lo + .001f, projectedEdge * .72f);
                to = Math.Min(hi - .001f, projectedEdge * 1.28f);
                span = to - from;
            }
            if (NativeCount != Trials || !(lo < from && from < to && hi > to)) return false;
            NativeCount = Trials - 2 * Paired;
            Distances[1] = (lo + from) * .5f;
            for (int j = 0; j < Paired; j++)
            {
                float z = from + span * j / (Paired - 1);
                Distances[FirstPair + j] = Distances[NativeCount + j] = Distances[NativeCount + Paired + j] = z;
            }
            int last = FirstPair + Paired - 1;
            for (int j = last + 1; j <= NativeCount - 2; j++)
                Distances[j] = Inverse(Map(to) + (Map(hi) - Map(to)) * (j - last) / (NativeCount - 2 - last));
            Distances[NativeCount - 1] = Math.Max(lo, Math.Min(hi, Reference + start * Scale));
            return true;
        }

        // The half-light edge is roughly one lens radius at scaleX * z / (z - shiftX) = 15.
        // This only positions the test points. Measured edges decide whether to apply.
        internal static float EdgeDepth(float shiftX, float scaleX, float depthUnits) =>
            scaleX > 15f ? -shiftX * depthUnits * 15f / (scaleX - 15f) : DenseEnd;

        // For a window that is already shifted, test widening the window
        // without moving its centre towards (or through) the camera plane.
        // Keep the dense near grid bit-for-bit, thin only the far tail, and
        // preserve the upper bound and the independent start probe.
        internal bool PlanScale(float shiftX, float scaleX, float depthUnits)
        {
            const int lastDense = ScaleNative - 8, last = ScaleNative - 2;
            if (NativeCount != Trials || !(Distances[0] < DenseStart && Distances[Trials - 2] > DenseEnd &&
                shiftX < 0 && !float.IsInfinity(shiftX) && scaleX > 0 && !float.IsInfinity(scaleX) &&
                depthUnits > 0 && depthUnits < 10)) return false;

            float estimate = EdgeDepth(shiftX, scaleX, depthUnits);
            int centre = 0;
            while (centre < lastDense && Distances[centre] < estimate) ++centre;
            NativeCount = ScaleNative;
            pairStart = Math.Max(4, Math.Min(lastDense - 2 * (PairCount - 1), centre - 3 * PairCount / 4));
            for (int i = lastDense + 1; i <= last; ++i)
                Distances[i] = Distances[lastDense + (Trials - 2 - lastDense) * (i - lastDense) / (last - lastDense)];
            Distances[NativeCount - 1] = Distances[Trials - 1];
            for (int j = 0; j < PairCount; ++j)
                Distances[NativeCount + j] = Distances[NativeCount + PairCount + j] = Distances[PairIndex(j)];
            return true;
        }

        internal float ScaleAt(int i) => !Scaling || i < NativeCount ? 1 :
            i < NativeCount + PairCount ? 2f : MaxWindowScale;

        // Relative to each trial depth, never an absolute value for a given lens.
        internal float ShiftAt(int i) => Scaling || i < NativeCount ? 0 :
            Distances[i] * (i < NativeCount + PairCount ? .5f : 2f / 3f);

        // Outermost sustained crossing, ignoring isolated bright specks and
        // central markings. Use relative lens coordinates for both edges.
        static float Edge(NativeArray<float> p, int first, float level)
        {
            for (int n = Unit; n >= 2; --n)
            {
                int i = first + n;
                if (!(p[i] >= level && p[i - 1] >= level && p[i - 2] >= level)) continue;
                if (n == Unit) return 1;
                float delta = p[i] - p[i + 1];
                return (n + (delta > 1e-7f ? (p[i] - level) / delta : 0)) / Unit;
            }
            return 0;
        }

        // The native grid is ordered by depth. Its last trial is an extra
        // probe, so it can compete on gap but must not extend a flat interval.
        // One radial step is 1/Unit of the reference radius. Require much tighter
        // agreement across a plateau than between two isolated crossings.
        const float FlatBand = 1f / (16 * Unit);
        const float PairBand = .5f / Unit;

        static bool MatchesPlateau(Reading sample, Reading best) =>
            sample.RelativeGap <= best.RelativeGap + FlatBand &&
            Math.Abs(sample.Ratio - best.Ratio) <= FlatBand;

        const float MinGain = .05f, StrictOrange = .90f;
        float minimumRed;
        internal int MaskIndex { get; private set; } = -1;

        // Return shared literals so the picker needs no diagnostic allocations.
        string? CentreFailure(Reading s, bool relative)
        {
            if (!s.Valid) return "invalid";
            if (s.Coverage < minimumRed) return "red-low";
            if (s.RelativeGap > .025f) return "gap-high";
            if (!(s.Orange > 0 && s.Orange <= s.Red)) return "invalid-orange";
            if (!relative) return s.OrangeRatio >= StrictOrange ? null : "orange-below-90";
            if (!(Unmodified.Orange > 0)) return "missing-native-orange";
            return s.OrangeRatio >= Unmodified.OrangeRatio + MinGain ? null : "orange-vs-best";
        }

        // Keep the native and corrected tiles paired at exactly the same
        // distance. Never cross the boundary between the two mask strengths.
        string? SupportFailure(int index, int first, bool relative, out int side)
        {
            side = 0;
            if (index <= first || index >= first + PairCount - 1) return "endpoint";
            int weak = 0;
            for (int j = index - 1; j <= index + 1; ++j)
            {
                side = j - index;
                var original = Samples[PairIndex(j - first)];
                var adjusted = Samples[j];
                if (!original.Valid || !adjusted.Valid) return "missing-pair";
                if (adjusted.Coverage < .95f) return "red-below-95";
                if (adjusted.Coverage < original.Coverage + MinGain) return "red-gain";
                if (!(original.Orange >= 0 && adjusted.Orange <= adjusted.Red)) return "invalid-orange";
                if (adjusted.OrangeRatio >= original.OrangeRatio + MinGain) continue;
                // In the relative pass the centre and at least one neighbour
                // still need 5 pp. The other neighbour must also improve.
                if (!relative || side == 0 || !(adjusted.OrangeRatio > original.OrangeRatio) || ++weak > 1)
                    return "orange-gain";
            }
            return null;
        }

        bool BetterGap(int i, int best)
        {
            if (best < 0) return true;
            var a = Samples[i];
            var b = Samples[best];
            return a.RelativeGap < b.RelativeGap || (a.RelativeGap == b.RelativeGap &&
                Math.Abs(a.Offset - baseOffset) < Math.Abs(b.Offset - baseOffset));
        }

        // Compare just the best red fit from each strength. Sub-step changes
        // in the gap can otherwise flip the distance on repeated entries.
        bool PreferRelative(int candidate, int current, float tolerance)
        {
            if (current < 0) return true;
            var a = Samples[candidate];
            var b = Samples[current];
            if (Math.Abs(a.RelativeGap - b.RelativeGap) <= Math.Min(PairBand, tolerance) &&
                Math.Abs(a.OrangeRatio - b.OrangeRatio) > PairBand)
                return a.OrangeRatio > b.OrangeRatio;
            return BetterGap(candidate, current);
        }

        Reading SelectMask(int index, string result)
        {
            MaskIndex = index;
            MaskShift = ShiftAt(index);
            MaskMultiplier = ScaleAt(index);
            Pick = Selection.Mask;
            FlatMin = FlatMax = 0;
            MaskResult = result;
            return Samples[index];
        }

        internal Reading Choose(float tolerance)
        {
            MaskIndex = -1;
            MaskShift = 0;
            MaskMultiplier = 1;
            MaskResult = null;
            minimumRed = 0;
            var raw = ChooseNative(tolerance, out var peak);
            Unmodified = raw;
            if (NativeCount == Trials || !raw.Valid) return raw;
            if (peak.Coverage > 1 - MinGain || !(raw.Orange >= 0 && raw.OrangeRatio <= .85f))
            {
                MaskResult = "native coverage sufficient";
                return raw;
            }
            minimumRed = Math.Max(.995f, Math.Max(1 - tolerance, peak.Coverage + MinGain));

            // Preserve the exact winning distance and strength of earlier
            // builds, including a successful stronger mask.
            for (int first = NativeCount; first < Trials; first += PairCount)
            {
                int best = -1;
                for (int i = first; i < first + PairCount; ++i)
                    if (CentreFailure(Samples[i], false) == null && BetterGap(i, best)) best = i;
                if (best >= 0 && SupportFailure(best, first, false, out _) == null)
                    return SelectMask(best, "selected");
            }

            // A failed neighbour used to discard an entire strength. Try all
            // other supported strict crossings before using relative orange.
            int fallback = -1;
            for (int first = NativeCount; first < Trials; first += PairCount)
            {
                int alternate = -1, relative = -1;
                for (int i = first + 1; i < first + PairCount - 1; ++i)
                {
                    var s = Samples[i];
                    if (CentreFailure(s, false) == null && SupportFailure(i, first, false, out _) == null)
                    {
                        if (BetterGap(i, alternate)) alternate = i;
                    }
                    else if (CentreFailure(s, true) == null && SupportFailure(i, first, true, out _) == null &&
                        BetterGap(i, relative)) relative = i;
                }
                if (alternate >= 0) return SelectMask(alternate, "selected alternate");
                if (relative >= 0 && PreferRelative(relative, fallback, tolerance)) fallback = relative;
            }
            if (fallback >= 0) return SelectMask(fallback, "selected relative");
            MaskResult = "no supported improvement";
            return raw;
        }

        Reading ChooseNative(float tolerance, out Reading peak)
        {
            Pick = Selection.BestGap;
            FlatMin = FlatMax = 0;
            var best = Measurement.Best(Samples, start, tolerance, out peak, out float minimum, 0, NativeCount);
            if (!best.Valid) return default;

            float gap = best.RelativeGap, band = Math.Min(tolerance, PairBand);
            bool split = peak.Ratio > 1 + gap + band;
            float span = (Distances[NativeCount - 2] - Distances[0]) * .25f;
            int run = 0;
            Reading near = default, far = default, flat = default, closest = default;
            for (int i = 0; i < NativeCount && i < Samples.Count; ++i)
            {
                var s = Samples[i];
                if (!s.Valid || s.Coverage < minimum) { run = 0; continue; }
                float g = s.RelativeGap;
                if (split && g <= gap + band)
                {
                    if (s.Offset < peak.Offset && (!near.Valid || g < near.RelativeGap)) near = s;
                    if (s.Offset > peak.Offset && (!far.Valid || g < far.RelativeGap)) far = s;
                }
                if (i == NativeCount - 1 || !MatchesPlateau(s, best))
                { run = 0; continue; }

                // Require both a long run and a wide depth range. A densely
                // sampled single optimum should keep the original ranking.
                if (run == 0 || Math.Abs(s.Offset - baseOffset) < Math.Abs(closest.Offset - baseOffset))
                    closest = s;
                ++run;
                var first = Samples[i - run + 1];
                if (run < Trials / 4 || (s.Offset - first.Offset) * Scale < span) continue;
                if (!flat.Valid || Math.Abs(closest.Offset - baseOffset) < Math.Abs(flat.Offset - baseOffset))
                    flat = closest;
                if (baseOffset >= first.Offset && baseOffset <= s.Offset)
                {
                    FlatMin = Reference + first.Offset * Scale;
                    FlatMax = Reference + s.Offset * Scale;
                }
            }
            if (flat.Valid)
            {
                Pick = Selection.Plateau;
                // Prefer direct evidence at the base over interpolation. If the
                // extra probe contradicts its neighbours, keep a verified trial.
                if (FlatMin > 0 && Samples.Count >= NativeCount && Math.Abs(start - baseOffset) < 1e-6f)
                {
                    var extra = Samples[NativeCount - 1];
                    if (extra.Valid && extra.Coverage >= minimum && MatchesPlateau(extra, best)) return extra;
                    FlatMin = FlatMax = 0;
                }
                return flat;
            }
            if (near.Valid && far.Valid) { Pick = Selection.NearPair; return near; }
            return best;
        }

        internal Reading Solve(NativeArray<float> p, float tolerance, float[] detected)
        {
            Samples.Clear();
            ValidCount = 0;
            if (!p.IsCreated || p.Length != Count || detected == null || detected.Length != Measurement.Rays) return default;
            float peak = 0;
            for (int i = 0; i < NativeCount * Measurement.Rays * Width; i += Width)
                for (int n = 0; n <= Unit; ++n)
                {
                    float light = p[i + n];
                    if (light > peak && light < 65504) peak = light;
                }
            if (!(peak > .0001f)) return default;
            int nativeValid = 0;
            for (int t = 0; t < Trials; ++t)
            {
                float red = 0, white = 0, orange = 0, gap = 0;
                int rays = 0;
                for (int ray = 0; ray < Measurement.Rays; ++ray)
                {
                    int first = (t * Measurement.Rays + ray) * Width;
                    float w = detected[ray], k = p[first + 122] * Tile;
                    if (!(w > 0 && w < 1.6f && k > 0)) continue;
                    float r = Edge(p, first, .5f * peak);
                    if (!(r > 0 && r <= 1)) continue;
                    white += w * k;
                    red += r * k;
                    orange += Edge(p, first, .9f * peak) * k;
                    gap += Math.Abs(r - w) * k;
                    ++rays;
                }
                float offset = Math.Max(-.2f, Math.Min(.2f, (Distances[t] - Reference) / Scale));
                // Leave holes in the ordered grid so a missing depth breaks a plateau.
                var sample = rays < 28 ? default : new Reading(offset, white / rays, red / rays, orange / rays, gap / rays);
                if (sample.Valid)
                {
                    ++ValidCount;
                    if (t < NativeCount) ++nativeValid;
                }
                Samples.Add(sample);
            }
            if (nativeValid < 4) return default;
            long began = Stopwatch.GetTimestamp();
            var chosen = Choose(tolerance);
            PickMs = (Stopwatch.GetTimestamp() - began) * 1000.0 / Stopwatch.Frequency;
            return chosen;
        }
    }

    // Bounded observation of the real lens after a change of view. Kept
    // separate from the scan and the camera offset calculation above.
    internal struct WindowDepth
    {
        internal const int Budget = 16;
        int remaining, consecutive;
        float next, start, age, previous, older, firstCheck;
        bool checkpoint;
        internal readonly float Expected;
        internal readonly bool Follow;
        internal bool Pending => remaining > 0;
        internal int Checks { get; private set; }
        internal int Samples { get; private set; }
        internal int OffCenter { get; private set; }
        internal int Invalid { get; private set; }
        internal float First { get; private set; }
        internal float Last { get; private set; }
        internal float Spread { get; private set; }
        internal bool Blocked { get; private set; }

        internal WindowDepth(float target, float now, bool follow = false) : this()
        {
            Expected = target;
            Follow = follow;
            remaining = Budget;
            start = now;
            next = .45f;
        }

        internal bool Due(float now, bool blocked)
        {
            age = now - start;
            Blocked = blocked;
            if (age > 3.05f) remaining = 0;
            if (blocked) { consecutive = 0; return false; }
            if (!Pending) return false;
            // Follow the current render frame only for a corrected primary
            // mask. Sparse checkpoints decide when to stop, not when to draw.
            checkpoint = age >= next;
            if (checkpoint)
            {
                next = age + .13f;
                --remaining;
                ++Checks;
            }
            else if (!Follow) return false;
            ++Samples;
            return true;
        }

        // The camera starts far behind the optic. During the raise, correct
        // only the approach inside the requested depth. A stable median can
        // still correct a view that actually settles beyond the target.
        internal bool Observe(float depth, out float candidate, bool centered = true)
        {
            candidate = 0;
            if (!(depth > .01f && depth < 1 && Expected > 0))
            {
                ++Invalid;
                consecutive = 0;
                return false;
            }
            if (First == 0) First = depth;
            Last = depth;
            if (!centered) { ++OffCenter; consecutive = 0; return false; }
            if (Follow && Pending) candidate = Math.Min(depth, Expected);
            if (!checkpoint) return false;
            if (firstCheck == 0) firstCheck = depth;
            float a = older, b = previous;
            older = b;
            previous = depth;
            if (++consecutive < 3) return false;

            float lo = Math.Min(a, Math.Min(b, depth)), hi = Math.Max(a, Math.Max(b, depth));
            Spread = hi - lo;
            // A rolling median tolerates idle breathing. Reject a moving
            // sample window until late in ADS, even if it crosses the target.
            bool moving = Math.Abs(firstCheck - depth) > .03f * Expected;
            bool late = age >= 2.2f || !Pending;
            float tolerance = late ? .02f : .0075f;
            // End tracking early if the motion has already stopped.
            if (moving && !late && (!Follow || Spread > Expected * .001f)) return false;
            if (Spread > Expected * tolerance) return false;
            candidate = a + b + depth - lo - hi;
            remaining = 0;
            return true;
        }

        internal bool NeedsWrite(float depth, float lastRatio) =>
            Follow && depth > 0 && Math.Abs(depth - Expected * lastRatio) > .005f * Expected;

        internal string Failure => Blocked ? "firing or paused" :
            Samples == 0 ? "no samples" : Invalid == Samples ? "invalid depth" :
            Samples - Invalid - OffCenter < 3 ? "too few centered samples" : "view still moving";

        // Preserve the tested outer projection scaleX*z/(z-shiftX).
        // Where SAO supplied shiftY, preserve its ratio to the requested
        // depth as well. Always calculate from the first, unadjusted pair.
        internal static bool Projection(float target, float actual, float shiftX, bool scaling,
            out float outer, out float inner)
        {
            outer = inner = 1;
            if (!(target > 0 && target < 1 && actual > .01f && shiftX < 0 && !float.IsInfinity(shiftX))) return false;
            float ratio = actual / target;
            if (!(ratio >= .65f && ratio <= 1.4f)) return false;
            if (Math.Abs(ratio - 1) < .01f) return true;
            float factor = target * (actual - shiftX) / (actual * (target - shiftX));
            if (!(factor > .7f && factor < 1.5f)) return false;
            if (scaling)
            {
                // Existing positive native shift. Keep its Y intact and
                // retain the tested limits for this family of windows.
                if (ratio >= .84f && ratio <= .96f) outer = Math.Min(1.10f, factor);
            }
            else
            {
                outer = factor;
                inner = ratio;
            }
            return true;
        }
    }
}
