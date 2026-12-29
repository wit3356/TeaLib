// VoicepackFleetData - which voice pack each ship uses, stored in the fleet file as <Voicepack>id</Voicepack>
// inside each <Ship> (same tag and place as the old Voicepack Selector, so old fleets keep their picks).
//
// Picks belong to ONE fleet file, never to a ship key alone: copied ship designs keep their key, so several fleet
// files can hold the same key (2026-12-20 bug: reading TF Scyzoryk / TF Zegarek for the Testing Range enemy list wiped
// the picks of JOHN NEBULOUS, which holds the same ships). So picks travel with the objects vanilla already passes along:
//
//   file / byte buffer --(ReadXMLFleet / LoadFromBuffer)--> SerializedFleet --(Fleet ctor)--> Fleet --> Ship.Fleet
//   Fleet --(GetSerializable)--> SerializedFleet --(WriteFleetFile)--> file
//
// Verified in the game decompile (0.6.2.6):
//  - SerializedShip.ReadFromDocument reads only the child elements it knows, so vanilla ignores the extra tag, and
//    Fleet.WriteFleetFile(folder, saveName, SerializedFleet) rewrites the whole file without it. We add it back right after.
//  - Fleet.ReadXMLFleet(FilePath) is the file reader behind LoadFromFile and every GetSummaryForFleet(FilePath ...).
//    Fleet lists (SaveFileCollection.GetAllFilesInFoldersAsync) call it on a worker thread (Task.Run).
//  - Fleet.LoadFromBuffer(byte[]) reads the fleet a match spawns from (SkirmishGameManager.TrySpawnPlayerFleet).
//    That buffer is the raw fleet file (Fleet.LoadBytesForTransfer and FleetSummary.Stage -> LocalFileSource.ReadFileBytes
//    are both File.ReadAllBytes), so our tags are in it, for lobby matches and the Testing Range.
//  - Fleet(string, HullBadge, SerializedFleet, Guid) (match) and Fleet(string, HullBadge, SerializedFleet, ShipSpawnCallback)
//    (editor, LoadFromFile) build a Fleet from a SerializedFleet. In a match, Ship.SyncroutineSpawnShipForPlayer calls
//    PlayerFleet.AddShip (-> Ship.SetFleet) before ShipController.Initialize, so Ship.Fleet is set when we apply the voice.
//  - Fleet.SaveToFile writes WriteFleetFile(folder, saveName, this.GetSerializable()); FleetSummary.SaveFile writes the
//    SerializedFleet it was read with. Both reach the WriteFleetFile postfix with a SerializedFleet that carries picks.
// ConditionalWeakTable keeps no object alive and is thread-safe. A pick set is filled before it is attached and only
// changed afterwards on the main thread (the ship identity window).

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Xml;
using Ships;
using Ships.Serialization;
using UnityEngine;
using Utility;

namespace AndrakeVoicepack
{
    internal static class VoicepackFleetData
    {
        public const string TagName = "Voicepack";

        private sealed class Picks
        {
            public readonly Dictionary<Guid, string> ByShip = new Dictionary<Guid, string>();
        }

        private static readonly ConditionalWeakTable<SerializedFleet, Picks> _serialized = new ConditionalWeakTable<SerializedFleet, Picks>();
        private static readonly ConditionalWeakTable<Fleet, Picks> _fleets = new ConditionalWeakTable<Fleet, Picks>();

        // ---- the ship identity window and the match ----

        public static string Get(Ship ship)
        {
            Fleet fleet = ship != null ? ship.Fleet : null;
            if (fleet == null) return null;
            return _fleets.TryGetValue(fleet, out Picks picks) && picks.ByShip.TryGetValue(ship.Key, out string id) ? id : null;
        }

        // Returns false when the ship has no fleet (nothing stored).
        public static bool Set(Ship ship, string id)
        {
            Fleet fleet = ship != null ? ship.Fleet : null;
            if (fleet == null) return false;
            Picks picks = _fleets.GetValue(fleet, _ => new Picks());
            if (string.IsNullOrEmpty(id)) picks.ByShip.Remove(ship.Key);
            else picks.ByShip[ship.Key] = id;
            return true;
        }

        // ---- reading (ReadXMLFleet / LoadFromBuffer postfixes) ----

        public static void ReadFromFile(FilePath path, SerializedFleet fleet)
        {
            if (fleet == null || !path.Exists) return;
            XmlDocument doc = new XmlDocument();
            using (FileStream stream = new FileStream(path.RelativePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                doc.Load(stream);
            Attach(fleet, ReadTags(doc));
        }

        public static void ReadFromBuffer(byte[] buffer, SerializedFleet fleet)
        {
            if (fleet == null || buffer == null || buffer.Length == 0) return;
            XmlDocument doc = new XmlDocument();
            using (MemoryStream stream = new MemoryStream(buffer, false))
                doc.Load(stream);
            Attach(fleet, ReadTags(doc));
        }

        private static Picks ReadTags(XmlDocument doc)
        {
            Picks picks = new Picks();
            foreach (XmlElement ship in ShipElements(doc))
            {
                if (!TryKey(ship, out Guid key)) continue;
                string id = ship[TagName]?.InnerText?.Trim();
                if (!string.IsNullOrEmpty(id)) picks.ByShip[key] = id;
            }
            return picks;
        }

        private static void Attach(SerializedFleet fleet, Picks picks)
        {
            _serialized.Remove(fleet);
            if (picks != null && picks.ByShip.Count > 0) _serialized.Add(fleet, picks);
        }

        // ---- passing along (Fleet ctor / GetSerializable postfixes) ----

        public static void CopyToFleet(SerializedFleet saved, Fleet fleet)
        {
            if (saved == null || fleet == null) return;
            _fleets.Remove(fleet);
            if (_serialized.TryGetValue(saved, out Picks picks))
                _fleets.Add(fleet, Clone(picks));
        }

        public static void CopyToSerialized(Fleet fleet, SerializedFleet result)
        {
            if (fleet == null || result == null) return;
            _serialized.Remove(result);
            if (_fleets.TryGetValue(fleet, out Picks picks) && picks.ByShip.Count > 0)
                _serialized.Add(result, Clone(picks));
        }

        private static Picks Clone(Picks source)
        {
            Picks copy = new Picks();
            foreach (var kv in source.ByShip) copy.ByShip[kv.Key] = kv.Value;
            return copy;
        }

        // ---- writing (WriteFleetFile postfix): vanilla just rewrote the file without our tags ----

        public static void WriteToFile(FilePath path, SerializedFleet fleet)
        {
            if (fleet == null || !path.Exists) return;
            if (!_serialized.TryGetValue(fleet, out Picks picks) || picks.ByShip.Count == 0) return;

            XmlDocument doc = new XmlDocument();
            using (FileStream stream = new FileStream(path.RelativePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                doc.Load(stream);

            int written = 0;
            foreach (XmlElement ship in ShipElements(doc))
            {
                if (!TryKey(ship, out Guid key)) continue;
                XmlElement old = ship[TagName];
                if (old != null) ship.RemoveChild(old);

                if (!picks.ByShip.TryGetValue(key, out string id) || string.IsNullOrEmpty(id)) continue;

                XmlElement tag = doc.CreateElement(TagName);
                tag.InnerText = id;
                XmlElement after = ship["SymbolOption"];
                if (after != null) ship.InsertAfter(tag, after);
                else ship.AppendChild(tag);
                written++;
            }
            if (written == 0) return;

            // Same pattern as vanilla WriteXmlDocument: write a temp file, then copy over the real one.
            FilePath temp = path.TempVariant();
            using (FileStream stream = new FileStream(temp.RelativePath, FileMode.Create))
                doc.Save(stream);
            File.Copy(temp.RelativePath, path.RelativePath, true);
            File.Delete(temp.RelativePath);
            Debug.Log($"{VoicepackSelectorEntry.LogTag} Saved {written} voice pack pick(s) into {path.RelativePath}");
        }

        private static IEnumerable<XmlElement> ShipElements(XmlDocument doc)
        {
            foreach (XmlNode node in doc.GetElementsByTagName("Ship"))
                if (node is XmlElement e && e.ParentNode != null && e.ParentNode.Name == "Ships")
                    yield return e;
        }

        private static bool TryKey(XmlElement ship, out Guid key)
        {
            key = Guid.Empty;
            string text = ship["Key"]?.InnerText?.Trim();
            return !string.IsNullOrEmpty(text) && Guid.TryParse(text, out key);
        }
    }
}
