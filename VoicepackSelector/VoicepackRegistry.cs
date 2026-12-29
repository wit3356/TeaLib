// VoicepackRegistry - finds every ship voice pack and announcer pack this client can use.
//
// Sources (verified in the game decompile, 0.6.2.6):
//  1. Addressables: vanilla ShipController.Initialize lists voices with
//     AddressableResourceCollection<VoiceCallbackSet>.GetCollection(new[] { "VoiceCallbackSet" }) and picks one at random.
//     Mods that ship an Addressables catalog (ModInfo.AssetCatalogs) with that label show up here too.
//     We ask for the same cached collection, so the list is the same one vanilla picks from.
//  2. Old-style mod bundles: manifest.xml <Voices><Entry Address=".."/></Voices> (and <Announcers>, the old
//     Voicepack Selector convention). Bundles.BundleManifest still has a Voices list, but BundleManager no longer loads it,
//     so packs shipped this way (e.g. Highfleet Voice-pack EN, Workshop 2932750736) are only usable through this mod.
//     BundleManager.ProcessAssetBundleInternal calls bundle.Unload(false) after processing each bundle, so by the time
//     the main menu is up the bundle objects in ModRecord._loadedBundles are unloaded. We load each mod bundle again
//     from its file (the same FilePath(AssetBundles[i], FileLocation.Directory) vanilla uses), read the manifest, load the
//     packs, load their audio data, then Unload(false) again so a later vanilla mod reload can open the file normally.
//
// Ids: bundle packs use the asset name (e.g. "HighfleetEN"; the same name the old Voicepack Selector wrote into fleet files).
// Addressable packs use the location's PrimaryKey; a fleet tag that holds only the short name (file name without folder and
// extension) also matches.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using Modding;
using Sound;
using UnityEngine;
using UnityEngine.ResourceManagement.ResourceLocations;
using Utility;

namespace AndrakeVoicepack
{
    internal sealed class VoicepackEntry
    {
        public string Id;
        public string Display;
        public VoiceCallbackSet Asset;          // bundle pack (already loaded), or null
        public IResourceLocation Location;      // Addressables pack, or null
    }

    internal sealed class AnnouncerEntry
    {
        public string Id;
        public string Display;
        public AnnouncerVoiceSet Asset;
    }

    internal static class VoicepackRegistry
    {
        public const string VoiceLabel = "VoiceCallbackSet";   // same label vanilla ShipController uses

        private static readonly List<VoicepackEntry> _bundlePacks = new List<VoicepackEntry>();
        private static readonly List<AnnouncerEntry> _announcers = new List<AnnouncerEntry>();
        private static AddressableResourceCollection<VoiceCallbackSet> _collection;

        public static IReadOnlyList<AnnouncerEntry> Announcers => _announcers;

        // Called after every (re)load of mods (MainMenu.OnFinishedLoading).
        public static void Rescan()
        {
            _bundlePacks.Clear();
            _announcers.Clear();

            foreach (ModRecord mod in ModDatabase.Instance.LoadedMods.ToList())
            {
                try { ScanMod(mod); }
                catch (Exception e)
                {
                    Debug.LogError($"{VoicepackSelectorEntry.LogTag} Failed to read voice packs from mod '{mod?.Info?.ModName}': {e}");
                }
            }

            _collection = AddressableResourceCollection<VoiceCallbackSet>.GetCollection(new[] { VoiceLabel });
            _collection.Completed += c =>
                Debug.Log($"{VoicepackSelectorEntry.LogTag} {c.Count} Addressables voice pack(s), {_bundlePacks.Count} bundle voice pack(s), {_announcers.Count} announcer pack(s).");
        }

        private static void ScanMod(ModRecord mod)
        {
            ModInfo info = mod?.Info;
            if (info?.AssetBundles == null || info.AssetBundles.Length == 0) return;

            List<AssetBundle> live = VoicepackAccess.LoadedBundles(mod);
            for (int i = 0; i < info.AssetBundles.Length; i++)
            {
                AssetBundle bundle = (live != null && i < live.Count) ? live[i] : null;
                bool ours = false;
                if (bundle == null)     // Unity null: vanilla already unloaded it (normal case)
                {
                    FilePath path = new FilePath(info.AssetBundles[i], info.FileLocation.Directory);
                    if (!path.Exists) continue;
                    bundle = AssetBundle.LoadFromFile(path.RelativePath);
                    if (bundle == null)
                    {
                        Debug.LogWarning($"{VoicepackSelectorEntry.LogTag} Could not open bundle {path.RelativePath} of mod '{info.ModName}'.");
                        continue;
                    }
                    ours = true;
                }

                try { ReadBundle(bundle, info); }
                finally { if (ours) bundle.Unload(false); }
            }
        }

        private static void ReadBundle(AssetBundle bundle, ModInfo info)
        {
            TextAsset manifestAsset = bundle.LoadAsset<TextAsset>("manifest.xml");
            if (manifestAsset == null) return;

            XmlDocument doc = new XmlDocument();
            doc.LoadXml(manifestAsset.text.TrimStart('\uFEFF'));
            XmlElement root = doc.DocumentElement;
            if (root == null) return;

            string basePath = root["BasePath"]?.InnerText?.Trim() ?? "";

            foreach (string address in EntryAddresses(root, "Voices"))
            {
                string full = string.IsNullOrEmpty(basePath) ? address : basePath + "/" + address;
                VoiceCallbackSet pack = bundle.LoadAsset<VoiceCallbackSet>(full);
                if (pack == null)
                {
                    Debug.LogWarning($"{VoicepackSelectorEntry.LogTag} Mod '{info.ModName}': no VoiceCallbackSet at '{full}'.");
                    continue;
                }
                if (_bundlePacks.Any(p => p.Id == pack.name))
                {
                    Debug.LogWarning($"{VoicepackSelectorEntry.LogTag} Mod '{info.ModName}': voice pack '{pack.name}' already loaded from another mod; skipped.");
                    continue;
                }
                PreloadVoice(pack);
                pack.SourceModId = info.UniqueIdentifier;
                _bundlePacks.Add(new VoicepackEntry { Id = pack.name, Display = pack.name, Asset = pack });
                Debug.Log($"{VoicepackSelectorEntry.LogTag} Loaded voice pack '{pack.name}' from mod '{info.ModName}'.");
            }

            foreach (string address in EntryAddresses(root, "Announcers"))
            {
                string full = string.IsNullOrEmpty(basePath) ? address : basePath + "/" + address;
                AnnouncerVoiceSet ann = bundle.LoadAsset<AnnouncerVoiceSet>(full);
                if (ann == null)
                {
                    Debug.LogWarning($"{VoicepackSelectorEntry.LogTag} Mod '{info.ModName}': no AnnouncerVoiceSet at '{full}'.");
                    continue;
                }
                // Vanilla reads TimeWarnings[...] and NumberedObjectives[...] without null/empty checks (SkirmishGameManager),
                // so an incomplete pack would throw every frame in a match. Refuse it instead.
                if (ann.TimeWarnings == null || ann.NumberedObjectives == null || ann.NumberedObjectives.Length == 0)
                {
                    Debug.LogWarning($"{VoicepackSelectorEntry.LogTag} Mod '{info.ModName}': announcer '{ann.name}' has no TimeWarnings or NumberedObjectives; skipped.");
                    continue;
                }
                if (_announcers.Any(a => a.Id == ann.name)) continue;
                PreloadAnnouncer(ann);
                _announcers.Add(new AnnouncerEntry { Id = ann.name, Display = $"{ann.name} ({info.ModName})", Asset = ann });
                Debug.Log($"{VoicepackSelectorEntry.LogTag} Loaded announcer pack '{ann.name}' from mod '{info.ModName}'.");
            }
        }

        private static IEnumerable<string> EntryAddresses(XmlElement root, string listName)
        {
            XmlElement list = root[listName];
            if (list == null) yield break;
            foreach (XmlNode node in list.ChildNodes)
            {
                if (node is XmlElement e && e.Name == "Entry")
                {
                    string address = e.GetAttribute("Address");
                    if (!string.IsNullOrWhiteSpace(address)) yield return address.Trim();
                }
            }
        }

        // The bundle is unloaded with Unload(false) right after; load the audio data now so clips stay playable.
        private static void PreloadVoice(VoiceCallbackSet pack)
        {
            foreach (var field in typeof(VoiceCallbackSet).GetFields())
            {
                if (field.FieldType != typeof(VoiceCallbackLine)) continue;
                VoiceCallbackLine line = field.GetValue(pack) as VoiceCallbackLine;
                if (line == null) continue;
                if (!FillEmptyStates(line))
                {
                    field.SetValue(pack, null);   // no clips at all: vanilla skips a null line without a warning
                    continue;
                }
                Preload(VoicepackAccess.LineCalm(line));
                Preload(VoicepackAccess.LineTense(line));
                Preload(VoicepackAccess.LinePanicked(line));
            }
        }

        // Incomplete packs (e.g. Highfleet EN) have lines with clips for only some crew states. Vanilla
        // VoiceCallbackLine.GetLine then returns null for the other states (it only falls back to HIGHER states), and
        // VoiceCallbackManager plays that null clip: "PlayOneShot was called with a null AudioClip" and silence
        // (seen on ship select, nds.log 2026-12-19). On our own loaded copy of a bundle pack, fill each empty state
        // from the nearest state that has clips. Returns false when the line has no clips at all.
        // Only bundle packs loaded by this mod are touched; Addressables and vanilla packs are never changed.
        private static bool FillEmptyStates(VoiceCallbackLine line)
        {
            AudioClip[] calm = Clean(VoicepackAccess.LineCalm(line));
            AudioClip[] tense = Clean(VoicepackAccess.LineTense(line));
            AudioClip[] panicked = Clean(VoicepackAccess.LinePanicked(line));
            if (calm == null && tense == null && panicked == null) return false;

            VoicepackAccess.LineCalm(line) = calm ?? tense ?? panicked;
            VoicepackAccess.LineTense(line) = tense ?? calm ?? panicked;
            VoicepackAccess.LinePanicked(line) = panicked ?? tense ?? calm;
            return true;
        }

        // Non-null clips only; null when none are left.
        private static AudioClip[] Clean(AudioClip[] clips)
        {
            if (clips == null) return null;
            AudioClip[] kept = clips.Where(c => c != null).ToArray();
            return kept.Length == 0 ? null : kept;
        }

        private static void PreloadAnnouncer(AnnouncerVoiceSet ann)
        {
            if (ann.TimeWarnings != null)
                foreach (AnnouncerVoiceSet.TimeHack hack in ann.TimeWarnings)
                    Preload(hack.Line);
            Preload(ann.GenericObjective);
            if (ann.NumberedObjectives != null)
                foreach (AnnouncerVoiceSet.Objective o in ann.NumberedObjectives)
                    Preload(o);
            Preload(ann.FriendlyFlagAction);
            Preload(ann.EnemyFlagAction);
        }

        private static void Preload(AnnouncerVoiceSet.Objective o)
        {
            Preload(o.FriendlyCaptured); Preload(o.FriendlyCapturing); Preload(o.Contesting);
            Preload(o.EnemyCapturing); Preload(o.EnemyCaptured);
        }

        private static void Preload(AnnouncerVoiceSet.Flag f)
        {
            Preload(f.Taken); Preload(f.Captured); Preload(f.Dropped); Preload(f.Returned);
        }

        private static void Preload(AudioClip[] clips)
        {
            if (clips == null) return;
            foreach (AudioClip clip in clips) Preload(clip);
        }

        private static void Preload(AudioClip clip)
        {
            if (clip != null && clip.loadState == AudioDataLoadState.Unloaded) clip.LoadAudioData();
        }

        // ---- lookups ----

        public static List<VoicepackEntry> AllVoicepacks()
        {
            var all = new List<VoicepackEntry>(_bundlePacks);
            if (_collection != null && _collection.Ready && _collection.AllLocations != null)
            {
                foreach (IResourceLocation loc in _collection.AllLocations)
                {
                    if (loc == null) continue;
                    all.Add(new VoicepackEntry { Id = loc.PrimaryKey, Display = ShortName(loc.PrimaryKey), Location = loc });
                }
            }
            return all.OrderBy(p => p.Display, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static VoicepackEntry Find(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            VoicepackEntry bundle = _bundlePacks.FirstOrDefault(p => p.Id == id);
            if (bundle != null) return bundle;
            if (_collection == null || !_collection.Ready || _collection.AllLocations == null) return null;

            IResourceLocation loc = _collection.AllLocations.FirstOrDefault(l => l != null && l.PrimaryKey == id)
                                    ?? _collection.AllLocations.FirstOrDefault(l => l != null &&
                                           string.Equals(ShortName(l.PrimaryKey), id, StringComparison.OrdinalIgnoreCase));
            return loc == null ? null : new VoicepackEntry { Id = loc.PrimaryKey, Display = ShortName(loc.PrimaryKey), Location = loc };
        }

        public static AnnouncerEntry FindAnnouncer(string id)
        {
            return string.IsNullOrEmpty(id) ? null : _announcers.FirstOrDefault(a => a.Id == id);
        }

        private static string ShortName(string key)
        {
            if (string.IsNullOrEmpty(key)) return key;
            int slash = key.LastIndexOf('/');
            string last = slash >= 0 ? key.Substring(slash + 1) : key;
            string noExt = Path.GetFileNameWithoutExtension(last);
            return string.IsNullOrEmpty(noExt) ? last : noExt;
        }
    }
}
