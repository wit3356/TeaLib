// HullSectionConfig - reads vanilla RandomModularHull piece lists and builds / edits its config.
//
// Verified in the decompile (Ships\RandomModularHull.cs, Ships\ModularHullPrimaryStructure.cs):
//   RandomModularHull private fields: ModularHullPrimaryStructure[] _bows, _cores, _sterns;
//     ModularHullSecondaryStructure[] _superstructures. Slot order in configs: 0 bow, 1 core, 2 stern.
//   RandomModularHull.RandomHullConfiguration : BaseHull.HullConfiguration (public) with
//     PrimaryStructure (ModularHullPrimaryStructure.SegmentConfiguration[3] {string Key; int[] Dressing}),
//     SecondaryStructure (RandomModularHull.SecondaryStructureConfig[] {string Key; int Segment; int SnapPoint}),
//     Color HullTint, Vector3 TextureVariation.
//   ModularHullPrimaryStructure.LoadConfiguration reads config.Dressing.Length -> Dressing must never be null.
//   BuildSecondaryStructure indexes SuperstructurePoints[SnapPoint] without a bounds check -> Repair() drops
//     a tower whose segment / snap point doesn't exist. New towers always use SnapPoint 0 (one snap point per section).
//   ModularHullPrimaryStructure._key defaults to Guid.NewGuid(); BuildPrimaryStructure picks FirstOrDefault by key,
//     and SelectRandom (UnityEngine.Random) when no key matches -> Repair() maps unknown keys to the first entry.
//
// We never change vanilla's format: the result is a normal RandomHullConfiguration, saved in the fleet / ship XML
// exactly like the Marauder's, and sent to clients inside the ship XML by vanilla.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Ships;
using UnityEngine;

namespace AndrakeHullSections
{
    internal static class HullSectionConfig
    {
        // Fixed cosmetics for default layouts, so server and every client build the exact same hull even when a
        // ship arrives with no config at all. (Vanilla's random roll uses grey 0.35-0.8 and a random offset.)
        private static readonly Color DefaultTint = new Color(0.575f, 0.575f, 0.575f, 1f);

        private static FieldInfo _fBows, _fCores, _fSterns, _fSupers;

        // Called once by the entry point. Throws if a field is missing, so patching is aborted all-or-nothing.
        public static void ResolveFields()
        {
            _fBows = Require(AccessTools.Field(typeof(RandomModularHull), "_bows"), "_bows");
            _fCores = Require(AccessTools.Field(typeof(RandomModularHull), "_cores"), "_cores");
            _fSterns = Require(AccessTools.Field(typeof(RandomModularHull), "_sterns"), "_sterns");
            _fSupers = Require(AccessTools.Field(typeof(RandomModularHull), "_superstructures"), "_superstructures");
        }

        private static FieldInfo Require(FieldInfo f, string name)
        {
            if (f == null) throw new MissingFieldException("Ships.RandomModularHull", name);
            return f;
        }

        public static ModularHullPrimaryStructure[] GetSections(RandomModularHull hull, HullSectionSlot slot)
        {
            if (hull == null) return new ModularHullPrimaryStructure[0];
            FieldInfo f = slot == HullSectionSlot.Bow ? _fBows : slot == HullSectionSlot.Core ? _fCores : _fSterns;
            return (f?.GetValue(hull) as ModularHullPrimaryStructure[] ?? new ModularHullPrimaryStructure[0])
                .Where(x => x != null).ToArray();
        }

        public static ModularHullSecondaryStructure[] GetTowers(RandomModularHull hull)
        {
            if (hull == null) return new ModularHullSecondaryStructure[0];
            return (_fSupers?.GetValue(hull) as ModularHullSecondaryStructure[] ?? new ModularHullSecondaryStructure[0])
                .Where(x => x != null).ToArray();
        }

        public static string GetPieceKey(GameObject piece)
        {
            if (piece == null) return null;
            ModularHullPrimaryStructure p = piece.GetComponent<ModularHullPrimaryStructure>();
            if (p != null) return p.Key;
            ModularHullSecondaryStructure s = piece.GetComponent<ModularHullSecondaryStructure>();
            return s != null ? s.Key : null;
        }

        private static ModularHullPrimaryStructure.SegmentConfiguration MakeSegment(ModularHullPrimaryStructure prefab)
        {
            // One dressing entry per ModularHullDressing in the prefab, all set to option 0.
            // Same lookup and order as ModularHullPrimaryStructure.InitializeNewRandom / LoadConfiguration.
            return new ModularHullPrimaryStructure.SegmentConfiguration
            {
                Key = prefab.Key,
                Dressing = new int[DressingCount(prefab)],
            };
        }

        // Default: first entry of each list, first tower (or none when there are no towers).
        public static RandomModularHull.RandomHullConfiguration BuildDefault(RandomModularHull hull, SelectableHullSections helper)
        {
            ModularHullPrimaryStructure[] bows = GetSections(hull, HullSectionSlot.Bow);
            ModularHullPrimaryStructure[] cores = GetSections(hull, HullSectionSlot.Core);
            ModularHullPrimaryStructure[] sterns = GetSections(hull, HullSectionSlot.Stern);
            if (bows.Length == 0 || cores.Length == 0 || sterns.Length == 0)
                throw new InvalidOperationException($"Hull '{hull.name}' needs at least one bow, core and stern in RandomModularHull.");

            RandomModularHull.RandomHullConfiguration config = new RandomModularHull.RandomHullConfiguration
            {
                PrimaryStructure = new[] { MakeSegment(bows[0]), MakeSegment(cores[0]), MakeSegment(sterns[0]) },
                SecondaryStructure = new RandomModularHull.SecondaryStructureConfig[0],
                HullTint = DefaultTint,
                TextureVariation = Vector3.zero,
            };

            ModularHullSecondaryStructure[] towers = GetTowers(hull);
            if (towers.Length > 0)
                config = WithTower(config, towers[0].Key, helper);
            return config;
        }

        public static RandomModularHull.RandomHullConfiguration Clone(RandomModularHull.RandomHullConfiguration src)
        {
            if (src == null) return null;
            RandomModularHull.RandomHullConfiguration copy = new RandomModularHull.RandomHullConfiguration
            {
                HullTint = src.HullTint,
                TextureVariation = src.TextureVariation,
                PrimaryStructure = src.PrimaryStructure != null
                    ? src.PrimaryStructure.Select(s => new ModularHullPrimaryStructure.SegmentConfiguration
                    {
                        Key = s.Key,
                        Dressing = s.Dressing != null ? (int[])s.Dressing.Clone() : new int[0],
                    }).ToArray()
                    : null,
                SecondaryStructure = src.SecondaryStructure != null
                    ? (RandomModularHull.SecondaryStructureConfig[])src.SecondaryStructure.Clone()
                    : new RandomModularHull.SecondaryStructureConfig[0],
            };
            return copy;
        }

        private static int DressingCount(ModularHullPrimaryStructure prefab)
            => prefab.GetComponentsInChildren<ModularHullDressing>(true).Length;

        // ModularHullPrimaryStructure.LoadConfiguration only calls Select() for the first Dressing.Length dressings;
        // any dressing past that keeps ALL its options visible. So the array is padded with option 0 up to the
        // prefab's dressing count. Longer arrays are fine (vanilla uses Mathf.Min).
        private static int[] PadDressing(int[] dressing, int count)
        {
            if (dressing == null) return new int[count];
            if (dressing.Length >= count) return dressing;
            int[] padded = new int[count];
            Array.Copy(dressing, padded, dressing.Length);
            return padded;
        }

        private static bool HasSnapPoint(ModularHullPrimaryStructure prefab, int snapPoint)
        {
            Transform[] points = prefab != null ? prefab.SuperstructurePoints : null;
            return points != null && snapPoint >= 0 && snapPoint < points.Length && points[snapPoint] != null;
        }

        // Returns a repaired COPY of the config that every machine builds the same way, or null when it can't be
        // repaired (caller then uses the default). Only prefab data is used, never randomness, so the server and
        // every client get the identical result from the same input.
        //   - Fewer than 3 primary entries -> null.
        //   - Unknown section key -> first entry of that list (vanilla would pick a RANDOM piece per machine).
        //   - Dressing null / too short -> padded with option 0.
        //   - Tower with unknown key -> first tower (or dropped when the hull has none).
        //   - Tower on a segment / snap point that doesn't exist (vanilla BuildSecondaryStructure has no bounds
        //     check and would throw) -> dropped (Wit's rule: never moved to another section).
        public static RandomModularHull.RandomHullConfiguration Repair(
            RandomModularHull hull, SelectableHullSections helper, RandomModularHull.RandomHullConfiguration src)
        {
            if (hull == null || src == null || src.PrimaryStructure == null || src.PrimaryStructure.Length < 3) return null;
            RandomModularHull.RandomHullConfiguration c = Clone(src);
            c.PrimaryStructure = c.PrimaryStructure.Take(3).ToArray(); // vanilla only reads 0..2

            ModularHullPrimaryStructure[] built = new ModularHullPrimaryStructure[3];
            for (int i = 0; i < 3; i++)
            {
                ModularHullPrimaryStructure[] options = GetSections(hull, (HullSectionSlot)i);
                if (options.Length == 0) return null;
                string key = c.PrimaryStructure[i].Key;
                ModularHullPrimaryStructure prefab = options.FirstOrDefault(x => x.Key == key);
                if (prefab == null)
                {
                    prefab = options[0];
                    Debug.LogWarning($"[AndrakeHullSections] Hull '{hull.SaveKey}': no {(HullSectionSlot)i} section with key '{key}', using '{prefab.name}'.");
                    c.PrimaryStructure[i] = MakeSegment(prefab);
                }
                else
                {
                    c.PrimaryStructure[i].Dressing = PadDressing(c.PrimaryStructure[i].Dressing, DressingCount(prefab));
                }
                built[i] = prefab;
            }

            ModularHullSecondaryStructure[] towers = GetTowers(hull);
            List<RandomModularHull.SecondaryStructureConfig> kept = new List<RandomModularHull.SecondaryStructureConfig>();
            foreach (RandomModularHull.SecondaryStructureConfig entry in c.SecondaryStructure ?? new RandomModularHull.SecondaryStructureConfig[0])
            {
                RandomModularHull.SecondaryStructureConfig s = entry;
                if (!towers.Any(x => x.Key == s.Key))
                {
                    if (towers.Length == 0)
                    {
                        Debug.LogWarning($"[AndrakeHullSections] Hull '{hull.SaveKey}': tower '{s.Key}' dropped, the hull has no towers.");
                        continue;
                    }
                    Debug.LogWarning($"[AndrakeHullSections] Hull '{hull.SaveKey}': no tower with key '{s.Key}', using '{towers[0].name}'.");
                    s.Key = towers[0].Key;
                }

                // Wit's rule: a tower whose segment / snap point doesn't exist is dropped, never moved.
                bool valid = s.Segment >= 0 && s.Segment < 3 && HasSnapPoint(built[s.Segment], s.SnapPoint);
                if (!valid)
                {
                    Debug.LogWarning($"[AndrakeHullSections] Hull '{hull.SaveKey}': tower '{s.Key}' dropped, segment {s.Segment} snap point {s.SnapPoint} does not exist in this layout.");
                    continue;
                }
                kept.Add(s);
            }
            c.SecondaryStructure = kept.ToArray();
            return c;
        }

        // Logs once per hull type when two pieces share a key. Duplicating a prefab in Unity (Ctrl+D) copies the
        // serialized _key, and vanilla always builds the FIRST piece with a key, so the copy could never be used.
        private static readonly HashSet<string> _keysChecked = new HashSet<string>();

        public static void CheckKeysOnce(RandomModularHull hull)
        {
            if (hull == null || !_keysChecked.Add(hull.SaveKey ?? "")) return;
            List<(string key, string name)> all = new List<(string, string)>();
            foreach (HullSectionSlot slot in new[] { HullSectionSlot.Bow, HullSectionSlot.Core, HullSectionSlot.Stern })
                all.AddRange(GetSections(hull, slot).Select(x => (x.Key, slot + " " + x.name)));
            all.AddRange(GetTowers(hull).Select(x => (x.Key, "Tower " + x.name)));

            foreach ((string key, string name) empty in all.Where(x => string.IsNullOrEmpty(x.key)))
                Debug.LogError($"[AndrakeHullSections] Hull '{hull.SaveKey}': piece '{empty.name}' has an empty key.");
            foreach (IGrouping<string, (string key, string name)> dup in all.Where(x => !string.IsNullOrEmpty(x.key)).GroupBy(x => x.key).Where(g => g.Count() > 1))
                Debug.LogError($"[AndrakeHullSections] Hull '{hull.SaveKey}': pieces {string.Join(", ", dup.Select(x => "'" + x.name + "'"))} share key '{dup.Key}'. Only the first can ever be built: give each piece its own key (new GUID) before saving ships with them.");
        }

        public static RandomModularHull.RandomHullConfiguration WithSection(
            RandomModularHull.RandomHullConfiguration current, HullSectionSlot slot, ModularHullPrimaryStructure prefab)
        {
            RandomModularHull.RandomHullConfiguration copy = Clone(current);
            int i = (int)slot;
            if (copy.PrimaryStructure[i].Key != prefab.Key)
                copy.PrimaryStructure[i] = MakeSegment(prefab); // new piece: its own dressing, all option 0
            return copy;
        }

        // towerKey null = no tower.
        public static RandomModularHull.RandomHullConfiguration WithTower(
            RandomModularHull.RandomHullConfiguration current, string towerKey, SelectableHullSections helper)
        {
            RandomModularHull.RandomHullConfiguration copy = Clone(current);
            if (string.IsNullOrEmpty(towerKey))
            {
                copy.SecondaryStructure = new RandomModularHull.SecondaryStructureConfig[0];
            }
            else
            {
                copy.SecondaryStructure = new[]
                {
                    new RandomModularHull.SecondaryStructureConfig
                    {
                        Key = towerKey,
                        Segment = (int)(helper != null ? helper.TowerSection : HullSectionSlot.Core),
                        SnapPoint = 0,
                    },
                };
            }
            return copy;
        }

        public static string CurrentKey(RandomModularHull.RandomHullConfiguration config, HullSectionSlot slot)
        {
            if (config?.PrimaryStructure == null || config.PrimaryStructure.Length <= (int)slot) return null;
            return config.PrimaryStructure[(int)slot].Key;
        }

        public static string CurrentTowerKey(RandomModularHull.RandomHullConfiguration config)
        {
            if (config?.SecondaryStructure == null || config.SecondaryStructure.Length == 0) return null;
            return config.SecondaryStructure[0].Key;
        }

        // "Mounting: 5x 2x2x2" style summary of a section's sockets, grouped by type and size.
        public static string SocketSummary(ModularHullPrimaryStructure prefab)
        {
            HullSocket[] sockets = prefab != null ? prefab.GetSockets() : new HullSocket[0];
            if (sockets.Length == 0) return "$ANDRAKE_HULLSECTIONS_NOSOCKETS|No sockets|";
            List<string> lines = new List<string>();
            foreach (IGrouping<HullSocketType, HullSocket> byType in sockets.GroupBy(s => s.Type).OrderBy(g => g.Key))
            {
                IEnumerable<string> sizes = byType
                    .GroupBy(s => s.Size.Dimensions)
                    .OrderByDescending(g => g.Key.x * g.Key.y * g.Key.z)
                    .Select(g => $"{g.Count()}x {g.Key.x}x{g.Key.y}x{g.Key.z}");
                lines.Add($"<b>{byType.Key.GetUIString()}:</b> {string.Join(", ", sizes)}");
            }
            return string.Join("\n", lines);
        }
    }
}
