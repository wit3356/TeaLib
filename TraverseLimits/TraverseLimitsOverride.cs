// TraverseLimitsOverride - gives a turret its own traverse limits instead of the ones set on the hull's socket.
//
// Put it on the root of the turret prefab, next to the weapon component (on a child object it does nothing). It is only
// data: the patches in TraverseLimitsEntry read it. Turrets without this component keep the hull's limits.
// The ship's automatic roll to bring guns to bear still follows the hull socket's Unmask Axis, not these limits.
//
// The same limits apply on every socket the turret is fitted to, measured from that socket's own forward direction.
// Vanilla's friendly fire check still runs (weapon component, Check Friendly Fire), so the turret holds fire while
// its own ship is in the line of fire.
//
// Scene view lines (Gizmos on), same colours as the hull socket: green = left limit, red = right limit,
// yellow = elevation limit (backwards for the traverse limits, forwards for the forward arc). Extra: cyan arc = where the turret may fire, magenta = blocked arc straight ahead.

using Ships;
using UnityEngine;
using Utility;

namespace AndrakeTraverseLimits
{
    [DisallowMultipleComponent]
    public class TraverseLimitsOverride : MonoBehaviour
    {
        [Tooltip("Off: the turret turns and fires all the way round. On: the limits below are used.")]
        [SerializeField] private bool _hasTraverseLimits = false;

        [Tooltip("Degrees to the left and right of the socket's forward direction. With Limit Firing Only off these are hard stops, " +
                 "like on a hull socket: even at 180/180 the turret never turns past the rear, it goes round the front instead. " +
                 "For a real full circle turn Has Traverse Limits off, or Limit Firing Only on with 180/180.")]
        [SerializeField] private TraversalLimits _traverseLimits = new TraversalLimits { LeftAngle = 180f, RightAngle = 180f };

        [Tooltip("On: guns and launchers can't fire inside an arc straight ahead of the socket (for example a tall bridge in front). " +
                 "Vanilla: radars and jammers ignore this arc, point defence ignores it when picking targets, and the fleet editor " +
                 "doesn't draw it. If you use only this one, keep Force Hard Traversal Limits off on the TurretController, " +
                 "otherwise the turret never turns past the rear.")]
        [SerializeField] private bool _hasForwardLimits = false;

        [Tooltip("The blocked arc straight ahead: degrees to the left and right of forward. With Use Elevation Limit on, " +
                 "the turret may still fire over it when the barrel is at least Elevation Angle degrees up (10 = 10 degrees up). " +
                 "Limit Firing Only does nothing here, vanilla ignores it for the forward arc.")]
        [SerializeField] private TraversalLimits _forwardLimits;

        // TurretController only checks the forward arc when traverse limits are set too, so a forward arc on its own
        // needs a full circle next to it.
        private static readonly TraversalLimits FullCircle =
            new TraversalLimits { LimitFiringOnly = true, LeftAngle = 185f, RightAngle = 185f };

        public TraversalLimits? TraverseLimits =>
            _hasTraverseLimits ? _traverseLimits : _hasForwardLimits ? FullCircle : (TraversalLimits?)null;

        public TraversalLimits? ForwardTraverseLimits
        {
            get
            {
                if (!_hasForwardLimits) return null;
                TraversalLimits limits = _forwardLimits;
                limits.ElevationAngle = 180f - ForwardElevation;
                return limits;
            }
        }

        // TurretController.FaceTarget lets the turret fire over the forward arc when elevation >= 180 - ElevationAngle,
        // so on a vanilla socket "10 degrees up" has to be typed as 170. Here plain degrees work. Values above 90 are
        // read the vanilla way, so those can be copied from a hull socket. 90 or less means something else there (in practice
        // "never fires over the arc").
        private float ForwardElevation => _forwardLimits.ElevationAngle > 90f
            ? 180f - _forwardLimits.ElevationAngle
            : _forwardLimits.ElevationAngle;

        private void OnValidate()
        {
            Clamp(ref _traverseLimits);
            Clamp(ref _forwardLimits);
        }

        // Above 180 is allowed, like on vanilla sockets (185 = may fire everywhere on that side; still a hard stop at the rear
        // when Limit Firing Only is off).
        private static void Clamp(ref TraversalLimits limits)
        {
            limits.LeftAngle = Mathf.Max(limits.LeftAngle, 0f);
            limits.RightAngle = Mathf.Max(limits.RightAngle, 0f);
        }

        private const float LineLength = 8f;      // long enough to stick out of a 20x20 stand (5 units wide)
        private const float ArcStep = 5f;         // degrees

        // Only the editor calls this. Debug.DrawLine without depth test, as vanilla TraversalLimits.DebugDraw does.
        private void OnDrawGizmos()
        {
            Transform origin = AimOrigin();

            if (_hasTraverseLimits)
            {
                Line(origin, Direction(-_traverseLimits.LeftAngle), Color.green);
                Line(origin, Direction(_traverseLimits.RightAngle), Color.red);
                if (_traverseLimits.UseElevationLimit)
                    Line(origin, Quaternion.AngleAxis(_traverseLimits.ElevationAngle, Vector3.right) * Vector3.back, Color.yellow);
                Arc(origin, -Mathf.Min(_traverseLimits.LeftAngle, 180f), Mathf.Min(_traverseLimits.RightAngle, 180f), 0.8f, Color.cyan);
            }
            else
            {
                Arc(origin, -180f, 180f, 0.8f, Color.cyan);
            }

            if (_hasForwardLimits)
            {
                Line(origin, Direction(-_forwardLimits.LeftAngle), Color.magenta);
                Line(origin, Direction(_forwardLimits.RightAngle), Color.magenta);
                if (_forwardLimits.UseElevationLimit)
                    Line(origin, Quaternion.AngleAxis(-ForwardElevation, Vector3.right) * Vector3.forward, Color.yellow);
                Arc(origin, -Mathf.Min(_forwardLimits.LeftAngle, 180f), Mathf.Min(_forwardLimits.RightAngle, 180f), 0.7f, Color.magenta);
            }
        }

        // The game measures the angles from the TurretController in use. If there is a second one on a child
        // (raised or shifted turret), that is the one in use, so take the last.
        private Transform AimOrigin()
        {
            TurretController controller = FindController(this);
            return controller != null ? controller.transform : transform;
        }

        internal static TurretController FindController(Component turret)
        {
            TurretController[] controllers = turret.GetComponentsInChildren<TurretController>(true);
            return controllers.Length > 0 ? controllers[controllers.Length - 1] : null;
        }

        private static Vector3 Direction(float angle)
        {
            return Quaternion.AngleAxis(angle, Vector3.up) * Vector3.forward;
        }

        private static void Line(Transform origin, Vector3 localDirection, Color color)
        {
            Vector3 from = origin.position;
            Debug.DrawLine(from, from + origin.TransformDirection(localDirection) * LineLength, color, 0f, false);
        }

        private static void Arc(Transform origin, float from, float to, float radius, Color color)
        {
            int steps = Mathf.CeilToInt((to - from) / ArcStep);
            if (steps <= 0) return;

            Vector3 centre = origin.position;
            Vector3 last = centre + origin.TransformDirection(Direction(from)) * (LineLength * radius);
            for (int i = 1; i <= steps; i++)
            {
                Vector3 next = centre + origin.TransformDirection(Direction(Mathf.Lerp(from, to, (float)i / steps))) * (LineLength * radius);
                Debug.DrawLine(last, next, color, 0f, false);
                last = next;
            }
        }
    }
}
