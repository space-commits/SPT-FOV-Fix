using Comfort.Common;
using EFT;
using EFT.Animations;
using EFT.CameraControl;
using EFT.InventoryLogic;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace FOVFix
{
    // Puts the scope picture at infinity with a fixed magnification. The lens shader draws the optic camera's
    // picture, and the reticle mark, on a scaled copy of the lens mesh pushed a little behind the lens
    // (_Scales.x, _Shifts.x along _ShiftDirection). At that distance zoom changes with eye distance and both
    // slide as the weapon moves. Here that plane is pushed far away and sized so it covers M times the optic
    // camera's angle. The optic camera itself stays vanilla, so the reticle keeps its subtension.
    public static class OpticWindow
    {
        private sealed class LensGeometry
        {
            // Lens-local point at uv (0,0), and lens-local offsets to uv (1,0) and (0,1).
            public Vector3 Origin;
            public Vector3 AxisU;
            public Vector3 AxisV;
            public string Source = "";
        }

        private const int MaxCachedLenses = 256;
        private const int ImageMaterialIndex = 0;
        // The shader draws the picture with uv * 10 - 4.5, so it spans mesh uv 0.45..0.55.
        private const float ImageHalfUvSpan = 0.05f;
        // Far enough that eye movement doesn't shift the picture, near enough to stay in float precision.
        private const float PlaneDistance = 50f;

        private static readonly int ScalesId = Shader.PropertyToID("_Scales");
        private static readonly int ShiftsId = Shader.PropertyToID("_Shifts");
        private static readonly int ShiftDirectionId = Shader.PropertyToID("_ShiftDirection");

        private static readonly Dictionary<int, LensGeometry> _lensCache = new Dictionary<int, LensGeometry>();
        private static readonly MaterialPropertyBlock _block = new MaterialPropertyBlock();
        private static Renderer? _lens;
        private static Vector4 _originalScales;
        private static Vector4 _originalShifts;
        private static int _lastLoggedLensId;
        private static float _nextDebugLogTime;
        private static bool _loggedError;

        public static void OnBeforeRender()
        {
            try
            {
                if (Plugin.EnableOpticWindow.Value && TryPushImagePlane()) return;
                Restore();
            }
            catch (System.Exception e)
            {
                // Runs every frame, so log once and fall back to vanilla.
                if (!_loggedError) Utils.Logger.LogError($"[OpticWindow] {e}");
                _loggedError = true;
                Restore();
            }
        }

        private static void Restore()
        {
            if (_lens == null) return;
            // Write the material's own values back rather than clearing, in case the block holds anything else.
            _lens.GetPropertyBlock(_block, ImageMaterialIndex);
            _block.SetVector(ScalesId, _originalScales);
            _block.SetVector(ShiftsId, _originalShifts);
            _lens.SetPropertyBlock(_block, ImageMaterialIndex);
            AutoOffset.ImagePlane.Release();
            _lens = null;
        }

        private static bool TryPushImagePlane()
        {
            if (!Utils.PlayerIsReady) return false;
            CameraManager cameraManager = CameraManager.Instance;
            if (cameraManager == null || cameraManager.OpticCameraManager == null) return false;
            Camera opticCamera = cameraManager.OpticCameraManager.Camera;
            if (opticCamera == null || !opticCamera.isActiveAndEnabled) return false;

            OpticSight optic = cameraManager.OpticCameraManager.CurrentOpticSight;
            Camera mainCamera = cameraManager.Camera;
            if (optic == null || optic.LensRenderer == null || optic.ScopeData == null || mainCamera == null) return false;

            Player? player = Singleton<GameWorld>.Instance?.MainPlayer;
            ProceduralWeaponAnimation? pwa = player != null ? player.ProceduralWeaponAnimation : null;
            if (pwa == null || pwa.PointOfView != EPointOfView.FirstPerson) return false;
            if (pwa.AimIndex >= pwa.ScopeAimTransforms.Count || !pwa.CurrentScope.IsOptic) return false;

            SightComponent sight = pwa.CurrentScope.Mod;
            float magnification = OpticZoom.GetMagnification(sight, optic, out float vanillaFov);
            if (magnification <= 0f || vanillaFov <= 0f) return false;

            Renderer lens = optic.LensRenderer;
            Material material = lens.sharedMaterial;
            if (material == null || !material.HasProperty(ScalesId) || !material.HasProperty(ShiftsId) || !material.HasProperty(ShiftDirectionId)) return false;

            if (lens != _lens) Restore();
            Vector4 scales = material.GetVector(ScalesId);
            Vector4 shifts = material.GetVector(ShiftsId);
            Vector3 shiftDirection = material.GetVector(ShiftDirectionId);
            LensGeometry geometry = GetLensGeometry(lens, optic.ScopeData.transform);

            // Same pose vanilla copies in LateUpdate, taken again here once the weapon pose is final.
            Transform pivot = optic.ScopeData.transform;
            opticCamera.transform.SetPositionAndRotation(pivot.position, pivot.rotation);

            // The shader rescales the object's Y axis to the X axis length, so the shift ignores any squash on Y.
            Matrix4x4 lensToWorld = lens.transform.localToWorldMatrix;
            Vector3 columnX = lensToWorld.GetColumn(0);
            Vector3 columnY = lensToWorld.GetColumn(1);
            lensToWorld.SetColumn(1, (Vector4)(columnY.normalized * columnX.magnitude));

            Vector3 shiftWorld = lensToWorld.MultiplyVector(shiftDirection);
            float shiftWorldLength = shiftWorld.magnitude;
            if (shiftWorldLength < 1e-6f) return false;
            Vector3 shiftAxis = shiftWorld / shiftWorldLength;

            Vector3 eye = mainCamera.transform.position;
            Vector3 lensOrigin = lensToWorld.MultiplyPoint3x4(Vector3.zero);
            // Push away from the eye, whichever way the material's direction points.
            float side = Vector3.Dot(shiftAxis, lensOrigin - eye) >= 0f ? 1f : -1f;
            float shift = side * PlaneDistance / shiftWorldLength;
            float eyeToPlane = PlaneDistance + side * Vector3.Dot(shiftAxis, lensOrigin - eye);

            // Half-width of the picture, in world units, at a scale of 1.
            Vector3 axisUWorld = lensToWorld.MultiplyVector(geometry.AxisU);
            Vector3 axisVWorld = lensToWorld.MultiplyVector(geometry.AxisV);
            float halfWidth = 0.5f * (axisUWorld.magnitude + axisVWorld.magnitude) * ImageHalfUvSpan;
            if (halfWidth < 1e-8f) return false;

            // Seen from the eye the picture's half-angle tangent is M * tan(optic fov / 2).
            float scale = magnification * OpticZoom.TanHalf(vanillaFov) * eyeToPlane / halfWidth;

            if (_lens == null)
            {
                _lens = lens;
                _originalScales = scales;
                _originalShifts = shifts;
            }
            lens.GetPropertyBlock(_block, ImageMaterialIndex);
            AutoOffset.ImagePlane.Compose(lens, mainCamera, _block, scale, shift, ref scales, ref shifts);
            _block.SetVector(ScalesId, new Vector4(scale, scales.y, scales.z, scales.w));
            _block.SetVector(ShiftsId, new Vector4(shift, shifts.y, shifts.z, shifts.w));
            lens.SetPropertyBlock(_block, ImageMaterialIndex);

            if (Plugin.OpticWindowDebug.Value)
            {
                LogLens(lens, geometry, sight, optic, magnification, vanillaFov, $"material image plane: scale {scales.x:G4}, shift {shifts.x:G4} along {shiftDirection:F2}");
                LogFrame(magnification, vanillaFov, scales.x, shifts.x, shiftAxis, shiftWorldLength, halfWidth, lensOrigin, eye, scale, shift);
            }
            return true;
        }

        private static LensGeometry GetLensGeometry(Renderer lens, Transform pivot)
        {
            int id = lens.GetInstanceID();
            if (_lensCache.TryGetValue(id, out LensGeometry cached)) return cached;

            Mesh? mesh = null;
            if (lens is SkinnedMeshRenderer skinned) mesh = skinned.sharedMesh;
            else
            {
                MeshFilter filter = lens.GetComponent<MeshFilter>();
                if (filter != null) mesh = filter.sharedMesh;
            }

            LensGeometry? geometry = null;
            if (mesh != null)
            {
                if (mesh.isReadable)
                {
                    geometry = FromCentreTriangle(mesh.vertices, mesh.uv, mesh.triangles, "cpu")
                        ?? FitFromUvs(mesh.vertices, mesh.uv, "uv fit");
                }
                else
                {
                    try { geometry = FitFromGpu(mesh); }
                    catch (System.Exception e) { Utils.Logger.LogWarning($"[OpticWindow] gpu mesh read failed for '{mesh.name}': {e.Message}"); }
                }
            }
            if (geometry == null) geometry = FromBounds(mesh != null ? mesh.bounds : lens.localBounds, lens.transform, pivot);

            if (_lensCache.Count >= MaxCachedLenses) _lensCache.Clear();
            _lensCache[id] = geometry;
            return geometry;
        }

        // Lens meshes aren't CPU-readable, but their vertex buffers can still be read back from the GPU.
        private static LensGeometry? FitFromGpu(Mesh mesh)
        {
            if (!mesh.HasVertexAttribute(VertexAttribute.Position) || !mesh.HasVertexAttribute(VertexAttribute.TexCoord0)) return null;
            int count = mesh.vertexCount;
            if (count < 3) return null;

            int positionStream = mesh.GetVertexAttributeStream(VertexAttribute.Position);
            int uvStream = mesh.GetVertexAttributeStream(VertexAttribute.TexCoord0);
            byte[] positionData = ReadVertexStream(mesh, positionStream);
            byte[] uvData = uvStream == positionStream ? positionData : ReadVertexStream(mesh, uvStream);

            int positionStride = mesh.GetVertexBufferStride(positionStream);
            int uvStride = mesh.GetVertexBufferStride(uvStream);
            int positionOffset = mesh.GetVertexAttributeOffset(VertexAttribute.Position);
            int uvOffset = mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord0);
            VertexAttributeFormat positionFormat = mesh.GetVertexAttributeFormat(VertexAttribute.Position);
            VertexAttributeFormat uvFormat = mesh.GetVertexAttributeFormat(VertexAttribute.TexCoord0);

            var vertices = new Vector3[count];
            var uvs = new Vector2[count];
            for (int i = 0; i < count; i++)
            {
                int p = i * positionStride + positionOffset;
                int t = i * uvStride + uvOffset;
                vertices[i] = new Vector3(
                    ReadComponent(positionData, p, 0, positionFormat),
                    ReadComponent(positionData, p, 1, positionFormat),
                    ReadComponent(positionData, p, 2, positionFormat));
                uvs[i] = new Vector2(ReadComponent(uvData, t, 0, uvFormat), ReadComponent(uvData, t, 1, uvFormat));
            }
            LensGeometry? fit = FitFromUvs(vertices, uvs, $"gpu uv fit (position {positionFormat}, uv {uvFormat})");
            // A readback that came back empty fits to a zero-size lens.
            if (fit == null || fit.AxisU.sqrMagnitude < 1e-12f || fit.AxisV.sqrMagnitude < 1e-12f) return null;

            int[]? triangles = ReadTriangles(mesh);
            LensGeometry? centre = triangles != null ? FromCentreTriangle(vertices, uvs, triangles, "gpu") : null;
            if (centre == null) return fit;
            centre.Source += $"; whole-lens fit would give u {fit.AxisU:F4} v {fit.AxisV:F4} ({fit.Source})";
            return centre;
        }

        private static int[]? ReadTriangles(Mesh mesh)
        {
            using (GraphicsBuffer buffer = mesh.GetIndexBuffer())
            {
                var data = new byte[buffer.count * buffer.stride];
                buffer.GetData(data);
                var indices = new int[buffer.count];
                for (int i = 0; i < indices.Length; i++)
                    indices[i] = buffer.stride == 2 ? System.BitConverter.ToUInt16(data, i * 2) : System.BitConverter.ToInt32(data, i * 4);
                return indices;
            }
        }

        // The picture only covers mesh uv 0.45..0.55, and lens uvs aren't uniform across the disc, so take the
        // exact uv-to-position map of the triangle under uv (0.5, 0.5) rather than an average over the lens.
        private static LensGeometry? FromCentreTriangle(Vector3[] vertices, Vector2[] uvs, int[] triangles, string label)
        {
            var centre = new Vector2(0.5f, 0.5f);
            for (int i = 0; i + 2 < triangles.Length; i += 3)
            {
                int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
                if (a >= uvs.Length || b >= uvs.Length || c >= uvs.Length) continue;
                Vector2 du1 = uvs[b] - uvs[a];
                Vector2 du2 = uvs[c] - uvs[a];
                float det = du1.x * du2.y - du2.x * du1.y;
                if (Mathf.Abs(det) < 1e-10f) continue;

                // Barycentric coordinates of the uv centre in this triangle.
                Vector2 d = centre - uvs[a];
                float s = (d.x * du2.y - du2.x * d.y) / det;
                float t = (du1.x * d.y - d.x * du1.y) / det;
                const float tolerance = 1e-4f;
                if (s < -tolerance || t < -tolerance || s + t > 1f + tolerance) continue;

                Vector3 e1 = vertices[b] - vertices[a];
                Vector3 e2 = vertices[c] - vertices[a];
                Vector3 axisU = (e1 * du2.y - e2 * du1.y) / det;
                Vector3 axisV = (e2 * du1.x - e1 * du2.x) / det;
                return new LensGeometry
                {
                    Origin = vertices[a] - uvs[a].x * axisU - uvs[a].y * axisV,
                    AxisU = axisU,
                    AxisV = axisV,
                    Source = $"{label} centre triangle ({vertices.Length} verts, uvs {uvs[a]:F3} {uvs[b]:F3} {uvs[c]:F3})"
                };
            }
            return null;
        }

        private static byte[] ReadVertexStream(Mesh mesh, int stream)
        {
            var data = new byte[mesh.GetVertexBufferStride(stream) * mesh.vertexCount];
            using (GraphicsBuffer buffer = mesh.GetVertexBuffer(stream))
            {
                buffer.GetData(data);
            }
            return data;
        }

        private static float ReadComponent(byte[] data, int offset, int component, VertexAttributeFormat format)
        {
            switch (format)
            {
                case VertexAttributeFormat.Float32: return System.BitConverter.ToSingle(data, offset + component * 4);
                case VertexAttributeFormat.Float16: return Mathf.HalfToFloat(System.BitConverter.ToUInt16(data, offset + component * 2));
                case VertexAttributeFormat.UNorm16: return System.BitConverter.ToUInt16(data, offset + component * 2) / 65535f;
                case VertexAttributeFormat.SNorm16: return Mathf.Max(System.BitConverter.ToInt16(data, offset + component * 2) / 32767f, -1f);
                case VertexAttributeFormat.UNorm8: return data[offset + component] / 255f;
                case VertexAttributeFormat.SNorm8: return Mathf.Max((sbyte)data[offset + component] / 127f, -1f);
                default: throw new System.NotSupportedException($"vertex format {format}");
            }
        }

        // Least-squares fit of position = Origin + u * AxisU + v * AxisV over the lens mesh.
        private static LensGeometry? FitFromUvs(Vector3[] vertices, Vector2[] uvs, string label)
        {
            int count = vertices.Length;
            if (count < 3 || uvs == null || uvs.Length != count) return null;

            double su = 0, sv = 0, suu = 0, suv = 0, svv = 0;
            double[] sp = new double[3], sup = new double[3], svp = new double[3];
            for (int i = 0; i < count; i++)
            {
                double u = uvs[i].x, v = uvs[i].y;
                su += u; sv += v; suu += u * u; suv += u * v; svv += v * v;
                for (int k = 0; k < 3; k++)
                {
                    double p = vertices[i][k];
                    sp[k] += p; sup[k] += u * p; svp[k] += v * p;
                }
            }

            // Normal equations [n su sv; su suu suv; sv suv svv] * [O A B] = [sp sup svp], per component.
            double n = count;
            double det = n * (suu * svv - suv * suv) - su * (su * svv - suv * sv) + sv * (su * suv - suu * sv);
            if (System.Math.Abs(det) < 1e-12) return null;

            Vector3 origin = Vector3.zero, axisU = Vector3.zero, axisV = Vector3.zero;
            for (int k = 0; k < 3; k++)
            {
                double b0 = sp[k], b1 = sup[k], b2 = svp[k];
                double o = (b0 * (suu * svv - suv * suv) - su * (b1 * svv - suv * b2) + sv * (b1 * suv - suu * b2)) / det;
                double a = (n * (b1 * svv - suv * b2) - b0 * (su * svv - suv * sv) + sv * (su * b2 - b1 * sv)) / det;
                double b = (n * (suu * b2 - b1 * suv) - su * (su * b2 - b1 * sv) + b0 * (su * suv - suu * sv)) / det;
                origin[k] = (float)o;
                axisU[k] = (float)a;
                axisV[k] = (float)b;
            }

            double squaredError = 0;
            for (int i = 0; i < count; i++)
            {
                Vector3 fitted = origin + uvs[i].x * axisU + uvs[i].y * axisV;
                squaredError += (fitted - vertices[i]).sqrMagnitude;
            }
            float rms = (float)System.Math.Sqrt(squaredError / count);
            float size = Mathf.Max(axisU.magnitude, axisV.magnitude);

            return new LensGeometry
            {
                Origin = origin,
                AxisU = axisU,
                AxisV = axisV,
                Source = $"{label}, {count} verts, rms error {rms:F5} ({(size > 0f ? rms / size * 100f : 0f):F1}% of lens size)"
            };
        }

        // Unreadable mesh: assume the uv square spans the flat face of the bounds, oriented like the scope.
        private static LensGeometry FromBounds(Bounds bounds, Transform lens, Transform pivot)
        {
            Vector3 size = bounds.size;
            int thin = size.x <= size.y && size.x <= size.z ? 0 : size.y <= size.z ? 1 : 2;
            int i = (thin + 1) % 3;
            int j = (thin + 2) % 3;

            Vector3 axisI = Vector3.zero, axisJ = Vector3.zero;
            axisI[i] = size[i];
            axisJ[j] = size[j];

            Vector3 worldI = lens.TransformDirection(axisI);
            Vector3 worldJ = lens.TransformDirection(axisJ);
            Vector3 right = pivot.right;
            Vector3 up = pivot.up;

            Vector3 axisU, axisV;
            if (Mathf.Abs(Vector3.Dot(worldI, right)) >= Mathf.Abs(Vector3.Dot(worldJ, right)))
            {
                axisU = axisI * Mathf.Sign(Vector3.Dot(worldI, right));
                axisV = axisJ * Mathf.Sign(Vector3.Dot(worldJ, up));
            }
            else
            {
                axisU = axisJ * Mathf.Sign(Vector3.Dot(worldJ, right));
                axisV = axisI * Mathf.Sign(Vector3.Dot(worldI, up));
            }

            return new LensGeometry
            {
                Origin = bounds.center - 0.5f * (axisU + axisV),
                AxisU = axisU,
                AxisV = axisV,
                Source = $"bounds (mesh not readable), size {size.x:F4} x {size.y:F4} x {size.z:F4}"
            };
        }

        private static void LogLens(Renderer lens, LensGeometry geometry, SightComponent sight, OpticSight optic, float magnification, float vanillaFov, string note)
        {
            if (!Plugin.OpticWindowDebug.Value) return;
            int id = lens.GetInstanceID();
            if (id == _lastLoggedLensId) return;
            _lastLoggedLensId = id;

            Material material = lens.sharedMaterial;
            string shader = material != null && material.shader != null ? material.shader.name : "none";
            string adjustable = "";
            if (optic.CameraData.IsAdjustableOptic)
            {
                ScopeZoomHandler zoomHandler = ((ScopeSmoothCameraData)optic.CameraData).ScopeZoomHandler;
                if (zoomHandler != null) adjustable = $", fov range {zoomHandler.MaxFov:F2}-{zoomHandler.MinFov:F2}";
            }

            var slots = new System.Text.StringBuilder();
            Material[] materials = lens.sharedMaterials;
            for (int i = 0; i < materials.Length; i++)
            {
                Material m = materials[i];
                if (m == null) { slots.Append($" [{i}] none;"); continue; }
                slots.Append($" [{i}] '{m.name}' shader '{(m.shader != null ? m.shader.name : "none")}'");
                if (m.HasProperty(ScalesId)) slots.Append($" scales {m.GetVector(ScalesId)}");
                if (m.HasProperty(ShiftsId)) slots.Append($" shifts {m.GetVector(ShiftsId)}");
                if (m.HasProperty(ShiftDirectionId)) slots.Append($" dir {m.GetVector(ShiftDirectionId)}");
                slots.Append(';');
            }
            Transform lensTransform = lens.transform;
            Utils.Logger.LogWarning(
                $"[OpticWindow] materials:{slots} lens lossy scale {lensTransform.lossyScale:F4}, local bounds {lens.localBounds.center:F4} size {lens.localBounds.size:F4}, " +
                $"camera-space reticle active {(CameraManager.Instance.OpticCameraManager.OpticRetrice != null && CameraManager.Instance.OpticCameraManager.OpticRetrice.CanUpdate)}");

            Utils.Logger.LogWarning(
                $"[OpticWindow] {optic.name} / {sight.Item.LocalizedShortName()} lens '{lens.name}' ({lens.GetType().Name}, shader '{shader}'): {geometry.Source}. " +
                $"Template zoom {sight.GetCurrentOpticZoom():F2} (min {sight.GetMinOpticZoom():F2}, max {sight.GetMaxOpticZoom():F2}), " +
                $"vanilla fov {vanillaFov:F2}{adjustable}, using {magnification:F2}x. " +
                $"Lens local origin {geometry.Origin:F4}, u {geometry.AxisU:F4}, v {geometry.AxisV:F4}, ScopeData local rot {optic.ScopeData.transform.localEulerAngles:F2}. {note}");
        }

        private static void LogFrame(float magnification, float vanillaFov, float materialScale, float materialShift, Vector3 shiftAxis, float shiftWorldLength,
            float halfWidth, Vector3 lensOrigin, Vector3 eye, float scale, float shift)
        {
            if (Time.unscaledTime < _nextDebugLogTime) return;
            _nextDebugLogTime = Time.unscaledTime + 2f;

            // What vanilla would show here: the material's plane, seen from this eye position.
            Vector3 vanillaPlane = lensOrigin + shiftAxis * (materialShift * shiftWorldLength);
            float vanillaDistance = Vector3.Dot(vanillaPlane - eye, shiftAxis) * Mathf.Sign(shift);
            float vanillaMagnification = vanillaDistance > 0f ? halfWidth * materialScale / vanillaDistance / OpticZoom.TanHalf(vanillaFov) : 0f;
            Utils.Logger.LogWarning(
                $"[OpticWindow] {magnification:F2}x (vanilla here ~{vanillaMagnification:F2}x), eye to lens {Vector3.Distance(eye, lensOrigin) * 1000f:F1} mm, " +
                $"vanilla plane {vanillaDistance * 1000f:F1} mm away, now scale {scale:G4} shift {shift:G4}");
        }
    }
}
