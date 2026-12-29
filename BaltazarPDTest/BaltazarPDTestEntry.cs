// ============================================================================================================
//  TEST ONLY - DO NOT SHIP. Delete the whole Scripts\BaltazarPDTest\ folder (and 0BaltazarPDTest.dll) before a
//  production build. This deliberately breaks the "no bleed into vanilla" rule, with Wit's OK (2026-12-14),
//  so BaltazarPD can be tested before a BaltazarPD craft exists.
// ============================================================================================================
//
// What it does: puts a BaltazarPDCraft marker on EVERY vanilla craft (Wit, 2026-12-15; before that only craft with
// a CraftGunTurretWeapon), so all craft get the BaltazarPD panel and close guard; craft with turret guns also get
// turret PD and the client turret fix.
// The switch is the DLL itself: present = on, removed = off. 0BaltazarPD.dll must also be loaded.
//
// Where: prefix on Spacecraft.FinalizePattern() (public, verified in ClaudeCode\Nebulous). That method finishes
// a craft pattern and then calls netIdentity.MakeRuntimePrefab(...), which only sets the Mirror assetId; craft
// are then spawned as copies of the pattern. Vanilla adds its own runtime weapon NetworkBehaviours to the
// pattern root in the same way (Spacecraft.AddRuntimeBehaviour<T> -> gameObject.AddComponent<T>() while the
// sockets finalize), so adding our NetworkBehaviour to the pattern root BEFORE that keeps the component order
// (and Mirror ComponentIndex) identical on server and clients, as long as both load this test DLL.
// Not verified from code: which code paths call FinalizePattern on server and on clients. Vanilla's runtime
// weapons depend on the same thing, so the marker is in the same position they are.
//
// Optional filter: put craft pattern names (GameObject name, or part of it) in OnlyCraftNamesContaining to limit
// the test to some craft. Empty = every vanilla craft.

using System;
using System.Reflection;
using BaltazarPD;
using HarmonyLib;
using Modding;
using SmallCraft;
using SmallCraft.Components;
using UnityEngine;

namespace BaltazarPDTest
{
    public class BaltazarPDTestEntry : IModEntryPoint
    {
        public const string HarmonyId = "andrake.baltazarpd.test";

        private static bool _done;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            Assembly asm = typeof(BaltazarPDTestEntry).Assembly;
            Harmony harmony = new Harmony(HarmonyId);
            try
            {
                harmony.PatchAll(asm);
                AssemblyName name = asm.GetName();
                Debug.LogWarning($"[BaltazarPD TEST] {name.Name} {name.Version} loaded: BaltazarPD is bolted onto EVERY VANILLA craft. TEST BUILD ONLY, remove before release.");
            }
            catch (Exception e)
            {
                Debug.LogError("[BaltazarPD TEST] Patching failed, vanilla craft stay vanilla: " + e);
                // Always pass our ID - UnpatchAll() without an ID removes EVERY mod's patches.
                try { harmony.UnpatchAll(HarmonyId); }
                catch (Exception e2) { Debug.LogError("[BaltazarPD TEST] Unpatch after failure also failed: " + e2); }
            }
        }
    }

    [HarmonyPatch(typeof(Spacecraft), nameof(Spacecraft.FinalizePattern))]
    internal static class BaltazarPDTestFinalizePatternPatch
    {
        // Empty = all vanilla craft. Example: { "Gunship", "Bomber" }.
        private static readonly string[] OnlyCraftNamesContaining = new string[0];

        private static void Prefix(Spacecraft __instance)
        {
            if (__instance == null || __instance.PatternFinalized) return;
            GameObject root = __instance.gameObject;
            if (root.GetComponent<BaltazarPDCraft>() != null) return;   // already a real BaltazarPD craft

            if (!NameAllowed(root.name)) return;

            CraftGunTurretWeapon[] turrets = root.GetComponentsInChildren<CraftGunTurretWeapon>(true);

            root.AddComponent<BaltazarPDCraft>();
            Debug.LogWarning($"[BaltazarPD TEST] Added BaltazarPDCraft to vanilla craft pattern '{root.name}' ({turrets.Length} turret gun(s)).");
        }

        private static bool NameAllowed(string craftName)
        {
            if (OnlyCraftNamesContaining.Length == 0) return true;
            for (int i = 0; i < OnlyCraftNamesContaining.Length; i++)
            {
                if (!string.IsNullOrEmpty(OnlyCraftNamesContaining[i]) && craftName.IndexOf(OnlyCraftNamesContaining[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }
    }
}
