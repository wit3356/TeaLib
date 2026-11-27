using System;
using System.Collections.Generic;
using Game.Orders.Tasks;
using Game.Sensors;
using Game.UI.Chessboard;
using Game.Units;
using MultiLock.Server;
using UnityEngine;

namespace MultiLock.Client
{
    /// <summary>
    /// Lock lines (blue dashed line ship -> target), client side.
    ///
    /// Vanilla: ShipDetailOverlay calls ShipEngagementWeb.SetTargets(fireLines, ship.GetLockEngagement())
    /// whenever the ship's orders change. GetLockEngagement() returns the FIRST lock order only, so only one
    /// line is drawn. ShipEngagementWeb sets the lock style (Shapes Draw.Color, thickness, dashes) and then
    /// calls Draw on that object, which does Draw.Line(ship -> target).
    ///
    /// For opted-in ships: return one object that draws every lock order's line, checked every frame
    /// (state from LockObserver, shared with lock reports):
    ///  - held      -> vanilla style
    ///  - can't lock -> Settings.CantLockLineColor / CantLockLineOpacity (off = like waiting)
    ///  - waiting   -> fainter (Settings.WaitingLineOpacity / WaitingLineColor)
    /// No network change, nothing extra on the server.
    /// </summary>
    internal static class LockLines
    {
        // ShipController.GetLockEngagement() : IEngagementWebTarget
        public static void GetLockEngagement_Postfix(ShipController __instance, ref IEngagementWebTarget __result)
        {
            try
            {
                if (__result == null || !LockManager.IsOptedIn(__instance))
                    return;

                LockObserver.ForgetOldStates();

                List<Line> lines = null;
                foreach (OrderTask order in __instance.ActiveOrders)
                {
                    if (!(order is LockTargetTask lockTask) || lockTask.IsFinished)
                        continue;

                    IEngagementWebTarget web = lockTask.GetEngagement();
                    if (web == null)
                        continue;

                    if (lines == null)
                        lines = new List<Line>();
                    lines.Add(new Line
                    {
                        Web = web,
                        Target = LockObserver.GetTarget(lockTask),
                        TargetId = lockTask.TargetID,
                        Key = lockTask.Key,
                    });
                }

                // Also used for a single lock, so a lone waiting lock is drawn faint too.
                if (lines != null && lines.Count > 0)
                    __result = new MultiLockWeb(__instance, lines);
            }
            catch (Exception e)
            {
                // Keep the vanilla single line on any problem.
                MLLog.Verbose("Lock lines failed: " + e.Message);
            }
        }

        private struct Line
        {
            public IEngagementWebTarget Web;
            public ITrack Target;
            public TrackIdentifier TargetId;
            public string Key;
        }

        private sealed class MultiLockWeb : IEngagementWebTarget
        {
            private readonly ShipController _ship;
            private readonly List<Line> _lines;

            public MultiLockWeb(ShipController ship, List<Line> lines)
            {
                _ship = ship;
                _lines = lines;
            }

            void IEngagementWebTarget.Draw(Transform shipTransform)
            {
                foreach (Line line in _lines)
                {
                    LockObserver.State state = LockObserver.Evaluate(_ship, line.Target, line.TargetId, line.Key);
                    if (state == LockObserver.State.Held)
                    {
                        line.Web.Draw(shipTransform);
                        continue;
                    }

                    Color lockColor = Shapes.Draw.Color; // vanilla lock style set by ShipEngagementWeb
                    Color color;
                    if (state == LockObserver.State.CantLock && Settings.CantLockLineColor.HasValue)
                    {
                        color = Settings.CantLockLineColor.Value;
                        color.a = lockColor.a * Settings.CantLockLineOpacity;
                    }
                    else
                    {
                        color = Settings.WaitingLineColor ?? lockColor;
                        color.a = lockColor.a * Settings.WaitingLineOpacity;
                    }

                    if (color.a <= 0f)
                        continue; // hidden

                    Shapes.Draw.Color = color;
                    try
                    {
                        line.Web.Draw(shipTransform);
                    }
                    finally
                    {
                        Shapes.Draw.Color = lockColor;
                    }
                }
            }
        }
    }
}
