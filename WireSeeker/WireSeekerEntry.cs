// WireSeekerEntry - mod entry point for the AndrakeWireSeeker DLL.
//
// One entry point per DLL (same pattern as AndrakePDEntry). Patches ONLY this assembly,
// under its own Harmony ID.
//
// PostLoad does two things:
//  1. Registers this DLL's [ShipStat] names (the "missile-wirelength" stat) with the game's
//     stat database, so spool modifiers and tooltips know the stat.
//  2. Applies the Harmony patches (explosion reports, wire start point at the launcher, and the
//     optional comms-warning UI patch).
//     All-or-nothing: if any patch target is missing after a game update, every patch of this
//     DLL is removed. The seeker itself still works (length + collision cuts); only explosion
//     cuts and the UI tweak stop.
//
// Runs on the dedicated server too. Explosion cuts are decided on the server, so the patches
// must be applied there.

using System;
using System.Reflection;
using HarmonyLib;
using Modding;
using Ships;
using UnityEngine;

namespace AndrakeWireSeeker
{
    public class WireSeekerEntry : IModEntryPoint
    {
        public const string HarmonyId = "andrake.wireseeker";

        private static bool _done;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            Assembly asm = typeof(WireSeekerEntry).Assembly;

            // 1. Stat registration. Calling this also runs StatTable's static constructor first,
            //    so vanilla stats are collected before ours.
            try
            {
                StatTable.CollectStatsFromAssembly(asm);
            }
            catch (Exception e)
            {
                Debug.LogError("[AndrakeWire] Registering the wire-length stat failed. Spool tooltips may show errors: " + e);
            }

            // 2. Harmony patches.
            Harmony harmony = new Harmony(HarmonyId);
            try
            {
                harmony.PatchAll(asm);
                AssemblyName name = asm.GetName();
                Debug.Log($"[AndrakeWire] Patches applied: {name.Name} {name.Version} (MVID {asm.ManifestModule.ModuleVersionId}).");
            }
            catch (Exception e)
            {
                Debug.LogError("[AndrakeWire] Harmony patching failed. Explosions will NOT cut wires, wire lines start at the ship center instead of the launcher, range/tooltip do not show the wire length, and the comms-warning UI tweak is off. Wire length and collision cuts still work: " + e);
                // Always pass our ID - UnpatchAll() without an ID removes EVERY mod's patches.
                try { harmony.UnpatchAll(HarmonyId); }
                catch (Exception e2) { Debug.LogError("[AndrakeWire] Unpatch after failure also failed: " + e2); }
            }
        }
    }
}
