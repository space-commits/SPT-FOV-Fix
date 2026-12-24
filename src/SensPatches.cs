using Comfort.Common;
using EFT;
using EFT.Settings;
using HarmonyLib;
using SPTushonka.Reflection.Patching;
using System.Reflection;

namespace FOVFix
{
    //With ChangeMouseSens on, _aimingSens is overwritten on every read, so the game's own scope multiplier (SightComponent.GetCurrentSensitivity) never gets through.
    //That getter is inlined into UpdateSensitivity on IL2CPP, a patch on it wouldn't run anyway
    public class AimingSensitivityPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return AccessTools.PropertyGetter(typeof(Player.FirearmController), nameof(Player.FirearmController.AimingSensitivity));
        }

        [PatchPrefix]
        public static void PatchPrefix(Player.FirearmController __instance)
        {
            if (Plugin.ChangeMouseSens.Value)
            {
                float newSens = 1f;
                bool isOptic = Plugin.FovController.OpticWatcher.WatchedValue;
                bool isAiming = Plugin.FovController.ADSWatcher.WatchedValue;
                bool calledToggleZoom = Plugin.FovController.IsToggleZoom;
                float toggleZoomMulti =
                    calledToggleZoom && isAiming && isOptic && Plugin.OpticToggleZoomMulti.Value != 1f ? Plugin.ToggleZoomOpticSensMulti.Value :
                    calledToggleZoom && isAiming && Plugin.NonOpticToggleZoomMulti.Value != 1f ? Plugin.ToggleZoomAimSensMulti.Value :
                    calledToggleZoom && Plugin.UnaimedToggleZoomMulti.Value != 1f ? Plugin.ToggleZoomUnAimSensMulti.Value : 1f;

                float scopeFOVMulti = isOptic && isAiming ? Utils.GetZoomSensValue(Plugin.FovController.CurrentScopeFOV) : Plugin.NonOpticSensMulti.Value;
                newSens = Singleton<SettingsManager>.Instance.Control.Settings.MouseAimingSensitivity.Value * toggleZoomMulti * scopeFOVMulti;
                __instance._aimingSens = newSens;
            }
        }
    }
}
