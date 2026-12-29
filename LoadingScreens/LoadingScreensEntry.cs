// LoadingScreensEntry - mod entry point for 0LoadingScreens.dll. Custom loading screen pictures and tips.
//
// Everything is read from the "LoadingScreens" folder next to this DLL (no asset bundle needed):
//
//   LoadingScreens/settings.txt      pictures = add | replace      tips = add | replace
//   LoadingScreens/Pictures/         any number of .png / .jpg files
//   LoadingScreens/tips.txt          one tip per line, lines starting with # are ignored
//
//   add     = our entries join the game's pool, every entry has the same chance
//   replace = only our entries are used (if there are none, the game's stay)
//
// Patches (postfix, looks only, the game's own lists are never modified):
//   UI.LoadingScreen.OnOpen              picture
//   Bundles.BundleManager.GetRandomTip   tip
//
// The first loading screen after starting the game opens before any mod is loaded. In replace mode it is switched to
// ours as soon as this mod has loaded; in add mode it is left alone.
//
// Local and visual only: nothing is synced. Does nothing on a headless server. (NetworkClient.active can't be the
// guard here: the main menu loading screen runs with no network at all.)

using System;
using System.Collections.Generic;
using System.Reflection;
using Bundles;
using HarmonyLib;
using Modding;
using TMPro;
using UI;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;
using Utility.Localization;

namespace AndrakeLoadingScreens
{
    public class LoadingScreensEntry : IModEntryPoint
    {
        public const string HarmonyId = "andrake.loadingscreens";
        public const string LogTag = "[LoadingScreens]";

        private static bool _done;
        private static FieldInfo _backgroundField;
        private static FieldInfo _vanillaImagesField;
        private static FieldInfo _tipTextField;
        private static FieldInfo _tipBackgroundField;
        private static FieldInfo _vanillaTipsField;

        // The picture on screen now. Only one custom picture is kept in memory.
        private static Texture2D _texture;
        private static Sprite _sprite;

        // The frame we reshaped for a picture that isn't 16:9, so it can be put back for a vanilla picture.
        private static AspectRatioFitter _fitter;
        private static float _fitterRatio;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;
            if (Application.isBatchMode || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;

            Assembly self = typeof(LoadingScreensEntry).Assembly;
            LoadingScreenFiles.SetFolder(self.Location);
            if (!ApplyPatches()) return;

            try { SwitchOpenScreen(); }
            catch (Exception e) { Debug.LogError($"{LogTag} Could not switch the screen that is already open: {e}"); }
        }

        public static bool ApplyPatches()
        {
            AssemblyName name = typeof(LoadingScreensEntry).Assembly.GetName();
            MethodInfo onOpen = AccessTools.Method(typeof(LoadingScreen), "OnOpen", Type.EmptyTypes);
            MethodInfo getTip = AccessTools.Method(typeof(BundleManager), "GetRandomTip", new[] { typeof(int).MakeByRefType() });
            _backgroundField = AccessTools.Field(typeof(LoadingScreen), "_background");
            _vanillaImagesField = AccessTools.Field(typeof(LoadingScreen), "_backgroundImages");
            _tipTextField = AccessTools.Field(typeof(LoadingScreen), "_tipText");
            _tipBackgroundField = AccessTools.Field(typeof(LoadingScreen), "_tipTextBackground");
            _vanillaTipsField = AccessTools.Field(typeof(BundleManager), "_tips");

            if (onOpen == null || getTip == null || _backgroundField == null || _vanillaImagesField == null
                || _tipTextField == null || _tipBackgroundField == null || _vanillaTipsField == null)
            {
                Debug.LogError($"{LogTag} {name.Name} {name.Version}: a vanilla member was not found. Nothing patched.");
                return false;
            }

            Harmony harmony = new Harmony(HarmonyId);
            try
            {
                harmony.Patch(onOpen, postfix: new HarmonyMethod(typeof(LoadingScreensEntry), nameof(OnOpenPostfix)));
                harmony.Patch(getTip, postfix: new HarmonyMethod(typeof(LoadingScreensEntry), nameof(GetRandomTipPostfix)));
                Debug.Log($"{LogTag} Patches applied: {name.Name} {name.Version}. {LoadingScreenFiles.Describe()}");
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError($"{LogTag} Harmony patching failed: {e}");
                // Always pass our ID - UnpatchAll() without an ID removes EVERY mod's patches.
                try { harmony.UnpatchAll(HarmonyId); }
                catch (Exception e2) { Debug.LogError($"{LogTag} Unpatch after failure also failed: {e2}"); }
                return false;
            }
        }

        private static void GetRandomTipPostfix(BundleManager __instance, ref string __result, ref int __0)
        {
            try
            {
                List<string> ours = LoadingScreenFiles.ReadTips(out bool replace);
                int vanilla = replace ? 0 : ((List<string>)_vanillaTipsField.GetValue(__instance))?.Count ?? 0;
                if (!PickOurs(ours.Count, vanilla, out int index)) return;
                __result = ours[index];
                __0 = vanilla + index; // the screen shows this + 1 as "TIP #n"
            }
            catch (Exception e) { Debug.LogError($"{LogTag} Custom tip failed, the game's tip stays: {e}"); }
        }

        private static void OnOpenPostfix(LoadingScreen __instance)
        {
            try { ShowPicture(__instance); }
            catch (Exception e) { Debug.LogError($"{LogTag} Custom picture failed: {e}"); }
        }

        /// <summary>True when the draw from the common pool lands on one of our entries.</summary>
        private static bool PickOurs(int ours, int vanilla, out int index)
        {
            index = ours == 0 ? -1 : UnityEngine.Random.Range(0, ours + vanilla) - vanilla;
            return index >= 0;
        }

        private static void ShowPicture(LoadingScreen screen)
        {
            if (_fitter != null) _fitter.aspectRatio = _fitterRatio;
            _fitter = null;

            Image background = (Image)_backgroundField.GetValue(screen);
            if (background == null) return;

            List<string> ours = LoadingScreenFiles.ListPictures(out bool replace);
            int vanilla = replace ? 0 : ((Sprite[])_vanillaImagesField.GetValue(screen))?.Length ?? 0;
            if (!PickOurs(ours.Count, vanilla, out int index)) return;

            // A broken file is skipped and the next one is tried.
            for (int i = 0; i < ours.Count; i++)
            {
                if (!LoadPicture(ours[(index + i) % ours.Count], out Texture2D texture)) continue;

                Sprite sprite = Sprite.Create(texture, new Rect(0f, 0f, texture.width, texture.height), new Vector2(0.5f, 0.5f));
                background.sprite = sprite;
                background.gameObject.SetActive(true);

                // Vanilla frame: 16:9, enlarged to cover the screen. Use the picture's own shape so it covers it too.
                AspectRatioFitter fitter = background.GetComponent<AspectRatioFitter>();
                if (fitter != null)
                {
                    _fitter = fitter;
                    _fitterRatio = fitter.aspectRatio;
                    fitter.aspectRatio = (float)texture.width / texture.height;
                }

                if (_sprite != null) UnityEngine.Object.Destroy(_sprite);
                if (_texture != null) UnityEngine.Object.Destroy(_texture);
                _sprite = sprite;
                _texture = texture;
                return;
            }
        }

        private static bool LoadPicture(string path, out Texture2D texture)
        {
            texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try
            {
                if (texture.LoadImage(System.IO.File.ReadAllBytes(path), true))
                {
                    texture.wrapMode = TextureWrapMode.Clamp;
                    return true;
                }
                Debug.LogError($"{LogTag} Not a readable png/jpg: {path}");
            }
            catch (Exception e) { Debug.LogError($"{LogTag} Could not read {path}: {e.Message}"); }

            UnityEngine.Object.Destroy(texture);
            texture = null;
            return false;
        }

        /// <summary>Replace mode only: the game's start-up loading screen opened before we existed, switch it now.</summary>
        private static void SwitchOpenScreen()
        {
            MenuController menus = MenuController.Instance;
            LoadingScreen screen = menus != null ? menus.GetMenu<LoadingScreen>("Loading") : null;
            if (screen == null || !screen.IsOpen) return;

            LoadingScreenFiles.ListPictures(out bool replacePictures);
            if (replacePictures) ShowPicture(screen);

            List<string> tips = LoadingScreenFiles.ReadTips(out bool replaceTips);
            if (!replaceTips || !PickOurs(tips.Count, 0, out int index)) return;
            TextMeshProUGUI text = (TextMeshProUGUI)_tipTextField.GetValue(screen);
            GameObject box = (GameObject)_tipBackgroundField.GetValue(screen);
            if (text == null || box == null) return;
            text.text = "$UI_TIP".Localize(("num", (object)(index + 1)), ("tip", (object)tips[index]));
            box.SetActive(true);
        }
    }
}
