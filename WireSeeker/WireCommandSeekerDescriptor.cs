// WireCommandSeekerDescriptor - the seeker component players put in the seeker socket.
//
// Inherits CommandSeekerDescriptor so the missile keeps:
//  - CommandSeekerSettings (saved missile settings classes must be listed in vanilla's
//    [XmlInclude] on MissileComponentSettings, so we must NOT add a settings class of our own)
//  - the "duplicate command seeker" design warning (DuplicatesFunctionality)
//  - SeekerUsage.Command, RequiresCommunicator = true (decided: small craft then treat wire
//    missiles as command missiles - command-missile cap, keep holding the track)
//
// FinalSetup does NOT call base: base would add the vanilla RuntimeCommandSeeker.
//
// Wire length: base value here (game units, 1 = 10 m) plus every installed support module modifier on the
// stat "missile-wirelength" (Literal in game units, no stacking penalty). Computed once per missile
// design in FinalSetup and baked into a serialized field on the runtime seeker, the same way
// vanilla bakes _maxHealth etc. (flying missiles are clones of the pattern and have no stat table).

using System.Text;
using Game.EWar;
using Munitions.ModularMissiles;
using Munitions.ModularMissiles.Descriptors;
using Munitions.ModularMissiles.Descriptors.Seekers;
using Munitions.ModularMissiles.Descriptors.Support;
using Ships;
using UnityEngine;
using Utility;

namespace AndrakeWireSeeker
{
    public enum WireLengthMode
    {
        StraightLine,   // distance launcher -> missile right now
        Trail           // length of the wire as drawn: start -> dropped points -> missile
                        // (same serialized value 1 as the old PathFlown, so assets keep their choice)
    }

    public enum WireHitCategory
    {
        Terrain,
        EnemyShip,
        FriendlyShip,
        EnemyMissileOrCraft,
        FriendlyMissileOrCraft
    }

    [CreateAssetMenu(fileName = "New Wire Command Seeker", menuName = "Nebulous/Missiles/Seekers/Wire Command")]
    public class WireCommandSeekerDescriptor : CommandSeekerDescriptor
    {
        public const string WireLengthStatName = "missile-wirelength";
        public const string WireHPStatName = "missile-wirehp";

        [Header("Wire")]
        [Tooltip("Base wire length in game units (1 unit = 10 m, 200 = 2 km). Wire spool support modules add to it: stat 'missile-wirelength', Literal in game units (50 = +500 m).")]
        [SerializeField] private float _wireLength = 200f;

        [Tooltip("StraightLine: current straight distance ship -> missile. Trail: length of the drawn wire (ship -> dropped points -> missile); ship movement counts.")]
        [SerializeField] private WireLengthMode _lengthMode = WireLengthMode.StraightLine;

        [Tooltip("Seconds between dropped wire points (game time). The wire runs through these points, so it lies where the missile flew.")]
        [SerializeField] private float _pointInterval = 1f;
        [Tooltip("Most wire points kept. When full, the oldest point is removed (the wire then runs straight from the ship to the next point). 0 = straight wire, no points.")]
        [SerializeField] private int _maxPoints = 64;
        [Tooltip("Each wire point drifts slowly in its own random direction (game units per second, 0.1 = 1 m/s). 0 = points stay still. Used for drawing AND cuts.")]
        [SerializeField] private float _pointDriftSpeed = 0.1f;
        [Tooltip("Random speed variation per point, 0..1 (0.5 = each point drifts at 50%..150% of Point Drift Speed).")]
        [SerializeField] private float _pointDriftSpread = 0.5f;

        [Tooltip("Seconds between wire checks on the server (game time).")]
        [SerializeField] private float _checkInterval = 0.2f;

        [Tooltip("On: like the vanilla command seeker (comms path, can be jammed, needs the ship's antenna and transmit on). Off: no comms path, cannot be jammed.")]
        [SerializeField] private bool _jammable = true;

        [Header("Wire HP (explosions only)")]
        [Tooltip("Base wire HP, one pool for the whole wire, no regeneration. Support modules add to it: stat 'missile-wirehp', Literal = extra HP. 0 = any explosion reaching the wire cuts it (old behaviour).")]
        [SerializeField] private float _wireHP = 16f;
        [Tooltip("On: damage falls off linearly from full at the explosion center to 0 at its radius. Off: every explosion that reaches the wire deals its full damage.")]
        [SerializeField] private bool _damageFalloff = true;
        [Tooltip("Damage at the center of an area blast (modular frag warheads, splash and cluster shells, mods using the same vanilla call). Falls off linearly to 0 at the blast radius.")]
        [SerializeField] private float _damageArea = 16f;
        [Tooltip("Damage at the center of a generic AoE effect explosion. Linear falloff to 0 at its radius.")]
        [SerializeField] private float _damageAoEModule = 16f;
        [Tooltip("Damage at the center of a legacy fragmentation warhead blast. Linear falloff to 0 at its radius.")]
        [SerializeField] private float _damageLegacyFrag = 16f;
        [Tooltip("Damage from an airburst flak shell, full at the burst point, 0 at the end of its blast cone.")]
        [SerializeField] private float _damageAirburstFlak = 6f;
        [Tooltip("Damage from a proximity shell, full at the burst point, 0 at the end of its fragment cone.")]
        [SerializeField] private float _damageProximity = 6f;

        [Header("What cuts the wire")]
        [SerializeField] private bool _cutByTerrain = true;
        [SerializeField] private bool _cutByEnemyShips = true;
        [SerializeField] private bool _cutByFriendlyShips = false;
        [SerializeField] private bool _cutByEnemyMissilesAndCraft = true;
        [Tooltip("Recommended OFF: missiles from the same salvo fly close together and would cut each other's wires.")]
        [SerializeField] private bool _cutByFriendlyMissilesAndCraft = false;
        [SerializeField] private bool _cutByExplosions = true;
        [Tooltip("Multiplier on an explosion's radius (or a directed burst's length) when testing whether it reaches the wire. 1 = full radius.")]
        [SerializeField] private float _explosionRadiusFactor = 1f;

        [Header("Wire visual (clients only)")]
        [Tooltip("Material for the wire line. Leave empty for no visible wire.")]
        [SerializeField] private Material _wireMaterial;
        [Tooltip("Line width in game units (1 unit = 10 m).")]
        [SerializeField] private float _wireWidth = 0.05f;
        [SerializeField] private Color _wireColor = new Color(0.8f, 0.8f, 0.8f, 0.6f);
        [Tooltip("On: everyone sees the wire (enemies and spectators too). Off: only the owner's team sees it.")]
        [SerializeField] private bool _showWireToEnemies = true;
        [Tooltip("After a cut, a loose piece of wire this long (game units, 1 unit = 10 m) stays on the missile and fades out. 0 = none.")]
        [SerializeField] private float _loosePieceLength = 30f;
        [Tooltip("Seconds the loose piece takes to fade out after a cut.")]
        [SerializeField] private float _loosePieceSeconds = 2f;

        [Header("Missile designer text")]
        [Tooltip("Off: the WIRE tag uses the game's yellow, like vanilla seekers. On: it uses the colour below.")]
        [SerializeField] private bool _useCustomTagColor = false;
        [Tooltip("Colour of the WIRE tag in missile summaries (weapon list, tooltips) when the toggle above is on.")]
        [SerializeField] private Color _tagColor = new Color(0.827f, 0.82f, 0.122f, 1f); // vanilla default yellow #D3D11F

        [Header("Debug")]
        [Tooltip("Log every object the wire line touches (layer, name, category) and every cut, to the game log.")]
        [SerializeField] private bool _debugLogHits = false;

        [ShipStat(WireHPStatName, "$ANDRAKE_WIRE_STAT_HP|Wire HP|", "",
            InitializeFrom = "_wireHP", MinValue = 0f, StackingPenalty = false, MaxModifier = 100f)]
        protected StatValue __stat_WireHP;

        // Stat stored in GAME UNITS like the rest of Unity; TextValueMultiplier 10 makes the
        // in-game text show meters. 500 m spool = Literal 50. No stacking penalty. MaxModifier
        // raised so percentage modifiers have no hidden +100% total cap.
        [ShipStat(WireLengthStatName, "$ANDRAKE_WIRE_STAT_LENGTH|Wire Length|", "$UNIT_METERS",
            InitializeFrom = "_wireLength", TextValueMultiplier = 10f, MinValue = 0f, StackingPenalty = false, MaxModifier = 100f)]
        protected StatValue __stat_WireLength;

        public WireLengthMode LengthMode => _lengthMode;
        public float CheckInterval => _checkInterval;
        public float PointInterval => _pointInterval;
        public int MaxPoints => _maxPoints;
        public float PointDriftSpeed => _pointDriftSpeed;
        public float PointDriftSpread => _pointDriftSpread;
        public bool Jammable => _jammable;
        public bool CutByExplosions => _cutByExplosions;
        public float ExplosionRadiusFactor => _explosionRadiusFactor;
        public Material WireMaterial => _wireMaterial;
        public float WireWidth => _wireWidth;
        public Color WireColor => _wireColor;
        public bool ShowWireToEnemies => _showWireToEnemies;
        public float LoosePieceLengthUnits => Mathf.Max(0f, _loosePieceLength);
        public float LoosePieceSeconds => _loosePieceSeconds;
        public bool DebugLogHits => _debugLogHits;

        public bool DamageFalloff => _damageFalloff;

        public float DamageFor(WireExplosionType type)
        {
            switch (type)
            {
                case WireExplosionType.Area: return _damageArea;
                case WireExplosionType.AoEModule: return _damageAoEModule;
                case WireExplosionType.LegacyFrag: return _damageLegacyFrag;
                case WireExplosionType.AirburstFlak: return _damageAirburstFlak;
                case WireExplosionType.Proximity: return _damageProximity;
                default: return 0f;
            }
        }

        public bool CutsWire(WireHitCategory category)
        {
            switch (category)
            {
                case WireHitCategory.Terrain: return _cutByTerrain;
                case WireHitCategory.EnemyShip: return _cutByEnemyShips;
                case WireHitCategory.FriendlyShip: return _cutByFriendlyShips;
                case WireHitCategory.EnemyMissileOrCraft: return _cutByEnemyMissilesAndCraft;
                case WireHitCategory.FriendlyMissileOrCraft: return _cutByFriendlyMissilesAndCraft;
                default: return false;
            }
        }

        public override void FinalSetup(ModularMissile missile)
        {
            // No base.FinalSetup: it would add the vanilla RuntimeCommandSeeker.

            // Jammable mode needs a Communicator on the missile, exactly like vanilla.
            // Non-jammable mode opens no comms path, so no Communicator is added.
            if (_jammable && ((Component)missile).GetComponent<Communicator>() == null)
                missile.GameObj.AddComponent<Communicator>();

            float lengthUnits, hp;
            ComputeWireStats(missile, out lengthUnits, out hp);

            RuntimeWireCommandSeeker seeker = missile.AddRuntimeBehaviour<RuntimeWireCommandSeeker>(this);
            seeker.SetBakedWireLength(lengthUnits);
            seeker.SetBakedWireHP(hp);
        }

        // Base length/HP + all support module modifiers, using vanilla's own StatTable/StatValue math.
        // A private StatTable is used, so no reflection into ModularMissile._statTable is needed.
        private void ComputeWireStats(ModularMissile missile, out float lengthUnits, out float hp)
        {
            StatTable table = new StatTable();
            foreach (StatValue value in StatHelpers.InitializeStatValues(this))
                table.RegisterStat(value);

            foreach (BaseSupportDescriptor support in missile.GetInstalledComponents<BaseSupportDescriptor>())
            {
                if (support == null || support._modifiers == null) continue;
                foreach (StatModifier modifier in support._modifiers)
                {
                    if (modifier.StatName == WireLengthStatName || modifier.StatName == WireHPStatName)
                        table.AddModifier(support, modifier);
                }
            }

            lengthUnits = __stat_WireLength != null ? __stat_WireLength.Value : _wireLength;
            hp = __stat_WireHP != null ? __stat_WireHP.Value : _wireHP;
        }

        // Rich-text colour for the WIRE tag: vanilla yellow, or the custom colour as #RRGGBB.
        private string TagColorString => _useCustomTagColor
            ? "#" + ColorUtility.ToHtmlStringRGB(_tagColor)
            : GameColors.YellowTextColor;

        public override string GetSummarySegment()
        {
            return $"<color={TagColorString}>$ANDRAKE_WIRE_SUMMARY|WIRE|</color>";
        }

        public override string GetDetailSummarySegment()
        {
            string jam = _jammable ? "$ANDRAKE_WIRE_JAMMABLE|jammable|" : "$ANDRAKE_WIRE_UNJAMMABLE|cannot be jammed|";
            return $"$ANDRAKE_WIRE_DETAIL|WIRE COMMAND| (<color={TagColorString}>{jam}</color>)";
        }

        // Reuses vanilla's command-seeker sentence fragment: it is inserted into a vanilla
        // sentence whose wording we have not seen, so a vanilla token is the safe choice.
        public override string GetFunctionalDescriptionSegment() => "$MISSILESEEKER_DETAIL_COMMAND";

        public override string GetFormattedDescription()
        {
            StringBuilder sb = new StringBuilder(base.GetFormattedDescription());
            sb.Append($"\n$ANDRAKE_WIRE_DESC_LENGTH|Base wire length|: {_wireLength * 10f:N0} $UNIT_METERS");
            if (_wireHP > 0f)
                sb.Append($"\n$ANDRAKE_WIRE_DESC_HP|Base wire HP (explosions)|: {_wireHP:N0}");
            else
                sb.Append("\n$ANDRAKE_WIRE_DESC_NOHP|Any explosion reaching the wire cuts it|");
            sb.Append(_lengthMode == WireLengthMode.StraightLine
                ? "\n$ANDRAKE_WIRE_DESC_MODE_STRAIGHT|Wire length is measured as straight-line distance to the ship|"
                : "\n$ANDRAKE_WIRE_DESC_MODE_TRAIL|Wire length is measured along the wire trail|");
            sb.Append(_jammable
                ? "\n$ANDRAKE_WIRE_DESC_JAM|Guidance can be jammed|"
                : "\n$ANDRAKE_WIRE_DESC_NOJAM|Guidance cannot be jammed|");
            sb.Append("\n$ANDRAKE_WIRE_DESC_CUT|A cut wire is never restored|");
            return sb.ToString();
        }
    }
}
