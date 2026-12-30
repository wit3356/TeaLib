// StandInBoards - the two boards themselves. Both build their boxes when a ship is linked, then vanilla takes over.

using System;
using System.Collections.Generic;
using Game.UI;
using Game.Units;
using UnityEngine;

namespace StandInBoard
{
    // Big damage control window: working list of every part (health, debuffs, crews, filters, repair priority).
    public class StandInDamageControlBoard : DamageControlBoard
    {
        public override void LinkShip(ShipController ship)
        {
            List<ShipStatusDisplayPart> boxes = new List<ShipStatusDisplayPart>();
            List<RectTransform> rowAreas = null;
            try
            {
                rowAreas = StandInBuilder.BuildList((RectTransform)transform, new StandInBuilder.HullParts(ship.Ship.Hull), boxes);
            }
            catch (Exception e)
            {
                Debug.LogError($"{StandInBoardEntry.LogTag} Building the component list failed: {e}");
            }
            StandInBuilder.SetDisplays(this, boxes);
            base.LinkShip(ship);
            if (rowAreas != null) StandInBuilder.FitRows(rowAreas);
        }
    }

    // Small panel next to the ship info bar: one coloured box per part.
    public class StandInStatusDisplay : ShipStatusDisplay
    {
        public override void LinkShip(ShipController ship)
        {
            List<ShipStatusDisplayPart> boxes = new List<ShipStatusDisplayPart>();
            try
            {
                StandInBuilder.BuildGrid((RectTransform)transform, new StandInBuilder.HullParts(ship.Ship.Hull), boxes);
            }
            catch (Exception e)
            {
                Debug.LogError($"{StandInBoardEntry.LogTag} Building the status grid failed: {e}");
            }
            StandInBuilder.SetDisplays(this, boxes);
            base.LinkShip(ship);
        }
    }
}
