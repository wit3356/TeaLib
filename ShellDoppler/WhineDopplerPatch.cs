// WhineDopplerPatch - sets the Doppler level of a lightweight shell's flight howl.
//
// Vanilla (verified in decompile): LightweightKineticMunitionContainer.ApplyTemplateInternal(Guid)
// sets _appliedTemplate, sets _audioSource.clip = template.Whine and plays it. It runs on the server
// directly (ApplyTemplate) and on clients through RpcApplyTemplate. No vanilla code sets dopplerLevel;
// the value comes from the container prefab.
//
// The container is pooled and shared by ALL lightweight shells, so we remember the prefab's own
// dopplerLevel the first time we see each AudioSource and put it back for shells that do not
// implement IWhineDopplerOverride. Otherwise vanilla shells reusing the container would keep ours.
//
// Audio only: runs only where NetworkClient.active (host or client), never on a headless server.
// Nothing is networked; each client sets its own AudioSource.

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mirror;
using Munitions;
using UnityEngine;

namespace AndrakeShellDoppler
{
    [HarmonyPatch]
    internal static class WhineDopplerPatch
    {
        private static FieldInfo _fAudioSource;
        private static FieldInfo _fAppliedTemplate;

        // Prefab dopplerLevel per container AudioSource, captured before we ever change it.
        private static readonly ConditionalWeakTable<AudioSource, StrongBox<float>> _original =
            new ConditionalWeakTable<AudioSource, StrongBox<float>>();

        private static MethodBase TargetMethod()
        {
            _fAudioSource = Require(AccessTools.Field(typeof(LightweightKineticMunitionContainer), "_audioSource"), "_audioSource");
            _fAppliedTemplate = Require(AccessTools.Field(typeof(LightweightKineticMunitionContainer), "_appliedTemplate"), "_appliedTemplate");
            MethodInfo m = AccessTools.DeclaredMethod(typeof(LightweightKineticMunitionContainer), "ApplyTemplateInternal", new[] { typeof(Guid) });
            if (m == null)
                throw new MissingMethodException("LightweightKineticMunitionContainer.ApplyTemplateInternal(Guid) not found");
            return m;
        }

        private static T Require<T>(T member, string name) where T : class
        {
            if (member == null)
                throw new MissingFieldException("LightweightKineticMunitionContainer." + name + " not found");
            return member;
        }

        private static void Postfix(LightweightKineticMunitionContainer __instance)
        {
            if (!NetworkClient.active) return; // audio is client-only

            AudioSource source = _fAudioSource.GetValue(__instance) as AudioSource;
            if (source == null) return;

            StrongBox<float> original = _original.GetValue(source, s => new StrongBox<float>(s.dopplerLevel));

            source.dopplerLevel = _fAppliedTemplate.GetValue(__instance) is IWhineDopplerOverride custom
                ? custom.WhineDopplerLevel
                : original.Value;
        }
    }
}
