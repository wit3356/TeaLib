// FlightDeckAnySpeedEntry - mod entry point for 0FlightDeckAnySpeed.dll.
//
// One entry point per DLL, own Harmony ID, all-or-nothing: if the target is missing or patching fails,
// every patch of THIS ID is removed again and an error is logged.
//
// Patch (postfix):
//   CraftCarrierController.InGreenDeckEnvelope(float shipSpeed, float crabAngle, out bool speedOk, out bool angleOk)
//   Vanilla: Green needs speed <= max(1.5, MaxSpeed * 0.33 + 0.2) (Flight Quarters speed) and a slide angle <= 7.5 deg,
//   and the ship not docked. The parameterless overload calls this one, so both are covered.
//   Ours: if the carrier's ship has a FlightDeckAnySpeed marker, speed and angle always pass; docked still fails.
//
// Server only. Vanilla calls this from UpdateDeckStatus ([Server]) and the server traffic loop (landing clearance).
// The resulting deck status is a vanilla SyncVar, so clients and the flight menu see Green without any code from us.

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mirror;
using Modding;
using Ships;
using UnityEngine;

namespace AndrakeFlightDeck
{
    public class FlightDeckAnySpeedEntry : IModEntryPoint
    {
        public const string HarmonyId = "andrake.flightdeckanyspeed";
        public const string LogTag = "[FlightDeckAnySpeed]";

        private static bool _done;

        // Marker lookup per carrier, cached. Weak keys so destroyed ships don't stay in memory.
        private class MarkerFlag { public bool Marked; }
        private static readonly ConditionalWeakTable<CraftCarrierController, MarkerFlag> _marked =
            new ConditionalWeakTable<CraftCarrierController, MarkerFlag>();

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            AssemblyName name = typeof(FlightDeckAnySpeedEntry).Assembly.GetName();

            MethodBase target = AccessTools.Method(typeof(CraftCarrierController), "InGreenDeckEnvelope",
                new[] { typeof(float), typeof(float), typeof(bool).MakeByRefType(), typeof(bool).MakeByRefType() });
            FieldInfo shipField = AccessTools.Field(typeof(CraftCarrierController), "_ship");
            if (target == null || shipField == null || shipField.FieldType != typeof(Ship))
            {
                Debug.LogError($"{LogTag} {name.Name} {name.Version}: CraftCarrierController.InGreenDeckEnvelope(float,float,out bool,out bool) or field _ship not found. Nothing patched; flight deck stays vanilla.");
                return;
            }

            Harmony harmony = new Harmony(HarmonyId);
            try
            {
                harmony.Patch(target, postfix: new HarmonyMethod(typeof(FlightDeckAnySpeedEntry), nameof(InGreenDeckEnvelopePostfix)));
                Debug.Log($"{LogTag} Patches applied: {name.Name} {name.Version}");
            }
            catch (Exception e)
            {
                Debug.LogError($"{LogTag} Harmony patching failed: {e}");
                // Always pass our ID - UnpatchAll() without an ID removes EVERY mod's patches.
                try { harmony.UnpatchAll(HarmonyId); }
                catch (Exception e2) { Debug.LogError($"{LogTag} Unpatch after failure also failed: {e2}"); }
            }
        }

        // Parameter names match the original; out params are taken by ref; no __args (HarmonyX 2.5.5).
        private static void InGreenDeckEnvelopePostfix(CraftCarrierController __instance, Ship ____ship,
            ref bool speedOk, ref bool angleOk, ref bool __result)
        {
            try
            {
                if (!NetworkServer.active) return;      // deck status is decided on the server only
                if (__result) return;                   // vanilla already allows it
                if (____ship == null || !IsMarked(__instance, ____ship)) return;
                if (____ship.Controller == null || ____ship.Controller.IsDocked) return;   // docked stays blocked, as vanilla

                speedOk = true;
                angleOk = true;
                __result = true;
            }
            catch (Exception e)
            {
                Debug.LogError($"{LogTag} InGreenDeckEnvelope postfix failed: {e}");
            }
        }

        private static bool IsMarked(CraftCarrierController carrier, Ship ship)
        {
            if (_marked.TryGetValue(carrier, out MarkerFlag flag)) return flag.Marked;

            bool marked = ship.GetComponentInChildren<FlightDeckAnySpeed>(true) != null
                          || ship.GetComponentInParent<FlightDeckAnySpeed>() != null
                          || (ship.Hull != null && ship.Hull.GetComponentInChildren<FlightDeckAnySpeed>(true) != null);
            _marked.Add(carrier, new MarkerFlag { Marked = marked });
            return marked;
        }
    }
}
