// HybridFuzePatches - per-missile proximity fuze check for HybridWarheadDescriptor.
//
// Vanilla (verified in decompile):
//   * ModularMissile.ProcessCollision calls RuntimeMissileWarhead.ShouldFuzeOnTarget(hitInfo, trigger)
//     on the server only, before any detonation.
//   * RuntimeMissileWarhead.ShouldFuzeOnTarget just forwards to _descriptor.ShouldFuzeOnTarget(hitInfo, trigger),
//     which has no missile reference. The descriptor is shared by every pooled missile of one design.
//   * RuntimeMissileWarhead.OnUnpooled runs each time the missile is taken from the pool.
//
// So for hybrid warheads only, the prefix calls ShouldFuzeOnTargetFor with this warhead's own missile.
// Every other warhead runs vanilla untouched (prefix returns true).
//
// Server/client: the fuze prefix only ever runs on the server (ProcessCollision returns early
// otherwise). The OnUnpooled postfix runs wherever missiles are unpooled; it only clears a
// managed table entry, nothing graphical or networked.

using System.Reflection;
using Game;
using HarmonyLib;
using Munitions;
using Munitions.ModularMissiles.Descriptors.Warheads;
using Munitions.ModularMissiles.Runtime;

namespace UniversalWarhead
{
  [HarmonyPatch]
  internal static class HybridShouldFuzePatch
  {
    private static MethodBase TargetMethod()
    {
      MethodInfo m = AccessTools.DeclaredMethod(typeof(RuntimeMissileWarhead), nameof(RuntimeMissileWarhead.ShouldFuzeOnTarget),
        new[] { typeof(MunitionHitInfo), typeof(bool) });
      if (m == null)
        throw new System.MissingMethodException("RuntimeMissileWarhead.ShouldFuzeOnTarget(MunitionHitInfo, bool) not found");
      if (AccessTools.Field(typeof(RuntimeMissileWarhead), "_descriptor") == null)
        throw new System.MissingFieldException("RuntimeMissileWarhead._descriptor not found");
      return m;
    }

    // ____descriptor = Harmony injection of the private field RuntimeMissileWarhead._descriptor.
    private static bool Prefix(RuntimeMissileWarhead __instance, BaseWarheadDescriptor ____descriptor,
                               MunitionHitInfo hitInfo, bool trigger, ref bool __result)
    {
      if (!(____descriptor is HybridWarheadDescriptor hybrid))
        return true; // not ours: vanilla
      __result = hybrid.ShouldFuzeOnTargetFor(__instance.Missile, hitInfo, trigger);
      return false;
    }
  }

  [HarmonyPatch]
  internal static class HybridUnpooledPatch
  {
    private static MethodBase TargetMethod()
    {
      MethodInfo m = AccessTools.DeclaredMethod(typeof(RuntimeMissileWarhead), nameof(RuntimeMissileWarhead.OnUnpooled), new System.Type[0]);
      if (m == null)
        throw new System.MissingMethodException("RuntimeMissileWarhead.OnUnpooled() not found");
      return m;
    }

    private static void Postfix(RuntimeMissileWarhead __instance, BaseWarheadDescriptor ____descriptor)
    {
      if (____descriptor is HybridWarheadDescriptor)
        HybridWarheadDescriptor.ClearProgrammedTarget(__instance.Missile);
    }
  }
}
