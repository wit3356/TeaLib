// WireStartPatch - tells a wire missile where its wire starts on the launching ship.
//
// Verified in the decompiled vanilla code:
//   Ships.MissileEjector.MissileInstantiated(NetworkPoolable obj, IMissile missile) is protected
//   virtual, runs on the server only (inside MissileEjector.LaunchMissile, started by the
//   launcher on the host), right after the missile is spawned at the ejector and imbued with
//   the ship. RackMissileEjector overrides it and calls base, so the postfix still runs.
//   BaseCellLauncherComponent keeps its cells in the protected abstract property
//   "_allCells" (IReadOnlyList<MissileEjector>), overridden by CellLauncherComponent and
//   ResizableCellLauncherComponent.
//
// The wire starts at the center of ALL cells of the cell launcher that fired (a 16-cell VLS
// = middle of the 16 cells). Tube launchers have one ejector: the wire starts at that tube.
// Small craft pylons (PylonMissileEjector) are not MissileEjectors: those missiles keep the
// default start, which is the craft itself (the missile is imbued with the craft).
//
// Only acts on missiles that carry the wire seeker. Any failure falls back to the launcher's
// center and never breaks a vanilla launch.

using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Mirror;
using Ships;
using UnityEngine;
using Utility;

namespace AndrakeWireSeeker
{
    [HarmonyPatch]
    internal static class Patch_MissileEjectorInstantiated
    {
        static MethodBase TargetMethod() => WirePatchUtil.Require(
            WirePatchUtil.FindDeclared("Ships.MissileEjector", "MissileInstantiated", 2),
            "Ships.MissileEjector.MissileInstantiated");

        static void Postfix(MissileEjector __instance, NetworkPoolable obj)
        {
            try
            {
                if (!NetworkServer.active || __instance == null || obj == null) return;
                RuntimeWireCommandSeeker seeker = obj.GetComponentInChildren<RuntimeWireCommandSeeker>(true);
                if (seeker == null) return;
                seeker.SetWireStartWorld(WireStartUtil.LauncherCellCenter(__instance));
            }
            catch (Exception e)
            {
                WireStartUtil.LogOnce(e);
            }
        }
    }

    internal static class WireStartUtil
    {
        private static MethodInfo _allCellsGetter;
        private static bool _lookupDone;
        private static bool _errorLogged;

        // Center of every cell of the launcher that owns this ejector, or the ejector itself.
        public static Vector3 LauncherCellCenter(MissileEjector ejector)
        {
            Vector3 own = ejector.transform.position;

            BaseCellLauncherComponent launcher = ejector.GetComponentInParent<BaseCellLauncherComponent>();
            if (launcher == null) return own; // tube launcher or unknown parent: this tube

            if (!_lookupDone)
            {
                _lookupDone = true;
                _allCellsGetter = AccessTools.PropertyGetter(typeof(BaseCellLauncherComponent), "_allCells");
                if (_allCellsGetter == null)
                    Debug.LogError("[AndrakeWire] BaseCellLauncherComponent._allCells not found: wires start at the firing cell instead of the launcher's center.");
            }
            if (_allCellsGetter == null) return own;

            IReadOnlyList<MissileEjector> cells = _allCellsGetter.Invoke(launcher, null) as IReadOnlyList<MissileEjector>;
            if (cells == null || cells.Count == 0) return own;

            Vector3 sum = Vector3.zero;
            int count = 0;
            bool containsThis = false;
            for (int i = 0; i < cells.Count; i++)
            {
                MissileEjector cell = cells[i];
                if (cell == null) continue;
                sum += cell.transform.position;
                count++;
                if (cell == ejector) containsThis = true;
            }
            // Safety: only trust the list if the firing cell is in it.
            if (count == 0 || !containsThis) return own;
            return sum / count;
        }

        public static void LogOnce(Exception e)
        {
            if (_errorLogged) return;
            _errorLogged = true;
            Debug.LogError("[AndrakeWire] Error while setting a wire start point (logged once): " + e);
        }
    }
}
