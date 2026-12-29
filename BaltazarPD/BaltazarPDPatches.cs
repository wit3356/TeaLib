// BaltazarPDPatches - all Harmony patches of 0BaltazarPD. Every patch returns at once for craft without
// BaltazarPDCraft, so vanilla and unmarked craft behave exactly as before.
//
// Verified targets (ClaudeCode\Nebulous):
//   RuntimeCraftAmmoWeapon: protected virtual void FixedUpdate(). RuntimeCraftDiscreteWeapon overrides it and
//     calls base.FixedUpdate(); Continuous/Burst do not override. One postfix on the base covers all of them.
//   Spacecraft: private void __DoRpcSetAttackTarget(TrackIdentifier? trackId). Runs on the server (from
//     SetAttackTargetInternal) and on pure clients (UserCode_RpcSetAttackTarget). Calls SetTargetTrack /
//     ClearTargetTrack on every weapon when the attack target changes.
//   Spacecraft: public Vector3? AttackTargetPIP(bool fallbackToTruePosition = false). Returns the CurrentPIP of
//     the first weapon (priority order) with CurrentPIP && !Empty && ReadyToFire && Authorized. Movement steers
//     with it (BaseCraftMovement, FighterMovement, SkiffMovement). A BaltazarPD turret aimed at a PD target would
//     otherwise drag the craft's attack run toward that target, so for marked craft turrets whose target is not
//     the attack target are skipped there.
//   RuntimeCraftAmmoWeapon: protected virtual bool CanFire() => this.Authorized (Burst override calls base).
//   RuntimeCraftAmmoWeapon: protected virtual bool AimCheck() (no overrides). It builds the PIP from the private
//     GetAimPoint() = _target.KnownPosition + _target.Trackable.Rotation * (OnCraft.SusbsystemTargetLocalPosition
//     ?? _aimOffset). Spacecraft.UpdateSubsystemAimpoint sets that subsystem point at the start of every attack run
//     on a ship when the flight has a subsystem target picked, and vanilla adds it to EVERY weapon target.
//   CraftInfoBar: private void MatchAllButtons() (called from Open and on posture/RTB changes), public void Close().
//   BaseCraftMovement: protected void FaceDirection(Vector3 targetDirection, Vector3 up, float turnRate). Every
//     facing change of every craft goes through it (SkiffMovement calls it from StrafeToPoint, OrbitPointInternal and
//     its public FaceDirection(Vector3, Vector3) override, which landing uses). Server only drives movement.
//   GuardShipTask: public override void FixedUpdate() (run by SpacecraftGroup.FixedUpdate only when isServer).
//   SpacecraftGroup: private void CheckStanceActions() (server, every 1 s: guard auto-attack, Aggressive attack
//     nearest); private void HandleMemberAttacked(Spacecraft) (counterattack when a member starts evading).

using System.Collections.Generic;
using Game.Orders.CraftTasks;
using Game.Sensors;
using Game.UI;
using HarmonyLib;
using Mirror;
using SmallCraft;
using SmallCraft.Components.Runtime;
using UnityEngine;

namespace BaltazarPD
{
    [HarmonyPatch(typeof(RuntimeCraftAmmoWeapon), "FixedUpdate")]
    internal static class BaltazarPDWeaponFixedUpdatePatch
    {
        private static void Postfix(RuntimeCraftAmmoWeapon __instance)
        {
            // Graphics only, and only where vanilla does nothing: pure clients.
            if (__instance.isServer || !NetworkClient.active) return;
            BaltazarPDClientAim.Aim(__instance);
        }
    }

    // Server gameplay. Vanilla: protected virtual bool CanFire() => this.Authorized; RuntimeCraftBurstWeapon
    // overrides it and calls base.CanFire() inside its burst timing, so patching the base keeps burst timing.
    // For a marked craft's turret that BaltazarPD has given a target, a weapon that vanilla switched off
    // AUTOMATICALLY (ship attack, ammo not recommended vs ships) may still fire at that target. A group switched
    // off by hand (ManuallyDeAuthed) stays off. Weapon.Authorized itself is never written.
    [HarmonyPatch(typeof(RuntimeCraftAmmoWeapon), "CanFire")]
    internal static class BaltazarPDCanFirePatch
    {
        private static void Postfix(RuntimeCraftAmmoWeapon __instance, ref bool __result)
        {
            if (__result || !__instance.isServer) return;
            Spacecraft craft = __instance.OnCraft;
            if (!BaltazarPDCraft.TryGet(craft, out BaltazarPDCraft marker)) return;
            if (!BaltazarPDAccess.IsTurret(__instance, out _)) return;
            if (!marker.Assignments.TryGetValue(__instance, out BaltazarPDCraft.TurretAssignment a) || a.Track == null) return;
            if (BaltazarPDAccess.WeaponTarget(__instance) != a.Track) return;   // only at the target we gave it
            if (!BaltazarPDAccess.TurretAllowed(craft, __instance)) return;     // manual switch-off wins
            __result = true;
        }
    }

    // PD aim fix (review 2026-12-17). During a ship strike with a subsystem target picked, vanilla would add the
    // ship's subsystem offset (turned by the MISSILE's rotation) to the aim point of a turret BaltazarPD gave a
    // missile or craft, so the turret aims beside it and AimCheck may never let it fire. For a marked craft's turret
    // whose target is not the craft's attack target, the subsystem point is hidden for the length of AimCheck only
    // (field written directly, not through the SyncVar setter, so nothing is marked dirty) and put back in the
    // finalizer, even if AimCheck throws. GetAimPoint is not patched itself because it is small and private (could be
    // inlined). Vanilla and unmarked craft, and turrets shooting the attack target, are untouched.
    [HarmonyPatch(typeof(RuntimeCraftAmmoWeapon), "AimCheck")]
    internal static class BaltazarPDAimCheckPatch
    {
        private static void Prefix(RuntimeCraftAmmoWeapon __instance, out Vector3? __state)
        {
            __state = null;
            Spacecraft craft = __instance.OnCraft;
            if (!BaltazarPDCraft.TryGet(craft, out _)) return;
            if (!BaltazarPDAccess.IsTurret(__instance, out _)) return;
            ITrack target = BaltazarPDAccess.WeaponTarget(__instance);
            if (target == null || target == craft.AttackTarget) return;
            ref Vector3? subsystem = ref BaltazarPDAccess.SubsystemAimPoint(craft);
            if (!subsystem.HasValue) return;
            __state = subsystem;
            subsystem = null;
        }

        // Wingman in the line of fire (Wit, 2026-12-25): vanilla said "fire", but our turret holds while a friendly craft
        // is, or will be when the shell gets there, inside the shot. Checked every physics step on the server, along
        // the barrel's real direction. The director meanwhile gives the turret another target with a clear shot.
        private static void Postfix(RuntimeCraftAmmoWeapon __instance, ref bool __result)
        {
            if (!__result || !__instance.isServer) return;
            if (!BaltazarPDCraft.TryGet(__instance.OnCraft, out _)) return;
            if (!BaltazarPDAccess.IsTurret(__instance, out _)) return;
            if (BaltazarPDLineOfFire.WingmanInBarrelLine(__instance)) __result = false;
        }

        private static void Finalizer(RuntimeCraftAmmoWeapon __instance, Vector3? __state)
        {
            if (!__state.HasValue) return;
            Spacecraft craft = __instance.OnCraft;
            if (craft != null) BaltazarPDAccess.SubsystemAimPoint(craft) = __state;
        }
    }

    [HarmonyPatch(typeof(Spacecraft), "__DoRpcSetAttackTarget")]
    internal static class BaltazarPDAttackTargetPatch
    {
        private static void Postfix(Spacecraft __instance)
        {
            // Gameplay: server only. On clients vanilla's SetTargetTrack has no visible effect (turrets are aimed
            // from our synced targets instead).
            if (!__instance.isServer) return;
            if (!BaltazarPDCraft.TryGet(__instance, out BaltazarPDCraft marker)) return;
            BaltazarPDDirector.ReapplyAfterAttackTargetChange(__instance, marker);
        }
    }

    [HarmonyPatch(typeof(Spacecraft), nameof(Spacecraft.AttackTargetPIP))]
    internal static class BaltazarPDAttackPipPatch
    {
        private static void Postfix(Spacecraft __instance, bool fallbackToTruePosition, ref Vector3? __result)
        {
            if (!__result.HasValue) return;                       // no attack target
            if (!BaltazarPDCraft.TryGet(__instance, out _)) return;
            ITrack attack = __instance.AttackTarget;
            IReadOnlyList<ICraftWeapon> weapons = __instance.Weapons;
            if (attack == null || weapons == null) return;

            // Same search as vanilla, minus our turrets that are busy with something else.
            for (int i = 0; i < weapons.Count; i++)
            {
                ICraftWeapon x = weapons[i];
                if (x is RuntimeCraftAmmoWeapon ammo && BaltazarPDAccess.IsTurret(ammo, out _)
                    && BaltazarPDAccess.WeaponTarget(ammo) != attack)
                    continue;
                Vector3? pip = x.CurrentPIP;
                if (pip.HasValue && !x.Empty && x.ReadyToFire && x.Authorized)
                {
                    __result = pip;
                    return;
                }
            }
            __result = fallbackToTruePosition ? attack.TruePosition : attack.KnownPosition;
        }
    }

    // PD facing (close PD guard mode): for a marked skiff with a facing pick from the director, swap vanilla's wanted
    // facing for one that puts the most turrets on the most urgent threat in reach (TURN YES), or otherwise turns
    // the best turret side away from the guarded ship (ROT OUT), matches the ship's heading (ROT HDG) or its movement
    // direction (ROT MOV). Turn rate
    // stays vanilla. Everything else
    // (unmarked craft, fighters, other orders, GRD OFF, attack runs, landing, evasion) gets vanilla's arguments.
    [HarmonyPatch(typeof(BaseCraftMovement), "FaceDirection", new[] { typeof(Vector3), typeof(Vector3), typeof(float) })]
    internal static class BaltazarPDFaceDirectionPatch
    {
        private static void Prefix(BaseCraftMovement __instance, ref Vector3 targetDirection, ref Vector3 up)
        {
            if (!__instance.isServer) return;
            Spacecraft craft = BaltazarPDAccess.MovementCraft(__instance);
            if (!BaltazarPDCraft.TryGet(craft, out BaltazarPDCraft marker)) return;
            if (BaltazarPDPilot.IsPiloted(craft)) return;   // a player flies it (pilot mod): never fight their aim
            bool hasPick = marker.FaceTrack != null || marker.FaceOutward || marker.FaceHeading || marker.FaceMovement;
            Vector3 forward = Vector3.zero, newUp = Vector3.up;
            bool applied = hasPick && BaltazarPDFacing.TryGetFacing(marker, __instance.transform, out forward, out newUp);
            if (!applied) return;
            targetDirection = forward;
            up = newUp;
        }
    }

    // Close PD guard station (GRD): a flight in close mode (BaltazarPDGuardStation.TryGetCloseGuard) holds a point just
    // outside the guarded ship's hull on the threat side instead of vanilla's 750-1250 m orbit/interpose. Beyond the
    // 125 unit leash, and for every flight not in close mode, vanilla's FixedUpdate runs unchanged.
    [HarmonyPatch(typeof(GuardShipTask), nameof(GuardShipTask.FixedUpdate))]
    internal static class BaltazarPDGuardShipPatch
    {
        private static bool Prefix(GuardShipTask __instance)
        {
            if (!NetworkServer.active) return true;
            SpacecraftGroup group = BaltazarPDAccess.GuardTaskGroup(__instance);
            return !BaltazarPDGuardStation.RunStation(__instance, group);
        }
    }

    // Close PD guard: no auto-chase (Wit, 2026-12-14). Skips vanilla's guard auto-attack and the Aggressive stance's
    // "attack nearest" for SKIFF flights in close mode only (other craft keep vanilla's chase, Wit 2026-12-15).
    // Orders the player gives still work (they end the guard order).
    [HarmonyPatch(typeof(SpacecraftGroup), "CheckStanceActions")]
    internal static class BaltazarPDStanceActionsPatch
    {
        private static bool Prefix(SpacecraftGroup __instance)
        {
            if (!NetworkServer.active) return true;
            return !BaltazarPDGuardStation.SkipsChase(__instance);
        }
    }

    // Close PD guard: no counterattack when a member starts evading, so a skiff flight stays on station.
    [HarmonyPatch(typeof(SpacecraftGroup), "HandleMemberAttacked", new[] { typeof(Spacecraft) })]
    internal static class BaltazarPDMemberAttackedPatch
    {
        private static bool Prefix(SpacecraftGroup __instance)
        {
            if (!NetworkServer.active) return true;
            return !BaltazarPDGuardStation.SkipsChase(__instance);
        }
    }

    [HarmonyPatch(typeof(CraftInfoBar), "MatchAllButtons")]
    internal static class BaltazarPDMatchAllButtonsPatch
    {
        private static void Postfix(CraftInfoBar __instance)
        {
            BaltazarPDPanel.OnMatchAllButtons(__instance);
        }
    }

    [HarmonyPatch(typeof(CraftInfoBar), nameof(CraftInfoBar.Close))]
    internal static class BaltazarPDCloseBarPatch
    {
        private static void Prefix(CraftInfoBar __instance)
        {
            BaltazarPDPanel.OnClose(__instance);
        }
    }
}
