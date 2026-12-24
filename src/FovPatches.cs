using Bsg.GameSettings;
using Comfort.Common;
using EFT;
using EFT.Animations;
using EFT.CameraControl;
using EFT.InventoryLogic;
using EFT.UI;
using EFT.UI.Settings;
using EFT.Settings;
using HarmonyLib;
using SPTushonka.Reflection.Patching;
using System;
using System.Reflection;
using UnityEngine;
using static EFT.Player;
using GameSettingsClass = EFT.Settings.Game.GameSettingsGroup;

namespace FOVFix
{
    //the next two are never enabled, kept for reference
#pragma warning disable SPT0013
    //can modifer Optic cam FOV here but doesnt' work for fixed optics, and causes bugs when swapping between variable and fixed optics on different guns
    public class CameraUpdatePatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return typeof(OpticComponentUpdater).GetMethod("LateUpdate", BindingFlags.Instance | BindingFlags.Public);
        }

        [PatchPostfix]
        private static void PatchPostfix(OpticComponentUpdater __instance)
        {
            Camera camera = __instance.opticCamera;
            ScopeZoomHandler scopeZoomHandler = __instance._scopeZoomHandler;
            if (camera != null && scopeZoomHandler != null) camera.fieldOfView = scopeZoomHandler.FiledOfView;
            Logger.LogWarning($"cam is null {(camera == null)}, scopezoom is null {(scopeZoomHandler == null)}");
        }
    }

    //can use to display aproximate IRL magnificaiton
    public class OpticPanelPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return typeof(AnimatedTextPanel).GetMethod("Show", BindingFlags.Instance | BindingFlags.Public);
        }

        [PatchPostfix]
        private static void PatchPostfix(AnimatedTextPanel __instance)
        {
            if (__instance.gameObject.name == "OpticCratePanel") Plugin.FovController.OpticPanel = __instance;
        }
    }
#pragma warning restore SPT0013


    //allows bigger base FOV range in settings. The slider gets its limits as constants from GameSettingsTab.ShowFieldOfView
    public class FovRangePatch : ModulePatch
    {
        private const string FOV_SETTING_KEY = "Settings/Game/FieldOfView";

        protected override MethodBase GetTargetMethod()
        {
            return AccessTools.Method(typeof(SettingFloatSlider), nameof(SettingFloatSlider.BindTo), new[] { typeof(GameSetting<int>), typeof(int), typeof(int) });
        }

        [PatchPrefix]
        private static void Prefix(GameSetting<int> setting, ref int minValue, ref int maxValue)
        {
            if (setting == null || setting.Key != FOV_SETTING_KEY) return;
            minValue = FovController.MinFOV;
            maxValue = FovController.MaxFOV;
        }
    }

    //allows bigger base FOV range in settings
    public class FovValuePatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            //the lambda GameSettingsGroup's constructor clamps FieldOfView with, x => Mathf.Clamp(x, 50, 75).
            //The number in the name can change with a game update: _1 is HeadBobbing (float), _2 is RagfairLinesCount (5 to 100)
            return AccessTools.Method(typeof(GameSettingsClass.__c), nameof(GameSettingsClass.__c.__ctor_b__41_0));
        }

        [PatchPostfix]
        private static void PostFix(ref int __result, int x)
        {
            __result = Mathf.Clamp(x, FovController.MinFOV, FovController.MaxFOV);
        }
    }

    //Required to prevent bugs and issues with my modifications to FOV when using freelook
    public class FreeLookPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return typeof(Player).GetMethod("Look", BindingFlags.Instance | BindingFlags.Public);
        }

        [PatchPrefix]
        private static bool Prefix(Player __instance, float deltaLookY, float deltaLookX, bool withReturn = true)
        {
            Player.FirearmController fc = __instance.HandsController as Player.FirearmController;
            if (fc == null || !__instance.IsYourPlayer) return true;
            //cutscene player, has its own much tighter look limits
            if (__instance is NarratePlayer) return true;

            bool _resetLook = __instance._resetLook;
            bool mouseLookControl = __instance._mouseLookControl;
            bool isResettingLook = __instance._isResettingLook;
            bool _setResetedLookNextFrame = __instance._setResetedLookNextFrame;

            float _horizontal = __instance._horizontal;
            float _vertical = __instance._vertical;

            bool isAiming = __instance.HandsController != null && __instance.HandsController.IsAiming && !__instance.IsAI;
            EFTHardSettings instance = EFTHardSettings.Instance;
            Vector2 horizontalLimit = new Vector2(-Plugin.FreeLookAngle.Value, Plugin.FreeLookAngle.Value);
            Vector2 mouse_LOOK_VERTICAL_LIMIT = instance.MOUSE_LOOK_VERTICAL_LIMIT;
            if (isAiming)
            {
                horizontalLimit *= instance.MOUSE_LOOK_LIMIT_IN_AIMING_COEF;
            }
            Vector3 eulerAngles = __instance.ProceduralWeaponAnimation.HandsContainer.CameraTransform.eulerAngles;
            if (eulerAngles.x >= 50f && eulerAngles.x <= 90f && __instance.MovementContext.IsSprintEnabled)
            {
                mouse_LOOK_VERTICAL_LIMIT.y = 0f;
            }
            __instance._horizontal = Mathf.Clamp(_horizontal - deltaLookY, horizontalLimit.x, horizontalLimit.y);
            __instance._vertical = Mathf.Clamp(_vertical + deltaLookX, mouse_LOOK_VERTICAL_LIMIT.x, mouse_LOOK_VERTICAL_LIMIT.y);
            float x2 = (_vertical > 0f) ? (_vertical * (1f - _horizontal / horizontalLimit.y * (_horizontal / horizontalLimit.y))) : _vertical;
            if (_setResetedLookNextFrame)
            {
                __instance._isResettingLook = false;
                __instance._setResetedLookNextFrame = false;
            }
            if (_resetLook)
            {
                __instance._mouseLookControl = false;
                __instance._resetLook = false;
                __instance._isResettingLook = true;
                deltaLookY = 0f;
                deltaLookX = 0f;
            }
            if (Math.Abs(deltaLookY) >= 1E-45f && Math.Abs(deltaLookX) >= 1E-45f)
            {
                __instance._mouseLookControl = true;
            }
            if (!mouseLookControl && withReturn)
            {
                if (Mathf.Abs(_horizontal) > 0.01f)
                {
                    __instance._horizontal = Mathf.Lerp(_horizontal, 0f, Time.deltaTime * 15f);
                }
                else
                {
                    __instance._horizontal = 0f;
                }
                if (Mathf.Abs(_vertical) > 0.01f)
                {
                    __instance._vertical = Mathf.Lerp(_vertical, 0f, Time.deltaTime * 15f);
                }
                else
                {
                    __instance._vertical = 0f;
                }
            }
            if (!isResettingLook && _horizontal != 0f && _vertical != 0f)
            {
                __instance._isLooking = true;
            }
            else
            {
                __instance._isLooking = false;
            }
            if (_horizontal == 0f && _vertical == 0f)
            {
                __instance._setResetedLookNextFrame = true;
            }
            __instance.HeadRotation = new Vector3(x2, _horizontal, 0f);
            __instance.ProceduralWeaponAnimation.SetHeadRotation(__instance.HeadRotation);
            return false;
        }
    }

    //Everything related to camera to scope distance, smoothing, etc.
    public class LerpCameraPatch : ModulePatch
    {
        private static float _yPos = 0f;
        private static float _collsionCameraSpeed = 1f;

        protected override MethodBase GetTargetMethod()
        {
            return typeof(EFT.Animations.ProceduralWeaponAnimation).GetMethod("LerpCamera", BindingFlags.Instance | BindingFlags.Public);
        }

        private static float SetBaseCamZOffset(bool isAiming, float camZ, bool treatAsPistol, bool isOptic)
        {
            return
                isAiming && !isOptic && treatAsPistol ? camZ - Plugin.PistolOffset.Value :
                isAiming && !isOptic ? camZ - Plugin.NonOpticOffset.Value :
                isAiming && isOptic ? camZ - Plugin.OpticPosOffset.Value :
                camZ;
        }

        private static float GetLeftShoulderZoffset(bool isPistol, bool isDoingLeftShoulder)
        {
            float offset = isDoingLeftShoulder ? (isPistol ? Plugin.PistolLeftShoulderOffset.Value : Plugin.RifleLeftShoulderOffset.Value) : 0f;
            return offset;
        }

        [PatchPrefix]
        private static bool Prefix(EFT.Animations.ProceduralWeaponAnimation __instance, float dt)
        {
            FirearmController firearmController = __instance._firearmController;
            if (firearmController == null) return true;
            Player player = firearmController._player;
            if (player != null && player.IsYourPlayer && firearmController.Weapon != null)
            {
                //collision isn't ported to Stance-Overhaul, no equivalent yet
                //bool isColliding = CommonLibCompat.StopCameraMovmentForCollision;
                bool stanceOverhaulInstalled = CommonLibCompat.StanceOverhaulInstalled;
                bool isMachinePistol = CommonLibCompat.IsMachinePistol;
                bool isPistolClass = Plugin.FovController.IsPistol;
                bool treatAsPistol = (isMachinePistol || isPistolClass) && !CommonLibCompat.HasShoulderContact;
                bool isOptic = __instance.CurrentScope.IsOptic;
                //float collsionCameraSpeed = CommonLibCompat.CameraMovmentForCollisionSpeed;
                bool isDoingLeftShoulder = CommonLibCompat.IsLeftShoulder || __instance.InLeftStance;
                float leftShoulderZOffset = GetLeftShoulderZoffset(treatAsPistol, isDoingLeftShoulder);
                bool isAiming = __instance.IsAiming;
                //the game treats the camera as not aiming while blindfiring
                bool isCameraAiming = isAiming && Mathf.Abs(__instance.BlindfireBlender.Target) < 1f;

                //_collsionCameraSpeed stays 1 until collision is ported
                //_collsionCameraSpeed = isColliding ? 0f : Mathf.Lerp(_collsionCameraSpeed, 1f, collsionCameraSpeed);

                float headBob = __instance.HeadBobbing;
                Vector3 localPosition = __instance.HandsContainer.CameraTransform.localPosition;
                float localX = localPosition.x;
                float localY = localPosition.y;
                float localZ = localPosition.z;

                float camXOffset = treatAsPistol ? Plugin.PistolCameraXOffset.Value : Plugin.RifleCameraXOffset.Value;
                float camYOffset = treatAsPistol ? Plugin.PistolCameraYOffset.Value : Plugin.RifleCameraYOffset.Value;
                float camZOffset = treatAsPistol ? Plugin.PistolCameraZOffset.Value : Plugin.RifleCameraZOffset.Value;

                float camX = __instance._vCameraTarget.x;
                float camY = __instance._vCameraTarget.y;
                float camZ = SetBaseCamZOffset(isAiming, __instance._vCameraTarget.z, treatAsPistol, isOptic);

                camZ = isAiming ? camZ + leftShoulderZOffset : camZ;
                camZ = isAiming && isMachinePistol ? camZ + (-0.1f) : camZ;
                camZ = isAiming ? camZ + Plugin.FovController.ScrollCameraOffset : camZ;

                float rifleSpeed = Plugin.RifleAimSpeed.Value * (stanceOverhaulInstalled ? 0.85f : 1f);
                float pistolSpeed = Plugin.PistolAimSpeed.Value * (stanceOverhaulInstalled ? 0.85f : 1f);
                float opticSpeed = isOptic ? Plugin.OpticAimSpeed.Value : 1f;
                float finalSpeed = opticSpeed * (treatAsPistol ? pistolSpeed : rifleSpeed);
                float smoothTime = finalSpeed * dt;

                float xAimBaseMulti = treatAsPistol ? Plugin.PistolAimSpeedX.Value : Plugin.RifleAimSpeedX.Value;
                float yAimBaseMulti = treatAsPistol ? Plugin.PistolAimSpeedY.Value : Plugin.RifleAimSpeedY.Value;
                float zAimBaseMulti = treatAsPistol ? Plugin.PistolAimSpeedZ.Value : Plugin.RifleAimSpeedZ.Value;

                float xUnAimBaseMulti = treatAsPistol ? Plugin.PistolUnAimSpeedX.Value : Plugin.RifleUnAimSpeedX.Value;
                float yUnAimBaseMulti = treatAsPistol ? Plugin.PistolUnAimSpeedY.Value : Plugin.RifleUnAimSpeedY.Value;
                float zUnAimBaseMulti = treatAsPistol ? Plugin.PistolUnAimSpeedZ.Value : Plugin.RifleUnAimSpeedZ.Value;

                //AimingLerpSpeed = _aimingSpeed * CameraSmoothBlender.Value * _overweightAimingMultiplier * the weapon's own aim-in multiplier
                float aimingSpeed = __instance._aimingSpeed;
                float aimSpeedModifier = Mathf.Pow(aimingSpeed, 0.6f);
                float weaponUnAimMulti = __instance.WeaponAiming.Enable ? __instance._aimingOutSpeedMultiplier.Invoke() : 1f;

                float aimFactorX = isCameraAiming ? __instance.AimingLerpSpeed * xAimBaseMulti : xUnAimBaseMulti * aimingSpeed * weaponUnAimMulti;
                float aimFactorY = isCameraAiming ? __instance.AimingLerpSpeed * yAimBaseMulti : yUnAimBaseMulti * aimingSpeed * weaponUnAimMulti;
                float aimFactorZ = isCameraAiming ? (1f + __instance.HandsContainer.HandsPosition.GetRelative().y * 100f + __instance.TurnAway.Position.y * 10f) * zAimBaseMulti * aimSpeedModifier : zUnAimBaseMulti * aimSpeedModifier;

                float targetX = Mathf.Lerp(localX, camX, smoothTime * aimFactorX * _collsionCameraSpeed);
                float targetY = Mathf.Lerp(localY, camY, smoothTime * aimFactorY * _collsionCameraSpeed);
                float targetZ = Mathf.Lerp(localZ, camZ, smoothTime * aimFactorZ * _collsionCameraSpeed);

                Vector3 newLocalPosition = new Vector3(targetX, targetY, targetZ) + __instance.HandsContainer.CameraPosition.GetRelative();

                if (__instance._aimSwayStrength > 0f)
                {
                    float blendValue = __instance._aimSwayBlender.Value;
                    if (isCameraAiming && blendValue > 0f)
                    {
                        __instance.HandsContainer.SwaySpring.ApplyVelocity(__instance._aimSwayDirection * blendValue);
                    }
                }

                _yPos = newLocalPosition.y;

                __instance.HandsContainer.CameraTransform.localPosition = new Vector3(newLocalPosition.x, _yPos, newLocalPosition.z);
                Quaternion animatedRotation = __instance.HandsContainer.CameraAnimatedFP.localRotation * __instance.HandsContainer.CameraAnimatedTP.localRotation;
                __instance.HandsContainer.CameraTransform.localRotation = Quaternion.Lerp(__instance._cameraIdenity, animatedRotation, headBob * (1f - __instance._tacticalReload.Value)) * Quaternion.Euler(__instance.HandsContainer.CameraRotation.Get() + __instance._headRotationVec) * __instance._rotationOffset;
                __instance.AddHandRecoilRotateToCamera(dt);
                __instance.HandsContainer.CameraTransform.localEulerAngles += __instance.Shootingg.CurrentRecoilEffect.GetCameraRotationRecoil() + __instance.Shootingg.CurrentRecoilEffect.WeaponRecoilEffect.GetCameraRotationRecoil();
                __instance.HandsContainer.CameraTransform.localEulerAngles += __instance.WeaponAiming.GetCameraRotation();

                //hud fov
                //this won't apply if doing the realism weapon to camera stuff, camera needs to be able to move to adjust to it
                __instance.HandsContainer.CameraOffset = new Vector3(camXOffset, camYOffset, camZOffset);

                return false;
            }
            return true;
        }
    }

    public class PwaWeaponParamsPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return typeof(EFT.Animations.ProceduralWeaponAnimation).GetMethod("OnAimOrPoseChanged", BindingFlags.Instance | BindingFlags.Public);
        }

        [PatchPostfix]
        private static void PatchPostfix(ref EFT.Animations.ProceduralWeaponAnimation __instance)
        {
            FirearmController firearmController = __instance._firearmController;
            if (firearmController == null) return;
            Player player = firearmController._player;
            if (player != null && player.IsYourPlayer)
            {
                Plugin.FovController.IsPistol = firearmController.Weapon.WeapClass == "pistol";
                Plugin.FovController.WeapId = Utils.GetPersistentWeaponId(player, firearmController.Weapon);
                Plugin.FovController.CurrentWeapon = firearmController.Weapon;
                Plugin.FovController.ChangeMainCamFOV();
            }
        }
    }

    //changes FOV Scale of the player model, how the player model is rendered
    public static class PlayerFovScale
    {
        public static void Apply(float scale)
        {
            Player player = Singleton<GameWorld>.Instance?.MainPlayer;
            if (player != null) Apply(player, scale);
        }

        public static void Apply(Player player, float scale)
        {
            player._ribcageScaleCompensated = scale;
            player.RibcageScaleCurrentTarget = scale;
            player.RibcageScaleCurrent = scale;
            player.ProceduralWeaponAnimation.ResetFovAdjustments(player);
            player.ProceduralWeaponAnimation.SetFovParams(scale);
        }

        //back to the scale the game works out from the FOV setting
        public static void Restore()
        {
            Player player = Singleton<GameWorld>.Instance?.MainPlayer;
            if (player == null) return;

            player.CalculateScaleValueByFov(player.ProceduralWeaponAnimation.FieldOfView);
            player.SetCompensationScale(true);
        }
    }

    //only runs when the FOV setting changes, the game's other calls to it are inlined. SetFovParamsPatch and LocalSceneFovPatch cover those
    public class SetCompensationScalePatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return AccessTools.Method(typeof(Player), nameof(Player.SetCompensationScale));
        }

        [PatchPrefix]
        private static bool Prefix(Player __instance)
        {
            if (!Plugin.EnableFovScaleFix.Value || !__instance.IsYourPlayer) return true;
            PlayerFovScale.Apply(__instance, Plugin.FovScale.Value);
            return false;
        }
    }

    //every place that sets the scale ends up here
    public class SetFovParamsPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return AccessTools.Method(typeof(ProceduralWeaponAnimation), nameof(ProceduralWeaponAnimation.SetFovParams));
        }

        [PatchPrefix]
        private static void Prefix(ProceduralWeaponAnimation __instance, ref float scale)
        {
            if (!Plugin.EnableFovScaleFix.Value) return;
            Player player = Singleton<GameWorld>.Instance?.MainPlayer;
            if (player != null && player.ProceduralWeaponAnimation?.Pointer == __instance.Pointer) scale = Plugin.FovScale.Value;
        }
    }

    //the game works out your player's scale from the FOV setting again every frame here
    public class LocalSceneFovPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return AccessTools.Method(typeof(Player), nameof(Player.EnqueueLocalSceneFovPlayer));
        }

        [PatchPostfix]
        private static void PatchPostfix(Player player)
        {
            if (!Plugin.EnableFovScaleFix.Value || player == null || !player.IsYourPlayer) return;

            float scale = Plugin.FovScale.Value;
            //the target is 1 instead while compensation is off, e.g. when opening a door
            if (player.RibcageScaleCurrentTarget == player._ribcageScaleCompensated) player.RibcageScaleCurrentTarget = scale;
            player._ribcageScaleCompensated = scale;
        }
    }

    //BSG changed the 3rd person ADS animation. It's enabled for 1st person too for some reason, making ADS camera movement janky.
    public class SetPlayerAimingPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return AccessTools.Method(typeof(Player.FirearmController), "SetAim", new[] { typeof(bool) });
        }

        [PatchPostfix]
        public static void PatchPostfix(Player.FirearmController __instance, bool value)
        {
            Player player = __instance._player;
            if (player.IsYourPlayer && player.ProceduralWeaponAnimation.PointOfView == EPointOfView.FirstPerson)
            {
                player.MovementContext.PlayerAnimator.SetAiming(false);
            }
        }
    }

}
