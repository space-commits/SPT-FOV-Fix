using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace FOVFix.AutoOffset
{
    // Mirrors EFT.EPlayerPose. The rendering and offline checks need no game types.
    internal enum AimPose { Unknown = -1, Prone = 0, Duck = 1, Stand = 2 }

    // Lifetime is exactly one activation. No choices survive ADS exit.
    internal sealed class Session
    {
        internal readonly Renderer Lens;
        internal readonly Disc Disc;
        internal readonly int Mode;
        internal readonly bool ClipOn, Mounted;
        internal readonly bool TestMask = ScopeOffset.AutoMask;
        internal MaskWindow.Source OriginalMask { get; private set; }
        MaskWindow? window;
        float maskShift, maskMultiplier = 1, outerMultiplier = 1, innerMultiplier = 1, worldShift;
        WindowDepth windowDepth;
        long depthTicks;
        int syncWrites, firstSync, lastSync;
        float lastRatio = 1;
        bool maskChanged;
        internal bool CheckingDepth => windowDepth.Pending;
        AimPose stance = AimPose.Unknown;
        float poseLevel, quietAfter, lastPercent;
        bool maskActive;
        bool Corrected => maskShift > 0 || maskMultiplier > 1;
        bool ApplyMask() => maskActive = window!.Apply(Lens, OriginalMask, maskShift, maskMultiplier);
        internal readonly RimProbe Probe;
        internal readonly string? Id;
        internal readonly bool Trace = ScopeOffset.Trace;
        internal int Frame = -1, DepthFrame = -1;
        readonly float initial, baseOffset;
        bool applied;
        internal bool Applied => applied;
        internal float Offset => applied ? DistanceRule.Offset(targetDepth, reference, scale, ScopeOffset.DistancePercent) : initial;
        internal bool Linked => view.Linked;
        SharedView view;
        internal DistanceScan? Scan { get; private set; }
        readonly float entered = ScopeOffset.Now;
        readonly int firstFrame = Time.frameCount;
        // A late GPU callback must not introduce a second movement at the end of ADS.
        const float EntryWindow = .25f;
        internal bool AwaitingProjection => ScopeOffset.Now - entered < .1f;
        float reference, scale, targetDepth, flatMin, flatMax;
        // The distance solve is final, but the weapon can still be leaving its
        // pre-ADS stance. Only the origin of the relative offset can move.
        internal bool TrackingReference { get; private set; }
        float firstReference, firstOffset, lastMotion;
        int aimFrame = -1, aimSamples, aimChanges, aimBlocked, aimInvalid;
        long aimTicks;
        bool finished, submitted;
        internal readonly Action<AsyncGPUReadbackRequest> OnBatch;
        internal bool NeedsScan => !submitted && !finished;

        internal Session(Renderer lens, Disc disc, int mode, float start, bool clipOn = false,
            bool linked = false, Session? continuing = null, bool mounted = false)
        {
            Disc = disc; Lens = lens; Mode = mode;
            if (Trace) Id = lens.name + "#" + mode;
            initial = start; ClipOn = clipOn;
            Mounted = mounted;
            // A retest starts at the displayed position. Keep the original FOV Fix
            // adjustment separate, without the slider or a previous SAO solution.
            baseOffset = continuing?.baseOffset ?? start;
            Probe = new RimProbe(this);
            view = continuing != null ? continuing.view : new SharedView(linked);
            OnBatch = ReadBatch;
            if (Trace) ScopeOffset.Report($"Entry {Id} | clip-on {clipOn} | initial {start:F4} | linked 1x {linked}" +
                $" | frame {firstFrame} | mounted {Mounted}");
        }

        internal float CameraBase(float z, float mountZ, bool linked)
        {
            bool changed = linked != Linked;
            float result = view.Resolve(z, mountZ, linked);
            if (changed && applied)
            {
                StopReference("shared view");
                if (linked) ReleaseMask();
                else
                {
                    if (Corrected && !ApplyMask() && Trace)
                        ScopeOffset.Report($"Mask {Id} | primary window changed on return from 1x, keeping native mask");
                    WatchDepth();
                }
            }
            if (changed && Trace)
                ScopeOffset.Report($"Shared view {Id} | linked 1x {linked} | frame {Time.frameCount} | relative Z {result - mountZ - Offset:F4}");
            return result;
        }

        internal bool PrepareMask(MaskWindow candidate, Material native, MaterialPropertyBlock block, float depthUnits)
        {
            if (!TestMask ||
                !candidate.Prepare(Lens, native, block, Scan!, depthUnits, out var source)) return false;
            OriginalMask = source;
            worldShift = source.Shift.x * depthUnits;
            window = candidate;
            return true;
        }

        internal void ComposeMask(ref Vector4 scales, ref Vector4 shifts)
        {
            if (!maskActive || maskChanged) return;
            if (OriginalMask.Scaling) scales.y = OriginalMask.Scale.y * maskMultiplier;
            else shifts.y = maskShift * innerMultiplier;
        }

        internal void ReleaseMask()
        {
            StopReference("view ended");
            if (windowDepth.Pending) ReportDepth(0, "view ended");
            windowDepth = default;
            if (maskActive) window!.Restore();
            maskActive = false;
            maskChanged = false;
            outerMultiplier = innerMultiplier = lastRatio = 1;
        }

        // The player can change height without changing the optic or exiting ADS.
        // Only transitions arm a short burst of projections. No new rim or GPU scan.
        internal void ObservePose(AimPose pose, float level, bool firing)
        {
            if (firing) quietAfter = ScopeOffset.Now + .2f;
            if (pose == stance && Math.Abs(level - poseLevel) < .05f && lastPercent == ScopeOffset.DistancePercent) return;
            if (windowDepth.Pending && windowDepth.Samples > 0) ReportDepth(0, "view changed");
            stance = pose;
            poseLevel = level;
            lastPercent = ScopeOffset.DistancePercent;
            if (applied && !Linked) WatchDepth();
        }

        void WatchDepth()
        {
            // Compare with the slider-adjusted target, so the user's deliberate
            // change of distance is never counted as a stance error.
            bool follow = maskActive && !maskChanged && ScopeOffset.AutoMask && worldShift < 0 &&
                !float.IsInfinity(worldShift) && OriginalMask.Scale.x > 0 && !float.IsInfinity(OriginalMask.Scale.x * 1.5f);
            if (!follow && !Trace) return;
            windowDepth = new WindowDepth(reference + Offset * scale, ScopeOffset.Now, follow);
            depthTicks = 0;
            syncWrites = 0;
            firstSync = lastSync = -1;
        }

        bool AlignDepth(float actual, out string result)
        {
            if (!maskActive || !ScopeOffset.AutoMask) { result = "native"; return false; }
            if (maskChanged) { result = "mask changed"; return false; }
            if (!(OriginalMask.Scale.x > 0 && !float.IsInfinity(OriginalMask.Scale.x * 1.5f)) ||
                !WindowDepth.Projection(windowDepth.Expected, actual, worldShift, OriginalMask.Scaling, out float outer, out float inner))
            { result = "outside projection range"; return false; }
            lastRatio = actual / windowDepth.Expected;
            if (outer == outerMultiplier && inner == innerMultiplier) { result = "unchanged"; return false; }
            if (!window!.Align(Lens, OriginalMask, maskShift, outer, inner))
            {
                maskChanged = true;
                result = "mask changed";
                return false;
            }
            outerMultiplier = outer;
            innerMultiplier = inner;
            result = "aligned";
            return true;
        }

        internal void CheckWindowDepth(Camera camera, Matrix4x4? pose = null)
        {
            if (!windowDepth.Pending) return;
            float now = ScopeOffset.Now, actual = 0;
            bool due = windowDepth.Due(now, now < quietAfter || Time.timeScale <= 0);
            if (!due && windowDepth.Pending) return;
            long begin = Trace ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            if (due)
            {
                var center = pose.HasValue ? pose.Value.MultiplyPoint3x4(Disc.Center) : Lens.transform.TransformPoint(Disc.Center);
                var point = camera.WorldToViewportPoint(center);
                bool centered = Mathf.Abs(point.x - .5f) < .1f && Mathf.Abs(point.y - .5f) < .1f;
                windowDepth.Observe(point.z, out actual, centered);
            }
            if (windowDepth.Pending)
            {
                // Compare with the last applied ratio, not the previous frame.
                // Slow, sub-threshold steps must add up without accumulating
                // multipliers or issuing a renderer write on every frame.
                if (!maskChanged && windowDepth.NeedsWrite(actual, lastRatio) && AlignDepth(actual, out _))
                {
                    lastSync = Time.frameCount - firstFrame;
                    if (++syncWrites == 1) firstSync = lastSync;
                }
                if (Trace) depthTicks += System.Diagnostics.Stopwatch.GetTimestamp() - begin;
                return;
            }
            string result;
            if (actual <= 0) result = windowDepth.Failure;
            else if (syncWrites > 0 && !maskChanged && !windowDepth.NeedsWrite(actual, lastRatio))
                result = "synced";
            else AlignDepth(actual, out result);
            if (Trace) depthTicks += System.Diagnostics.Stopwatch.GetTimestamp() - begin;
            ReportDepth(actual, result);
        }

        // A quick ADS or a change of posture can interrupt a check. Report the
        // observations already taken, without treating the last as settled.
        void ReportDepth(float actual, string result)
        {
            if (!Trace) return;
            float target = windowDepth.Expected;
            double ms = depthTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            string value = actual > 0 ? actual.ToString("F5") : "unavailable";
            ScopeOffset.Report($"Mask depth {Id} | pose {stance} level {poseLevel:F2} mounted {Mounted}" +
                $" | target {target:F5} actual {value} | {result}" +
                $" | scale X x{outerMultiplier:F4} shift Y x{innerMultiplier:F4}" +
                $" | samples {windowDepth.Samples} frame +{Time.frameCount - firstFrame}" +
                $" | first {windowDepth.First:F5} last {windowDepth.Last:F5} spread {windowDepth.Spread * 1000:F2} mm" +
                $" | off-center {windowDepth.OffCenter} invalid {windowDepth.Invalid} checks {windowDepth.Checks}" +
                $" | sync writes {syncWrites} first frame {firstSync} last frame {lastSync} | depth CPU {ms:F4} ms");
        }

        void Keep(string reason)
        {
            finished = true;
            Scan = null;
            if (!Trace) return;
            string cost = !Probe.Done ? " | " + Probe.Cost() : "";
            ScopeOffset.Report($"{Id} | {reason} | holding {Offset:F4} for this ADS{cost}");
        }

        internal void Tick()
        {
            if (!finished && ScopeOffset.Now - entered > EntryWindow) Keep("Entry window elapsed");
        }

        // Both hooks supply the unblended aim coordinate. Feeding the rendered
        // camera back here would also cancel FOV Fix's own raise animation.
        internal void SampleAim(Transform basis, float z, int frame, bool obstructed)
        {
            if (finished && (!TrackingReference || aimFrame == frame)) return;
            aimFrame = frame;
            long begin = 0;
            float now = ScopeOffset.Now;
            if (finished)
            {
                if (now - entered > 1.75f) { StopReference("time limit"); return; }
                if (obstructed || now < quietAfter || Time.timeScale <= 0)
                {
                    lastMotion = now;
                    ++aimBlocked;
                    return;
                }
                if (Trace) begin = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            var center = Lens.transform.TransformPoint(Disc.Center);
            float units = basis.TransformVector(Vector3.forward).magnitude;
            float zero = (basis.InverseTransformPoint(center).z - z) * units;
            if (!finished) { SetTarget(zero, units); return; }

            // Ignore sub-millimetre jitter. Compare to the last accepted base so
            // slow changes accumulate. Never rerun the solver or rearm the mask.
            ++aimSamples;
            if (!(units > .01f && units < 10 && Math.Abs(targetDepth - zero) <= .2f * units))
            {
                lastMotion = now;
                ++aimInvalid;
            }
            else if (Math.Abs(zero - reference) > .00025f || Math.Abs(units - scale) > .001f * scale)
            {
                reference = zero;
                scale = units;
                lastMotion = now;
                ++aimChanges;
            }
            if (Trace) aimTicks += System.Diagnostics.Stopwatch.GetTimestamp() - begin;
            if (now - entered >= .75f && now - lastMotion >= .18f) StopReference("stable");
        }

        void StopReference(string reason)
        {
            if (!TrackingReference) return;
            TrackingReference = false;
            if (!Trace) return;
            double ms = aimTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            ScopeOffset.Report($"Aim base {Id} | pose {stance} level {poseLevel:F2} mounted {Mounted}" +
                $" | zero {firstReference:F5} -> {reference:F5} | offset {firstOffset:F5} -> {Offset:F5}" +
                $" | target {reference + Offset * scale:F5} | {reason} frame +{Time.frameCount - firstFrame}" +
                $" | samples {aimSamples} updates {aimChanges} blocked {aimBlocked} invalid {aimInvalid}" +
                $" | base CPU {ms:F4} ms");
        }

        internal void SetTarget(float zeroDepth, float units)
        {
            if (finished) return;
            Tick();
            if (finished) return;
            if (!(units > .01f && units < 10 && zeroDepth + .2f * units > .025f && zeroDepth < 1)) return;
            reference = zeroDepth;
            scale = units;
            if (!(targetDepth > 0)) return;
            // Use the unmodified base only inside the measured flat interval.
            // This also accounts for movement between submission and readback.
            float original = reference + baseOffset * scale;
            if (flatMin > 0 && original >= flatMin && original <= flatMax) targetDepth = original;
            float solved = (targetDepth - reference) / scale;
            if (!(solved >= -.20001f && solved <= .20001f)) { Keep("Outside distance range"); return; }
            if (Corrected && (!ScopeOffset.AutoMask || (!Linked && !ApplyMask())))
            {
                Keep("Mask changed before apply");
                return;
            }
            applied = true;
            finished = true;
            firstReference = reference;
            firstOffset = Offset;
            lastMotion = ScopeOffset.Now;
            TrackingReference = true;
            if (!Linked) WatchDepth();
            if (Trace) ScopeOffset.Report($"Applied {Id}" +
                $" | frame +{Time.frameCount - firstFrame}, {(ScopeOffset.Now - entered) * 1000:F0} ms | zero {reference:F4}" +
                $" | measured {targetDepth:F4} | adjustment {ScopeOffset.DistancePercent:F1}%" +
                $" | target {reference + Offset * scale:F4} | locked {Offset:F4} | mask Y {maskShift:F5} linked {Linked}" +
                $" | scale Y x{maskMultiplier:F2} | pose {stance} level {poseLevel:F2} mounted {Mounted}");
        }

        internal bool NeedsTarget => !finished;
        internal bool AutoFailed => finished && !applied;
        internal void RejectRim()
        {
            finished = true;
            Scan = null;
        }

        internal bool BeginScan()
        {
            if (finished || submitted || scale <= 0 || Time.timeScale <= 0) return false;
            Tick();
            if (finished) return false;
            submitted = true;
            Scan = new DistanceScan(reference, scale, Offset, baseOffset);
            return true;
        }

        void ReadBatch(AsyncGPUReadbackRequest req)
        {
            if (ScopeOffset.Current != this || finished || Scan == null) return;
            try
            {
                Tick();
                if (finished) return;
                if (req.hasError || req.layerCount < 1) { Keep("Scan readback failed"); return; }
                var data = req.GetData<float>();
                if (data.Length != DistanceScan.Count) { Keep("Invalid scan size"); return; }
                // Consume the GPU readback in place. Its lifetime ends with this callback.
                Probe.Accept(data, DistanceScan.Width);
                if (Probe.Result == null) return;
                var chosen = Scan.Solve(data, ScopeOffset.Tolerance, Probe.Result.Radii);
                if (!chosen.Valid) { Keep("No usable red/white profile"); return; }
                targetDepth = Scan.Reference + chosen.Offset * Scan.Scale;
                flatMin = Scan.FlatMin;
                flatMax = Scan.FlatMax;
                maskShift = Scan.MaskShift;
                maskMultiplier = Scan.MaskMultiplier;
                if (Trace && Scan.MaskResult != null)
                {
                    var raw = Scan.Unmodified;
                    ScopeOffset.Report($"Mask {Id} | {Scan.MaskResult} | Y {maskShift:F5}" +
                        $" | red/white {raw.Ratio * 100:F2}% -> {chosen.Ratio * 100:F2}%" +
                        $" | orange/white {100 * raw.Orange / raw.White:F2}% -> {100 * chosen.Orange / chosen.White:F2}%" +
                        $" | native shift Y {OriginalMask.Shift.y:F5} scale Y {OriginalMask.Scale.y:F4} x{maskMultiplier:F2}" +
                        $" | depth {Scan.Reference + raw.Offset * Scan.Scale:F4} -> {targetDepth:F4}");
                }
                if (Trace) ScopeOffset.Report($"Batch {Id}" +
                    $" | frame +{Time.frameCount - firstFrame}, {(ScopeOffset.Now - entered) * 1000:F0} ms" +
                    $" | {Scan.ValidCount} valid | {chosen} | pick {Scan.Pick} | pick CPU {Scan.PickMs:F3} ms");
                Scan = null;
            }
            catch (Exception e) { ScopeOffset.Fault(e); }
        }
    }
}
