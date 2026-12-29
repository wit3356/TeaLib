// NestedSocketRegistry - all logic for sockets that live inside a fitted component (NestedSocketHost).
//
// Verified vanilla facts this relies on (decompile, 2026-12-18):
//   - BaseHull._socketLookup (Dictionary<string, HullSocket>) is built once from the hull's own sockets and never
//     rebuilt; AllSockets, GetSocket, AllComponents, save (Ship SocketMap) and load all go through it.
//   - HullSocket._key is a serialized string, so two copies of one prefab share keys -> must be rekeyed.
//   - HullSocket.SetComponent instantiates the component under the socket; the child sockets' Awake finds the hull
//     with GetComponentInParent<BaseHull>.
//   - Ship.SetSocketComponent unhooks weapon groups / magazines / hangars before BaseHull.SetSocketComponent.
//   - HullPartResourceConnected.UpdateWorkingState is the only place that turns IsDoingWork on; it runs every
//     0.25 s on server AND clients (ShipController.CoroutineInternalTick -> Ship.RunResourceTick).
//   - Part network ids (HullComponentRouter.RegisterPart) are handed out in AllParts order after loading, so the
//     lookup must be built the same way on server and clients: it is, because both load the same SocketMap.
//   - DC board pieces (ShipStatusDisplayPart._partKeys) list socket keys; one piece may hold several keys.

using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using FleetEditor;
using Game.UI;
using HarmonyLib;
using Ships;
using UnityEngine;

namespace AndrakeNestedSockets
{
    internal static class NestedSocketRegistry
    {
        internal const string LogTag = "[AndrakeNestedSockets]";

        private static readonly FieldInfo _fSocketKey = AccessTools.Field(typeof(HullSocket), "_key");
        private static readonly FieldInfo _fSocketEditorMode = AccessTools.Field(typeof(HullSocket), "_editorMode");
        private static readonly FieldInfo _fSocketLookup = AccessTools.Field(typeof(BaseHull), "_socketLookup");
        private static readonly MethodInfo _mSetIsDoingWork = AccessTools.Method(typeof(HullPart), "SetIsDoingWork", new[] { typeof(bool) });
        private static readonly MethodInfo _mDisplays = AccessTools.PropertyGetter(typeof(ShipStatusDisplay), "_displays");
        private static readonly FieldInfo _fPartKeys = AccessTools.Field(typeof(ShipStatusDisplayPart), "_partKeys");
        private static readonly FieldInfo _fShipEditorPane = AccessTools.Field(typeof(FleetCompositionSubmodeController), "_shipEditorPane");
        private static readonly FieldInfo _fSocketOutlines = AccessTools.Field(typeof(FleetCompositionSubmodeController), "_socketOutlines");
        // SocketOutlineManager derives from a Shapes type; reached by reflection so this DLL needs no Shapes reference.
        private static readonly MethodInfo _mSetSockets = AccessTools.Method(AccessTools.TypeByName("FleetEditor.SocketOutlineManager"), "SetSockets", new[] { typeof(HullSocket[]) });

        // Child socket -> host that owns it.
        private static readonly Dictionary<HullSocket, NestedSocketHost> _hostBySocket = new Dictionary<HullSocket, NestedSocketHost>();
        // Hulls (fleet editor only) whose socket list changed and whose editor panes need a refresh.
        private static readonly HashSet<BaseHull> _editorDirty = new HashSet<BaseHull>();

        // Returns the name of the first missing vanilla member, or null when all were found.
        internal static string FindMissingMember()
        {
            if (_fSocketKey == null) return "HullSocket._key";
            if (_fSocketEditorMode == null) return "HullSocket._editorMode";
            if (_fSocketLookup == null) return "BaseHull._socketLookup";
            if (_mSetIsDoingWork == null) return "HullPart.SetIsDoingWork(bool)";
            if (_mDisplays == null) return "ShipStatusDisplay._displays";
            if (_fPartKeys == null) return "ShipStatusDisplayPart._partKeys";
            if (_fShipEditorPane == null) return "FleetCompositionSubmodeController._shipEditorPane";
            if (_fSocketOutlines == null) return "FleetCompositionSubmodeController._socketOutlines";
            if (_mSetSockets == null) return "SocketOutlineManager.SetSockets(HullSocket[])";
            return null;
        }

        // ---------- fit / remove ----------

        // After BaseHull.SetSocketComponent installed a component: expose its sockets if it is a host.
        internal static void Register(BaseHull hull, HullSocket parentSocket, HullComponent installed)
        {
            if (hull == null || parentSocket == null || installed == null) return;
            NestedSocketHost host = installed.GetComponent<NestedSocketHost>();
            if (host == null || host.Registered) return;

            if (_hostBySocket.ContainsKey(parentSocket))
            {
                Debug.LogWarning($"{LogTag} '{installed.name}' is fitted on a socket that is itself on another component. Only one level is supported; its own sockets stay hidden.");
                return;
            }

            host.HostComponent = installed;
            host.ParentSocket = parentSocket;
            host.Hull = hull;
            host.ChildSockets.Clear();

            // Sockets that belong to this component (not to a component fitted further down). Prefab order = stable order.
            HashSet<string> used = new HashSet<string>();
            foreach (HullSocket s in installed.GetComponentsInChildren<HullSocket>(true))
            {
                if (s == null || s.GetComponentInParent<HullComponent>() != installed) continue;

                string original = _fSocketKey.GetValue(s) as string;
                string local = string.IsNullOrEmpty(original) ? s.name : original;
                if (!used.Add(local))
                {
                    string fixedKey = local + "#" + host.ChildSockets.Count;
                    Debug.LogWarning($"{LogTag} '{installed.name}': socket '{s.name}' has the same Key as another socket on this component. Using '{fixedKey}'; give it its own Key in the prefab.");
                    local = fixedKey;
                    used.Add(local);
                }
                _fSocketKey.SetValue(s, parentSocket.Key + "/" + local);
                host.ChildSockets.Add(s);
            }

            if (host.ChildSockets.Count == 0) return;

            Dictionary<string, HullSocket> lookup = _fSocketLookup.GetValue(hull) as Dictionary<string, HullSocket>;
            if (lookup == null)
            {
                // Not built yet: vanilla builds it from the hierarchy, which now holds the rekeyed sockets.
                IReadOnlyCollection<HullSocket> unused = hull.AllSockets;
                lookup = _fSocketLookup.GetValue(hull) as Dictionary<string, HullSocket>;
            }

            bool editorMode = (bool)_fSocketEditorMode.GetValue(parentSocket);
            foreach (HullSocket child in host.ChildSockets)
            {
                if (lookup != null && !lookup.ContainsKey(child.Key))
                    lookup.Add(child.Key, child);
                _hostBySocket[child] = host;
                if (editorMode) child.SetEditorMode();
            }

            host.Registered = true;
            hull.MakePartCollectionsDirty();
            if (editorMode) _editorDirty.Add(hull);
        }

        // Before BaseHull.SetSocketComponent replaces or clears a socket: empty and hide the old host's sockets.
        internal static void Unregister(BaseHull hull, HullSocket parentSocket)
        {
            if (hull == null || parentSocket == null) return;
            HullComponent current = parentSocket.Component;
            if (current == null) return;
            NestedSocketHost host = current.GetComponent<NestedSocketHost>();
            if (host == null || !host.Registered) return;

            Ship ship = hull.MyShip;
            foreach (HullSocket child in host.ChildSockets)
            {
                if (child == null || child.Component == null) continue;
                // Ship.SetSocketComponent also unhooks weapon groups, magazines and hangars.
                if (ship != null) ship.SetSocketComponent(child, null);
                else hull.SetSocketComponent(child, null);
            }

            Dictionary<string, HullSocket> lookup = _fSocketLookup.GetValue(hull) as Dictionary<string, HullSocket>;
            bool editorMode = (bool)_fSocketEditorMode.GetValue(parentSocket);
            foreach (HullSocket child in host.ChildSockets)
            {
                if (child == null) continue;
                if (lookup != null) lookup.Remove(child.Key);
                _hostBySocket.Remove(child);
            }

            host.ChildSockets.Clear();
            host.Registered = false;
            hull.MakePartCollectionsDirty();
            if (editorMode) _editorDirty.Add(hull);
        }

        // Host GameObject destroyed (ship despawned, component removed): drop stale entries.
        internal static void Forget(NestedSocketHost host)
        {
            if (_hostBySocket.Count == 0) return;
            List<HullSocket> remove = null;
            foreach (KeyValuePair<HullSocket, NestedSocketHost> kv in _hostBySocket)
            {
                if (kv.Value == host || kv.Value == null || kv.Key == null)
                {
                    if (remove == null) remove = new List<HullSocket>();
                    remove.Add(kv.Key);
                }
            }
            if (remove != null)
                foreach (HullSocket s in remove) _hostBySocket.Remove(s);
            _editorDirty.RemoveWhere(h => h == null);
        }

        // ---------- host destroyed -> children stop working ----------

        // Returns true when the original UpdateWorkingState must be skipped (part was forced off).
        internal static bool ForceOffIfHostDestroyed(HullPartResourceConnected part)
        {
            if (_hostBySocket.Count == 0) return false;
            HullComponent component = part as HullComponent;
            if (component == null) return false;
            HullSocket socket = component.Socket as HullSocket;
            if (socket == null) return false;
            NestedSocketHost host;
            if (!_hostBySocket.TryGetValue(socket, out host) || host == null) return false;
            if (!host.HostDestroyed) return false;

            _mSetIsDoingWork.Invoke(part, new object[] { false });
            return true;
        }

        // ---------- DC board ----------

        // Adds the nested socket keys to the board piece of their parent socket, so the roof parts show on the
        // parent's square (health averaged, tooltip lists them). Must run before ShipStatusDisplay.LinkShip.
        internal static void AddNestedKeysToBoard(ShipStatusDisplay display, BaseHull hull)
        {
            if (_hostBySocket.Count == 0 || display == null || hull == null) return;

            Dictionary<string, List<string>> childKeysByParent = null;
            foreach (KeyValuePair<HullSocket, NestedSocketHost> kv in _hostBySocket)
            {
                NestedSocketHost host = kv.Value;
                if (kv.Key == null || host == null || host.Hull != hull || host.ParentSocket == null) continue;
                if (childKeysByParent == null) childKeysByParent = new Dictionary<string, List<string>>();
                List<string> list;
                if (!childKeysByParent.TryGetValue(host.ParentSocket.Key, out list))
                {
                    list = new List<string>();
                    childKeysByParent.Add(host.ParentSocket.Key, list);
                }
                list.Add(kv.Key.Key);
            }
            if (childKeysByParent == null) return;

            IReadOnlyList<ShipStatusDisplayPart> parts = _mDisplays.Invoke(display, null) as IReadOnlyList<ShipStatusDisplayPart>;
            if (parts == null) return;
            foreach (ShipStatusDisplayPart part in parts)
            {
                if (part == null) continue;
                string[] keys = _fPartKeys.GetValue(part) as string[];
                if (keys == null) continue;
                List<string> add = null;
                foreach (string key in keys)
                {
                    List<string> children;
                    if (key == null || !childKeysByParent.TryGetValue(key, out children)) continue;
                    foreach (string child in children)
                    {
                        if (System.Array.IndexOf(keys, child) >= 0) continue;
                        if (add == null) add = new List<string>();
                        if (!add.Contains(child)) add.Add(child);
                    }
                }
                if (add != null) _fPartKeys.SetValue(part, keys.Concat(add).ToArray());
            }
        }

        // ---------- fleet editor ----------

        // After the editor handled a socket change: rebuild the socket list and outlines if nested sockets came or went.
        internal static void RefreshEditorIfNeeded(FleetCompositionSubmodeController controller, Ship ship)
        {
            if (controller == null || ship == null) return;
            BaseHull hull = ship.Hull;
            if (hull == null || !_editorDirty.Remove(hull)) return;

            EditorShipController active = controller.ActiveShip;
            if (active == null || active.Ship != ship) return;

            ShipEditorPane pane = _fShipEditorPane.GetValue(controller) as ShipEditorPane;
            if (pane != null) pane.SetShip(active);
            object outlines = _fSocketOutlines.GetValue(controller);
            if (outlines != null) _mSetSockets.Invoke(outlines, new object[] { hull.AllSockets.ToArray() });
        }
    }
}
