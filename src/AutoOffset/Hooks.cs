using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using EFT.Animations;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace FOVFix.AutoOffset
{
    // Ordinary ADS goes through LerpCameraPatch directly. Mounting uses a
    // separate native blend, so insert the offset just before that blend.
    internal static class CameraHook
    {
        internal static readonly AccessTools.FieldRef<ProceduralWeaponAnimation, EFT.Player.FirearmController> Firearm =
            AccessTools.FieldRefAccess<ProceduralWeaponAnimation, EFT.Player.FirearmController>("_firearmController");

        internal static void Install(Harmony harmony)
        {
            try
            {
                var mounted = AccessTools.DeclaredMethod(typeof(ProceduralWeaponAnimation), "MountedWeaponCamera", new[] { typeof(float) });
                if (mounted == null) throw new MissingMethodException("MountedWeaponCamera");
                harmony.Patch(mounted, transpiler: new HarmonyMethod(typeof(CameraHook), nameof(RewriteMounted))
                { priority = Priority.Last });
            }
            catch (Exception e) { Utils.Logger.LogWarning($"Mounted camera unavailable, keeping native mount. {e.Message}"); }
        }

        // The second Vector3 on the stack is the unblended aim point in
        // CameraTransform.parent space. Let EFT apply its own ADS weight,
        // mounting smoothing, sway and recoil to the resulting target.
        internal static IEnumerable<CodeInstruction> RewriteMounted(IEnumerable<CodeInstruction> source)
        {
            var code = source.ToList();
            var weight = AccessTools.Field(typeof(ProceduralWeaponAnimation), "_aimingWeight");
            var target = AccessTools.Field(typeof(ProceduralWeaponAnimation), "_vCameraTarget");
            var blend = AccessTools.Method(typeof(Vector3), nameof(Vector3.Lerp), new[] { typeof(Vector3), typeof(Vector3), typeof(float) });
            int site = -1;
            for (int i = 2; i + 1 < code.Count; ++i)
            {
                if (!code[i].Calls(blend) || !code[i - 1].LoadsField(weight) || code[i - 2].opcode != OpCodes.Ldarg_0 ||
                    !code[i + 1].StoresField(target)) continue;
                if (site >= 0) throw new InvalidOperationException("Ambiguous mounted aim blend");
                site = i - 2;
            }
            if (site < 0) throw new MissingMethodException("Mounted aim blend");
            var load = new CodeInstruction(OpCodes.Ldarg_0);
            load.MoveLabelsFrom(code[site]);
            code.InsertRange(site, new[]{load,new CodeInstruction(OpCodes.Call,
                AccessTools.Method(typeof(ScopeOffset),nameof(ScopeOffset.MountedAim)))});
            return code;
        }

    }

    internal static class LensHook
    {
        internal static readonly AccessTools.FieldRef<SSAAPropagator, Renderer> Lens =
            AccessTools.FieldRefAccess<SSAAPropagator, Renderer>("_opticLensRenderer");
        internal static readonly AccessTools.FieldRef<SSAAPropagator, Material> Native =
            AccessTools.FieldRefAccess<SSAAPropagator, Material>("_opticLensMaterial");
        internal static readonly AccessTools.FieldRef<SSAAPropagator, RenderTexture[]> Targets =
            AccessTools.FieldRefAccess<SSAAPropagator, RenderTexture[]>("_resampledColorTargetHDR");
        internal static readonly AccessTools.FieldRef<SSAAPropagator, RenderTexture> Depth =
            AccessTools.FieldRefAccess<SSAAPropagator, RenderTexture>("_resampledDepthTarget");
        internal static readonly AccessTools.FieldRef<SSAAPropagator, Camera> Camera =
            AccessTools.FieldRefAccess<SSAAPropagator, Camera>("_camera");
        internal static readonly AccessTools.FieldRef<SSAAPropagator, CommandBuffer> Buffer =
            AccessTools.FieldRefAccess<SSAAPropagator, CommandBuffer>("_cmdBuf");

        internal static void Install(Harmony harmony)
        {
            var target = AccessTools.Method(typeof(SSAAPropagator), "FillCommandBuffer",
                new[] { typeof(CommandBuffer), typeof(RenderTargetIdentifier), typeof(RenderTargetIdentifier) });
            harmony.Patch(target, transpiler: new HarmonyMethod(typeof(LensHook), nameof(Rewrite))
            {
                priority = Priority.Last,
                after = new[] { "com.mizmii.reclassic" }
            });
        }

        internal static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> source)
        {
            var code = source.ToList();
            var mat = AccessTools.Field(typeof(SSAAPropagator), "_opticLensMaterial");
            var draw = AccessTools.Method(typeof(CommandBuffer), "DrawRenderer", new[] { typeof(Renderer), typeof(Material) });
            int site = -1;
            for (int i = 2; i < code.Count; i++)
            {
                bool native = code[i].Calls(draw) && code[i - 1].LoadsField(mat);
                bool classic = code[i].opcode == OpCodes.Call && code[i].operand is MethodInfo m &&
                    m.Name == "DrawLensAndGlass" && code[i - 1].opcode == OpCodes.Ldarg_0 && code[i - 2].LoadsField(mat);
                if (!native && !classic) continue;
                if (site >= 0) throw new InvalidOperationException("Multiple native optic draws");
                site = i + 1;
            }
            if (site < 0) throw new MissingMethodException("Native optic draw not found");
            // The material block must be current before the renderer is recorded.
            // Keep the full draw argument sequence intact for other lens hooks.
            var lens = AccessTools.Field(typeof(SSAAPropagator), "_opticLensRenderer");
            int before = site - 1;
            int args = before - (code[before].Calls(draw) ? 5 : 6);
            if (args >= 0 && code[args + 1].opcode == OpCodes.Ldarg_0 && code[args + 2].LoadsField(lens) &&
                code[args + 3].opcode == OpCodes.Ldarg_0 && code[args + 4].LoadsField(mat)) before = args;
            var load = new CodeInstruction(OpCodes.Ldarg_0);
            load.MoveLabelsFrom(code[before]);
            code.InsertRange(before, new[]{load,new CodeInstruction(OpCodes.Call,
                AccessTools.Method(typeof(ScopeOffset),nameof(ScopeOffset.SyncMask)))});
            site += 2;
            // Leave any existing post-draw hooks ahead of the offscreen scan.
            while (site + 2 < code.Count && code[site].opcode == OpCodes.Ldarg_0 && code[site + 1].opcode == OpCodes.Ldarg_1 &&
                code[site + 2].operand is MethodInfo hook && hook.Name == "AfterNativeLens") site += 3;
            code.InsertRange(site, new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ScopeOffset), nameof(ScopeOffset.Render))) });
            // All paths (including a skipped vanilla draw) rejoin before night vision.
            // Pass the original destination so an offscreen-only 1x scan can restore it.
            var night = AccessTools.Field(typeof(SSAAPropagator), "_nightVisionMaterial");
            for (int i = site + 3; i + 1 < code.Count && night != null; i++)
            {
                if (code[i].opcode != OpCodes.Ldarg_0 || !code[i + 1].LoadsField(night)) continue;
                var first = new CodeInstruction(OpCodes.Ldarg_0);
                first.MoveLabelsFrom(code[i]);
                code.InsertRange(i, new[] { first, new CodeInstruction(OpCodes.Ldarg_1), new CodeInstruction(OpCodes.Ldarg_3),
                    new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ScopeOffset), nameof(ScopeOffset.RenderLinked))) });
                return code;
            }
            throw new MissingFieldException("SSAA linked-view drawing point not found");
        }
    }
}
