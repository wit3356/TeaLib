// MapPatches - the host's "Map Size" slider and the way the chosen size reaches everyone.
//
//   SkirmishGameSettings.ResolveSelectedMap (postfix, server)   add / remove the slider when the selected map changes
//   SkirmishGameSettings.GetLaunchOptions (postfix)             put the slider's size into the map that gets launched
//   BundleManager.GetMap, GetMapIncludeAddressable (prefix)     resolve a key with a size in it ("...@80")
//   SyncedSliderOption.BuildSliderValueText (postfix)           show "50 km" instead of "+50 km", on our slider only
//
// The slider is vanilla's own SyncedSliderOption: vanilla sends it to clients, shows it there read only and lets only the
// server change it. Clients never decide the size: at launch they get it inside the map key that the server sends.

using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Bundles;
using Game;
using Game.Map;
using HarmonyLib;
using Mirror;
using Networking;

namespace MapScale
{
    internal static class MapPatches
    {
        // Vanilla makes the shown text and its translation key from this name.
        public const string OptionName = "Map Size";
        // Never shown (the slider has no negative side); marks the slider as ours for the text patch.
        private const string OptionMark = "MapScale";

        private static readonly MethodInfo ResolveSelectedMap = AccessTools.Method(typeof(SkirmishGameSettings), "ResolveSelectedMap", new System.Type[0]);
        private static readonly MethodInfo GetLaunchOptions = AccessTools.Method(typeof(SkirmishGameSettings), "GetLaunchOptions", new System.Type[0]);
        private static readonly MethodInfo GetMap = AccessTools.Method(typeof(BundleManager), "GetMap", new[] { typeof(string) });
        private static readonly MethodInfo GetMapIncludeAddressable = AccessTools.Method(typeof(BundleManager), "GetMapIncludeAddressable", new[] { typeof(string) });
        private static readonly MethodInfo BuildSliderValueText = AccessTools.Method(typeof(SyncedSliderOption), "BuildSliderValueText",
            new[] { typeof(int), typeof(bool), typeof(string), typeof(string), typeof(string), typeof(string) });
        private static readonly FieldInfo SyncedSettings = AccessTools.Field(typeof(BaseLobbySettings), "_syncedSettings");

        // Which map the slider was made for, per lobby. Picking another map starts again at that map's own size.
        private class SliderOwner { public string BaseKey; }
        private static readonly ConditionalWeakTable<SkirmishGameSettings, SliderOwner> Owners =
            new ConditionalWeakTable<SkirmishGameSettings, SliderOwner>();

        public static string FindMissing()
        {
            if (ResolveSelectedMap == null) return "SkirmishGameSettings.ResolveSelectedMap";
            if (GetLaunchOptions == null) return "SkirmishGameSettings.GetLaunchOptions";
            if (GetMap == null) return "BundleManager.GetMap";
            if (GetMapIncludeAddressable == null) return "BundleManager.GetMapIncludeAddressable";
            if (BuildSliderValueText == null) return "SyncedSliderOption.BuildSliderValueText";
            if (SyncedSettings == null || !typeof(SyncList<SyncedOption>).IsAssignableFrom(SyncedSettings.FieldType)) return "BaseLobbySettings._syncedSettings";
            return null;
        }

        public static void Apply(Harmony harmony)
        {
            harmony.Patch(GetMap, prefix: Own(nameof(ResolveSizedKey)));
            harmony.Patch(GetMapIncludeAddressable, prefix: Own(nameof(ResolveSizedKey)));
            harmony.Patch(ResolveSelectedMap, postfix: Own(nameof(UpdateSlider)));
            harmony.Patch(GetLaunchOptions, postfix: Own(nameof(LaunchAtSize)));
            harmony.Patch(BuildSliderValueText, postfix: Own(nameof(DropPlusSign)));
        }

        private static HarmonyMethod Own(string name) => new HarmonyMethod(typeof(MapPatches), name);

        // Same parameter name as vanilla: key.
        private static bool ResolveSizedKey(BundleManager __instance, string key, ref ISkirmishBattlespaceInfo __result)
        {
            if (!ScaledMap.TrySplitKey(key, out string baseKey, out int km))
                return true;
            // The plain key has no size mark, so this inner call runs vanilla's own lookup.
            __result = (__instance.GetMap(baseKey) as ScaledMap)?.AtSize(km);
            return false;
        }

        private static void UpdateSlider(SkirmishGameSettings __instance)
        {
            if (!__instance.isServer)
                return;

            ScaledMap map = __instance.SelectedMap as ScaledMap;
            SyncList<SyncedOption> options = Options(__instance);
            SliderOwner owner = Owners.GetOrCreateValue(__instance);
            SyncedSliderOption slider = FindSlider(options);

            // Same map as before (this also runs when the game mode changes): keep the host's choice.
            if (map != null && slider != null && owner.BaseKey == map.BaseKey)
                return;

            if (slider != null)
                options.Remove(slider);
            owner.BaseKey = map?.BaseKey;
            if (map == null)
                return;

            slider = __instance.AddSliderOption(OptionName, map.StockKm, ScaledMap.MaxKm, map.StartKm, false, "", OptionMark, "", " km");
            if (slider != null)
                slider.Universal = true; // vanilla clears the other options when the game mode changes
        }

        private static void LaunchAtSize(SkirmishGameSettings __instance, SkirmishScenarioLaunchOptions __result)
        {
            if (__result?.Map is ScaledMap map)
                __result.Map = map.AtSize(FindSlider(Options(__instance))?.Value ?? map.StartKm);
        }

        // Same parameter name as vanilla: negSideName.
        private static void DropPlusSign(string negSideName, ref string __result)
        {
            if (negSideName == OptionMark && __result != null)
                __result = __result.TrimStart('+');
        }

        private static SyncList<SyncedOption> Options(SkirmishGameSettings settings)
        {
            return (SyncList<SyncedOption>)SyncedSettings.GetValue(settings);
        }

        // Also matches on our mark, so a "Map Size" option from another mod is left alone.
        private static SyncedSliderOption FindSlider(IEnumerable<SyncedOption> options)
        {
            return options.OfType<SyncedSliderOption>().FirstOrDefault(o => o.Name == OptionName && o.NegativeSideName == OptionMark);
        }
    }
}
