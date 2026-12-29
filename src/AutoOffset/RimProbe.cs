using Unity.Collections;
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Clock = System.Diagnostics.Stopwatch;

namespace FOVFix.AutoOffset
{
    // One lazy probe per automatic session. Cache outlines and short-lived failures only.
    internal sealed class RimProbe
    {
        readonly Session session;
        internal (int lens, int mesh, int mode, bool linked) Key;
        internal bool Prepared, Started, Done;
        internal AutoRim? Result;
        internal RimGeometry? Owner;
        internal string? Failure;
        long start, cpu, fitTicks;
        bool attempted;
        internal bool Linked => Key.linked;
        internal bool Native => !Linked;
        internal double FitMs => 1000.0 * fitTicks / Clock.Frequency;
        bool badDepth;
        readonly int frame = Time.frameCount;
        readonly float entered = ScopeOffset.Now;
        // Reserve time for the normal scan, readback and camera hook inside the ADS window.
        const float ViewGrace = .12f;
        internal string Source => Linked ? "linked" : "game-depth";

        internal RimProbe(Session s)
        {
            session = s;
            Key = (s.Lens.GetInstanceID(), s.Disc.Mesh.GetInstanceID(), s.Mode, s.Linked);
        }

        // Time only synchronous rim work. Exclude time between frames, GPU
        // readback latency, the offset solver and log formatting.
        internal void BeginWork() { if (session.Trace) start = Clock.GetTimestamp(); }
        internal void EndWork()
        {
            if (start == 0) return;
            cpu += Clock.GetTimestamp() - start;
            start = 0;
        }
        internal string Cost()
        {
            EndWork();
            return $"fit CPU {FitMs:F3} ms{(attempted ? "" : " (skipped)")} | probe CPU {cpu * 1000.0 / Clock.Frequency:F3} ms";
        }

        internal void Complete(AutoRim? fit, string source, bool remember, string? failure = null)
        {
            if (Done) return;
            Started = Done = true;
            Result = fit;
            Failure = failure;
            EndWork();
            if (remember) Owner?.Remember(this);
            if (fit == null)
            {
                session.RejectRim();
                if (session.Trace) ScopeOffset.Report($"AutoRim {session.Id} | {source}" +
                    $" | failed: {failure ?? "no outline"} | {Cost()}" +
                    $" | frame +{Time.frameCount - frame}, {(ScopeOffset.Now - entered) * 1000:F0} ms | keeping FOV Fix");
                return;
            }
            if (session.Trace && source != "cache")
            {
                string shape = session.Disc.Round ? "fixed" : "free";
                if (fit.Recentered) shape += " recentered";
                string edge = fit.Transmission ? "transmission" : fit.PictureLimited ? "sharp" : fit.BareLens ? "mesh" : "visible";
                ScopeOffset.Report($"AutoRim {session.Id} | {source} | radius {fit.Mean:F4} | rays {fit.Inliers}/64" +
                    $" | pull {AutoRim.Pulls[fit.PullStep] * 1000:F1} mm | edge {edge} | centre {shape} pairs {fit.Pairs}" +
                    $" | {Cost()}");
            }
        }

        // The first native draw can occur before the lens reaches the screen.
        // Defer only an unmeasured rim. Don't spend a scan or cache a transient failure.
        internal void Missing(string reason)
        {
            if (Started || ScopeOffset.Now - entered < ViewGrace) return;
            Complete(null, Source, false, reason);
        }

        internal bool Ready(Camera camera, RenderTexture color, RenderTexture depth)
        {
            if (Started && !badDepth) return true;
            BeginWork();
            try { return CheckView(camera, color, depth); }
            finally { EndWork(); }
        }

        bool CheckView(Camera camera, RenderTexture color, RenderTexture depth)
        {
            if (!depth || !depth.IsCreated() || depth.width != color.width ||
                depth.height != color.height || depth.antiAliasing != 1)
            {
                badDepth = true;
                if (!Started && ScopeOffset.Now - entered >= ViewGrace)
                {
                    string detail = depth ? $"{depth.width}x{depth.height} MSAA={depth.antiAliasing} created={depth.IsCreated()}" : "missing";
                    Missing($"unusable camera depth {detail} color={color.width}x{color.height}");
                }
                return false;
            }
            badDepth = false;
            if (Started) return true;
            var c = camera.WorldToViewportPoint(session.Lens.localToWorldMatrix.MultiplyPoint3x4(session.Disc.Center));
            float delta = Mathf.Max(Mathf.Abs(c.x - .5f), Mathf.Abs(c.y - .5f));
            if (!(c.z > camera.nearClipPlane && delta < .5f))
            {
                if (ScopeOffset.Now - entered >= ViewGrace) Missing($"lens outside view XY={c.x:F3},{c.y:F3} depth={c.z:F4}");
                return false;
            }
            return delta <= .25f || ScopeOffset.Now - entered >= ViewGrace;
        }

        internal void Accept(NativeArray<float> rows, int stride)
        {
            if (Done) return;
            attempted = true;
            BeginWork();
            try
            {
                AutoRim? fit;
                string? why;
                try
                {
                    fit = AutoRim.Fit(rows, stride, out why, session.Disc.Round, Linked, Native,
                    session.Scan?.NativeCount ?? DistanceScan.Trials);
                }
                finally { if (session.Trace) fitTicks = Clock.GetTimestamp() - start; EndWork(); }
                Complete(fit, Source, true, why);
            }
            catch (Exception ex) { Error("fit", ex); }
        }

        internal void Error(string stage, Exception ex) =>
            Complete(null, Source, true, stage + " " + ex.GetType().Name + " " + ex.Message.Split('\n', '\r')[0]);

    }

    internal sealed class RimGeometry : IDisposable
    {
        const int Size = 256, MaxDraws = 24, MaxVertices = 150000;
        readonly Dictionary<(int, int, int, bool), (AutoRim? fit, string? failure, float time)> cache =
            new Dictionary<(int, int, int, bool), (AutoRim?, string?, float)>();
        static readonly int Visible = Shader.PropertyToID("_SAOVisibleLens");
        static readonly int Bare = Shader.PropertyToID("_SAOBareLens");
        readonly List<Renderer> local = new List<Renderer>(16);
        readonly List<Material> materials = new List<Material>(4);
        readonly MaterialPropertyBlock block = new MaterialPropertyBlock();
        readonly Material material;
        RenderTexture? mask;
        internal int Measurements { get; private set; }
        internal RimGeometry(Material m) { material = m; }

        internal void Remember(RimProbe probe)
        {
            if (cache.Count >= 64) cache.Clear();
            cache[probe.Key] = (probe.Result, probe.Failure, ScopeOffset.Now);
        }

        static RenderTexture Target(int width, int height, int depth, RenderTextureFormat format)
        {
            var target = new RenderTexture(width, height, depth, format, RenderTextureReadWrite.Linear)
            { name = "SAO aperture", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            if (target.Create()) return target;
            UnityEngine.Object.Destroy(target);
            throw new NotSupportedException("Rim mask format");
        }

        // Only for a hidden primary, where no camera depth corresponds
        // to this lens. Never reuse these results for ordinary visible PiP lenses.
        static Matrix4x4 Plane(Disc disc, Matrix4x4 pose, Camera camera)
        {
            var u = disc.U / (disc.Radius * AutoRim.Extent);
            var v = disc.V / (disc.Radius * AutoRim.Extent);
            var n = Vector3.Cross(disc.U, disc.V);
            if (Vector3.Dot(n, pose.inverse.MultiplyPoint3x4(camera.transform.position) - disc.Center) < 0) n = -n;
            n /= -16 * disc.Radius;
            var matrix = Matrix4x4.identity;
            matrix.SetRow(0, new Vector4(u.x, u.y, u.z, -Vector3.Dot(u, disc.Center)));
            matrix.SetRow(1, new Vector4(v.x, v.y, v.z, -Vector3.Dot(v, disc.Center)));
            matrix.SetRow(2, new Vector4(n.x, n.y, n.z, .5f - Vector3.Dot(n, disc.Center)));
            return matrix;
        }

        void Geometry(CommandBuffer cb, Session s, Camera camera)
        {
            var disc = s.Disc;
            var pose = s.Lens.localToWorldMatrix;
            var plane = Plane(disc, pose, camera);
            block.SetMatrix("_SAOPlane", plane);
            block.SetFloat("_SAOCoverage", 1);
            cb.SetRenderTarget(Bare);
            cb.ClearRenderTarget(false, true, Color.black);
            cb.DrawMesh(disc.Mesh, Matrix4x4.identity, material, 0, 1, block);
            cb.SetGlobalTexture("_SAOHiddenLens", new RenderTargetIdentifier(Bare));
            cb.SetRenderTarget(mask);
            cb.ClearRenderTarget(true, true, Color.black);
            cb.DrawMesh(disc.Mesh, Matrix4x4.identity, material, 0, 1, block);

            var root = LensSource.Root(s.Lens.transform);
            var top = root ? root : s.Disc.Scope;
            if (top == null || !s.Lens.transform.IsChildOf(top)) return;
            top.GetComponentsInChildren(true, local);
            block.SetFloat("_SAOCoverage", 0);
            int draws = 0, vertices = 0;
            var toPlane = plane * pose.inverse;
            foreach (var part in local)
            {
                if (!(part is MeshRenderer) || !part || part == s.Lens || !part.enabled || part.forceRenderingOff) continue;
                if (!part.gameObject.activeInHierarchy && !part.transform.IsChildOf(s.Lens.transform)) continue;
                if (root && LensSource.Root(part.transform) != root) continue;
                var mesh = part.GetComponent<MeshFilter>()?.sharedMesh;
                if (mesh == null || mesh == disc.Mesh || mesh.vertexCount == 0) continue;
                part.GetSharedMaterials(materials);
                block.SetMatrix("_SAOPlane", toPlane * part.localToWorldMatrix);
                for (int j = 0; j < mesh.subMeshCount && j < materials.Count; j++)
                {
                    var mat = materials[j];
                    if (!mat || mat.renderQueue > 2500) continue;
                    string shader = mat.shader ? mat.shader.name : "";
                    if (shader.IndexOf("BackLens", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        shader.IndexOf("OpticSight", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        shader.IndexOf("Collimator", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        shader.IndexOf("Glass", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (++draws > MaxDraws || (vertices += mesh.vertexCount) > MaxVertices)
                    {
                        // Discard incomplete housing. The isolated lens remains usable.
                        cb.ClearRenderTarget(false, true, Color.black);
                        return;
                    }
                    cb.DrawMesh(mesh, Matrix4x4.identity, material, j, 1, block);
                }
            }
        }

        // Resolve cached failures before scheduling the much larger distance scan.
        internal void Prepare(Session s)
        {
            var probe = s.Probe;
            if (probe.Started || (probe.Prepared && probe.Linked == s.Linked)) return;
            probe.Key.linked = s.Linked;
            probe.Prepared = true;
            probe.Owner = this;
            probe.BeginWork();
            try
            {
                // Only trust a successful visible measurement of this exact primary.
                // Never promote an estimate made while hidden to a live PiP entry.
                if (probe.Linked)
                {
                    var primary = probe.Key;
                    primary.linked = false;
                    if (cache.TryGetValue(primary, out var measured) && measured.fit != null)
                    {
                        probe.Complete(measured.fit, "primary-cache", false);
                        return;
                    }
                }
                if (cache.TryGetValue(probe.Key, out var old) &&
                    (old.fit != null || ScopeOffset.Now - old.time < 2f))
                {
                    probe.Complete(old.fit, "cache", false, old.failure);
                    return;
                }
                string? problem = !SystemInfo.supportsAsyncGPUReadback ? "async GPU readback unavailable" :
                    !SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.R8) ? "R8 unavailable" :
                    s.Disc.Mesh.vertexCount > MaxVertices ? $"lens vertices={s.Disc.Mesh.vertexCount} limit={MaxVertices}" :
                    s.Disc.Mesh.subMeshCount < 1 ? "lens has no submesh" : null;
                if (problem != null)
                {
                    probe.Complete(null, probe.Source, true, problem);
                    return;
                }
            }
            catch (Exception ex)
            {
                probe.Error("setup", ex);
            }
            finally { probe.EndWork(); }
        }

        // Draw only the lens, against the existing eyepiece prepass. Back-to-front
        // levels leave the least pull that passes ZTest at each visible texel.
        // Moving along the view ray preserves screen position and never moves the camera.
        void VisibleLens(CommandBuffer cb, Session s, RenderTexture depth)
        {
            var pose = s.Lens.localToWorldMatrix;
            var disc = s.Disc;
            cb.SetRenderTarget(new RenderTargetIdentifier(Visible), new RenderTargetIdentifier(depth));
            cb.ClearRenderTarget(false, true, Color.black);
            for (int i = AutoRim.Pulls.Length - 1; i >= 0; i--)
            {
                block.SetVector("_SAOTestPull", new Vector4(AutoRim.Pulls[i], i + 1, 0, 0));
                cb.DrawMesh(disc.Mesh, pose, material, 0, 3, block);
            }
            cb.SetGlobalTexture("_SAORimMask", new RenderTargetIdentifier(Visible));
            cb.SetGlobalVector("_SAORimOrigin", pose.MultiplyPoint3x4(disc.Center));
            cb.SetGlobalVector("_SAORimU", pose.MultiplyVector(disc.U * disc.Radius));
            cb.SetGlobalVector("_SAORimV", pose.MultiplyVector(disc.V * disc.Radius));
        }

        internal void Record(CommandBuffer cb, Session s, Camera camera, RenderTexture batch, RenderTexture? depth)
        {
            var probe = s.Probe;
            if (probe.Started) return;
            probe.Started = true;
            bool temporary = false, bare = false;
            probe.BeginWork();
            try
            {
                Measurements++;
                if (probe.Native)
                {
                    if (depth == null) throw new InvalidOperationException("Missing lens depth");
                    cb.GetTemporaryRT(Visible, depth.width, depth.height, 0, FilterMode.Point, RenderTextureFormat.R8, RenderTextureReadWrite.Linear);
                    temporary = true;
                    VisibleLens(cb, s, depth);
                }
                else
                {
                    if (mask == null) mask = Target(Size, Size, 16, RenderTextureFormat.R8);
                    cb.GetTemporaryRT(Bare, Size, Size, 0, FilterMode.Bilinear, RenderTextureFormat.R8, RenderTextureReadWrite.Linear);
                    bare = true;
                    Geometry(cb, s, camera);
                    cb.SetGlobalTexture("_SAORimMask", mask);
                }
                cb.SetGlobalFloat("_SAOUseDepth", temporary ? 1 : bare ? -1 : 0);
                cb.SetRenderTarget(batch);
                cb.SetViewport(new Rect(batch.width - AutoRim.Columns, 0, AutoRim.Columns, DistanceScan.Height));
                cb.DrawProcedural(Matrix4x4.identity, material, 2, MeshTopology.Triangles, 3);
            }
            catch (Exception ex) { probe.Error("draw", ex); }
            finally
            {
                if (temporary)
                {
                    cb.SetGlobalTexture("_SAORimMask", Texture2D.blackTexture);
                    cb.SetGlobalFloat("_SAOUseDepth", 0);
                    cb.ReleaseTemporaryRT(Visible);
                }
                if (bare)
                {
                    cb.SetGlobalTexture("_SAOHiddenLens", Texture2D.blackTexture);
                    cb.SetGlobalFloat("_SAOUseDepth", 0);
                    cb.ReleaseTemporaryRT(Bare);
                }
                local.Clear(); materials.Clear();
                probe.EndWork();
            }
        }

        public void Dispose()
        {
            cache.Clear();
            if (mask != null) { mask.Release(); UnityEngine.Object.Destroy(mask); }
        }
    }
}
