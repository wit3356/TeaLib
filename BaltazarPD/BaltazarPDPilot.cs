// BaltazarPDPilot - soft link to a future pilot mod (Wit, 2026-12-16). Server only.
//
// When a player flies a craft by hand, BaltazarPD must not steer it: the PD facing (FaceDirection prefix) and the close
// guard station (GuardShipTask.FixedUpdate prefix, incl. the speed cap) step aside for that craft. Everything else
// (turret targets, radar lock, CanFire, attack PIP) works the same under a pilot, plus the pilot's TurretLock.
//
// TurretLock (Wit 2026-12-18): the pilot marks a track with C; it sits in the component's public ITrack field or
// property "TurretLock" (optional: an older pilot mod without it just has no TurretLock). The director gives it to
// every turret of that craft that can reach it (BaltazarPDTargeting.CanTakeTurretLock), before normal PD ranking.
//
// No DLL reference either way (Wit chose a check by component name): the pilot mod puts a component whose class is
// named exactly "PilotCraft" (any namespace) on the craft ROOT (same GameObject as Spacecraft), with a public bool
// field or property "IsPiloted". The pilot mod must set it on the SERVER (that is where these checks run).
// Without the pilot mod nothing is found and nothing changes. If the class or member is renamed there, this check
// silently stops working, so both names are a contract between the two mods.
//
// Lookup: the type is searched ONCE in the loaded assemblies, on the first check (in a match, so every mod DLL is
// loaded by then). Not found = no pilot mod, and every later check returns false at once. Per craft: typed
// GetComponent, then the cached member.

using System;
using System.Reflection;
using Game.Sensors;
using SmallCraft;
using UnityEngine;

namespace BaltazarPD
{
    internal static class BaltazarPDPilot
    {
        public const string ComponentTypeName = "PilotCraft";
        public const string FlagMemberName = "IsPiloted";
        public const string TurretLockMemberName = "TurretLock";

        private static Type _type;
        private static FieldInfo _field;
        private static PropertyInfo _property;
        private static FieldInfo _lockField;
        private static PropertyInfo _lockProperty;
        private static bool _searched;
        private static bool _loggedError;

        // True when the craft carries the pilot mod's component and it says a player is flying it.
        internal static bool IsPiloted(Spacecraft craft)
        {
            if (craft == null || !Resolve()) return false;
            try
            {
                Component c = craft.GetComponent(_type);
                if (c == null) return false;
                object value = _field != null ? _field.GetValue(c) : _property.GetValue(c, null);
                return value is bool b && b;
            }
            catch (Exception e)
            {
                if (!_loggedError)
                {
                    _loggedError = true;
                    Debug.LogError("[BaltazarPD] Reading " + ComponentTypeName + "." + FlagMemberName + " failed (logged once): " + e);
                }
                return false;
            }
        }

        // The pilot's TurretLock on a piloted craft, else null. Not checked for validity here (the director does).
        internal static ITrack TurretLock(Spacecraft craft)
        {
            if (craft == null || !Resolve() || (_lockField == null && _lockProperty == null)) return null;
            try
            {
                Component c = craft.GetComponent(_type);
                if (c == null) return null;
                object flag = _field != null ? _field.GetValue(c) : _property.GetValue(c, null);
                if (!(flag is bool b) || !b) return null;
                object value = _lockField != null ? _lockField.GetValue(c) : _lockProperty.GetValue(c, null);
                return value as ITrack;
            }
            catch (Exception e)
            {
                if (!_loggedError)
                {
                    _loggedError = true;
                    Debug.LogError("[BaltazarPD] Reading " + ComponentTypeName + "." + TurretLockMemberName + " failed (logged once): " + e);
                }
                return null;
            }
        }

        private static bool Resolve()
        {
            if (_type != null) return true;
            if (_searched) return false;
            _searched = true;

            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types; }
                catch (Exception) { continue; }
                if (types == null) continue;

                for (int i = 0; i < types.Length; i++)
                {
                    Type t = types[i];
                    if (t == null || t.Name != ComponentTypeName || !typeof(Component).IsAssignableFrom(t)) continue;

                    const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
                    FieldInfo field = t.GetField(FlagMemberName, flags);
                    PropertyInfo property = field == null ? t.GetProperty(FlagMemberName, flags) : null;
                    if (field != null && field.FieldType != typeof(bool)) field = null;
                    if (property != null && (property.PropertyType != typeof(bool) || !property.CanRead)) property = null;
                    if (field == null && property == null)
                    {
                        Debug.LogWarning($"[BaltazarPD] Found {t.FullName} but it has no public bool {FlagMemberName}; piloted craft are not detected.");
                        continue;
                    }

                    _type = t;
                    _field = field;
                    _property = property;

                    // Optional TurretLock member (public ITrack field or readable property).
                    _lockField = t.GetField(TurretLockMemberName, flags);
                    if (_lockField != null && _lockField.FieldType != typeof(ITrack)) _lockField = null;
                    _lockProperty = _lockField == null ? t.GetProperty(TurretLockMemberName, flags) : null;
                    if (_lockProperty != null && (_lockProperty.PropertyType != typeof(ITrack) || !_lockProperty.CanRead)) _lockProperty = null;

                    Debug.Log($"[BaltazarPD] Pilot mod found ({t.FullName}.{FlagMemberName}): piloted craft are left to the pilot."
                        + (_lockField != null || _lockProperty != null ? " TurretLock supported." : " No TurretLock member."));
                    return true;
                }
            }
            return false;
        }
    }
}
