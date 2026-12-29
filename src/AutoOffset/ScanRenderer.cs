using System;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace FOVFix.AutoOffset
{
    internal sealed class Disc
    {
        internal readonly Mesh Mesh;
        internal readonly Vector3 Center, U, V;
        internal readonly float Radius;
        internal readonly bool Round;
        internal readonly Transform Scope;

        internal Disc(Mesh mesh, Transform scope)
        {
            Mesh = mesh;
            Scope = scope;
            var bounds = mesh.bounds;
            Vector3 size = bounds.size;
            int thin = size.x <= size.y && size.x <= size.z ? 0 : size.y <= size.z ? 1 : 2;
            U = thin == 0 ? Vector3.up : Vector3.right;
            V = thin == 2 ? Vector3.up : Vector3.forward;
            float width = Vector3.Dot(size, U), height = Vector3.Dot(size, V);
            float radius = .5f * Mathf.Min(width, height);
            Round = Mathf.Max(width, height) <= 1.02f * Mathf.Min(width, height);
            Center = bounds.center;
            Radius = radius;
        }
    }

    // Own only our temporary renderer overrides. Restore the original values on exit.
    internal sealed class MaskWindow
    {
        static readonly int Shifts = Shader.PropertyToID("_Shifts");
        static readonly int Scales = Shader.PropertyToID("_Scales");
        static readonly int Mask = Shader.PropertyToID("_MaskTex");
        internal readonly struct Source
        {
            internal readonly Vector4 Shift, Scale;
            internal readonly Texture Texture;
            internal readonly Shader Shader;
            internal bool Scaling => Mathf.Abs(Shift.y) >= 1e-5f;
            internal int Property => Scaling ? Scales : Shifts;
            internal Vector4 Original => Scaling ? Scale : Shift;
            internal Source(Material material)
            {
                Shift = material.GetVector(Shifts);
                Scale = material.GetVector(Scales);
                Texture = material.GetTexture(Mask);
                Shader = material.shader;
            }
            internal Vector4 Adjust(float shift, float multiplier)
            {
                var value = Original;
                value.y = Scaling ? Scale.y * multiplier : shift;
                return value;
            }
        }
        readonly MaterialPropertyBlock previous = new MaterialPropertyBlock();
        readonly MaterialPropertyBlock scratch = new MaterialPropertyBlock();
        Renderer? active;
        int property;
        Vector4 applied, extraScale;
        bool paired, indexed, composing;

        static bool Compatible(Material material, MaterialPropertyBlock block, out Source source)
        {
            source = default;
            if (!material || !material.HasProperty(Shifts) || !material.HasProperty(Scales) ||
                !material.HasProperty(Mask) || block.HasProperty(Shifts) || block.HasProperty(Scales) ||
                block.HasProperty(Mask) || material.shader.name != "CW FX/OpticSight") return false;
            source = new Source(material);
            return source.Texture && source.Shift.y >= -1e-5f && !float.IsInfinity(source.Shift.y) &&
                source.Scale.y > 0 && !float.IsInfinity(source.Scale.y * DistanceScan.MaxWindowScale);
        }

        internal bool Prepare(Renderer lens, Material native, MaterialPropertyBlock block, DistanceScan scan,
            float depthUnits, out Source source)
        {
            if (!Compatible(native, block, out source)) return false;
            // An indexed block would take precedence over a renderer-wide override.
            lens.GetPropertyBlock(scratch, 0);
            if (!scratch.isEmpty && !ImagePlane.CanCompose(lens) &&
                !ImagePlane.NativeValues(scratch, source.Scale, source.Shift)) return false;
            var scales = source.Scale;
            var shifts = source.Shift;
            if (ImagePlane.On(lens)) ImagePlane.Project(ref scales, ref shifts);
            if (source.Scaling) return scan.PlanScale(shifts.x, scales.x, depthUnits);
            return scan.PlanMask(ImagePlane.On(lens) ? DistanceScan.EdgeDepth(shifts.x, scales.x, depthUnits) : 0);
        }

        // SSAA may supply a material instance separate from sharedMaterial.
        // Verify that both expose the same mask and projection parameters.
        // The shader was checked once at scan time. Compare its identity here
        // to avoid allocating a shader name for each animation update.
        static bool Unchanged(Renderer lens, Source original)
        {
            var material = lens.sharedMaterial;
            return material && material.shader == original.Shader &&
                material.GetTexture(Mask) == original.Texture &&
                material.GetVector(Shifts) == original.Shift && material.GetVector(Scales) == original.Scale;
        }

        internal bool Apply(Renderer lens, Source original, float shift, float multiplier)
        {
            if (active || !lens || !(original.Scaling ? multiplier > 1 : shift > 0)) return false;
            lens.GetPropertyBlock(previous);
            if (previous.HasProperty(Shifts) || previous.HasProperty(Scales) || previous.HasProperty(Mask) ||
                !Unchanged(lens, original)) return false;
            property = original.Property;
            // During projection, ComposeMask supplies Y to the existing write.
            // Do not touch the renderer-wide block or compete for the X axis.
            composing = ImagePlane.CanCompose(lens);
            if (composing) { active = lens; return true; }

            lens.GetPropertyBlock(scratch, 0);
            indexed = !scratch.isEmpty;
            if (indexed)
            {
                if (!ImagePlane.NativeValues(scratch, original.Scale, original.Shift)) return false;
                lens.GetPropertyBlock(previous, 0);
            }
            else lens.GetPropertyBlock(scratch);
            applied = original.Adjust(shift, multiplier);
            paired = false;
            scratch.SetVector(property, applied);
            active = lens;
            Write(lens);
            return true;
        }

        void Write(Renderer lens)
        {
            if (indexed) lens.SetPropertyBlock(scratch, 0);
            else lens.SetPropertyBlock(scratch);
        }

        bool OwnsBlock(Renderer lens)
        {
            if (indexed) lens.GetPropertyBlock(scratch, 0);
            else lens.GetPropertyBlock(scratch);
            if (!scratch.HasVector(property) || scratch.GetVector(property) != applied || scratch.HasProperty(Mask))
                return false;
            int other = property == Scales ? Shifts : Scales;
            if (!indexed && !paired) return !scratch.HasProperty(other);
            return scratch.HasVector(other) && scratch.GetVector(other) == (paired ? extraScale : previous.GetVector(other));
        }

        internal bool Align(Renderer lens, Source original, float shift, float outer, float inner)
        {
            if (!lens || lens != active || property != original.Property || !Unchanged(lens, original)) return false;
            if (composing) return ImagePlane.CanCompose(lens);
            if (!indexed)
            {
                lens.GetPropertyBlock(scratch, 0);
                if (!scratch.isEmpty && !ImagePlane.CanCompose(lens)) return false;
            }
            if (!OwnsBlock(lens)) return false;
            if (original.Scaling) applied.x = original.Scale.x * outer;
            else
            {
                // One renderer update for the pair. Never change the shared
                // material, or multiply the previous pose's correction again.
                applied.y = shift * inner;
                extraScale = original.Scale;
                extraScale.x *= outer;
                scratch.SetVector(Scales, extraScale);
                paired = true;
            }
            scratch.SetVector(property, applied);
            Write(lens);
            return true;
        }

        internal void Restore()
        {
            var lens = active;
            active = null;
            // Leave an override installed by another renderer owner alone.
            if (lens != null && !composing && OwnsBlock(lens))
            {
                if (indexed)
                {
                    scratch.SetVector(Scales, previous.GetVector(Scales));
                    scratch.SetVector(Shifts, previous.GetVector(Shifts));
                    Write(lens);
                }
                else lens.SetPropertyBlock(previous.isEmpty ? null : previous);
            }
            previous.Clear();
            scratch.Clear();
        }
    }

    internal sealed class ScanRenderer : IDisposable
    {
        readonly Material material;
        readonly AssetBundle bundle;
        internal readonly RimGeometry Geometry;
        readonly MaterialPropertyBlock block = new MaterialPropertyBlock();
        readonly MaskWindow window = new MaskWindow();
        RenderTexture? rows;
        static readonly int White = Shader.PropertyToID("_SAOWhite");
        static readonly int Black = Shader.PropertyToID("_SAOBlack");
        static readonly int NonJittered = Shader.PropertyToID("NonJitteredProj");
        static readonly int CamTex = Shader.PropertyToID("_CamTex");
        static byte[] Resource()
        {
            using (var stream = typeof(ScanRenderer).Assembly.GetManifestResourceStream("FOVFix.ScopeScan.bundle"))
            using (var buffer = new MemoryStream())
            {
                if (stream == null) throw new IOException("Missing scope scan bundle");
                stream.CopyTo(buffer);
                return buffer.ToArray();
            }
        }
        internal ScanRenderer() : this(Resource()) { }
        internal ScanRenderer(byte[] bytes)
        {
            bundle = AssetBundle.LoadFromMemory(bytes);
            if (!bundle) throw new IOException("Scope scan bundle failed to load");
            foreach (var shader in bundle.LoadAllAssets<Shader>())
                if (shader.name == "FOVFix/ScopeScan" && shader.isSupported)
                    material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            if (material == null || material.passCount != 4)
            {
                Dispose();
                throw new NotSupportedException("FOVFix/ScopeScan shader unavailable");
            }
            Geometry = new RimGeometry(material);
        }

        static RenderTexture Make(int w, int h, RenderTextureFormat format)
        {
            var rt = new RenderTexture(w, h, 0, format, RenderTextureReadWrite.Linear)
            {
                name = "SAO probe",
                hideFlags = HideFlags.HideAndDontSave,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp
            };
            if (!rt.Create()) { Object.Destroy(rt); throw new NotSupportedException("SAO " + format); }
            return rt;
        }

        void Batch(CommandBuffer cb, Session s, Camera camera, Material native, Texture? camTex, Matrix4x4 pose,
            RenderTexture? depth = null)
        {
            const int tile = DistanceScan.Tile;
            const int width = tile * DistanceScan.Across, height = tile * DistanceScan.Down;
            if (rows == null) rows = Make(DistanceScan.Width, DistanceScan.Height, RenderTextureFormat.RFloat);

            // Remove the animated translation and tilt, preserving aspect and roll.
            var disc = s.Disc;
            var view = camera.worldToCameraMatrix * pose;
            var normal = Vector3.Cross(view.MultiplyVector(disc.U), view.MultiplyVector(disc.V)).normalized;
            if (normal.z < 0) normal = -normal;
            view = Matrix4x4.Rotate(Quaternion.FromToRotation(normal, Vector3.forward)) * view;
            view.m03 = view.m13 = view.m23 = 0;
            Vector3 center = view.MultiplyPoint3x4(disc.Center);
            var u = view.MultiplyVector(disc.U * disc.Radius);
            var v = view.MultiplyVector(disc.V * disc.Radius);
            float k = .42f / Mathf.Max(u.magnitude, v.magnitude);
            cb.SetGlobalVector("_SAOAxes", new Vector4(u.x, u.y, v.x, v.y) * k);
            var cameraToWorld = camera.cameraToWorldMatrix;
            var projection = GL.GetGPUProjectionMatrix(Matrix4x4.Perspective(90, 1, .001f, 10), true);
            float signY = Mathf.Sign(projection.m11);
            s.Lens.GetPropertyBlock(block);
            float depthUnits = Mathf.Abs(view.MultiplyVector(Vector3.Cross(disc.U, disc.V)).z);
            bool mask = s.PrepareMask(window, native, block, depthUnits);
            var source = s.OriginalMask;
            // DrawMesh does not inherit the per-material block used by DrawRenderer.
            // Use the same projected X for both exposures and every mask variant.
            Vector4 trialScale = default, trialShift = default;
            bool projected = ImagePlane.On(s.Lens);
            if (projected)
            {
                trialScale = native.GetVector("_Scales");
                trialShift = native.GetVector("_Shifts");
                ImagePlane.Project(ref trialScale, ref trialShift);
                block.SetVector("_Scales", trialScale);
                block.SetVector("_Shifts", trialShift);
            }
            Vector4 Trial(float shift, float multiplier)
            {
                var result = source.Adjust(shift, multiplier);
                if (projected) result.x = source.Scaling ? trialScale.x : trialShift.x;
                return result;
            }

            // Only the projected radius is normalized. The native shader sees
            // the actual per-trial depth, so the shadow is free to change.
            void Tiles(int target, Texture texture)
            {
                if (s.Linked) block.SetTexture(CamTex, texture);
                else cb.SetGlobalTexture(CamTex, texture);
                // The black run restarts with the original, unmodified window.
                if (mask) block.SetVector(source.Property, Trial(source.Shift.y, 1));
                cb.SetRenderTarget(target);
                cb.ClearRenderTarget(false, true, Color.clear);
                for (int i = 0; i < DistanceScan.Trials; i++)
                {
                    float z = s.Scan!.Distances[i];
                    view.m03 = -center.x; view.m13 = -center.y; view.m23 = -center.z - z;
                    projection.m00 = 2 * k * z;
                    projection.m11 = signY * projection.m00;
                    cb.SetViewport(new Rect(i % DistanceScan.Across * tile, i / DistanceScan.Across * tile, tile, tile));
                    block.SetMatrix(NonJittered, projection);
                    // The scale stays constant for each group of 16 draws.
                    if (mask && i >= s.Scan.NativeCount && (!s.Scan.Scaling || i == s.Scan.NativeCount ||
                        i == s.Scan.NativeCount + s.Scan.PairCount))
                        block.SetVector(source.Property, Trial(s.Scan.ShiftAt(i), s.Scan.ScaleAt(i)));
                    cb.DrawMesh(disc.Mesh, cameraToWorld * view, native, 0, -1, block);
                }
            }
            // Only the small result texture must outlive the command buffer.
            // Return both 9 MiB scratch targets to Unity as soon as they are sampled.
            cb.GetTemporaryRT(White, width, height, 0, FilterMode.Bilinear, RenderTextureFormat.RHalf, RenderTextureReadWrite.Linear);
            cb.GetTemporaryRT(Black, width, height, 0, FilterMode.Bilinear, RenderTextureFormat.RHalf, RenderTextureReadWrite.Linear);
            try
            {
                Tiles(White, Texture2D.whiteTexture);
                Tiles(Black, Texture2D.blackTexture);
                cb.SetRenderTarget(rows);
                cb.DrawProcedural(Matrix4x4.identity, material, 0, MeshTopology.Triangles, 3);
            }
            finally
            {
                if (!s.Linked) cb.SetGlobalTexture(CamTex, camTex);
                cb.ReleaseTemporaryRT(White);
                cb.ReleaseTemporaryRT(Black);
            }
            Geometry.Record(cb, s, camera, rows, depth);
            cb.RequestAsyncReadback(rows, 0, s.OnBatch);
        }

        // A 1x-only entry may never execute the native optic draw. Use the
        // primary mesh and material without activating it or drawing an overlay.
        internal void RecordLinked(CommandBuffer cb, Session s, Camera camera, RenderTargetIdentifier destination)
        {
            var native = s.Lens.sharedMaterial;
            if (!s.Linked) return;
            if (cb == null || !native)
            {
                s.Probe.Missing(!native ? "missing linked material" : "missing linked camera buffer");
                return;
            }
            Geometry.Prepare(s);
            if (!s.BeginScan()) return;
            cb.EnableShaderKeyword("TAA");
            cb.EnableShaderKeyword("NON_JITTERED");
            try { Batch(cb, s, camera, native, null, s.Lens.transform.localToWorldMatrix); }
            finally
            {
                cb.DisableShaderKeyword("NON_JITTERED");
                cb.DisableShaderKeyword("TAA");
                cb.SetRenderTarget(destination);
            }
        }

        internal void Record(Material native, CommandBuffer cb, Session s, Camera camera,
            RenderTexture color, RenderTexture depth)
        {
            var camTex = Shader.GetGlobalTexture(CamTex);
            if (!native || !camTex || cb == null || color.width < 16 || color.height < 16)
            {
                s.Probe.Missing(!native ? "missing lens material" : !camTex ? "missing camera texture" :
                    cb == null ? "missing camera buffer" : "camera target too small");
                return;
            }
            Geometry.Prepare(s);
            if (!s.Probe.Ready(camera, color, depth)) return;
            if (!s.BeginScan()) return;
            try { Batch(cb, s, camera, native, camTex, s.Lens.localToWorldMatrix, depth); }
            finally { cb.SetRenderTarget(new RenderTargetIdentifier(color), new RenderTargetIdentifier(depth)); }
        }

        public void Dispose()
        {
            window.Restore();
            Geometry?.Dispose();
            if (rows != null) { rows.Release(); Object.Destroy(rows); }
            if (material) Object.Destroy(material);
            if (bundle) bundle.Unload(true);
        }
    }
}
