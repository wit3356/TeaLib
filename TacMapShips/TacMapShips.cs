// TacMapShips - draws every ship's real mesh on the tactical map, in the style of the asteroids.
//
// On the tactical map vanilla redraws every opaque object on the layers AvoidanceObstacles (the asteroids) and
// TacticalOverlay with one material (custom passes switched on by ChessboardManager.SetTacticalViewOpen). The normal camera
// does not draw TacticalOverlay. So every ship gets copies of its renderers on that layer, seen on the map only.
//
// Colors: the same as the ship's own marker on the map (own, ally, enemy, neutral, grey for a dead ship), including the
// player's color settings.
//
// Clients only, nothing is sent over the network and nothing of the ship is changed. A ship is drawn only while the local
// player can see it (vanilla's ISelectable.IsVisible), so the map shows no more than the normal view does.

using System.Collections.Generic;
using System.Reflection;
using Game;
using Game.UI;
using Game.UI.Chessboard;
using Game.Units;
using Mirror;
using UnityEngine;

namespace AndrakeTacMapShips
{
    public class TacMapShips : MonoBehaviour
    {
        private const float RefreshInterval = 0.25f;
        private static readonly FieldInfo _mapMaterial = typeof(ChessboardManager).GetField("_sensorObjectsMaterial", BindingFlags.Instance | BindingFlags.NonPublic);

        private readonly Dictionary<ShipController, TacMapShipMesh> _meshes = new Dictionary<ShipController, TacMapShipMesh>();
        private readonly List<ShipController> _gone = new List<ShipController>();
        private float _nextRefresh;

        private void Update()
        {
            SkirmishGameManager game = NetworkClient.active ? SkirmishGameManager.Instance : null;
            if (game == null || !game.InTacticalView)
            {
                _nextRefresh = 0f;                      // refresh at once when the map opens
                return;
            }
            if (Time.unscaledTime < _nextRefresh) return;     // unscaled: also works while the game is paused
            _nextRefresh = Time.unscaledTime + RefreshInterval;

            Material material = MapMaterial(game);
            if (material == null) return;

            foreach (ShipController ship in _meshes.Keys)
                if (ship == null) _gone.Add(ship);
            foreach (ShipController ship in _gone) _meshes.Remove(ship);
            _gone.Clear();

            foreach (ShipController ship in ShipController.ActiveShips)
            {
                if (ship == null || ship.Ship == null || ship.Ship.Hull == null) continue;
                bool visible = ((ISelectable)ship).IsVisible;
                Color color = ((IBoardPiece)ship).OverrideColor ?? ship.GetIFF(game.LocalPlayer).GetColor();   // as in vanilla's Lollipop
                if (!_meshes.TryGetValue(ship, out TacMapShipMesh mesh))
                {
                    if (!visible) continue;             // made when the ship is seen for the first time
                    mesh = new TacMapShipMesh(ship.Ship.Hull.transform, material);
                    _meshes.Add(ship, mesh);
                }
                mesh.Refresh(visible, color);
            }
        }

        private Material MapMaterial(SkirmishGameManager game)
        {
            Material material = _mapMaterial != null && game.Chessboard != null ? _mapMaterial.GetValue(game.Chessboard) as Material : null;
            if (material == null && enabled)
            {
                Debug.LogError($"{TacMapShipsEntry.LogTag} ChessboardManager._sensorObjectsMaterial not found, ships are not drawn on the tactical map.");
                enabled = false;
            }
            return material;
        }
    }
}
