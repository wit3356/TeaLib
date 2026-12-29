// BaltazarPDSettings - the ten per-flight panel settings (MODE, ZONE, COHR, RNG, GRD, POS, ROT, TURN, LAYOUT, SPACING)
// and their wire format. MODE (Wit, 2026-12-15) merges the old TRRT (on/off) and TYPE (what to shoot) rows.
//
// Settings belong to the flight (SpacecraftGroup), but every marked craft keeps a copy in its BaltazarPDCraft
// (synced to clients by hand, see BaltazarPDCraft). The server keeps the copies equal (BaltazarPDDirector).
//
// Distances: Nebulous world units are 10 m each (CraftInfoBar.Update shows speed as velocity.magnitude * 10 in
// $UNIT_METERSPERSEC). The RNG and GRD options are in metres, so they are divided by 10 before use.

using System;
using Game.Sensors;
using Mirror;

namespace BaltazarPD
{
    // int-backed on purpose so Unity serializes them as plain inspector dropdowns on the marker.
    public enum BaltazarPDMode { Both = 0, Missiles = 1, Craft = 2, Off = 3 }   // turrets: what to shoot, OFF = BaltazarPD off for the flight
    public enum BaltazarPDZone { Guard = 0, Self = 1, Area = 2 }
    public enum BaltazarPDCoherence { Split = 0, Focus = 1, Share = 2 }
    public enum BaltazarPDRange { M800 = 0, M1200 = 1, M1600 = 2, Max = 3 }
    public enum BaltazarPDGuard { Off = 0, M100 = 1, M250 = 2, M500 = 3 }   // close PD guard gap outside the hull
    public enum BaltazarPDPosition { Manual = 0, Auto = 1 }                // close PD guard spot: MAN = where ordered, AUTO = meet threats
    public enum BaltazarPDRotate { Outward = 0, Heading = 1, Movement = 2 } // close PD guard quiet facing: OUT = best turret side away from ship, HDG = ship's heading, MOV = ship's (last) movement direction
    public enum BaltazarPDTurn { No = 0, Yes = 1 }                         // close PD guard: turn toward threats in turret reach
    public enum BaltazarPDLayout { Ring = 0, Sphere = 1 }                  // close PD guard: wingmen on a ring around the ship, or on a sphere around the lead's spot
    public enum BaltazarPDSpacing { M50 = 0, M100 = 1, M250 = 2, Even = 3 } // close PD guard: gap between neighbouring craft, EVEN = spread evenly

    [Serializable]
    public struct BaltazarPDSettings : IEquatable<BaltazarPDSettings>
    {
        public const float MetersPerWorldUnit = 10f;

        public BaltazarPDMode Mode;     // MODE: BOTH / MSL / CRFT / OFF
        public BaltazarPDZone Zone;
        public BaltazarPDCoherence Coherence;
        public BaltazarPDRange Range;
        public BaltazarPDGuard Guard;   // close PD guard mode (BaltazarPDGuardStation); OFF = vanilla guard
        public BaltazarPDPosition Positioning; // close PD guard spot (POS): MAN = where the guard order found it, AUTO = threat side
        public BaltazarPDRotate Rotate;        // close PD guard facing when not turned to a threat (ROT): OUT / HDG / MOV
        public BaltazarPDTurn Turn;            // close PD guard: turn toward threats in turret reach (TURN): YES / NO
        public BaltazarPDLayout Layout;        // close PD guard wingmen (LAYOUT): RING / SPHERE
        public BaltazarPDSpacing Spacing;      // close PD guard wingmen (SPACING): 50 / 100 / 250 m / EVEN

        // TRRT was merged into MODE: OFF = BaltazarPD off for this flight.
        public bool TurretsOn => Mode != BaltazarPDMode.Off;

        public static BaltazarPDSettings Default => new BaltazarPDSettings
        {
            Mode = BaltazarPDMode.Both,
            Zone = BaltazarPDZone.Guard,
            Coherence = BaltazarPDCoherence.Split,
            Range = BaltazarPDRange.Max,   // Wit 2026-12-18: default RNG MAX
            Guard = BaltazarPDGuard.M250,
            Positioning = BaltazarPDPosition.Manual,
            Rotate = BaltazarPDRotate.Outward,
            Turn = BaltazarPDTurn.Yes,
            Layout = BaltazarPDLayout.Ring,
            Spacing = BaltazarPDSpacing.M100,
        };

        // Search radius around the zone centre, in world units. MAX = no zone limit (weapon range still applies).
        public float RangeWorldUnits
        {
            get
            {
                switch (Range)
                {
                    case BaltazarPDRange.M800: return 800f / MetersPerWorldUnit;
                    case BaltazarPDRange.M1600: return 1600f / MetersPerWorldUnit;
                    case BaltazarPDRange.Max: return float.PositiveInfinity;
                    default: return 1200f / MetersPerWorldUnit;
                }
            }
        }

        // Close PD guard: gap between the guarded ship's hull (bounding radius) and the station, in world units.
        // 0 = OFF (vanilla guard).
        public float GuardGapWorldUnits
        {
            get
            {
                switch (Guard)
                {
                    case BaltazarPDGuard.M100: return 100f / MetersPerWorldUnit;
                    case BaltazarPDGuard.M250: return 250f / MetersPerWorldUnit;
                    case BaltazarPDGuard.M500: return 500f / MetersPerWorldUnit;
                    default: return 0f;
                }
            }
        }

        // Close PD guard: gap between neighbouring craft, in world units. 0 = EVEN (spread evenly, see the station).
        public float SpacingWorldUnits
        {
            get
            {
                switch (Spacing)
                {
                    case BaltazarPDSpacing.M50: return 50f / MetersPerWorldUnit;
                    case BaltazarPDSpacing.M250: return 250f / MetersPerWorldUnit;
                    case BaltazarPDSpacing.Even: return 0f;
                    default: return 100f / MetersPerWorldUnit;
                }
            }
        }

        public bool Allows(ContactClassification type)
        {
            switch (type)
            {
                case ContactClassification.Missile:
                    return Mode == BaltazarPDMode.Missiles || Mode == BaltazarPDMode.Both;
                case ContactClassification.SmallCraft:
                    return Mode == BaltazarPDMode.Craft || Mode == BaltazarPDMode.Both;
                default:
                    return false; // never ships, structures, shells, lifeboats
            }
        }

        // Clamp anything out of range (bad network data, old prefab values) back to the default for that field.
        public BaltazarPDSettings Sanitized()
        {
            BaltazarPDSettings d = Default;
            BaltazarPDSettings s = this;
            if ((int)s.Mode < 0 || (int)s.Mode > 3) s.Mode = d.Mode;
            if ((int)s.Zone < 0 || (int)s.Zone > 2) s.Zone = d.Zone;
            if ((int)s.Coherence < 0 || (int)s.Coherence > 2) s.Coherence = d.Coherence;
            if ((int)s.Range < 0 || (int)s.Range > 3) s.Range = d.Range;
            if ((int)s.Guard < 0 || (int)s.Guard > 3) s.Guard = d.Guard;
            if ((int)s.Positioning < 0 || (int)s.Positioning > 1) s.Positioning = d.Positioning;
            if ((int)s.Rotate < 0 || (int)s.Rotate > 2) s.Rotate = d.Rotate;
            if ((int)s.Turn < 0 || (int)s.Turn > 1) s.Turn = d.Turn;
            if ((int)s.Layout < 0 || (int)s.Layout > 1) s.Layout = d.Layout;
            if ((int)s.Spacing < 0 || (int)s.Spacing > 3) s.Spacing = d.Spacing;
            return s;
        }

        // 10 bytes on the wire, same order everywhere (panel order).
        public void Write(NetworkWriter writer)
        {
            writer.WriteByte((byte)Mode);
            writer.WriteByte((byte)Zone);
            writer.WriteByte((byte)Coherence);
            writer.WriteByte((byte)Range);
            writer.WriteByte((byte)Guard);
            writer.WriteByte((byte)Positioning);
            writer.WriteByte((byte)Rotate);
            writer.WriteByte((byte)Turn);
            writer.WriteByte((byte)Layout);
            writer.WriteByte((byte)Spacing);
        }

        public static BaltazarPDSettings Read(NetworkReader reader)
        {
            BaltazarPDSettings s;
            s.Mode = (BaltazarPDMode)reader.ReadByte();
            s.Zone = (BaltazarPDZone)reader.ReadByte();
            s.Coherence = (BaltazarPDCoherence)reader.ReadByte();
            s.Range = (BaltazarPDRange)reader.ReadByte();
            s.Guard = (BaltazarPDGuard)reader.ReadByte();
            s.Positioning = (BaltazarPDPosition)reader.ReadByte();
            s.Rotate = (BaltazarPDRotate)reader.ReadByte();
            s.Turn = (BaltazarPDTurn)reader.ReadByte();
            s.Layout = (BaltazarPDLayout)reader.ReadByte();
            s.Spacing = (BaltazarPDSpacing)reader.ReadByte();
            return s.Sanitized();
        }

        public bool Equals(BaltazarPDSettings o)
        {
            return Mode == o.Mode && Zone == o.Zone && Coherence == o.Coherence && Range == o.Range && Guard == o.Guard && Positioning == o.Positioning && Rotate == o.Rotate && Turn == o.Turn && Layout == o.Layout && Spacing == o.Spacing;
        }

        public override bool Equals(object obj) => obj is BaltazarPDSettings o && Equals(o);

        public override int GetHashCode()
        {
            return (int)Mode | ((int)Zone << 2) | ((int)Coherence << 4) | ((int)Range << 6) | ((int)Guard << 8) | ((int)Positioning << 10) | ((int)Rotate << 12) | ((int)Turn << 14) | ((int)Layout << 16) | ((int)Spacing << 18);
        }

        public override string ToString() => $"MODE={Mode} ZONE={Zone} COHR={Coherence} RNG={Range} GRD={Guard} POS={Positioning} ROT={Rotate} TURN={Turn} LAYOUT={Layout} SPACING={Spacing}";
    }
}
