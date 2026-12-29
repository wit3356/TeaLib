// BaltazarPDClientAim - turns the turrets of marked craft on pure clients (graphics only).
//
// Vanilla bug this works around, ONLY for craft with BaltazarPDCraft: RuntimeCraftAmmoWeapon.FixedUpdate returns
// at once when !isServer, so on a dedicated server with separate clients craft turrets never rotate on clients.
// Vanilla and unmarked craft are not touched.
//
// The server syncs each turret's target track ID (BaltazarPDCraft, dirty bit 1). Here the client resolves it with
// SpacecraftGroup.GetSensorTrack(TrackIdentifier) - the same call vanilla's client uses for attack targets in
// Spacecraft.__DoRpcSetAttackTarget - and aims with vanilla's own lead maths from RuntimeCraftAmmoWeapon.AimCheck:
//   pip = MathHelpers.EstimateLeadPosition(_weapon.AimCheckFrom.position, ammo.FlightSpeed, aimPoint,
//                                          target.AbsoluteVelocity, Vector3.zero, out _, target.Age)
//   pip += OnCraft.transform.TransformDirection(_muzzleAimOffset)
//   _weapon.FaceTarget(pip)
// (aimPoint = KnownPosition: vanilla only adds an aim offset for ships and structures. PD never targets them; a
// pilot's TurretLock may be a ship, then the client turret points at the ship's centre. Graphics only: the server's
// aim and hits are vanilla.)
// No weapon state is changed on the client: no SetTargetTrack, no Authorized. Firing and damage stay on the server.
// Synced ID 0 = turret idle on the server, so the client leaves the turret where it is.

using Game.Sensors;
using Munitions;
using SmallCraft;
using SmallCraft.Components;
using SmallCraft.Components.Runtime;
using UnityEngine;
using Utility;

namespace BaltazarPD
{
    internal static class BaltazarPDClientAim
    {
        // Called from the RuntimeCraftAmmoWeapon.FixedUpdate postfix, only when !isServer && NetworkClient.active.
        internal static void Aim(RuntimeCraftAmmoWeapon weapon)
        {
            Spacecraft craft = weapon.OnCraft;
            if (craft == null) return;
            if (!BaltazarPDCraft.TryGet(craft, out BaltazarPDCraft marker)) return;
            if (!BaltazarPDAccess.IsTurret(weapon, out CraftGunTurretWeapon turret)) return;
            if (!marker.TryGetTurretTarget(weapon.ComponentIndex, out ushort trackId)) return;

            SpacecraftGroup group = craft.Group;
            if (group == null) return;
            ITrack target = group.GetSensorTrack(new TrackIdentifier(trackId));
            if (target == null || !target.IsValid) return;   // e.g. a team that cannot see this track

            IMunition ammo = weapon.CurrentAmmoType;
            Transform from = turret.AimCheckFrom;
            if (ammo == null || from == null) return;

            Vector3 pip = MathHelpers.EstimateLeadPosition(from.position, ammo.FlightSpeed, target.KnownPosition,
                target.AbsoluteVelocity, Vector3.zero, out float _, target.Age);
            pip += craft.transform.TransformDirection(BaltazarPDAccess.MuzzleAimOffset(weapon));
            turret.FaceTarget(pip);
        }
    }
}
