// SCMWarheadsEntry - mod entry point for the 0SCMWarheads DLL.
//
// One entry point per DLL, patches ONLY this assembly under its own Harmony ID.
// All-or-nothing: if a patch target is missing after a game update, every patch of this DLL is
// removed. Hybrid warheads then still work, but their proximity fuze cannot tell what the missile
// is after, so a ship-bound missile may fuze on a passing enemy small craft or missile.
//
// Applied identically on dedicated server and clients; nothing here touches graphics.

using System;
using System.Reflection;
using HarmonyLib;
using Modding;
using UnityEngine;

namespace UniversalWarhead
{
  public class SCMWarheadsEntry : IModEntryPoint
  {
    public const string HarmonyId = "andrake.scmwarheads";

    private static bool _done;

    public void PreLoad() { }

    public void PostLoad()
    {
      if (_done) return;
      _done = true;

      Assembly asm = typeof(SCMWarheadsEntry).Assembly;
      Harmony harmony = new Harmony(HarmonyId);
      try
      {
        harmony.PatchAll(asm);
        AssemblyName name = asm.GetName();
        Debug.Log($"[AndrakeSCMWarheads] Patches applied: {name.Name} {name.Version} (MVID {asm.ManifestModule.ModuleVersionId}).");
      }
      catch (Exception e)
      {
        Debug.LogError("[AndrakeSCMWarheads] Harmony patching failed. Hybrid warheads fall back to fuzing on any enemy small craft or missile: " + e);
        // Always pass our ID - UnpatchAll() without an ID removes EVERY mod's patches.
        try { harmony.UnpatchAll(HarmonyId); }
        catch (Exception e2) { Debug.LogError("[AndrakeSCMWarheads] Unpatch after failure also failed: " + e2); }
      }
    }
  }
}
