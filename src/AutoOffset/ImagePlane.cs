using UnityEngine;

namespace FOVFix.AutoOffset
{
    // OpticWindow owns the projected image (X) and the only indexed write.
    // Share its live plane with the offscreen scan. Only Y belongs to the mask.
    internal static class ImagePlane
    {
        static Renderer? active;
        static bool canMask;
        static float scaleX, shiftX;

        internal static bool On(Renderer lens) => active == lens;
        internal static bool CanCompose(Renderer lens) => canMask && On(lens);

        internal static void Release()
        {
            active = null;
            canMask = false;
        }

        // After Restore, OpticWindow deliberately leaves the two native vectors
        // in slot zero. Keep any other properties another mod placed there.
        internal static bool NativeValues(MaterialPropertyBlock block, Vector4 scales, Vector4 shifts) =>
            block.HasVector("_Scales") && block.GetVector("_Scales") == scales &&
            block.HasVector("_Shifts") && block.GetVector("_Shifts") == shifts && !block.HasProperty("_MaskTex");

        internal static void Compose(Renderer lens, Camera camera, MaterialPropertyBlock block,
            float scale, float shift, ref Vector4 scales, ref Vector4 shifts)
        {
            if (active != lens)
                canMask = block.isEmpty || NativeValues(block, scales, shifts);
            active = lens;
            scaleX = scale;
            shiftX = shift;
            var s = ScopeOffset.Current;
            if (!canMask || s == null || s.Lens != lens || s.Linked || !s.Applied) return;
            try
            {
                if (s.CheckingDepth && s.DepthFrame != Time.frameCount)
                {
                    s.DepthFrame = Time.frameCount;
                    s.CheckWindowDepth(camera);
                }
                s.ComposeMask(ref scales, ref shifts);
            }
            catch (System.Exception e) { ScopeOffset.Fault(e); }
        }

        internal static void Project(ref Vector4 scales, ref Vector4 shifts)
        {
            scales.x = scaleX;
            shifts.x = shiftX;
        }
    }
}
