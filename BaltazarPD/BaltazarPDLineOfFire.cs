// BaltazarPDLineOfFire - is anything friendly in the way of a turret's shot? Server only.
//
// Wit, 2026-12-25 (skiffs with flechettes sometimes hit wingmen in big formations): a turret with a wingman in its line
// of fire takes another threat with a clear shot, and holds fire only if there is none.
//
// Why vanilla's check is not enough: RuntimeCraftAmmoWeapon.AimCheck sends ONE thin ray from the muzzle to the lead
// point and looks at the first hit (MunitionsHelpers.CheckFriendlyShipsInWay). It does not see the spread of the gun,
// the width of the shell (a cluster shell hits everything inside its look-ahead sphere, friends too), or a wingman who
// flies into the line while the shell is under way. It also only stops the shot; nothing picks another target.
//
// Two users:
//   Blocked (director, 0.25 s, per possible target): wingmen + friendly ships + obstacles on the way to the lead point.
//   WingmanInBarrelLine (AimCheck postfix, every physics step, only when vanilla would fire): wingmen, along the barrel.
//
// Wingman = any living, flying friendly craft (own or allied, marked or not) except the shooter. Each is treated as a ball
// that keeps its velocity; blocked when the shell's path and the ball come closer than ball radius + shell radius +
// spread at that distance + a margin, up to the lead point. Behind the target is NOT checked: otherwise turrets would
// stop shooting a missile that is flying at a wingman.
//
// Verified in the decompile (ClaudeCode\Nebulous):
//   SpacecraftGroupPooler.Instance.AllActiveGroups; SpacecraftGroup.Members; Spacecraft: Position, Velocity, IsFlying,
//     IsDead, OwnedBy, GetIFF(IPlayer), BoundingRadius (= the LONGEST SIDE of the selection box, so half of it is used).
//   CraftGunWeapon: AimCheckFrom, Muzzles, CheckObstaclesInWay, CheckFriendlyShipsInWay (public fields).
//   IMunition.FlightSpeed; INonphysicalMunition.SphereCast / SphereCastRadius; radii of the cluster and proximity shells
//     (BaltazarPDAccess). Shells do not inherit the shooter's speed in vanilla's own lead maths (Vector3.zero).
//   MathHelpers.RandomRayInCone(direction, halfAngle): +-halfAngle DEGREES in both axes, so up to 1.41x in the corners.
//   Layers (SpecialLayers): Mask_Default = ships and craft, Mask_AvoidanceObstacles = what vanilla's AimCheck linecasts.

using System.Collections.Generic;
using Game;
using Munitions;
using Ships;
using SmallCraft;
using SmallCraft.Components;
using SmallCraft.Components.Runtime;
using UnityEngine;
using Utility;

namespace BaltazarPD
{
    internal static class BaltazarPDLineOfFire
    {
        // Physics rays (ship, obstacle) only for a turret's most urgent targets; the wingman test runs for all of them.
        internal const int MaxRaysPerTurret = 8;

        // Extra room around a wingman, world units. The director asks for a bit more than the trigger, so a turret does
        // not get a target its own trigger then refuses.
        private const float TriggerMargin = 0.5f;
        private const float DirectorMargin = 1f;

        private const float SpreadCorner = 1.4143f;

        private struct Friend
        {
            public Spacecraft Craft;
            public Vector3 Position;
            public Vector3 Velocity;
            public float Radius;
        }

        // Every flying craft of every side, refreshed at most once per physics step.
        private static readonly List<Friend> _craft = new List<Friend>();
        private static float _craftTime = -1f;
        private static readonly RaycastHit[] _hits = new RaycastHit[8];

        // Can this weapon not shoot at the given lead point right now?
        internal static bool Blocked(RuntimeCraftAmmoWeapon weapon, Vector3 leadPoint, bool useRays)
        {
            Spacecraft craft = weapon.OnCraft;
            CraftGunWeapon gun = BaltazarPDAccess.WeaponComponent(weapon);
            if (craft == null || gun == null || gun.AimCheckFrom == null) return false;
            Vector3 from = gun.AimCheckFrom.position;
            Vector3 to = leadPoint - from;
            float distance = to.magnitude;
            if (distance < 0.01f) return false;
            if (WingmanInLine(weapon, craft, gun, from, to / distance, distance, DirectorMargin)) return true;
            if (!useRays) return false;
            if (gun.CheckFriendlyShipsInWay && FriendlyHullInWay(craft, from, to / distance, distance)) return true;
            return gun.CheckObstaclesInWay && Physics.Linecast(craft.Position, leadPoint, SpecialLayers.Mask_AvoidanceObstacles, QueryTriggerInteraction.Ignore);
        }

        // Would a shot fired now, the way the barrel points, meet a wingman before the target?
        internal static bool WingmanInBarrelLine(RuntimeCraftAmmoWeapon weapon)
        {
            Spacecraft craft = weapon.OnCraft;
            CraftGunWeapon gun = BaltazarPDAccess.WeaponComponent(weapon);
            Vector3? pip = weapon.CurrentPIP;
            if (craft == null || gun == null || gun.AimCheckFrom == null || !pip.HasValue) return false;
            Transform barrel = gun.AimCheckFrom;
            return WingmanInLine(weapon, craft, gun, barrel.position, barrel.forward,
                Vector3.Distance(barrel.position, pip.Value), TriggerMargin);
        }

        private static bool WingmanInLine(RuntimeCraftAmmoWeapon weapon, Spacecraft self, CraftGunWeapon gun, Vector3 from,
            Vector3 direction, float distance, float margin)
        {
            RefreshCraft();
            if (_craft.Count < 2) return false;
            IMunition ammo = weapon.CurrentAmmoType;
            if (ammo == null) return false;
            IPlayer owner = self.OwnedBy;
            float room = ShellRadius(ammo) + margin;
            float spread = SpreadPerUnit(gun);
            for (int i = 0; i < _craft.Count; i++)
            {
                Friend f = _craft[i];
                if (ReferenceEquals(f.Craft, self)) continue;
                if (!InPath(f.Position - from, f.Velocity, direction, distance, ammo.FlightSpeed, f.Radius + room, spread)) continue;
                if (f.Craft != null && f.Craft.GetIFF(owner).IsFriendly()) return true;
            }
            return false;
        }

        // Closest approach of a shell (from the origin along direction at shellSpeed, flying `distance`) and a ball moving
        // at `velocity`. Room for spread grows with the distance the shell has flown.
        internal static bool InPath(Vector3 offset, Vector3 velocity, Vector3 direction, float distance, float shellSpeed,
            float radius, float spreadPerUnit)
        {
            float flown;
            Vector3 gap;
            if (shellSpeed > 0.01f)
            {
                Vector3 relative = velocity - direction * shellSpeed;
                float sqr = relative.sqrMagnitude;
                float time = sqr > 0.0001f ? Mathf.Clamp(-Vector3.Dot(offset, relative) / sqr, 0f, distance / shellSpeed) : 0f;
                flown = shellSpeed * time;
                gap = offset + relative * time;
            }
            else
            {
                flown = Mathf.Clamp(Vector3.Dot(offset, direction), 0f, distance);
                gap = offset - direction * flown;
            }
            if (flown <= 0f) return false;   // behind the muzzle, or moving away from the shot
            float room = radius + spreadPerUnit * flown;
            return gap.sqrMagnitude < room * room;
        }

        // A friendly ship (or craft) hull on the straight way to the lead point. Same test as vanilla's
        // CheckFriendlyShipsInWay, but it looks past the shooter's own hull: the turret may still point elsewhere.
        private static bool FriendlyHullInWay(Spacecraft self, Vector3 from, Vector3 direction, float distance)
        {
            int count = Physics.RaycastNonAlloc(from, direction, _hits, distance, SpecialLayers.Mask_Default, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < count; i++)
            {
                Transform root = _hits[i].transform.root;
                if (root == self.transform.root) continue;
                IOwned owned = root.GetComponent<IOwned>();
                if (owned != null && owned.GetIFF(self.OwnedBy).IsFriendly()) return true;
            }
            return false;
        }

        private static float ShellRadius(IMunition ammo)
        {
            if (ammo is LightweightClusterShell cluster) return BaltazarPDAccess.ClusterRadius(cluster);
            if (ammo is LightweightProximityShell proximity) return BaltazarPDAccess.ProximityRadius(proximity);
            return ammo is INonphysicalMunition shell && shell.SphereCast ? shell.SphereCastRadius : 0f;
        }

        // How far a shot can stray sideways per unit flown (worst muzzle of the weapon).
        private static float SpreadPerUnit(CraftGunWeapon gun)
        {
            float degrees = 0f;
            Muzzle[] muzzles = gun.Muzzles;
            for (int i = 0; muzzles != null && i < muzzles.Length; i++)
                if (muzzles[i] is AccuracyMuzzle accuracy) degrees = Mathf.Max(degrees, BaltazarPDAccess.MuzzleSpread(accuracy));
            return Mathf.Tan(Mathf.Clamp(degrees, 0f, 45f) * Mathf.Deg2Rad) * SpreadCorner;
        }

        private static void RefreshCraft()
        {
            float now = Time.fixedTime;
            if (_craftTime == now) return;
            _craftTime = now;
            _craft.Clear();
            SpacecraftGroupPooler pooler = SpacecraftGroupPooler.Instance;
            IReadOnlyList<SpacecraftGroup> groups = pooler != null ? pooler.AllActiveGroups : null;
            if (groups == null) return;
            for (int g = 0; g < groups.Count; g++)
            {
                IEnumerable<Spacecraft> members = groups[g] != null ? groups[g].Members : null;
                if (members == null) continue;
                foreach (Spacecraft craft in members)
                {
                    if (craft == null || craft.IsDead || !craft.IsFlying) continue;
                    _craft.Add(new Friend
                    {
                        Craft = craft, Position = craft.Position, Velocity = craft.Velocity, Radius = craft.BoundingRadius * 0.5f,
                    });
                }
            }
        }
    }
}
