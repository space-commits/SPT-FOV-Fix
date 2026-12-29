using System;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using EFT.Animations;
using EFT.CameraControl;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using FirearmController = EFT.Player.FirearmController;

namespace FOVFix.AutoOffset
{
    // FOV Fix owns the camera. This module supplies only its unblended ADS Z.
    internal static class ScopeOffset
    {
        static ConfigEntry<bool> enabled = null!, correctMask = null!, diagnostics = null!;
        static ConfigEntry<float> distance = null!;
        static readonly ScopeLinks links = new ScopeLinks();
        static Harmony? hooks;
        static Func<bool>? suppressed;
        static ScanRenderer? drawing;
        static int lastCameraFrame;
        static bool available, projectionEnabled;
        static Session? current;
        internal static Session? Current
        {
            get => current;
            private set
            {
                var old = current;
                current = value;
                if (old != value) old?.ReleaseMask();
            }
        }

        internal const float Tolerance = .005f;
        internal static float Now => Time.unscaledTime;
        internal static bool Trace => diagnostics.Value;
        internal static bool AutoMask => correctMask.Value;
        internal static float DistancePercent => distance.Value;
        static bool Active => available && enabled.Value && hooks != null;

        internal static void Bind(ConfigFile config, string section)
        {
            enabled = config.Bind(section, "Automatic Scope Offset", true,
                new ConfigDescription("Measure eye relief on ADS. Unsupported sights keep the normal camera offset.",
                    null, new ConfigurationManagerAttributes { Order = 14 }));
            correctMask = config.Bind(section, "Automatic Scope Mask Correction", true,
                new ConfigDescription("Reduce residual dark edges on compatible scopes. Only affects automatic offsets.",
                    null, new ConfigurationManagerAttributes { Order = 13 }));
            distance = config.Bind(section, "Scope Distance Percent", 0f,
                new ConfigDescription("Adjust measured eye relief. Positive moves the scope farther away. Negative brings it closer.",
                    new AcceptableValueRange<float>(-50f, 50f), new ConfigurationManagerAttributes { Order = 12 }));
            diagnostics = config.Bind(section, "Log Scope Measurements", false,
                new ConfigDescription("Log automatic scope measurements, timings and fallback reasons.",
                    null, new ConfigurationManagerAttributes { Order = 11, IsAdvanced = true }));
        }

        // Run after all BepInEx plugins have loaded. Never apply two solvers.
        internal static void Start()
        {
            if (Chainloader.PluginInfos.ContainsKey("com.charl.scopeautooffset.dev"))
            {
                Utils.Logger.LogInfo("Standalone Scope Auto Offset detected. Built-in automatic offsets are inactive.");
                return;
            }
            if (!SystemInfo.supportsAsyncGPUReadback) return;
            available = true;
            try
            {
                if (Chainloader.PluginInfos.TryGetValue("com.fiodor.pipdisabler", out var pip) && pip.Instance != null)
                {
                    var type = pip.Instance.GetType().Assembly.GetType("PiPDisabler.ScopeLifecycle", true);
                    suppressed = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>),
                        AccessTools.Method(type, "ShouldSuppressVanillaPiPNow", Type.EmptyTypes));
                }
                Update();
            }
            catch (Exception e) { Fault(e); }
        }

        internal static void Update()
        {
            if (!available) return;
            try
            {
                if (enabled.Value && hooks == null)
                {
                    hooks = new Harmony("com.fontaine.fovfix.autooffset");
                    LensHook.Install(hooks);
                    CameraHook.Install(hooks);
                }
                if (Current == null && !links.HasView) return;
                if (!enabled.Value || Time.frameCount - lastCameraFrame > 3 || (Current != null && !Current.Lens))
                    Reset();
                else Current?.Tick();
            }
            catch (Exception e) { Fault(e); }
        }

        static void Reset()
        {
            Current = null;
            links.Clear();
        }

        internal static void Shutdown()
        {
            available = false;
            Reset();
            hooks?.UnpatchSelf();
            hooks = null;
            drawing?.Dispose();
            drawing = null;
        }

        static int logStart, messages;
        internal static void Report(string text)
        {
            int now = Environment.TickCount;
            if (unchecked((uint)(now - logStart)) >= 1000) { logStart = now; messages = 0; }
            if (messages < 32) { ++messages; Utils.Logger.LogInfo("[SAO] " + text); }
        }

        internal static void Fault(Exception e)
        {
            if (!available) return;
            available = false;
            Reset();
            Utils.Logger.LogWarning("Automatic scope offsets disabled for this session. " + e);
        }

        static float Original(float previous)
        {
            Reset();
            return previous;
        }

        internal static float Resolve(ProceduralWeaponAnimation pwa, FirearmController firearm,
            bool ads, bool optic, float previous)
        {
            if (!Active) return previous;
            if (!ads) return Current == null && !links.HasView ? previous : Original(previous);
            try { return Measure(pwa, firearm, optic, pwa._vCameraTarget.z, previous, false); }
            catch (ArgumentOutOfRangeException) { return Original(previous); }
            catch (Exception e) { Fault(e); return previous; }
        }

        internal static Vector3 MountedAim(Vector3 aim, ProceduralWeaponAnimation pwa)
        {
            if (!Active || !pwa.FirstPersonPointOfView) return aim;
            try
            {
                var firearm = CameraHook.Firearm(pwa);
                if (!firearm || !firearm._player || !firearm._player.IsYourPlayer) return aim;
                if (!pwa.IsAiming || pwa.ScopeAimTransforms == null || pwa.AimIndex < 0 || pwa.ScopeAimTransforms.Count == 0)
                {
                    if (Current != null || links.HasView) Reset();
                    return aim;
                }
                aim.z = Measure(pwa, firearm, pwa.CurrentScope?.IsOptic == true, aim.z, aim.z, true);
            }
            catch (ArgumentOutOfRangeException) { Reset(); }
            catch (Exception e) { Fault(e); }
            return aim;
        }

        static float Measure(ProceduralWeaponAnimation pwa, FirearmController firearm, bool optic,
            float z, float previous, bool mounted)
        {
            lastCameraFrame = Time.frameCount;
            if (suppressed?.Invoke() == true) return Original(previous);
            if (!links.Find(pwa, optic, out var cache, out int mode, out bool linked))
            {
                Current = null;
                return previous;
            }

            var sight = cache.GetScopeModeInfo(mode)?.OpticSight;
            if (sight == null || !sight.LensRenderer) return Original(previous);
            var lens = sight.LensRenderer;
            var data = sight.ScopeData;
            var thermal = data?.ThermalVisionData;
            var night = data?.NightVisionData;
            var thermalRoot = thermal != null && thermal.ThermalVision ? thermal.transform : null;
            var nightRoot = night != null && night.NightVision ? night.transform : null;
            bool clipOn = thermalRoot != null || nightRoot != null;
            if (clipOn && !links.Borrowed(lens.transform, thermalRoot, nightRoot))
            {
                Current = null;
                return previous;
            }

            // Changing the camera basis starts a fresh solve. A mask setting or
            // clip-on change on the same optic preserves the current position.
            var s = Current;
            bool projection = Plugin.EnableOpticWindow.Value;
            bool same = s != null && s.Lens == lens && s.Mode == mode && s.Mounted == mounted;
            if (s == null || !same || s.ClipOn != clipOn || s.TestMask != AutoMask || projectionEnabled != projection)
            {
                float start = same ? s!.Offset : mounted ? Plugin.OpticPosOffset.Value : z - previous;
                if (!(Math.Abs(start) <= .20001f)) return Original(previous);
                Current = null;
                var mesh = lens.GetComponent<MeshFilter>()?.sharedMesh;
                if (mesh == null || mesh.vertexCount == 0) return Original(previous);
                var disc = new Disc(mesh, cache.transform);
                if (!(disc.Radius > 1e-5f)) return Original(previous);
                projectionEnabled = projection;
                Current = s = new Session(lens, disc, mode, start, clipOn, linked, same ? s : null, mounted);
            }
            if (s.AutoFailed) return previous;

            var hands = pwa.HandsContainer;
            var origin = mounted || pwa.InLeftStance ? hands.CameraTransform : hands.WeaponRoot;
            if (!origin || !origin.parent) return Original(previous);
            var basis = origin.parent;
            z = s.CameraBase(z, basis.InverseTransformPoint(cache.transform.position).z, linked);
            var owner = firearm._player;
            if (owner && owner.MovementContext != null)
                s.ObservePose((AimPose)owner.Pose, owner.PoseLevel, firearm.IsTriggerPressed);
            if (s.NeedsTarget || s.TrackingReference)
                s.SampleAim(basis, z, lastCameraFrame, !mounted && pwa.TurnAway != null &&
                    Mathf.Abs(pwa.TurnAway.Position.y) > .0001f);
            if (s.AutoFailed || (mounted && !s.Applied)) return previous;
            return z - s.Offset;
        }

        static Camera? MainCamera(SSAAPropagator ssaa)
        {
            var camera = LensHook.Camera(ssaa);
            return camera && CameraManager.Exist && CameraManager.Instance.Camera == camera &&
                suppressed?.Invoke() != true ? camera : null;
        }

        // Before the native draw, only while a corrected lens is settling.
        internal static void SyncMask(SSAAPropagator ssaa)
        {
            var s = Current;
            if (s == null || !s.CheckingDepth || s.Linked || s.DepthFrame == Time.frameCount || !Active || !ssaa) return;
            try
            {
                if (!s.Lens || LensHook.Lens(ssaa) != s.Lens) return;
                var camera = MainCamera(ssaa);
                if (camera == null) return;
                s.DepthFrame = Time.frameCount;
                s.CheckWindowDepth(camera);
            }
            catch (Exception e) { Fault(e); }
        }

        internal static void Render(SSAAPropagator ssaa, CommandBuffer external)
        {
            var s = Current;
            if (s == null || !s.NeedsScan || s.Linked || s.Frame == Time.frameCount || !Active || !ssaa) return;
            try
            {
                if (!s.Lens || LensHook.Lens(ssaa) != s.Lens) return;
                var camera = MainCamera(ssaa);
                if (camera == null) return;
                // The first ADS camera frame may precede the first projected draw.
                if (projectionEnabled && !ImagePlane.On(s.Lens) && s.AwaitingProjection) return;
                var targets = LensHook.Targets(ssaa);
                var depth = LensHook.Depth(ssaa);
                if (targets == null || targets.Length == 0 || !targets[0] || !depth)
                {
                    s.Probe.Missing(!depth ? "missing camera depth" : "missing camera color");
                    return;
                }
                s.Frame = Time.frameCount;
                drawing ??= new ScanRenderer();
                drawing.Record(LensHook.Native(ssaa), external ?? LensHook.Buffer(ssaa), s, camera, targets[0], depth);
            }
            catch (Exception e) { Fault(e); }
        }

        internal static void RenderLinked(SSAAPropagator ssaa, CommandBuffer external, RenderTargetIdentifier destination)
        {
            var s = Current;
            if (s == null || !s.NeedsScan || !s.Linked || s.Frame == Time.frameCount || !Active || !ssaa) return;
            try
            {
                if (!s.Lens) return;
                var camera = MainCamera(ssaa);
                if (camera == null) return;
                s.Frame = Time.frameCount;
                drawing ??= new ScanRenderer();
                drawing.RecordLinked(external ?? LensHook.Buffer(ssaa), s, camera, destination);
            }
            catch (Exception e) { Fault(e); }
        }
    }
}
