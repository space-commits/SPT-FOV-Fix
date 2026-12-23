using Comfort.Common;
using EFT;
using EFT.Animations;
using EFT.CameraControl;
using EFT.InventoryLogic;
using UnityEngine;

namespace FOVFix
{
    // The rated magnification of an optic, from the item template's Zooms. A variable optic's current zoom
    // comes from where its optic camera FOV sits in the template's MinMaxFov range.
    public static class OpticZoom
    {
        // The local player's current optic, while its picture is being rendered (i.e. aiming through it).
        public static bool TryGetCurrent(out float magnification)
        {
            return TryGetCurrent(out magnification, out _);
        }

        public static bool TryGetCurrent(out float magnification, out OpticSight? optic)
        {
            magnification = 0f;
            optic = null;
            if (!Utils.PlayerIsReady) return false;
            CameraManager cameraManager = CameraManager.Instance;
            optic = cameraManager != null && cameraManager.OpticCameraManager != null ? cameraManager.OpticCameraManager.CurrentOpticSight : null;
            if (optic == null) return false;

            Player? player = Singleton<GameWorld>.Instance?.MainPlayer;
            ProceduralWeaponAnimation? pwa = player != null ? player.ProceduralWeaponAnimation : null;
            if (pwa == null || pwa.AimIndex >= pwa.ScopeAimTransforms.Count || !pwa.CurrentScope.IsOptic) return false;

            magnification = GetMagnification(pwa.CurrentScope.Mod, optic, out _);
            return magnification > 0f;
        }

        public static float GetMagnification(SightComponent sight, OpticSight optic, out float cameraFov)
        {
            cameraFov = 0f;
            if (sight == null || optic == null || optic.CameraData == null) return 0f;

            if (!optic.CameraData.IsAdjustableOptic)
            {
                cameraFov = ((ScopeCameraData)optic.CameraData).FieldOfView;
                return sight.GetCurrentOpticZoom();
            }

            ScopeZoomHandler zoomHandler = ((ScopeSmoothCameraData)optic.CameraData).ScopeZoomHandler;
            if (zoomHandler == null) return 0f;
            cameraFov = zoomHandler.FiledOfView;

            float minZoom = sight.GetMinOpticZoom();
            float maxZoom = sight.GetMaxOpticZoom();
            // MinFov is the widest setting (lowest zoom), MaxFov the narrowest.
            float tanWide = TanHalf(zoomHandler.MinFov);
            float tanNarrow = TanHalf(zoomHandler.MaxFov);
            float tanNow = TanHalf(cameraFov);
            if (maxZoom <= minZoom || tanNow <= 0f || tanWide <= 0f) return sight.GetCurrentOpticZoom();

            // Zoom goes as 1/tan(fov/2). The exponent makes both ends of the scroll range land on the rated
            // min and max even if a template's FOV range and Zooms don't quite agree (it's ~1 for BSG's data).
            float exponent = tanNarrow > 0f && tanWide > tanNarrow ? Mathf.Log(maxZoom / minZoom) / Mathf.Log(tanWide / tanNarrow) : 1f;
            float zoom = minZoom * Mathf.Pow(tanWide / tanNow, exponent);
            return Mathf.Clamp(zoom, minZoom, maxZoom);
        }

        public static float TanHalf(float fovDegrees)
        {
            return Mathf.Tan(0.5f * fovDegrees * Mathf.Deg2Rad);
        }
    }
}
