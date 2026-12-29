using Unity.Collections;
using System;

namespace FOVFix.AutoOffset
{
    // Fit the aperture in mesh coordinates using the same readback as the transmission profiles.
    internal sealed class AutoRim
    {
        internal const int Rays = 64, Samples = 256, Columns = 4;
        internal const float Extent = 1.25f;
        internal readonly float X, Y, A, B, C, Mean, Residual;
        internal readonly int Inliers;
        internal int PullStep { get; private set; }
        internal bool PictureLimited { get; private set; }
        internal bool BareLens { get; private set; }
        internal bool Transmission { get; private set; }
        internal int Pairs { get; private set; }
        internal bool Recentered { get; private set; }
        internal static readonly float[] Pulls = { .0001f, .001f, .004f, .008f, .015f };
        internal readonly float[] Radii = new float[Measurement.Rays];
        static readonly double[] U = new double[Rays], V = new double[Rays];
        static AutoRim()
        {
            for (int i = 0; i < Rays; ++i)
            {
                U[i] = Math.Cos(2 * Math.PI * i / Rays);
                V[i] = Math.Sin(2 * Math.PI * i / Rays);
            }
        }

        AutoRim(double[] p, double mean, double residual, int count)
        {
            X = (float)p[0]; Y = (float)p[1];
            // Stay just inside the visible edge to avoid counting the bevel as usable glass.
            double inner = Math.Min(.97, mean - .01), scale = mean / inner;
            A = (float)(p[2] * scale * scale); B = (float)(p[3] * scale * scale); C = (float)(p[4] * scale * scale);
            Inliers = count;
            Residual = (float)(residual / mean);
            Mean = (float)inner;
            for (int i = 0; i < Radii.Length; i++)
                Radii[i] = (float)Radius(i * Rays / Radii.Length);
        }

        static double Cross(double x, double y, double u, double v, double a, double b, double c)
        {
            double h = a * u * u + b * v * v + 2 * c * u * v;
            double t = (a * x + c * y) * u + (b * y + c * x) * v;
            double d = a * x * x + b * y * y + 2 * c * x * y - 1;
            return (t + Math.Sqrt(t * t - h * d)) / h;
        }
        double Radius(int i) => Cross(X, Y, U[i], V[i], A, B, C);

        // Four unused columns in each row of the existing 128 x 4096 readback.
        internal static AutoRim? Fit(NativeArray<float> pixels, int stride) => Fit(pixels, stride, out _);

        static AutoRim? Fail(string message, out string? reason)
        {
            reason = message;
            return null;
        }

        // Use the outer envelope of a small subset of the already rendered
        // candidates. A moving fade or a reticle must not become a second rim.
        static double SharpEnd(NativeArray<float> data, int nativeCount, out int full)
        {
            full = 0;
            var ends = new int[Measurement.Rays];
            int count = 0;
            for (int ray = 0; ray < Measurement.Rays; ray++)
            {
                int lit = 0, black = 0, open = 0;
                for (int trial = 0; trial < nativeCount; trial += nativeCount / 16)
                {
                    int first = (trial * Measurement.Rays + ray) * DistanceScan.Width;
                    if (data[first] < .5f && data[first + 12] < .5f && data[first + 24] < .5f) continue;
                    open++;
                    for (int n = DistanceScan.Unit; n > lit; n--)
                    {
                        float light = data[first + n];
                        if (light >= .001f && n > black) black = n;
                        if (light >= .05f) { lit = n; break; }
                    }
                    if (black == DistanceScan.Unit)
                    {
                        if (data[first + DistanceScan.Unit - 1] >= .001f && data[first + DistanceScan.Unit - 2] >= .001f) full++;
                        break;
                    }
                }
                if (open >= 2 && lit > 0 && black < DistanceScan.Unit && black - lit < .08 * DistanceScan.Unit)
                    ends[count++] = black;
            }
            if (count <= Measurement.Rays / 2) return 0;
            Array.Sort(ends, 0, count);
            return (double)ends[count / 2] / DistanceScan.Unit;
        }

        internal static AutoRim? Fit(NativeArray<float> pixels, int stride, out string? reason,
            bool round = false, bool linked = false, bool depth = true, int nativeCount = DistanceScan.Trials)
        {
            reason = null;
            if (!pixels.IsCreated || stride < Columns || pixels.Length != stride * Rays * Samples / Columns ||
                (nativeCount != DistanceScan.Trials && nativeCount != DistanceScan.Trials / 2 &&
                 nativeCount != DistanceScan.ScaleNative))
                return Fail($"bad layout length={pixels.Length} stride={stride}", out reason);
            int levels = linked ? 2 : depth ? Pulls.Length : 1;
            // The value at a visible point is the first redraw level that clears depth.
            // Weight radial samples by annulus area, like counting visible central texels.
            var areas = new int[levels];
            const int inner = (int)(.5f * Samples / Extent);
            int coreArea = Rays * inner * inner, clipped = 0;
            for (int j = 0; j < inner; j++)
            {
                int start = (j / Columns * Rays + 1) * stride - Columns + j % Columns;
                for (int i = 0; i < Rays; i++)
                {
                    float tag = pixels[start + i * stride];
                    if (!(tag >= -1 && tag <= levels)) return Fail($"invalid mask value at ray={i} sample={j}", out reason);
                    if (tag < 0) clipped += 2 * j + 1;
                    else if (tag >= 1) areas[(int)tag - 1] += 2 * j + 1;
                }
            }
            int visible = 0, step = 0;
            for (; step < areas.Length; step++)
            {
                visible += areas[step];
                if (visible >= .60 * coreArea) break;
            }
            if (step == areas.Length)
                return Fail($"centre visible={100.0 * visible / coreArea:F1}% required=60% clipped={100.0 * clipped / coreArea:F1}% levels={step}", out reason);

            int full = 0;
            double cutoff = stride == DistanceScan.Width ? SharpEnd(pixels, nativeCount, out full) : 0;
            var fit = Outline(pixels, stride, step, round, cutoff, out reason);
            if (!linked) return fit;
            // 1 = visible in the housing, 2 = present on the isolated primary mesh.
            // Both are packed in this same batch. Never request a second GPU scan.
            if (fit == null && step == 0)
            {
                step = 1;
                fit = Outline(pixels, stride, step, round, cutoff, out reason);
            }
            if (fit == null && round && stride == DistanceScan.Width)
            {
                // Some materials are carried on a square quad. Require both the
                // isolated mesh and the native image to support a circular boundary.
                double limit = cutoff >= .5 ? cutoff : full >= Measurement.Rays * 3 / 4 ? 1 : 0;
                if (limit > 0)
                {
                    int n = (int)((limit - .02) * Samples / Extent), inside = 0;
                    int start = (n / Columns * Rays + 1) * stride - Columns + n % Columns;
                    for (int i = 0; i < Rays; i++)
                        if (pixels[start + i * stride] >= 1) inside++;
                    if (inside >= Rays * 3 / 4)
                    {
                        double inv = 1 / (limit * limit);
                        fit = new AutoRim(new[] { 0d, 0, inv, inv, 0 }, limit, 0, inside)
                        { PictureLimited = cutoff >= .5, Transmission = true };
                        reason = null;
                    }
                }
            }
            if (fit != null)
            {
                fit.BareLens = step == 1 || fit.Transmission;
                fit.PullStep = 0;
            }
            return fit;
        }

        static AutoRim? Outline(NativeArray<float> pixels, int stride, int step, bool round, double cutoff, out string? reason)
        {
            reason = null;
            var edge = new double[Rays];
            var sorted = new double[Rays];
            int count = 0, truncated = 0, oversize = 0;
            for (int i = 0; i < Rays; i++)
            {
                int start = (i + 1) * stride - Columns;
                // Sweep inward from outside. Ignore interior occluders and isolated pixels.
                int run = 0;
                bool border = false;
                for (int j = Samples - 1; j >= .3 * Samples / Extent; j--)
                {
                    float cur = pixels[start + (j / Columns) * Rays * stride + j % Columns];
                    if (cur < 0) { border = true; run = 0; continue; }
                    if (!(cur >= 1 && cur <= step + 1)) { border = false; run = 0; continue; }
                    if (++run < 2) continue;
                    if (border) { truncated++; break; }
                    double candidate = (j + 1.5) * Extent / Samples;
                    if (candidate >= 1.21) { oversize++; break; }
                    sorted[count++] = edge[i] = candidate;
                    break;
                }
            }
            if (count <= Rays / 2 || oversize > Rays / 4)
                return Fail($"coverage rays={count}/{Rays} clipped={truncated} beyond-mask={oversize} pull={step}", out reason);
            Array.Sort(sorted, 0, count);
            double median = sorted[count / 2];
            if (median < .5 || median > 1.08)
                return Fail($"edge out of bounds median={median:F4} rays={count} pull={step}", out reason);
            if (cutoff >= .5 && cutoff < median)
            {
                // A hard circular cut in the game material can be smaller than the eyepiece.
                double inv = 1 / (cutoff * cutoff);
                return new AutoRim(new[] { 0d, 0, inv, inv, 0 }, cutoff, 0, count) { PullStep = step, PictureLimited = true };
            }
            int near = 0;
            double deltaSum = 0;
            for (int i = 0; i < count; i++)
            {
                double delta = Math.Abs(sorted[i] - median);
                if (delta <= .022) { near++; deltaSum += delta; }
            }
            // Use a centred median for round lenses. A few obstructed
            // sectors should not drag the fit towards the centre of the screen.
            if (near >= .80 * count && near > Rays / 2)
            {
                double inv = 1 / (median * median);
                return new AutoRim(new[] { 0d, 0, inv, inv, 0 }, median, deltaSum / near, near) { PullStep = step };
            }
            var p = new double[5];
            var matrix = new double[5, 6];
            var row = new double[5];
            // Fit a conic, discard narrow obstructions, then refit.
            for (int pass = 0; pass < 2; ++pass)
            {
                Array.Clear(matrix, 0, matrix.Length);
                for (int i = 0; i < Rays; i++)
                {
                    if (edge[i] == 0) continue;
                    double x = U[i] * edge[i], y = V[i] * edge[i];
                    row[0] = x * x; row[1] = y * y; row[2] = 2 * x * y; row[3] = x; row[4] = y;
                    for (int j = 0; j < 5; j++)
                    {
                        for (int k = 0; k < 5; k++) matrix[j, k] += row[j] * row[k];
                        matrix[j, 5] += row[j];
                    }
                }
                if (!Solve(matrix, p, out var failure))
                    return Fail($"{failure} rays={count} median={median:F4} pull={step}", out reason);
                double total = 0, error = 0, max = 0;
                count = 0;
                for (int i = 0; i < Rays; i++)
                {
                    double r = Cross(p[0], p[1], U[i], V[i], p[2], p[3], p[4]);
                    if (!(r > .5 && r < 1.22)) return Fail($"fitted radius={r:F4} ray={i} pull={step}", out reason);
                    total += r;
                    if (edge[i] == 0) continue;
                    double delta = Math.Abs(edge[i] - r);
                    if (pass == 0 && delta > .045) { edge[i] = 0; continue; }
                    error += delta; max = Math.Max(max, delta);
                    ++count;
                }
                if (count <= Rays / 2) return Fail($"too few inliers={count}/{Rays} median={median:F4} pull={step}", out reason);
                if (pass == 1)
                {
                    double mean = total / Rays;
                    if (error / count > .025 * mean || max > .055 || mean < .5 || mean > 1.09)
                        return Fail($"irregular outline mean={mean:F4} MAE={100 * error / count / mean:F2}% max={max:F4} rays={count}", out reason);
                    if (round)
                    {
                        // A translated circle keeps its diameter. Only use the wider
                        // side of opposite pairs when the outline is actually deformed.
                        double trace = p[2] + p[3], diff = p[2] - p[3];
                        bool translated = Math.Sqrt(diff * diff + 4 * p[4] * p[4]) <= .02 * trace &&
                            error / count <= .01 * mean;
                        int pairs = 0;
                        for (int i = 0; !translated && i < Rays / 2; i++)
                        {
                            double a = edge[i], b = edge[i + Rays / 2];
                            if (a > 0 && b > 0) sorted[pairs++] = Math.Max(a, b);
                        }
                        double radius = translated ? Math.Sqrt(2 / trace) : median;
                        if (pairs >= Rays / 4)
                        {
                            Array.Sort(sorted, 0, pairs);
                            radius = sorted[pairs / 2];
                        }
                        bool limited = cutoff >= .5 && cutoff < radius;
                        if (limited) radius = cutoff;
                        double inv = 1 / (radius * radius), loss = 0;
                        for (int i = 0; i < Rays; i++)
                            if (edge[i] > 0) loss += Math.Abs(radius - edge[i]);
                        return new AutoRim(new[] { 0d, 0, inv, inv, 0 }, radius, loss / count, count)
                        { PullStep = step, PictureLimited = limited, Pairs = pairs, Recentered = translated };
                    }
                    return new AutoRim(p, mean, error / count, count) { PullStep = step };
                }
            }
            return Fail("no conic solution", out reason);
        }

        static bool Solve(double[,] m, double[] p, out string? failure)
        {
            failure = null;
            for (int i = 0; i < 5; i++)
            {
                int pivot = i;
                for (int j = i + 1; j < 5; j++) if (Math.Abs(m[j, i]) > Math.Abs(m[pivot, i])) pivot = j;
                if (Math.Abs(m[pivot, i]) < 1e-8) { failure = "singular outline"; return false; }
                for (int k = i; k <= 5; k++) { double t = m[i, k]; m[i, k] = m[pivot, k]; m[pivot, k] = t; }
                double div = m[i, i];
                for (int k = i; k <= 5; k++) m[i, k] /= div;
                for (int j = 0; j < 5; j++)
                {
                    if (j == i) continue;
                    double f = m[j, i];
                    for (int k = i; k <= 5; k++) m[j, k] -= f * m[i, k];
                }
            }
            double a = m[0, 5], b = m[1, 5], c = m[2, 5], d = m[3, 5], e = m[4, 5], det = a * b - c * c;
            if (!(a > 0 && b > 0 && det > 1e-6)) { failure = "non-elliptic outline"; return false; }
            double x = (c * e - b * d) / (2 * det), y = (c * d - a * e) / (2 * det);
            double norm = 1 + a * x * x + b * y * y + 2 * c * x * y;
            if (x * x + y * y > .2 * .2) { failure = $"centre outside limit XY={x:F4},{y:F4}"; return false; }
            if (Math.Sqrt((a - b) * (a - b) + 4 * c * c) > .438 * (a + b)) { failure = "axis ratio above 1.6"; return false; }
            p[0] = x; p[1] = y; p[2] = a / norm; p[3] = b / norm; p[4] = c / norm;
            return true;
        }
    }
}
