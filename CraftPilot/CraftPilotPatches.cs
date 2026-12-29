// CraftPilotPatches - all Harmony patches of 0CraftPilot.dll, applied by hand in CraftPilotEntry (exact overloads).
// Every patch only changes behaviour for a craft a player is piloting (server) or for the local pilot (client).

using System;
using System.Reflection;
using HarmonyLib;
using Game;
using Game.Sensors;
using Mirror;
using SmallCraft;
using UI.Controls;
using UnityEngine;

namespace AndrakeCraftPilot
{
    internal static class CraftPilotPatches
    {
        // True while CraftPilotServer.Drive steers, so our own FaceDirection call passes the block below.
        internal static bool Driving;
        // True while CraftPilotServer sets the pilot's lock as the craft's attack target (passes the block below).
        internal static bool Targeting;

        internal static void Apply(Harmony harmony)
        {
            HarmonyMethod floatNav = Prefix(nameof(FloatNav_Prefix));
            HarmonyMethod voidNav = Prefix(nameof(VoidNav_Prefix));
            HarmonyMethod boolNav = Prefix(nameof(BoolNav_Prefix));
            HarmonyMethod key = Prefix(nameof(Key_Prefix));

            harmony.Patch(CraftPilotAccess.FighterStrafeToPoint, prefix: floatNav);
            harmony.Patch(CraftPilotAccess.FighterNavigateToPoint, prefix: floatNav);
            harmony.Patch(CraftPilotAccess.FighterOrbitPoint, prefix: voidNav);
            harmony.Patch(CraftPilotAccess.FighterIdle0, prefix: voidNav);
            harmony.Patch(CraftPilotAccess.FighterIdle2, prefix: voidNav);
            harmony.Patch(CraftPilotAccess.FighterAttackTarget, prefix: boolNav);
            harmony.Patch(CraftPilotAccess.FighterFaceDirection, prefix: voidNav);
            harmony.Patch(CraftPilotAccess.BaseHoldFormation, prefix: voidNav);
            harmony.Patch(CraftPilotAccess.BeginEvasion, prefix: Prefix(nameof(BeginEvasion_Prefix)));
            harmony.Patch(CraftPilotAccess.KeyLevel, prefix: key);
            harmony.Patch(CraftPilotAccess.KeyDown, prefix: key);
            harmony.Patch(CraftPilotAccess.KeyUp, prefix: key);
            harmony.Patch(CraftPilotAccess.AmmoWeaponAimCheck, prefix: Prefix(nameof(GunGateAim_Prefix)));
            harmony.Patch(CraftPilotAccess.AmmoWeaponCanFire, prefix: Prefix(nameof(GunGate_Prefix)));
            harmony.Patch(CraftPilotAccess.SetAttackTargetInternal, prefix: Prefix(nameof(SetAttackTarget_Prefix)));
            harmony.Patch(CraftPilotAccess.PoolAimCheck, prefix: Prefix(nameof(MissileAim_Prefix)));
            harmony.Patch(CraftPilotAccess.GroupCheckWeaponRTB, prefix: Prefix(nameof(WeaponRtb_Prefix)));
            harmony.Patch(CraftPilotAccess.LandStuckTeleport, prefix: Prefix(nameof(StuckTeleport_Prefix)));
            harmony.Patch(CraftPilotAccess.PlayerSetSelected, prefix: Prefix(nameof(SetSelected_Prefix)));
            harmony.Patch(CraftPilotAccess.ClientRegisterSystemHandlers, postfix: new HarmonyMethod(typeof(CraftPilotPatches).GetMethod(nameof(RegisterSystemHandlers_Postfix), BindingFlags.Static | BindingFlags.NonPublic)));
        }

        private static HarmonyMethod Prefix(string name)
        {
            return new HarmonyMethod(typeof(CraftPilotPatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));
        }

        private static bool Blocked(BaseCraftMovement movement)
        {
            return !Driving && NetworkServer.active && CraftPilotServer.IsPiloted(movement);
        }

        // StrafeToPoint / NavigateToPoint return a distance; MaxValue is what vanilla returns while evading.
        private static bool FloatNav_Prefix(BaseCraftMovement __instance, ref float __result)
        {
            if (!Blocked(__instance)) return true;
            __result = float.MaxValue;
            return false;
        }

        private static bool VoidNav_Prefix(BaseCraftMovement __instance)
        {
            return !Blocked(__instance);
        }

        private static bool BoolNav_Prefix(BaseCraftMovement __instance, ref bool __result)
        {
            if (!Blocked(__instance)) return true;
            __result = false;
            return false;
        }

        private static bool BeginEvasion_Prefix(Spacecraft __instance)
        {
            return !(NetworkServer.active && CraftPilotServer.IsPiloted(__instance));
        }

        // Client: while the local player pilots, vanilla key controls go quiet except an allow-list.
        private static bool Key_Prefix(BindableControls control, ref bool __result)
        {
            if (!CraftPilotClient.BlocksControl(control)) return true;
            __result = false;
            return false;
        }

        // Server: on a piloted craft the pilot fires the fixed guns, not the AI. Both vanilla gates (CanFire and AimCheck)
        // answer "armed and trigger held" for fixed Gun-category weapons and "no" for any other ammo weapon on that craft.
        // TURRETS are left to vanilla (Wit 2026-12-18): they share Category Gun, but vanilla AimCheck is what computes
        // the turret's aim point, so gating it froze the turrets. Now they track and fire by themselves: BaltazarPD runs
        // them on a marked craft (PD + the pilot's TurretLock, key C); on an unmarked craft vanilla aims them at the
        // craft's attack target (= the X lock). LMB does not fire turrets. Other craft are untouched.
        private static bool GunGate_Prefix(SmallCraft.Components.Runtime.RuntimeCraftAmmoWeapon __instance, ref bool __result)
        {
            if (!NetworkServer.active) return true;
            ICraftWeapon w = __instance;
            if (!CraftPilotServer.TryGetGunTrigger(w.OnCraft, out bool fire)) return true;
            if (CraftPilotAccess.IsTurret(w)) return true;
            __result = fire && w.Category == CraftWeaponCategory.Gun;
            return false;
        }

        // AimCheck side of the gate, plus the timed fuze (Wit 2026-12-18, flak / timed ammo). Vanilla sets the fuze only
        // inside AimCheck, which the gate skips for pilot-fired guns, so it would keep a stale value. Here, while the
        // trigger is held: fuze = flight time from the muzzle to the lead point of the X lock (same maths as vanilla, so
        // the shell bursts at the intercept point); without a lock, the ammo's full flight time (IMunition.Lifetime).
        // Vanilla still adds the weapon's TimedFuzeAdjustment when the shot leaves (OnShotFired). Ammo without a timed
        // fuze ignores it. Turrets are not gated, so vanilla AimCheck already fuzes them for their own target.
        private static bool GunGateAim_Prefix(SmallCraft.Components.Runtime.RuntimeCraftAmmoWeapon __instance, ref bool __result)
        {
            if (!GunGate_Prefix(__instance, ref __result)) // false = gate answered (piloted craft, not a turret)
            {
                if (__result) SetPilotFuze(__instance);
                return false;
            }
            return true;
        }

        private static void SetPilotFuze(SmallCraft.Components.Runtime.RuntimeCraftAmmoWeapon w)
        {
            Munitions.IMunition ammo = w.CurrentAmmoType;
            if (ammo == null || ammo.FlightSpeed <= 0f) return;
            SmallCraft.Components.CraftGunWeapon gun = CraftPilotAccess.WeaponComponent(w);
            Spacecraft craft = ((ICraftWeapon)w).OnCraft;
            Vector3 from = gun != null && gun.AimCheckFrom != null ? gun.AimCheckFrom.position : craft.transform.position;
            float time;
            if (CraftPilotServer.TryGetLock(craft, out ITrack t) && t != null && t.IsValid)
                global::Utility.MathHelpers.EstimateLeadPosition(from, ammo.FlightSpeed, t.KnownPosition, t.AbsoluteVelocity, Vector3.zero, out time, t.Age);
            else
                time = ammo.Lifetime; // no lock: full flight time (Wit 2026-12-18)
            CraftPilotAccess.SetFuzeTime(w, time);
        }

        // Server: on a piloted craft only the pilot picks the attack target (X lock). AI orders set it every tick
        // (AttackTargetTask, order change), so their calls are dropped. Clearing still passes when the pilot holds no
        // valid lock or the craft is dead (vanilla clears an invalid target and on destruction).
        private static bool SetAttackTarget_Prefix(Spacecraft __instance, ITrack target)
        {
            if (Targeting || !NetworkServer.active) return true;
            if (!CraftPilotServer.TryGetLock(__instance, out ITrack lockTrack)) return true;
            if (target != null) return false;
            return lockTrack == null || !lockTrack.IsValid || __instance.IsDead;
        }

        // Server: the AI never launches missiles from a piloted craft (its launch needs pool AimCheck). The pilot fires
        // with RMB through CraftPilotServer, which does not call AimCheck.
        private static bool MissileAim_Prefix(object __instance, ref bool __result)
        {
            if (!NetworkServer.active || !(__instance is ICraftWeapon w) || !CraftPilotServer.IsPiloted(w.OnCraft)) return true;
            __result = false;
            return false;
        }

        // Server: no automatic weapon RTB (Skosh / Winchester) while the lead is piloted (Wit 2026-12-18: RTB only when
        // the pilot leaves or presses the RTB key). Vanilla only remembers the weapon state inside CheckWeaponRTB, so the
        // check made on release still sees the change. Bingo fuel is NOT blocked: it forces RTB and the pilot goes to
        // ride-along (CraftPilotServer.Check).
        private static bool WeaponRtb_Prefix(SpacecraftGroup __instance)
        {
            return !(NetworkServer.active && __instance != null && CraftPilotServer.IsPiloted(__instance.LeadCraft));
        }

        // Server: a return-to-base order (fuel, manual) never teleports a piloted flight to its carrier.
        // UNTESTED: what the landing sequence does if the pilot flies into the carrier's landing pattern.
        private static bool StuckTeleport_Prefix(object __instance)
        {
            if (!NetworkServer.active) return true;
            SpacecraftGroup g = CraftPilotAccess.LandTaskGroup.GetValue(__instance) as SpacecraftGroup;
            return !(g != null && CraftPilotServer.IsPiloted(g.LeadCraft));
        }

        // Client: while the local player pilots, nothing can be selected (clearing is still allowed). That keeps the
        // vanilla craft info bar, the right-click order gizmo and the selection ring away.
        private static bool SetSelected_Prefix(ISelectable selector)
        {
            return !(selector != null && CraftPilotClient.Viewing);
        }

        private static void RegisterSystemHandlers_Postfix()
        {
            try
            {
                CraftPilotNet.RegisterClientHandler();
            }
            catch (Exception e)
            {
                UnityEngine.Debug.LogError("[CraftPilot] Client handler registration failed: " + e);
            }
        }
    }
}
