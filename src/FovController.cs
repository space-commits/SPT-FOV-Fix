using BepInEx;
using Comfort.Common;
using EFT;
using EFT.Animations;
using EFT.InventoryLogic;
using EFT.UI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using UnityEngine;
using EFT.CameraControl;
using static EFT.Player;

namespace FOVFix
{
    //don't remember its purpose...
    public static class WeaponClassExtension
    {
        private static readonly ConditionalWeakTable<Item, StrongBox<string>> _customPropertyValues = new ConditionalWeakTable<Item, StrongBox<string>>();

        public static string GetCustomProperty(this Item instance)
        {
            if (_customPropertyValues.TryGetValue(instance, out var box))
                return box.Value;
            return default;
        }

        public static void SetCustomProperty(this Item instance, string value)
        {
            if (_customPropertyValues.TryGetValue(instance, out var box))
                box.Value = value;
            else
                _customPropertyValues.Add(instance, new StrongBox<string>(value));
        }
    }


    public class ValueWatcher<T>
    {
        private T _watchedValue;
        public T WatchedValue
        {
            get => _watchedValue;
            set
            {
                if (!Equals(_watchedValue, value))
                {
                    _watchedValue = value;
                    OnValueChanged?.Invoke(value);
                }
            }
        }

        public event Action<T> OnValueChanged;
    }

    //to-do: redo everything and put it in here
    public class FovController
    {
        public const int MinFOV = 30;
        public const int MaxFOV = 120;

        private Player _player = null;
        public AnimatedTextPanel OpticPanel = null;
        public EftBattleUIScreen? BattleScreen = null;

        public ValueWatcher<bool> ADSWatcher = null;
        ValueWatcher<float> ScopeFOVWatcher = null;
        ValueWatcher<bool> ToggleZoomWatcher = null;
        public ValueWatcher<bool> OpticWatcher = null;

        public Dictionary<string, float> WeaponOffsets = new Dictionary<string, float>();

        public Weapon CurrentWeapon { get; set; }
        public string WeapId { get; set; }
        public float CurrentScopeFOV { get; set; } = 0f;
        public bool IsToggleZoom { get; set; } = false;
        public bool IsPistol { get; set; } = false;
        private bool _wasAiming = false;

        public float ScrollCameraOffset 
        {
            get 
            {
                if (CurrentWeapon != null) 
                {
                    string id;
                    if (Utils.IsInHideout)
                    {
                        id = WeaponClassExtension.GetCustomProperty(CurrentWeapon);
                    }
                    else id = WeapId;

                    WeaponOffsets.TryGetValue(id, out float offset);
                    return offset;
                }
   
                return 0f;
            }
            set 
            {
                float scrollCameraOffset = Mathf.Clamp(value, -0.04f, 0.04f);
                string id;
                if (Utils.IsInHideout)
                {
                    id = WeaponClassExtension.GetCustomProperty(CurrentWeapon);
                }
                else id = WeapId;
                if (!id.IsNullOrWhiteSpace()) WeaponOffsets[id] = scrollCameraOffset;
            }
        }

        public FovController()
        {
            ADSWatcher = new ValueWatcher<bool>();
            ADSWatcher.OnValueChanged += newValue => ChangeMainCamFOV();
            ScopeFOVWatcher = new ValueWatcher<float>();
            ScopeFOVWatcher.OnValueChanged += newValue => HandleScopeFOVChange();
            ToggleZoomWatcher = new ValueWatcher<bool>();
            ToggleZoomWatcher.OnValueChanged += newValue => HandleToggleZoomChange();
            OpticWatcher = new ValueWatcher<bool>();
            OpticWatcher.OnValueChanged += newValue => HandleToggleZoomChange();
        }

        public void ChangeMainCamFOV()
        {
            if (IsPWANull()) return;
            var pwa = _player.ProceduralWeaponAnimation;
            var fc = _player.HandsController as FirearmController;

            float baseFOV = _player.ProceduralWeaponAnimation.HeadBobbing;
            int aimIndex = _player.ProceduralWeaponAnimation.AimIndex;
            float toggleZoomMulti = 1f;
            float magnificationModifier = 1f;


            if (fc == null || !pwa.IsAiming)
            {
                if (_wasAiming && Plugin.CancelToggleOnUnADS.Value) IsToggleZoom = false;
                else toggleZoomMulti = IsToggleZoom ? Plugin.UnaimedToggleZoomMulti.Value : 1f;
            }

            bool fcIsNull = fc != null && fc?.Weapon != null;
            if (fcIsNull && pwa.PointOfView == EPointOfView.FirstPerson && !pwa.Sprint && pwa.IsAiming && aimIndex < pwa.ScopeAimTransforms.Count)
            {
                toggleZoomMulti = !IsToggleZoom ? 1f : OpticWatcher.WatchedValue ? Plugin.OpticToggleZoomMulti.Value : Plugin.NonOpticToggleZoomMulti.Value;
                magnificationModifier = OpticWatcher.WatchedValue ? Plugin.GlobalADSMulti.Value : Plugin.NonOpticFOVMulti.Value; //in future once scope FOV is standardized, will need to use current scope FOV to figure out what equiivalent scope mag it is, and use that to modify main cam FOV
            }

            float zoom = baseFOV * magnificationModifier * toggleZoomMulti;
            CameraManager.Instance.SetFov(zoom, 1f, !pwa.IsAiming);
            _wasAiming = pwa.IsAiming;
        }

        public bool IsPWANull()
        {
            ProceduralWeaponAnimation pwa = _player.ProceduralWeaponAnimation;
            return pwa == null;
        }

        public void HandleScopeFOVChange() 
        {
            ChangeMainCamFOV();
        }

        public void HandleToggleZoomChange()
        {
            ChangeMainCamFOV();
        }

        public void HandleScopeChange()
        {
            ChangeMainCamFOV();
        }

        public void CheckAiming() 
        {
            if (IsPWANull()) return;
            ADSWatcher.WatchedValue = _player.ProceduralWeaponAnimation.IsAiming;
        }

        public void CheckScopeFOV()
        {
            if (IsPWANull()) return;
            ScopeFOVWatcher.WatchedValue = CurrentScopeFOV;
        }

        public void CheckScope()
        {
            if (IsPWANull() || !Utils.WeaponIsReady) return;
            var pwa = _player.ProceduralWeaponAnimation;
            if (pwa.AimIndex < pwa.ScopeAimTransforms.Count) OpticWatcher.WatchedValue = pwa.CurrentScope.IsOptic;
        }

        public void CheckToggleZoom()
        {
            ToggleZoomWatcher.WatchedValue = IsToggleZoom;
        }

        public void UpdateToggleZoom()
        {
            if (Plugin.ToggleZoomOnHoldBreath.Value) DoHoldBreahtToggleZoom();
            else DoKeybindToggleZoom();
        }

        public void DoHoldBreahtToggleZoom() 
        {
            if (_player.Physical.HoldingBreath) IsToggleZoom = true;
            else if (!_player.Physical.HoldingBreath) IsToggleZoom = false;
        }

        public void DoKeybindToggleZoom() 
        {
            if (Plugin.HoldToggleZoom.Value) IsToggleZoom = Plugin.ToggleZoomBind.IsHeld;
            else if (Plugin.ToggleZoomBind.ConsumePress()) IsToggleZoom = !IsToggleZoom;
        }

        public void UpateScopeFOV()
        {
            if (CameraManager.Instance?.OpticCameraManager?.Camera != null) CurrentScopeFOV = CameraManager.Instance.OpticCameraManager.Camera.fieldOfView;
        }


        private const float ZoomReadoutInterval = 0.1f;
        private OpticSight? _zoomReadoutOptic = null;
        private float _shownZoom = 0f;
        private float _lastZoomReadoutTime = 0f;

        // Shows a variable optic's live zoom in the game's own magnification panel. Each Show restarts the
        // panel's fade-in, so calls are spaced out; the loop catches up to the final value once scrolling stops.
        private void UpdateZoomReadout()
        {
            if (!Plugin.ShowVariableOpticZoom.Value || !OpticZoom.TryGetCurrent(out float zoom, out OpticSight? optic)
                || optic == null || optic.CameraData == null || !optic.CameraData.IsAdjustableOptic)
            {
                _zoomReadoutOptic = null;
                return;
            }

            float rounded = Mathf.Round(zoom * 10f) / 10f;
            // A new optic or a fresh ADS sets the starting value without showing it.
            if (optic != _zoomReadoutOptic)
            {
                _zoomReadoutOptic = optic;
                _shownZoom = rounded;
                return;
            }
            if (rounded == _shownZoom || Time.unscaledTime - _lastZoomReadoutTime < ZoomReadoutInterval) return;
            // The panel is picked up the first time the game reports a zoom change; until then, try again next frame.
            if (OpticPanel == null) return;

            _shownZoom = rounded;
            _lastZoomReadoutTime = Time.unscaledTime;
            // Same format as vanilla's readout, e.g. "x1", "x4.2".
            OpticPanel.Show(string.Format("x{0}", rounded));
            if (BattleScreen != null) BattleScreen.HideRaidTime();
        }

        private void HandleCameraOffsetInput()
        {
            if (Plugin.CameraIncreaseOffsetBind.IsHeld)
            {
                ScrollCameraOffset += 0.0005f;
            }
            if (Plugin.CameraDecreaseOffsetBind.IsHeld)
            {
                ScrollCameraOffset -= 0.0005f;
            }
        }

        public void ControllerUpdate()
        {
            Utils.CheckIsReady();
            if (!Utils.PlayerIsReady) return;

            if (_player == null) _player = Singleton<GameWorld>.Instance.MainPlayer;
            if (_player != null)
            {
                HandleCameraOffsetInput();
                UpateScopeFOV();
                UpdateToggleZoom();
                CheckAiming();
                CheckScopeFOV();
                CheckToggleZoom();
                CheckScope();
                UpdateZoomReadout();
            }
        }
    }
}
