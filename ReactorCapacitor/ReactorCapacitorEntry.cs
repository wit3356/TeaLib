// ReactorCapacitorEntry - mod entry point for 0ReactorCapacitor.dll.
//
// One entry point per DLL, own Harmony ID, all-or-nothing: every target and field is looked up first; if any is
// missing nothing is patched. If patching throws, every patch of THIS ID is removed again. Errors are logged.
//
// Patches:
//   Ship.SpawnAndAllocateResources()          postfix  map the ship's Power pool to its capacitors (CapacitorPower)
//   ResourcePool.TickConsumers()              prefix   offer stored power before consumers draw
//   ResourcePool.TickConsumers()              postfix  server: discharge what was drawn, charge from surplus, sync
//   Mirror NetworkClient.RegisterSystemHandlers(bool) postfix  register the client message handler (CapacitorSync)
// Only ships with a CapacitorComponent are touched; every other pool returns at the first lookup.
//
// Patch params: __instance / __state only (no __args; players run HarmonyX 2.5.5).

#nullable enable

using System;
using System.Reflection;
using HarmonyLib;
using Mirror;
using Modding;
using Ships;
using UnityEngine;

namespace AndrakeCapacitor
{
    public class ReactorCapacitorEntry : IModEntryPoint
    {
        public const string HarmonyId = "andrake.reactorcapacitor";
        public const string LogTag = "[ReactorCapacitor]";

        private static bool _done;

        public void PreLoad() { }

        public void PostLoad()
        {
            if (_done) return;
            _done = true;

            AssemblyName name = typeof(ReactorCapacitorEntry).Assembly.GetName();

            MethodInfo spawn = AccessTools.Method(typeof(Ship), "SpawnAndAllocateResources", Type.EmptyTypes);
            MethodInfo tick = AccessTools.Method(typeof(ResourcePool), "TickConsumers", Type.EmptyTypes);
            MethodInfo register = AccessTools.Method(typeof(NetworkClient), "RegisterSystemHandlers", new[] { typeof(bool) });
            FieldInfo deferred = AccessTools.Field(typeof(ResourcePool), "_deferredConsumed");
            if (spawn == null || tick == null || register == null || deferred == null || deferred.FieldType != typeof(int))
            {
                Debug.LogError($"{LogTag} {name.Name} {name.Version}: a target was not found " +
                               $"(Ship.SpawnAndAllocateResources={spawn != null}, ResourcePool.TickConsumers={tick != null}, " +
                               $"NetworkClient.RegisterSystemHandlers={register != null}, ResourcePool._deferredConsumed={deferred != null}). " +
                               "Nothing patched; capacitors do nothing.");
                return;
            }
            CapacitorPower.DeferredConsumedField = deferred;
            CapacitorSync.InstallSerializers();

            Harmony harmony = new Harmony(HarmonyId);
            try
            {
                harmony.Patch(spawn, postfix: new HarmonyMethod(typeof(CapacitorPower), nameof(CapacitorPower.SpawnAndAllocateResourcesPostfix)));
                harmony.Patch(tick,
                    prefix: new HarmonyMethod(typeof(CapacitorPower), nameof(CapacitorPower.TickConsumersPrefix)),
                    postfix: new HarmonyMethod(typeof(CapacitorPower), nameof(CapacitorPower.TickConsumersPostfix)));
                harmony.Patch(register, postfix: new HarmonyMethod(typeof(ReactorCapacitorEntry), nameof(RegisterSystemHandlersPostfix)));
                Debug.Log($"{LogTag} Patches applied: {name.Name} {name.Version}");
            }
            catch (Exception e)
            {
                Debug.LogError($"{LogTag} Harmony patching failed: {e}");
                // Always pass our ID - UnpatchAll() without an ID removes EVERY mod's patches.
                try { harmony.UnpatchAll(HarmonyId); }
                catch (Exception e2) { Debug.LogError($"{LogTag} Unpatch after failure also failed: {e2}"); }
                return;
            }

            // Already connected when the mod loaded (unlikely): register now.
            if (NetworkClient.active)
            {
                CapacitorSync.RegisterClientHandler();
            }
        }

        private static void RegisterSystemHandlersPostfix()
        {
            CapacitorSync.RegisterClientHandler();
        }
    }
}
