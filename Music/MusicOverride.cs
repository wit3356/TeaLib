// MusicOverride.cs - client-side music override for Nebulous: Fleet Command.
// NOT COMPILED against Nebulous.dll yet - expect to fix small compile errors on first build.
//
//  * Players drop .ogg/.wav/.mp3 files into folders named after vanilla tracks
//    (e.g. "Skirmish Hunt"). A prefix on MusicManager.PlaySong swaps the vanilla track
//    for a random user file (shuffle bag, no immediate repeat). Vanilla plays on any problem.
//  * Endgame: once the leading team has >= EndgamePercent of the victory points (default 90%, i.e. 900 of 1000), the match is in
//    exactly one of three situations, judged per local player:
//        Ahead  - my team leads by a big margin
//        Behind - the other team leads by a big margin
//        Close  - the race is close (incl. a tie); also what spectators hear
//    Each situation has its own subfolder inside "Skirmish Hunt" and "Skirmish Fight",
//    so the game's Hunt/Fight switching keeps working.
//  * Sequence packs: any other subfolder of a track folder is a pack. Its files play in natural name
//    order; a file with "intro" or "start" in its name plays once first, the rest loops in order.
//  * mixed.txt in a folder: vanilla joins the pool (empty file = equal share, "30" = about 30%).
//  * vanilla.txt in a folder: game tracks (also campaign ones) join the pool by their Addressables name,
//    one per line, e.g. "ss-battle", "Campaign/Music/tbr-post" or a part of a music set "fl-skirmish:Fight".
//    "in order" at the end of a line plays a segmented track's parts in their order instead of at random.
//  * Long files: MaxFileSizeMB limit, clips load one at a time, optional resume position.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.Networking;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.ResourceLocations;
using UnityEngine.SceneManagement;
using Game;
using Modding;   // IModEntryPoint
using Sound;
using Utility;   // TeamIdentifier

namespace MusicOverride
{
    // ------------------------------------------------------------------ entry point
    public class MusicOverrideEntry : IModEntryPoint
    {
        private static bool _patched;

        public void PreLoad()
        {
            try
            {
                if (_patched) return;           // DLL may ship in two mods
                _patched = true;
                Settings.Load();
                new Harmony("musicoverride.nebulous").PatchAll(typeof(MusicOverrideEntry).Assembly);
                Log.Info("Patches applied. Build MVID " + typeof(MusicOverrideEntry).Module.ModuleVersionId
                         + ". Music folder: " + Settings.Root);
            }
            catch (Exception e) { Log.Error("PreLoad failed - vanilla music stays.", e); }
        }

        public void PostLoad()
        {
            try
            {
                var go = new GameObject("MusicOverrideRunner");
                go.hideFlags = HideFlags.HideAndDontSave;
                UnityEngine.Object.DontDestroyOnLoad(go);
                var runner = go.AddComponent<MusicRunner>();
                Library.Scan(runner);
                MusicCommands.TryRegister(true);   // F2 console commands (re-checked periodically by MusicRunner)
                SceneManager.sceneLoaded += (scene, mode) => { if (scene.buildIndex == 0) Library.Scan(runner); };
            }
            catch (Exception e) { Log.Error("PostLoad failed - vanilla music stays.", e); }
        }
    }

    // ------------------------------------------------------------------ logging
    internal static class Log
    {
        public static bool Verbose;
        public static void Info(string m) { Debug.Log("[MusicOverride] " + m); }
        public static void Dbg(string m) { if (Verbose) Debug.Log("[MusicOverride] " + m); }
        public static void Error(string m, Exception e = null)
        {
            Debug.LogError("[MusicOverride] " + m + (e != null ? "\n" + e : ""));
        }
    }

    // ------------------------------------------------------------------ settings
    internal static class Settings
    {
        public static string Root;
        public static float EndgamePercent = 90f;      // the LEADING team needs this % of the victory points (1000 -> 900)
        public static int EndgamePoints = 0;           // > 0: fixed number of points instead of the percentage

        public static int ThresholdFor(int victoryPoints)
        {
            if (EndgamePoints > 0) return EndgamePoints;
            return Mathf.Max(1, Mathf.CeilToInt(victoryPoints * EndgamePercent / 100f));
        }
        public static float BigLeadFraction = 0.25f;   // lead >= this fraction of VictoryPoints = Ahead/Behind, else Close
        public static float EnterSeconds = 3f;         // a new situation must hold this long before switching
        public static float HoldSeconds = 30f;         // minimum time between situation switches
        public static bool DisableInCampaign = true;
        public static float MaxFileSizeMB = 150f;      // bigger files are skipped (0 = no limit)
        public static bool ResumePosition = true;      // long single files / packs continue where they were cut off
        public static bool CreateFoldersForNewTracks = true;   // make a folder for every track name the game requests
        public const float ResumeMinSeconds = 120f;    // single files shorter than this always restart

        private const string Defaults =
            "# MusicOverride settings. Decimal point or comma both work.\n" +
            "# Endgame starts when the leading team has at least this % of the match's victory points (90 = 900 of 1000):\n" +
            "EndgamePercent = 90\n" +
            "# Optional: a fixed number of points instead of the percentage (0 = use the percentage).\n" +
            "EndgamePoints = 0\n" +
            "# From then on: lead >= this fraction of the victory points = Ahead/Behind, otherwise Close.\n" +
            "BigLeadFraction = 0.25\n" +
            "EnterSeconds = 3\n" +
            "HoldSeconds = 30\n" +
            "# Set DisableInCampaign = false to replace campaign music too.\n" +
            "DisableInCampaign = true\n" +
            "# Files bigger than this (MB) are skipped and logged. 0 = no limit.\n" +
            "MaxFileSizeMB = 150\n" +
            "# Long files and packs continue where they were cut off (Hunt -> Fight -> Hunt).\n" +
            "ResumePosition = true\n" +
            "# Create a folder for every track name the game asks for (names also go to the log).\n" +
            "CreateFoldersForNewTracks = true\n" +
            "Verbose = false\n";

        public static void Load()
        {
            Root = Path.Combine(Application.persistentDataPath, "MusicOverride");
            Directory.CreateDirectory(Root);
            string cfg = Path.Combine(Root, "MusicOverride.cfg");
            if (!File.Exists(cfg)) File.WriteAllText(cfg, Defaults);

            foreach (string raw in File.ReadAllLines(cfg))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                string v = line.Substring(eq + 1).Trim();
                switch (k)
                {
                    case "endgamepercent": EndgamePercent = F(v, EndgamePercent, 1f, 100f); break;
                    case "endgamepoints": EndgamePoints = Mathf.RoundToInt(F(v, EndgamePoints, 0f, 1000000f)); break;
                    // the old key "EndgameThreshold" is ignored on purpose: it was a fixed 900, which the percentage replaces
                    case "bigleadfraction": BigLeadFraction = F(v, BigLeadFraction, 0f, 0.9f); break;
                    case "enterseconds": EnterSeconds = F(v, EnterSeconds, 0f, 60f); break;
                    case "holdseconds": HoldSeconds = F(v, HoldSeconds, 0f, 300f); break;
                    case "disableincampaign": DisableInCampaign = v.ToLowerInvariant() == "true"; break;
                    case "maxfilesizemb": MaxFileSizeMB = F(v, MaxFileSizeMB, 0f, 100000f); break;
                    case "resumeposition": ResumePosition = v.ToLowerInvariant() == "true"; break;
                    case "createfoldersfornewtracks": CreateFoldersForNewTracks = v.ToLowerInvariant() == "true"; break;
                    case "verbose": Log.Verbose = v.ToLowerInvariant() == "true"; break;
                }
            }
        }

        private static float F(string s, float def, float min, float max)
        {
            s = s.Replace(',', '.');
            return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float r)
                ? Mathf.Clamp(r, min, max) : def;
        }
    }

    // ------------------------------------------------------------------ a track that plays a loaded clip
    // Base for everything the shuffle bag can hold (a single file or a sequence pack).
    internal abstract class UserTrack : MusicTrack
    {
        public abstract bool Ready { get; }
        public virtual void ResetResume() { }
        public virtual bool InUse { get { return false; }}   // currently on an AudioSource: must not be destroyed
        // Assumed to be "public virtual void PrepareToStop()" in MusicTrack. If the compiler
        // complains about this line, delete this method and the one in PackTrack.
        public override void PrepareToStop() { }
    }

    internal class ClipMusicTrack : UserTrack
    {
        public AudioClip Clip;
        public string FilePath;
        public UnityWebRequest Request;   // kept alive on purpose: a streamed clip needs its handler
        public AudioType Type;
        public long Bytes;                // file size, for the memory estimate in the log
        public bool Queued;               // already in the loading queue (or loaded)
        public bool Dead;                 // released by a rescan: a load that finishes later must discard its clip
        private AudioSource _src;
        private bool _prevLoop;
        private float _resume;            // where a long file was cut off

        public override bool Ready { get { return Clip != null; } }
        public override void ResetResume() { _resume = 0f; }
        public override bool InUse { get { return _src != null && Clip != null && _src.clip == Clip; } }

        public void Release()
        {
            Dead = true;
            if (Clip != null) UnityEngine.Object.Destroy(Clip);
            Clip = null;
            if (Request != null) { Request.Dispose(); Request = null; }
        }

        public override void Play(IMusicSource playFrom)
        {
            _src = playFrom.Source;       // Stop() gets no argument, so remember the source
            _prevLoop = _src.loop;
            _src.clip = Clip;
            _src.loop = true;
            float start = 0f;
            if (Settings.ResumePosition && Clip.length >= Settings.ResumeMinSeconds
                && _resume > 1f && _resume < Clip.length - 2f)
                start = _resume;
            _src.time = start;
            _src.Play();
        }

        public override void Stop()
        {
            if (_src == null) return;
            if (_src.clip == Clip)        // don't stop a different track that took this source over
            {
                _resume = _src.time;
                _src.Stop();
                _src.loop = _prevLoop;
            }
            _src = null;
        }
    }

    // A sequence pack: [intro] then parts in order, looping over the parts.
    // Parts switch on the same AudioSource when the clip ends (a gap of a frame or less is possible;
    // merge the parts into one file if that bothers you).
    internal class PackTrack : UserTrack
    {
        public readonly List<ClipMusicTrack> Items = new List<ClipMusicTrack>();   // intro first, if HasIntro
        public bool HasIntro;
        public string Key;                // cache key: the file list
        private AudioSource _src;
        private bool _prevLoop;
        private bool _stopping;           // PrepareToStop: do not start another part
        private int _gen;                 // invalidates a running coroutine
        private int _idx;                 // index of the part now playing
        private bool _resumeValid;
        private int _resumeIdx;
        private float _resumePos;

        private int LoopStart { get { return HasIntro ? 1 : 0; } }

        public override bool Ready
        {
            get { return Items.Count > 0 && Items.TrueForAll(i => i.Ready); }
        }

        public override void ResetResume() { _resumeValid = false; }
        public override bool InUse { get { return _src != null; } }

        public override void Play(IMusicSource playFrom)
        {
            _gen++;
            _src = playFrom.Source;
            _prevLoop = _src.loop;
            _stopping = false;

            int i = 0;
            float pos = 0f;
            if (Settings.ResumePosition && _resumeValid && _resumeIdx >= 0 && _resumeIdx < Items.Count)
            { i = _resumeIdx; pos = _resumePos; }

            var runner = MusicRunner.Instance;
            if (runner == null) { StartItem(i, pos); return; }
            runner.StartCoroutine(Run(_gen, i, pos));
        }

        private void StartItem(int i, float pos)
        {
            AudioClip clip = Items[i].Clip;
            _idx = i;
            _src.clip = clip;
            // a single looping part (e.g. "room-start" + "room-loop") loops on the source itself
            _src.loop = i >= LoopStart && Items.Count - LoopStart == 1;
            _src.time = (pos > 0f && pos < clip.length - 1f) ? pos : 0f;
            _src.Play();
        }

        private IEnumerator Run(int gen, int i, float pos)
        {
            StartItem(i, pos);
            while (gen == _gen && _src != null)
            {
                if (_src.loop) yield break;                       // the source does the looping
                AudioClip cur = Items[_idx].Clip;
                while (gen == _gen && _src != null && _src.clip == cur && !PartEnded(cur))
                    yield return null;
                if (gen != _gen || _src == null || _src.clip != cur) yield break;   // stopped or taken over
                if (_stopping) yield break;                       // the game is about to switch tracks
                int next = _idx + 1 < Items.Count ? _idx + 1 : LoopStart;
                StartItem(next, 0f);
            }
        }

        private bool PartEnded(AudioClip cur)
        {
            float t = _src.time;
            if (cur.length - t < 0.03f) return true;
            // stopped on its own at the end (time wraps to 0); not just paused somewhere in the middle
            return !_src.isPlaying && !AudioListener.pause && (t < 0.05f || cur.length - t < 0.3f);
        }

        public override void PrepareToStop() { _stopping = true; }

        public override void Stop()
        {
            _gen++;
            if (_src == null) return;
            if (_idx >= 0 && _idx < Items.Count && _src.clip == Items[_idx].Clip)
            {
                _resumeValid = true;
                _resumeIdx = _idx;
                _resumePos = _src.time;
                _src.Stop();
                _src.loop = _prevLoop;
            }
            _src = null;
        }
    }

    // ------------------------------------------------------------------ a game track referenced by name (vanilla.txt)
    // Wraps a MusicTrack that ships with the game (or a mod catalog), e.g. the campaign's "ss-battle".
    // Play/Stop go straight to the game's own track, so segmented tracks keep their intro, shuffle and crossfades.
    internal class VanillaRefTrack : UserTrack
    {
        public string Spec;               // the line from vanilla.txt
        public string Address;            // resolved Addressables key
        public string Part;               // Hunt / Fight / Recovery when the address is a music set, else null
        public bool InOrder;              // "in order": the parts of a segmented track play in their order
        public MusicTrack Inner;          // the game's track, once loaded
        public bool Loading;
        public bool Failed;
        public VanillaRefTrack Canonical; // one wrapper per game track: two lines naming the same track share it
        private bool _playing;

        public override bool Ready { get { return Inner != null; } }
        public override bool InUse { get { return _playing; } }

        public override void Play(IMusicSource playFrom)
        {
            _playing = true;
            Inner.Play(playFrom);
        }

        public override void Stop()
        {
            _playing = false;
            if (Inner != null) Inner.Stop();
        }

        public override void PrepareToStop()
        {
            if (Inner != null) Inner.PrepareToStop();
        }
    }

    // Plays the clips of a game SegmentedMusicTrack in their order (intro once, then the parts looping in order)
    // instead of at random. Scheduling copies vanilla SegmentedMusicTrack: the next part is started with
    // PlayScheduled on the music manager's second AudioSource, so the joins are as gapless as in vanilla.
    internal class OrderedSegmentTrack : MusicTrack
    {
        private const float BufferTime = 2f;          // vanilla _bufferTime
        public AudioClip[] Intros;
        public AudioClip[] Clips;
        public double MergeTime;
        private IMusicSource _playingOn;
        private Coroutine _play;
        private AudioSource _activeSource;

        private static readonly BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic;

        // null if the game track is not segmented (or has no parts)
        public static OrderedSegmentTrack From(MusicTrack t)
        {
            var seg = t as SegmentedMusicTrack;
            if (seg == null) return null;
            var clips = typeof(SegmentedMusicTrack).GetField("_clips", F)?.GetValue(seg) as AudioClip[];
            if (clips == null || clips.Length == 0) return null;
            var o = ScriptableObject.CreateInstance<OrderedSegmentTrack>();
            o.hideFlags = HideFlags.HideAndDontSave;
            o.name = t.name + " (in order)";
            o.Clips = clips.Where(c => c != null).ToArray();
            o.Intros = (typeof(SegmentedMusicTrack).GetField("_intros", F)?.GetValue(seg) as AudioClip[] ?? new AudioClip[0])
                       .Where(c => c != null).ToArray();
            object m = typeof(SegmentedMusicTrack).GetField("_mergeTime", F)?.GetValue(seg);
            o.MergeTime = m is double d ? d : 0.2;
            return o.Clips.Length > 0 ? o : null;
        }

        public override void Play(IMusicSource playFrom)
        {
            _playingOn = playFrom;
            _playingOn.Source.loop = false;
            _activeSource = _playingOn.Source;
            _play = _playingOn.StartCoroutine(Run());
        }

        private IEnumerator Run()
        {
            if (Intros.Length > 0)
            {
                AudioClip intro = Intros[0];
                _playingOn.Source.clip = intro;
                _playingOn.Source.time = 0f;
                _playingOn.Source.Play();
                yield return new WaitForSecondsRealtime(intro.length - BufferTime);
            }
            int next = 0;
            while (_playingOn != null)
            {
                AudioClip clip = Clips[next];
                next = (next + 1) % Clips.Length;
                double timeRemaining = TimeRemaining(_playingOn.Source);
                _playingOn.NextSource.clip = clip;
                _playingOn.NextSource.loop = false;
                _playingOn.NextSource.volume = SingletonMonobehaviour<MusicManager>.Instance.MaxVolume;
                _playingOn.NextSource.time = 0f;
                _playingOn.NextSource.PlayScheduled(AudioSettings.dspTime + timeRemaining - MergeTime);
                yield return new WaitForSecondsRealtime(BufferTime);
                if (_playingOn == null) break;
                _playingOn.FlipSources();
                _activeSource = _playingOn.Source;
                yield return new WaitForSecondsRealtime((float)TimeRemaining(_playingOn.Source) - BufferTime);
            }
            _play = null;
        }

        private static double TimeRemaining(AudioSource source)
        {
            if (source.clip == null) return 0.0;
            int f = source.clip.frequency;
            return (double)source.clip.samples / f - (double)source.timeSamples / f;
        }

        public override void Stop()
        {
            if (_playingOn == null) return;
            if (_activeSource != null) _activeSource.Stop();
            if (_play != null) { _playingOn.StopCoroutine(_play); _play = null; }
            _playingOn = null;
            _activeSource = null;
        }

        public override void PrepareToStop()
        {
            if (_playingOn == null || _play == null) return;
            _playingOn.StopCoroutine(_play);
            _play = null;
        }
    }

    // Reads vanilla.txt files and loads the named game tracks (once per session; they are never released).
    internal static class VanillaRefs
    {
        public const string FileName = "vanilla.txt";
        // tried in this order, so "ss-battle" finds "Campaign/Music/ss-battle"
        private static readonly string[] Prefixes = { "", "Campaign/Music/", "Music/" };
        public static readonly string[] Parts = { "Hunt", "Fight", "Recovery" };

        private static readonly Dictionary<string, VanillaRefTrack> _bySpec =
            new Dictionary<string, VanillaRefTrack>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<MusicTrack, VanillaRefTrack> _byInner =
            new Dictionary<MusicTrack, VanillaRefTrack>();
        private static readonly HashSet<string> _warned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // One entry per usable line. Lines starting with # or // are comments.
        public static List<VanillaRefTrack> ReadFile(string path)
        {
            var list = new List<VanillaRefTrack>();
            string[] lines;
            try { lines = File.ReadAllLines(path); }
            catch (Exception e) { Log.Error("Could not read " + path, e); return list; }
            foreach (string raw in lines)
            {
                string line = (raw ?? "").Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("//")) continue;
                VanillaRefTrack r = Get(line, path);
                if (r != null) list.Add(r);
            }
            return list;
        }

        private static void WarnOnce(string key, string msg)
        {
            if (_warned.Add(key)) Log.Info(msg);
        }

        public static VanillaRefTrack Get(string spec, string from)
        {
            VanillaRefTrack w;
            if (_bySpec.TryGetValue(spec, out w)) return w.Failed ? null : w;

            string name = spec, part = null;
            bool inOrder = false;
            const string Ordered = "in order";
            if (name.EndsWith(Ordered, StringComparison.OrdinalIgnoreCase))
            {
                inOrder = true;
                name = name.Substring(0, name.Length - Ordered.Length).Trim();
            }
            int colon = name.LastIndexOf(':');
            if (colon > 0)
            {
                part = name.Substring(colon + 1).Trim();
                name = name.Substring(0, colon).Trim();
                string match = Parts.FirstOrDefault(x => string.Equals(x, part, StringComparison.OrdinalIgnoreCase));
                if (match == null)
                {
                    WarnOnce(spec, "'" + spec + "' in " + from + ": unknown set part '" + part + "' (use Hunt, Fight or Recovery).");
                    return null;
                }
                part = match;
            }

            Type type = part == null ? typeof(MusicTrack) : typeof(DynamicSkirmishMusicSet);
            string address = Resolve(name, type);
            if (address == null)
            {
                // not cached: a mod catalog that loads later may still add it (the next rescan tries again)
                WarnOnce(spec, "'" + spec + "' in " + from + ": no game " + (part == null ? "music track" : "music set")
                               + " with that name. The console command mo_vanilla lists the names.");
                return null;
            }

            w = ScriptableObject.CreateInstance<VanillaRefTrack>();
            w.hideFlags = HideFlags.HideAndDontSave;   // else UnloadUnusedAssets may destroy it
            w.name = "MO:ref " + spec;
            w.Spec = spec;
            w.Address = address;
            w.Part = part;
            w.InOrder = inOrder;
            w.Canonical = w;
            _bySpec[spec] = w;
            if (!Application.isBatchMode) Load(w);       // a server never plays music
            return w;
        }

        // First Addressables key that exists for this type: the name as written, then with the usual folders.
        private static string Resolve(string name, Type type)
        {
            foreach (string pre in Prefixes)
            {
                string key = pre + name;
                foreach (var loc in Addressables.ResourceLocators)
                {
                    IList<IResourceLocation> found;
                    if (loc.Locate(key, type, out found) && found != null && found.Count > 0) return key;
                }
            }
            return null;
        }

        private static void Load(VanillaRefTrack w)
        {
            w.Loading = true;
            try
            {
                if (w.Part == null)
                {
                    var h = Addressables.LoadAssetAsync<MusicTrack>(w.Address);
                    h.Completed += op =>
                    {
                        w.Loading = false;
                        if (op.Status == AsyncOperationStatus.Succeeded && op.Result != null) SetInner(w, op.Result);
                        else Fail(w, op.OperationException);
                    };
                }
                else
                {
                    var h = Addressables.LoadAssetAsync<DynamicSkirmishMusicSet>(w.Address);
                    h.Completed += op =>
                    {
                        w.Loading = false;
                        if (op.Status != AsyncOperationStatus.Succeeded || op.Result == null) { Fail(w, op.OperationException); return; }
                        DynamicSkirmishMusicSet set = op.Result;
                        MusicTrack t = w.Part == "Hunt" ? set.HuntTrack : w.Part == "Fight" ? set.FightTrack : set.RecoveryTrack;
                        if (t != null) SetInner(w, t);
                        else Fail(w, null);
                    };
                }
            }
            catch (Exception e) { w.Loading = false; Fail(w, e); }
        }

        private static void SetInner(VanillaRefTrack w, MusicTrack inner)
        {
            if (w.InOrder)
            {
                OrderedSegmentTrack o = OrderedSegmentTrack.From(inner);
                if (o != null) inner = o;
                else Log.Info("'" + w.Spec + "': '" + inner.name + "' has no parts to order - it plays as the game plays it.");
            }
            w.Inner = inner;
            VanillaRefTrack first;
            if (_byInner.TryGetValue(inner, out first)) w.Canonical = first;
            else _byInner[inner] = w;
            Log.Info("Game track '" + w.Spec + "' ready (" + w.Address + (w.Part != null ? " " + w.Part : "")
                     + " = '" + inner.name + "', " + inner.GetType().Name + ").");
        }

        private static void Fail(VanillaRefTrack w, Exception e)
        {
            w.Failed = true;
            Log.Error("Could not load game track '" + w.Spec + "' (" + w.Address + ") - left out of the pool.", e);
        }

        // For mo_status.
        public static string Describe()
        {
            if (_bySpec.Count == 0) return "none";
            return string.Join(", ", _bySpec.Values.Select(w => w.Spec + (w.Ready ? "" : w.Failed ? " (failed)" : " (loading)")).ToArray());
        }

        // For mo_vanilla: every track and music set the loaded catalogs know (the game's and mods').
        public static string ListAll()
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("Game music you can name in vanilla.txt (short names work: the Campaign/Music/ or Music/ part may be left out):\n");
            foreach (string label in new[] { "MusicTrack", "MusicSet" })
            {
                var keys = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                var h = Addressables.LoadResourceLocationsAsync(label);
                try
                {
                    IList<IResourceLocation> locs = h.WaitForCompletion();
                    if (locs != null) foreach (var l in locs) keys.Add(l.PrimaryKey);
                }
                finally { Addressables.Release(h); }
                sb.Append(label == "MusicTrack" ? "Tracks: " : "Music sets (add :Hunt, :Fight or :Recovery): ");
                sb.Append(keys.Count == 0 ? "(none)" : string.Join(", ", keys.ToArray()));
                sb.Append("\n");
            }
            return sb.ToString().TrimEnd();
        }
    }

    // ------------------------------------------------------------------ shuffle bag for one folder
    internal class Bag
    {
        public readonly List<UserTrack> Tracks = new List<UserTrack>();   // files and packs
        public bool Mixed;                // mixed.txt in the folder: vanilla track joins the pool
        public int VanillaPercent;        // mixed.txt holds a number: vanilla plays about this % of picks (0 = equal share)
        public bool FromMods;             // filled from MusicOverride folders of loaded mods, not from the player's folder

        // Another mod ships files for the same slot: they join the pool.
        public void Absorb(Bag o)
        {
            Tracks.AddRange(o.Tracks);
            if (o.Mixed) { Mixed = true; VanillaPercent = Math.Max(VanillaPercent, o.VanillaPercent); }
        }
        private readonly HashSet<MusicTrack> _played = new HashSet<MusicTrack>();
        private MusicTrack _last;

        public bool HasUsable { get { return Tracks.Exists(t => t.Ready); } }

        public MusicTrack Pick(MusicTrack vanilla)
        {
            var all = new List<MusicTrack>();
            foreach (var t in Tracks) if (t.Ready) all.Add(Unwrap(t, vanilla));
            all = all.Distinct().ToList();                   // the same game track named twice counts once
            if (all.Count == 0) return null;                 // nothing usable: caller keeps vanilla

            if (Mixed && vanilla != null)
            {
                if (VanillaPercent <= 0) { if (!all.Contains(vanilla)) all.Add(vanilla); }   // equal share
                else if (_last != vanilla && UnityEngine.Random.Range(0f, 100f) < VanillaPercent)
                { _last = vanilla; return vanilla; }         // weighted: vanilla never twice in a row
            }

            var pool = all.Where(t => !_played.Contains(t)).ToList();
            if (pool.Count == 0)                             // bag empty: reshuffle
            {
                _played.Clear();
                pool = all.ToList();
                if (pool.Count > 1 && _last != null) pool.Remove(_last);
            }
            var pick = pool[UnityEngine.Random.Range(0, pool.Count)];
            _played.Add(pick);
            _last = pick;
            return pick;
        }

        // A vanilla.txt entry plays through its shared wrapper; if it names the very track the game
        // asked for, the game's own object is returned (two objects must never drive the same track).
        private static MusicTrack Unwrap(UserTrack t, MusicTrack vanilla)
        {
            var r = t as VanillaRefTrack;
            if (r == null) return t;
            if (vanilla != null && r.Inner == vanilla) return vanilla;
            return r.Canonical ?? r;
        }
    }

    // ------------------------------------------------------------------ endgame situation
    internal enum Side { None, Ahead, Behind, Close }

    internal static class Situation
    {
        // The debounced situation the PlaySong patch uses. Set only by MusicRunner.
        public static Side Effective = Side.None;

        // Test override set by the console (mo_side). null = automatic. Not persisted.
        public static Side? Forced = null;

        // Music is client-side, so each client judges its OWN team: no networking needed.
        public static Side Compute(SkirmishGameManager gm)
        {
            var sc = gm.Score;
            if (sc == null) return Side.None;
            int vp = sc.VictoryPoints;
            if (vp <= 0) return Side.None;                                      // mode without points

            int a = sc.GetTeamScore(TeamIdentifier.TeamA);
            int b = sc.GetTeamScore(TeamIdentifier.TeamB);
            int leader = Mathf.Max(a, b);
            int gap = Mathf.Abs(a - b);
            if (leader < Settings.ThresholdFor(vp)) return Side.None;           // not the endgame yet

            if (gap == 0 || gap < vp * Settings.BigLeadFraction) return Side.Close;

            var lp = gm.LocalPlayer;                                            // big lead: depends on my side
            if (lp == null || lp.IsSpectator) return Side.None;                 // spectators only get Close
            TeamIdentifier me = lp.TeamId;
            if (me != TeamIdentifier.TeamA && me != TeamIdentifier.TeamB) return Side.None;
            int mine = me == TeamIdentifier.TeamA ? a : b;
            int theirs = me == TeamIdentifier.TeamA ? b : a;
            return mine > theirs ? Side.Ahead : Side.Behind;
        }
    }

    // ------------------------------------------------------------------ file library
    internal static class Library
    {
        // Known vanilla names (from Player.log). Other folders are accepted too: they only
        // matter if the game really plays a track with that name.
        private static readonly string[] KnownVanilla =
            { "Loading", "Main Theme", "Fleet Editor", "Deployment", "Skirmish Arrival", "Skirmish Hunt", "Skirmish Fight", "Skirmish Recovery" };
        private static readonly string[] VariantTracks = { "Skirmish Hunt", "Skirmish Fight" };
        private static readonly string[] Variants = { "Ahead", "Behind", "Close" };

        private static Dictionary<string, Bag> _bags =
            new Dictionary<string, Bag>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, ClipMusicTrack> _byPath =
            new Dictionary<string, ClipMusicTrack>(StringComparer.OrdinalIgnoreCase);

        // For mo_status: every folder that has files, with loaded/total counts.
        public static string Describe()
        {
            var parts = _bags.Where(kv => kv.Value.Tracks.Count > 0)
                .Select(kv => kv.Key + " (" + kv.Value.Tracks.Count(t => t.Ready) + "/" + kv.Value.Tracks.Count + " loaded"
                              + (kv.Value.Mixed ? ", mixed" + (kv.Value.VanillaPercent > 0 ? " " + kv.Value.VanillaPercent + "%" : "") : "")
                              + (kv.Value.FromMods ? ", from mods" : "")
                              + ")")
                .ToArray();
            return parts.Length == 0 ? "no files found" : string.Join("; ", parts);
        }

        public static Bag Get(string key)
        {
            Bag b; return _bags.TryGetValue(key, out b) ? b : null;
        }

        // Variant folder first (only if it has usable files), else the base folder.
        public static string KeyFor(string trackName, Side side, out Bag bag)
        {
            trackName = Safe(trackName);
            string[] fnames = IsEditorTrack(trackName) ? EditorWatcher.Names
                            : IsMatchFactionTrack(trackName) ? MatchWatcher.Names : null;
            if (fnames != null)
            {
                foreach (string c in fnames)
                {
                    string fk = trackName + "/" + c;
                    Bag fb = Get(fk);
                    if (fb != null && fb.HasUsable) { bag = fb; return fk; }
                }
            }
            if (side != Side.None)
            {
                string vk = trackName + "/" + side;
                Bag vb = Get(vk);
                if (vb != null && vb.HasUsable) { bag = vb; return vk; }
            }
            bag = Get(trackName);
            return trackName;
        }

        // ---- editor music per faction ("Fleet Editor\<faction>\")
        public const string EditorTrack = "Fleet Editor";
        public static bool FactionsDirty;      // a faction became known after the last scan: rescan needed
        private static readonly HashSet<string> _factionNames =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> _createdFolders =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, string> _nameOwner =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static bool IsEditorTrack(string trackName)
        {
            return string.Equals(Safe(trackName), EditorTrack, StringComparison.OrdinalIgnoreCase);
        }

        // Tracks of the match that can have faction folders (the faction of the local player's fleet).
        public static readonly string[] MatchFactionTracks = { "Deployment", "Skirmish Arrival" };

        public static bool IsMatchFactionTrack(string trackName)
        {
            string n = Safe(trackName);
            foreach (string t in MatchFactionTracks)
                if (string.Equals(n, t, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // Editor, Deployment, Skirmish Arrival: faction subfolders are recognised there (and not taken for packs).
        public static bool IsFactionTrack(string trackName)
        {
            return IsEditorTrack(trackName) || IsMatchFactionTrack(trackName);
        }

        // Folder-name candidates for a faction: its save key (e.g. Stock_Alliance) and its name (Alliance).
        // Also remembers them, so a subfolder with such a name is a faction folder and not a pack.
        public static string[] RegisterFaction(Factions.FactionDescription f, bool createFolder)
        {
            string sk = string.IsNullOrEmpty(f.SaveKey) ? null : Safe(f.SaveKey);
            string fn = string.IsNullOrEmpty(f.FactionName) ? null : Safe(f.FactionName);
            var names = new List<string>();
            if (sk != null) names.Add(sk);
            if (fn != null && !string.Equals(fn, sk, StringComparison.OrdinalIgnoreCase)) names.Add(fn);
            foreach (string n in names)
                if (_factionNames.Add(n)) FactionsDirty = true;

            if (createFolder && names.Count > 0)
            {
                // the plain name is friendlier; if two factions share it, the second one gets its save key
                string pref = fn ?? sk;
                string owner;
                if (fn != null && _nameOwner.TryGetValue(fn, out owner) && owner != f.SaveKey) pref = sk ?? fn;
                else if (fn != null) _nameOwner[fn] = f.SaveKey;
                try
                {
                    if (_createdFolders.Add(pref))      // once per faction, not on every poll
                    {
                        Directory.CreateDirectory(Path.Combine(Settings.Root, EditorTrack, pref));
                        foreach (string t in MatchFactionTracks)
                            Directory.CreateDirectory(Path.Combine(Settings.Root, t, pref));
                    }
                }
                catch (Exception e) { Log.Error("Could not create faction folder '" + pref + "'.", e); }
            }
            return names.ToArray();
        }

        // All factions the game knows (modded ones too): remember their names and create their folders.
        public static void LoadFactionFolders()
        {
            try
            {
                var mgr = Bundles.BundleManager.Instance;
                if (mgr == null || mgr.AllFactions == null) return;
                foreach (var f in mgr.AllFactions)
                {
                    if (f == null) continue;
                    RegisterFaction(f, !f.HideInFleetEditor);    // hidden factions get a folder when one is opened
                }
            }
            catch (Exception e) { Log.Dbg("Faction list not available yet: " + e.Message); }
        }

        public static string FactionFolderList()
        {
            return _factionNames.Count == 0 ? "(none known yet)" : string.Join(", ", _factionNames.ToArray());
        }

        // Track names can contain characters a folder name cannot.
        public static string Safe(string name)
        {
            if (string.IsNullOrEmpty(name)) return "_";
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            name = name.Trim().TrimEnd('.');
            return name.Length == 0 ? "_" : name;
        }

        // Called once per new track name the game asks for: log it and make a folder for it.
        public static void NoteTrack(string name)
        {
            try
            {
                Log.Info("Track requested by the game: '" + name + "' (folder name: '" + Safe(name) + "')");
                if (!Settings.CreateFoldersForNewTracks) return;
                string dir = Path.Combine(Settings.Root, Safe(name));
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                    Log.Info("Created folder '" + Safe(name) + "' (new files are picked up at the next rescan).");
                }
            }
            catch (Exception e) { Log.Error("NoteTrack failed.", e); }
        }

        // New match: long files and packs start from the beginning again.
        public static void ResetResume()
        {
            foreach (var b in _bags.Values)
                foreach (var t in b.Tracks) t.ResetResume();
        }

        private static void EnsureFolders()
        {
            foreach (string n in KnownVanilla) Directory.CreateDirectory(Path.Combine(Settings.Root, n));
            foreach (string n in VariantTracks)
                foreach (string s in Variants)
                    Directory.CreateDirectory(Path.Combine(Settings.Root, n, s));
            string readme =
                "FILES\n" +
                "  Put .ogg (best, also for long files), .wav or .mp3 files into the folders here.\n" +
                "  Folder name = the game track it replaces (e.g. 'Skirmish Hunt').\n" +
                "  Several loose files in a folder = random pick, no immediate repeat.\n" +
                "  Files bigger than MaxFileSizeMB (MusicOverride.cfg) are skipped and logged.\n" +
                "\n" +
                "VANILLA MUSIC SOMETIMES\n" +
                "  Create an empty file named mixed.txt in a folder: vanilla is one more entry in the random pool.\n" +
                "  Put a number in mixed.txt (e.g. 30): vanilla plays about that % of the time.\n" +
                "\n" +
                "GAME TRACKS (also campaign music)\n" +
                "  Create a file named vanilla.txt in a folder and write one game track per line, e.g.\n" +
                "    ss-battle            (Seven Sisters battle music from the campaign)\n" +
                "    tbr-post\n" +
                "    fl-skirmish:Fight    (the Fight part of a music set: Hunt, Fight or Recovery)\n" +
                "    ss-battle in order   (intro once, then its parts in order and looping; the game picks them at random)\n" +
                "  Each line is one more entry in the random pool, like a file. Lines starting with # are ignored.\n" +
                "  The console command mo_vanilla lists every name. Works with mixed.txt, packs and files.\n" +
                "\n" +
                "SEQUENCE PACKS (a track cut into parts)\n" +
                "  Make a subfolder inside a track folder (any name except Ahead / Behind / Close).\n" +
                "  Its files play in name order (a2 before a10). A file with 'intro' or 'start' in its name\n" +
                "  plays once first; the others then loop in order. Several packs = random pick between them.\n" +
                "  Loose files and packs in the same folder are all part of the same random pool.\n" +
                "\n" +
                "ENDGAME\n" +
                "  Once the leading team reaches the endgame threshold in MusicOverride.cfg (default 90% of the\n" +
                "  victory points, so 900 of 1000),\n" +
                "  the subfolders Ahead / Behind / Close inside 'Skirmish Hunt' and 'Skirmish Fight' are used:\n" +
                "    Ahead  = your team leads by a big margin\n" +
                "    Behind = the other team leads by a big margin\n" +
                "    Close  = the score is close or tied (spectators hear this one too)\n" +
                "  Files and packs both work in them. Empty subfolder = the base folder is used.\n" +
                "  Empty base folder = vanilla music.\n" +
                "\n" +
                "MATCH INTRO MUSIC\n" +
                "  'Deployment' = while you choose your spawn position. 'Skirmish Arrival' = the hyperspace arrival.\n" +
                "  Both work like the other tracks (files, packs, mixed.txt); Ahead / Behind / Close do not apply.\n" +
                "  Both can also have faction folders (see below): the faction of YOUR fleet in the match.\n" +
                "  Spectators and unknown factions get the files directly in the folder.\n" +
                "\n" +
                "BY FACTION (Fleet Editor, Deployment, Skirmish Arrival)\n" +
                "  Each of these folders contains one folder per faction (made by the mod, named like the faction).\n" +
                "  Fleet Editor: plays while a fleet of that faction is open in the editor.\n" +
                "  Files directly in 'Fleet Editor' play for any other faction, and while the faction picker is open.\n" +
                "  A folder named after the faction's save key (e.g. Stock_Alliance) works as well.\n" +
                "  Packs and mixed.txt work inside faction folders too.\n" +
                "\n" +
                "FOR MOD AUTHORS\n" +
                "  A mod can ship music: put a folder named MusicOverride inside your mod folder, next to ModInfo.xml,\n" +
                "  with the same layout as this folder (Skirmish Fight, Fleet Editor\\<faction name>, packs, mixed.txt ...).\n" +
                "  It is used only while your mod is enabled and loaded. If the player's own folder here has files for\n" +
                "  the same slot, the player's files win; otherwise the files of all loaded mods are mixed into one pool.\n" +
                "  Without this music mod installed the folder is simply ignored.\n" +
                "\n" +
                "CAMPAIGN\n" +
                "  Set DisableInCampaign = false in MusicOverride.cfg to replace campaign music too.\n" +
                "  Every track name the game asks for gets its own folder here and a line in the log.\n" +
                "\n" +
                "New files are picked up when you return to the main menu (or with the console command mo_rescan).\n" +
                "\n" +
                "MEMORY\n" +
                "  Every file in use stays in RAM while the game runs. .ogg / .mp3 are small (about 5 MB per track),\n" +
                "  .wav is uncompressed (about 40 MB per 4 minutes): prefer .ogg.\n";
            string path = Path.Combine(Settings.Root, "README.txt");
            string old = null;
            try { if (File.Exists(path)) old = File.ReadAllText(path); } catch (Exception) { }
            if (old != readme) File.WriteAllText(path, readme);      // no disk write when nothing changed
        }

        // ---- music shipped by other mods: <mod folder>\MusicOverride\...
        public static string ModSources = "none";

        private struct ModRoot { public string Name; public string Dir; }

        // The loaded mods (enabled AND loaded, local and workshop alike) that ship a MusicOverride folder.
        private static List<ModRoot> ModRoots()
        {
            var list = new List<ModRoot>();
            try
            {
                var db = Modding.ModDatabase.Instance;
                if (db == null) return list;
                string gameDir = Path.GetDirectoryName(Application.dataPath);
                string own = Path.GetFullPath(Settings.Root);
                foreach (var rec in db.LoadedMods.OrderBy(r => r.LoadOrder))
                {
                    var info = rec.Info;
                    if (info == null) continue;
                    string dir = info.FileLocation.Directory;
                    if (string.IsNullOrEmpty(dir)) continue;
                    if (!Path.IsPathRooted(dir)) dir = Path.Combine(gameDir, dir);
                    string music = Path.GetFullPath(Path.Combine(dir, "MusicOverride"));
                    if (!Directory.Exists(music)) continue;
                    if (string.Equals(music, own, StringComparison.OrdinalIgnoreCase)) continue;
                    list.Add(new ModRoot { Name = info.ModName, Dir = music });
                }
            }
            catch (Exception e) { Log.Dbg("Mod list not available: " + e.Message); }
            return list;
        }

        // Changes when a mod finishes loading (some load after ours): the runner rescans then.
        // Order-independent hash, no allocations worth mentioning (runs once per second).
        public static int ModSignature()
        {
            try
            {
                var db = Modding.ModDatabase.Instance;
                if (db == null) return 0;
                int count = 0, sum = 0, xor = 0;
                foreach (var r in db.LoadedMods)
                {
                    int h = r.Info.UniqueIdentifier.GetHashCode();
                    count++;
                    unchecked { sum += h; }
                    xor ^= h * 31 + 7;
                }
                unchecked { return (count * 397) ^ sum ^ (xor * 17); }
            }
            catch (Exception) { return 0; }
        }

        public static void Scan(MonoBehaviour host)
        {
            try
            {
                LoadFactionFolders();
                EnsureFolders();

                // layer 1: the player's own folder
                var fresh = new Dictionary<string, Bag>(StringComparer.OrdinalIgnoreCase);
                foreach (string dir in Directory.GetDirectories(Settings.Root))
                    AddFolder(Path.GetFileName(dir), dir, host, fresh, true);

                // layer 2: "MusicOverride" folders shipped inside loaded mods (read-only for us),
                // merged per slot. Used only where the player's own folder has no files.
                var fromMods = new Dictionary<string, Bag>(StringComparer.OrdinalIgnoreCase);
                var names = new List<string>();
                foreach (ModRoot root in ModRoots())
                {
                    var one = new Dictionary<string, Bag>(StringComparer.OrdinalIgnoreCase);
                    foreach (string dir in Directory.GetDirectories(root.Dir))
                        AddFolder(Path.GetFileName(dir), dir, host, one, true);
                    int slots = 0;
                    foreach (var kv in one)
                    {
                        if (kv.Value.Tracks.Count == 0) continue;
                        slots++;
                        Bag existing;
                        if (fromMods.TryGetValue(kv.Key, out existing)) existing.Absorb(kv.Value);
                        else { kv.Value.FromMods = true; fromMods[kv.Key] = kv.Value; }
                    }
                    names.Add(root.Name);
                    Log.Info("Music shipped by mod '" + root.Name + "': " + slots + " folder(s) with files (" + root.Dir + ")");
                }
                foreach (var kv in fromMods)
                {
                    Bag mine;
                    if (fresh.TryGetValue(kv.Key, out mine) && mine.Tracks.Count > 0) continue;   // the player's files win
                    fresh[kv.Key] = kv.Value;
                }
                ModSources = names.Count == 0 ? "none" : string.Join(", ", names.ToArray());

                _bags = fresh;
                Commit(fresh, host);
                PlaySongPatch.ForgetChoice();   // the cached pick may have been released: choose again on the next request
                FactionsDirty = false;
                Log.Info("Scan done. Folders with files: " +
                         string.Join(", ", fresh.Where(kv => kv.Value.Tracks.Count > 0).Select(kv => kv.Key).ToArray()));
            }
            catch (Exception e) { Log.Error("Scan failed.", e); }
        }

        // One folder = one bag: loose files, plus one pack per non-variant subfolder.
        // At track level the subfolders Ahead/Behind/Close become their own bags.
        private static void AddFolder(string key, string dir, MonoBehaviour host, Dictionary<string, Bag> into, bool topLevel)
        {
            var bag = new Bag();
            string mixed = Path.Combine(dir, "mixed.txt");
            if (File.Exists(mixed))
            {
                bag.Mixed = true;
                bag.VanillaPercent = ParsePercent(File.ReadAllText(mixed));
            }

            foreach (string f in Directory.GetFiles(dir))
            {
                ClipMusicTrack c = GetClip(f, host);
                if (c != null) bag.Tracks.Add(c);
            }

            string refs = Path.Combine(dir, VanillaRefs.FileName);
            if (File.Exists(refs)) bag.Tracks.AddRange(VanillaRefs.ReadFile(refs).Cast<UserTrack>());

            foreach (string sd in Directory.GetDirectories(dir))
            {
                string sn = Path.GetFileName(sd);
                if (Variants.Contains(sn, StringComparer.OrdinalIgnoreCase))
                {
                    if (topLevel) AddFolder(key + "/" + sn, sd, host, into, false);
                    else Log.Info("Ignoring nested folder: " + key + "/" + sn);
                }
                else if (topLevel && IsFactionTrack(key) && _factionNames.Contains(sn))
                    AddFolder(key + "/" + sn, sd, host, into, false);      // faction folder in the editor track
                else AddPack(sd, bag, host);
            }
            into[key] = bag;
        }

        private static int ParsePercent(string s)
        {
            string digits = new string((s ?? "").Where(char.IsDigit).ToArray());
            int n;
            if (digits.Length == 0 || digits.Length > 3 || !int.TryParse(digits, out n)) return 0;
            return Mathf.Clamp(n, 0, 99);
        }

        private static bool TryType(string file, out AudioType at)
        {
            string ext = Path.GetExtension(file).ToLowerInvariant();
            at = AudioType.UNKNOWN;
            if (ext == ".ogg") at = AudioType.OGGVORBIS;
            else if (ext == ".wav") at = AudioType.WAV;
            else if (ext == ".mp3") at = AudioType.MPEG;
            else return false;
            return true;
        }

        private static bool IsIntroName(string fileNameNoExt)
        {
            string n = fileNameNoExt.ToLowerInvariant();
            return n.Contains("intro") || n.Contains("start");
        }

        // A subfolder of a track folder: files in natural name order, intro/start first and played once.
        private static void AddPack(string packDir, Bag bag, MonoBehaviour host)
        {
            var files = new List<string>();
            foreach (string f in Directory.GetFiles(packDir))
            {
                AudioType at;
                if (TryType(f, out at)) files.Add(f);
            }
            if (files.Count == 0) return;
            files.Sort((a, b) => Natural(Path.GetFileName(a), Path.GetFileName(b)));

            if (files.Count > 1)
            {
                int introAt = files.FindIndex(f => IsIntroName(Path.GetFileNameWithoutExtension(f)));
                if (introAt > 0)
                {
                    string intro = files[introAt];
                    files.RemoveAt(introAt);
                    files.Insert(0, intro);
                }
            }

            // The same pack as in the previous scan (same files) is reused: keeps its resume state, no new object.
            string packKey = string.Join("|", files.ToArray());
            PackTrack pack;
            if (_packs.TryGetValue(packKey, out pack) && pack != null)
            {
                foreach (var it in pack.Items) GetClip(it.FilePath, host);   // makes sure the clips are still registered
                bag.Tracks.Add(pack);
                return;
            }
            pack = ScriptableObject.CreateInstance<PackTrack>();
            pack.hideFlags = HideFlags.HideAndDontSave;
            pack.name = "MO:pack " + Path.GetFileName(packDir);
            pack.Key = packKey;
            for (int i = 0; i < files.Count; i++)
            {
                ClipMusicTrack c = GetClip(files[i], host);
                if (c == null) continue;                                   // skipped (too big): the pack goes on without it
                if (i == 0 && files.Count > 1 && IsIntroName(Path.GetFileNameWithoutExtension(files[0])))
                    pack.HasIntro = true;
                pack.Items.Add(c);
            }
            if (pack.Items.Count - (pack.HasIntro ? 1 : 0) < 1)
            {
                Log.Info("Pack '" + Path.GetFileName(packDir) + "' has no loopable file - ignored.");
                return;
            }
            _packs[packKey] = pack;
            bag.Tracks.Add(pack);
            Log.Dbg("Pack '" + Path.GetFileName(packDir) + "': " + pack.Items.Count + " files"
                    + (pack.HasIntro ? " (with intro)" : ""));
        }

        // Natural order: "a2" before "a10".
        private static int Natural(string a, string b)
        {
            int i = 0, j = 0;
            while (i < a.Length && j < b.Length)
            {
                if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
                {
                    int si = i, sj = j;
                    while (i < a.Length && char.IsDigit(a[i])) i++;
                    while (j < b.Length && char.IsDigit(b[j])) j++;
                    string na = a.Substring(si, i - si).TrimStart('0');
                    string nb = b.Substring(sj, j - sj).TrimStart('0');
                    if (na.Length != nb.Length) return na.Length - nb.Length;
                    int c = string.CompareOrdinal(na, nb);
                    if (c != 0) return c;
                }
                else
                {
                    int c = char.ToLowerInvariant(a[i]).CompareTo(char.ToLowerInvariant(b[j]));
                    if (c != 0) return c;
                    i++; j++;
                }
            }
            return (a.Length - i) - (b.Length - j);
        }

        // One ClipMusicTrack per file; null for unsupported or too big files.
        private static ClipMusicTrack GetClip(string f, MonoBehaviour host)
        {
            AudioType at;
            if (!TryType(f, out at)) return null;
            ClipMusicTrack t;
            if (_byPath.TryGetValue(f, out t)) return t;

            if (Settings.MaxFileSizeMB > 0f)
            {
                long len = new FileInfo(f).Length;
                if (len > (long)(Settings.MaxFileSizeMB * 1024f * 1024f))
                {
                    Log.Info("Skipping " + Path.GetFileName(f) + ": " + (len / 1048576) + " MB is over MaxFileSizeMB ("
                             + Settings.MaxFileSizeMB + "). Convert it to .ogg or raise the limit in the cfg.");
                    return null;
                }
            }

            t = ScriptableObject.CreateInstance<ClipMusicTrack>();
            t.hideFlags = HideFlags.HideAndDontSave;   // else UnloadUnusedAssets may destroy it
            t.name = "MO:" + Path.GetFileName(f);
            t.FilePath = f;
            t.Type = at;
            try { t.Bytes = new FileInfo(f).Length; } catch (Exception) { }
            _byPath[f] = t;             // loaded later, and only if the scan result really uses it (Commit)
            return t;
        }

        private static readonly Dictionary<string, PackTrack> _packs = new Dictionary<string, PackTrack>();

        // After a scan: release what is no longer used (removed files, mod music that lost to the player's
        // own files, changed packs) and queue loading for what is used and not loaded yet.
        // Anything playing right now is kept until a later scan.
        private static void Commit(Dictionary<string, Bag> fresh, MonoBehaviour host)
        {
            var usedClips = new HashSet<ClipMusicTrack>();
            var usedPacks = new HashSet<PackTrack>();
            foreach (var bag in fresh.Values)
                foreach (var t in bag.Tracks)
                {
                    var c = t as ClipMusicTrack;
                    var p = t as PackTrack;
                    if (c != null) usedClips.Add(c);
                    if (p != null) { usedPacks.Add(p); foreach (var it in p.Items) usedClips.Add(it); }
                }

            foreach (string k in _packs.Where(kv => !usedPacks.Contains(kv.Value)).Select(kv => kv.Key).ToList())
            {
                PackTrack p = _packs[k];
                if (p != null && p.InUse) continue;
                _packs.Remove(k);
                if (p != null) UnityEngine.Object.Destroy(p);
            }

            int freed = 0;
            foreach (string k in _byPath.Where(kv => !usedClips.Contains(kv.Value)).Select(kv => kv.Key).ToList())
            {
                ClipMusicTrack c = _byPath[k];
                if (c != null && (c.InUse || _packs.Values.Any(pk => pk != null && pk.Items.Contains(c)))) continue;
                _byPath.Remove(k);
                if (c != null)
                {
                    if (c.Clip != null) freed++;
                    c.Release();
                    UnityEngine.Object.Destroy(c);
                }
            }
            if (freed > 0) Log.Info("Released " + freed + " clip(s) that are no longer used.");

            foreach (var c in usedClips)
            {
                if (c.Queued) continue;
                c.Queued = true;
                _queue.Enqueue(new KeyValuePair<ClipMusicTrack, AudioType>(c, c.Type));
            }
            if (!_loading && _queue.Count > 0)
            {
                _loading = true;
                try { host.StartCoroutine(Drain()); }
                catch (Exception) { _loading = false; throw; }   // e.g. host disabled: let the next scan try again
            }
        }

        // Clips load one at a time, so a big library does not spike memory and disk at startup.
        private static readonly Queue<KeyValuePair<ClipMusicTrack, AudioType>> _queue =
            new Queue<KeyValuePair<ClipMusicTrack, AudioType>>();
        private static bool _loading;

        // An error in one file must not stop the queue: each LoadClip step runs inside try/catch
        // (C# does not allow "yield" inside a try that has a catch, so the steps are driven by hand),
        // and the finally always clears _loading, so a later Commit can start a new Drain.
        private static IEnumerator Drain()
        {
            try
            {
                while (_queue.Count > 0)
                {
                    var kv = _queue.Dequeue();
                    if (kv.Key == null || kv.Key.Dead) continue;
                    IEnumerator load = LoadClip(kv.Key, kv.Value);
                    while (true)
                    {
                        object step;
                        try
                        {
                            if (!load.MoveNext()) break;
                            step = load.Current;
                        }
                        catch (Exception e)
                        {
                            string file = kv.Key != null ? kv.Key.FilePath : "?";
                            Log.Error("Loading " + file + " failed - file skipped, the other files keep loading.", e);
                            break;
                        }
                        yield return step;
                    }
                }
            }
            finally { _loading = false; }

            try
            {
                int ok = 0;
                long bytes = 0;
                foreach (var t in _byPath.Values) if (t != null && t.Ready) { ok++; bytes += t.Bytes; }
                Log.Info("Clip loading finished: " + ok + " of " + _byPath.Count + " files ready (about "
                         + (bytes / 1048576) + " MB of files kept in memory).");
            }
            catch (Exception e) { Log.Error("Clip loading summary failed.", e); }
        }

        // Streams the file first (long tracks are not decoded fully). If the engine cannot create the
        // sound that way, it retries once without streaming. A file that still fails is logged BY NAME
        // and never enters the pool (a broken clip would play silence).
        private static IEnumerator LoadClip(ClipMusicTrack t, AudioType at)
        {
            string uri = new Uri(t.FilePath).AbsoluteUri;
            string shortName = Path.GetFileName(t.FilePath);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                bool stream = attempt == 0;
                var req = UnityWebRequestMultimedia.GetAudioClip(uri, at);
                ((DownloadHandlerAudioClip)req.downloadHandler).streamAudio = stream;
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                {
                    Log.Error("Could not load " + t.FilePath + ": " + req.error);
                    req.Dispose();
                    yield break;
                }
                AudioClip clip = DownloadHandlerAudioClip.GetContent(req);
                // The engine logs "Cannot create FMOD::Sound" and still returns a clip: it is recognisable
                // by length 0 (valid streamed clips have their real length once the request is done).
                if (clip == null || clip.loadState == AudioDataLoadState.Failed || clip.length <= 0f)
                {
                    Log.Info((stream ? "Streaming failed for '" : "Decoding failed for '") + shortName + "'"
                             + (stream ? " - retrying without streaming." : " - file skipped."));
                    if (clip != null) UnityEngine.Object.Destroy(clip);
                    req.Dispose();
                    if (!stream)
                        Log.Info("'" + shortName + "' cannot be played: unsupported or damaged audio. "
                                 + "A common cause: an .ogg that contains Opus instead of Vorbis. "
                                 + "Re-encode it as Ogg Vorbis (Audacity: Export as Ogg Vorbis; ffmpeg: -c:a libvorbis -q:a 5).");
                    continue;
                }
                if (t == null || t.Dead)          // released by a rescan while this was loading
                {
                    UnityEngine.Object.Destroy(clip);
                    req.Dispose();
                    yield break;
                }
                clip.name = t.name;
                clip.hideFlags = HideFlags.HideAndDontSave;
                t.Clip = clip;
                if (stream) t.Request = req;      // a streamed clip needs its handler: never disposed
                else req.Dispose();               // fully decoded: the handler is not needed any more
                Log.Dbg("Loaded " + t.FilePath + (stream ? " (streamed)" : " (decoded)"));
                yield break;
            }
        }
    }

    // ------------------------------------------------------------------ faction of the fleet open in the editor
    internal static class EditorWatcher
    {
        public static string[] Names;     // folder-name candidates of that faction, or null (no editor / no fleet yet)
        private static FleetEditor.FleetEditorController _ctl;

        public static void Reset() { Names = null; _ctl = null; }

        // Reads the faction now. Returns true if it differs from the last reading.
        public static bool Poll()
        {
            string[] now = null;
            try
            {
                if (_ctl == null) _ctl = UnityEngine.Object.FindObjectOfType<FleetEditor.FleetEditorController>();
                if (_ctl != null && _ctl.Fleet != null)
                {
                    var faction = _ctl.Fleet.Faction;
                    if (faction != null) now = Library.RegisterFaction(faction, true);   // also covers hidden factions
                }
            }
            catch (Exception e) { Log.Dbg("Editor poll failed: " + e.Message); }

            bool changed = !Same(now, Names);
            Names = now;
            if (changed) Log.Info("Editor faction -> " + (now == null ? "none" : string.Join(" / ", now)));
            return changed;
        }

        private static bool Same(string[] a, string[] b)
        {
            if (a == null || b == null) return a == b;
            return a.SequenceEqual(b);
        }

        public static string Describe()
        {
            return Names == null ? "none" : string.Join(" / ", Names);
        }
    }

    // ------------------------------------------------------------------ faction of the local player's fleet in a match
    internal static class MatchWatcher
    {
        public static string[] Names;     // folder-name candidates, or null (spectator / no fleet yet / no match)

        public static void Reset() { Names = null; }

        // Read when the game asks for Deployment / Skirmish Arrival: the fleet exists by then.
        public static bool Poll()
        {
            string[] now = null;
            try
            {
                var gm = SkirmishGameManager.Instance;
                var lp = gm != null ? gm.SkirmishLocalPlayer : null;
                if (lp != null && !lp.IsSpectator && lp.PlayerFleet != null)
                {
                    var faction = lp.PlayerFleet.Faction;
                    if (faction != null) now = Library.RegisterFaction(faction, true);
                }
            }
            catch (Exception e) { Log.Dbg("Match faction poll failed: " + e.Message); }

            bool changed = (now == null) != (Names == null) || (now != null && !now.SequenceEqual(Names));
            Names = now;
            if (changed) Log.Info("Match faction -> " + Describe());
            return changed;
        }

        public static string Describe()
        {
            return Names == null ? "none (spectator, no fleet yet, or not in a match)" : string.Join(" / ", Names);
        }
    }

    // ------------------------------------------------------------------ the PlaySong patch
    [HarmonyPatch(typeof(MusicManager), nameof(MusicManager.PlaySong))]
    internal static class PlaySongPatch
    {
        private static string _lastRequested;
        public static void ForgetChoice() { _lastRequested = null; }
        private static string _lastKey;
        private static MusicTrack _lastChosen;
        private static MusicTrack _lastVanilla;   // the vanilla track the game last asked for
        private static readonly HashSet<string> _seen = new HashSet<string>();   // every track name requested so far

        public static string SeenNames()
        {
            return _seen.Count == 0 ? "(none yet)" : string.Join(", ", _seen.Select(n => "'" + n + "'").ToArray());
        }

        // Void prefix: the original always runs, we only may change the track argument.
        private static void Prefix(ref MusicTrack track)
        {
            try
            {
                if (track == null || Application.isBatchMode) return;

                // log every track name once (also in campaign), so folder names can be found out
                if (!track.name.StartsWith("MO:") && _seen.Add(track.name)) Library.NoteTrack(track.name);

                var gm = SkirmishGameManager.Instance;
                if (Settings.DisableInCampaign && gm != null && gm.InCampaign)
                { _lastRequested = null; _lastChosen = null; _lastVanilla = null; return; }

                string name = track.name;
                _lastVanilla = track;
                // The game re-requests the same vanilla track about once a second (Hunt),
                // so choose ONCE per entry and keep returning the same choice.
                if (name != _lastRequested)
                {
                    _lastRequested = name;
                    if (Library.IsFactionTrack(name))
                    {
                        // the editor asks once, at the end of its Start(); the match asks for Deployment / Arrival
                        // when the fleets already exist: read the faction of the relevant fleet now
                        if (Library.IsEditorTrack(name)) EditorWatcher.Poll();
                        else MatchWatcher.Poll();
                        if (Library.FactionsDirty && MusicRunner.Instance != null)
                            Library.Scan(MusicRunner.Instance);   // a new faction folder must not be mistaken for a pack
                    }
                    Bag bag;
                    _lastKey = Library.KeyFor(name, Situation.Effective, out bag);
                    _lastChosen = bag != null ? bag.Pick(track) : null;
                    Log.Dbg("requested '" + name + "' (" + Situation.Effective + ") -> folder '" + _lastKey + "' -> "
                            + (_lastChosen != null ? _lastChosen.name : "vanilla"));
                }
                if (_lastChosen != null) track = _lastChosen;
            }
            catch (Exception e) { Log.Error("PlaySong prefix failed - vanilla plays.", e); }
        }

        // For mo_status.
        public static string Describe()
        {
            string asked = _lastVanilla != null ? _lastVanilla.name : "(nothing yet)";
            string played = _lastChosen != null ? _lastChosen.name : "vanilla";
            return "game asked for '" + asked + "', playing " + played + " (folder '" + (_lastKey ?? "-") + "')";
        }

        // Called after Situation.Effective changed: if a different folder now applies to the track
        // that is playing, switch to it now instead of waiting for the next Hunt/Fight transition.
        public static void Refresh()
        {
            try
            {
                var v = _lastVanilla;
                if (v == null) return;
                Bag bag;
                string key = Library.KeyFor(v.name, Situation.Effective, out bag);
                if (key == _lastKey) return;          // same folder: leave the current track alone
                _lastRequested = null;                // force a new pick in the prefix
                MusicManager.PlaySong(v, MusicManager.CrossfadeType.Overlap, 1f);
            }
            catch (Exception e) { Log.Error("Refresh failed.", e); }
        }
    }

    // ------------------------------------------------------------------ once per second: judge the situation
    internal class MusicRunner : MonoBehaviour
    {
        private float _next;
        private int _modSig;
        private Side _candidate = Side.None;
        private float _candidateSince;
        private float _lastSwitch = -9999f;
        private SkirmishGameManager _lastGm;
        private bool _wasForced;

        public static MusicRunner Instance;
        private void Awake() { Instance = this; }

        private void Update()
        {
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 1f;
            try
            {
                MusicCommands.TryRegister();   // throttled inside; re-adds commands if the console rebuilt its table
                int sig = Library.ModSignature();
                if (sig != _modSig)            // a mod finished loading (or was enabled): music shipped by mods may have changed
                {
                    _modSig = sig;
                    Library.Scan(this);
                }
                Tick();
            }
            catch (Exception e) { Log.Error("Tick failed.", e); }
        }

        // Fleet editor: New / Load can change the faction at any time (scene 1 = FleetEditor).
        private void EditorTick()
        {
            if (!SceneManager.GetSceneByBuildIndex(1).isLoaded)
            {
                EditorWatcher.Reset();      // no refresh here: the next scene asks for its own music
                return;
            }
            bool changed = EditorWatcher.Poll();
            if (Library.FactionsDirty) { Library.Scan(this); changed = true; }
            if (changed) PlaySongPatch.Refresh();
        }

        private void Tick()
        {
            if (Application.isBatchMode) return;
            EditorTick();
            var gm = SkirmishGameManager.Instance;
            if (gm != _lastGm)                                        // new match (or left one): reset
            {
                _lastGm = gm;
                _candidate = Side.None;
                _lastSwitch = -9999f;
                Situation.Effective = Side.None;
                MatchWatcher.Reset();
                Library.ResetResume();                                // new match: long files / packs start over
            }
            if (gm == null || (Settings.DisableInCampaign && gm.InCampaign) || !gm.IsGameActive)
            {
                Situation.Effective = Side.None;                      // silent: no track switch
                _candidate = Side.None;
                return;
            }

            if (Situation.Forced.HasValue)                            // console test override: immediate, no timers
            {
                _wasForced = true;
                Side f = Situation.Forced.Value;
                if (Situation.Effective != f)
                {
                    Situation.Effective = f;
                    Log.Info("Situation FORCED -> " + f);
                    PlaySongPatch.Refresh();
                }
                return;
            }
            if (_wasForced)                                           // back to automatic: apply the real situation now
            {
                _wasForced = false;
                Situation.Effective = Situation.Compute(gm);
                _candidate = Situation.Effective;
                _lastSwitch = -9999f;
                Log.Info("Situation AUTO -> " + Situation.Effective);
                PlaySongPatch.Refresh();
            }

            Side now = Situation.Compute(gm);
            float t = Time.unscaledTime;
            if (now != _candidate) { _candidate = now; _candidateSince = t; }

            if (_candidate != Situation.Effective
                && t - _candidateSince >= Settings.EnterSeconds
                && t - _lastSwitch >= Settings.HoldSeconds)
            {
                Situation.Effective = _candidate;
                _lastSwitch = t;
                Log.Info("Situation -> " + _candidate);
                PlaySongPatch.Refresh();
            }
        }
    }

    // ------------------------------------------------------------------ F2 console commands (Quantum Console)
    // QC scans for [Command] once at game start, before mods load, so we register this type ourselves
    // via reflection (same method as MultiLock). Needs a reference to the game's QFSW.QC assembly.
    public static class MusicCommands
    {
        [QFSW.QC.Command("mo_help")]
        public static string Help()
        {
            return "MusicOverride commands:\n" +
                   "  mo_side                  show the forced/automatic situation\n" +
                   "  mo_side <ahead|behind|close|none>   force a situation (test) - start a match first, Hunt/Fight must be playing\n" +
                   "  mo_side auto             back to the real score logic\n" +
                   "  mo_status                scores, situation, what is playing, folders with files\n" +
                   "  mo_rescan                reload the music folders now\n" +
                   "  mo_tracks                track names the game has asked for so far (= folder names)\n" +
                   "  mo_vanilla               game music names you can use in vanilla.txt\n" +
                   "Current: " + (Situation.Forced.HasValue ? "forced " + Situation.Forced.Value : "automatic");
        }

        [QFSW.QC.Command("mo_side")]
        public static string Show()
        {
            return "Situation: " + (Situation.Forced.HasValue ? "FORCED " + Situation.Forced.Value : "automatic")
                   + " (effective now: " + Situation.Effective + ")";
        }

        [QFSW.QC.Command("mo_side")]
        public static string Set(string v)
        {
            try
            {
                string s = (v ?? "").Trim().ToLowerInvariant();
                switch (s)
                {
                    case "ahead": Situation.Forced = Side.Ahead; break;
                    case "behind": Situation.Forced = Side.Behind; break;
                    case "close": Situation.Forced = Side.Close; break;
                    case "none": Situation.Forced = Side.None; break;
                    case "auto":
                    case "off":
                    case "reset": Situation.Forced = null; break;
                    default: return "Unknown value '" + v + "'. Use ahead, behind, close, none or auto.";
                }
                return "Situation: " + (Situation.Forced.HasValue ? "FORCED " + Situation.Forced.Value : "automatic")
                       + ". Applies within a second during a running match.";
            }
            catch (Exception e) { return "Error: " + e.Message; }
        }

        [QFSW.QC.Command("mo_status")]
        public static string Status()
        {
            try
            {
                var gm = SkirmishGameManager.Instance;
                string match = "no match";
                if (gm != null)
                {
                    match = gm.IsGameActive ? "match running" : "match not running (" + gm.CurrentGameState + ")";
                    var sc = gm.Score;
                    if (sc != null && gm.IsGameActive)
                        match += ", score A " + sc.GetTeamScore(TeamIdentifier.TeamA) + " / B " + sc.GetTeamScore(TeamIdentifier.TeamB)
                                 + " of " + sc.VictoryPoints + ", computed: " + Situation.Compute(gm);
                    if (gm.InCampaign && Settings.DisableInCampaign) match += " (campaign: mod disabled)";
                }
                return match + "\n" +
                       "Situation: " + (Situation.Forced.HasValue ? "FORCED " + Situation.Forced.Value : "automatic")
                       + ", effective " + Situation.Effective + "\n" +
                       "Endgame from " + (Settings.EndgamePoints > 0 ? Settings.EndgamePoints + " points (fixed)"
                           : Settings.EndgamePercent + "% of the victory points"
                             + (gm != null && gm.Score != null && gm.Score.VictoryPoints > 0
                                 ? " = " + Settings.ThresholdFor(gm.Score.VictoryPoints) + " points" : ""))
                       + ", big lead " + Settings.BigLeadFraction + " of victory points\n" +
                       "Music: " + PlaySongPatch.Describe() + "\n" +
                       "Editor faction: " + EditorWatcher.Describe() + "\n" +
                       "Match faction: " + MatchWatcher.Describe() + "\n" +
                       "Folders: " + Library.Describe() + "\n" +
                       "Mods shipping music: " + Library.ModSources + "\n" +
                       "Game tracks (vanilla.txt): " + VanillaRefs.Describe() + "\n" +
                       "Path: " + Settings.Root;
            }
            catch (Exception e) { return "Error: " + e.Message; }
        }

        [QFSW.QC.Command("mo_vanilla")]
        public static string Vanilla()
        {
            try { return VanillaRefs.ListAll(); }
            catch (Exception e) { return "Error: " + e.Message; }
        }

        [QFSW.QC.Command("mo_tracks")]
        public static string Tracks()
        {
            return "Track names requested so far: " + PlaySongPatch.SeenNames()
                   + "\nFaction folder names (inside 'Fleet Editor', 'Deployment', 'Skirmish Arrival'): " + Library.FactionFolderList();
        }

        [QFSW.QC.Command("mo_rescan")]
        public static string Rescan()
        {
            try
            {
                if (MusicRunner.Instance == null) return "Mod not running.";
                Library.Scan(MusicRunner.Instance);
                return "Rescanned. Clips load in the background; mo_status shows loaded counts.";
            }
            catch (Exception e) { return "Error: " + e.Message; }
        }

        // ---- registration (from the F2 console reference)
        private static MethodInfo _load;
        private static object _table;
        private static float _next;
        private static bool _gaveUp;

        public static void TryRegister(bool force = false)
        {
            if (_gaveUp) return;
            if (!force && Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 10f;
            try
            {
                if (_load == null)
                {
                    Type p = AppDomain.CurrentDomain.GetAssemblies()
                        .Select(a => a.GetType("QFSW.QC.QuantumConsoleProcessor", false))
                        .FirstOrDefault(t => t != null);
                    if (p == null)
                    {
                        Log.Info("Quantum Console not found - console commands unavailable (settings come from the cfg).");
                        _gaveUp = true;
                        return;
                    }
                    const BindingFlags f = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                    _load = p.GetMethod("LoadCommandsFromType", f, null, new[] { typeof(Type) }, null);
                    _table = p.GetField("_commandTable", f) != null ? p.GetField("_commandTable", f).GetValue(null) : null;
                    if (_load == null)
                    {
                        Log.Info("QuantumConsoleProcessor.LoadCommandsFromType not found - console commands unavailable.");
                        _gaveUp = true;
                        return;
                    }
                }

                var dict = _table as System.Collections.IDictionary;
                if (dict != null && dict.Contains("mo_help(0)")) return;       // already registered

                _load.Invoke(null, new object[] { typeof(MusicCommands) });

                if (dict == null) _gaveUp = true;                              // can't verify: register once, never again
                else if (!dict.Contains("mo_help(0)"))
                {
                    Log.Info("Console registration did not take effect - giving up.");
                    _gaveUp = true;
                }
                else Log.Dbg("Console commands registered.");
            }
            catch (Exception e)
            {
                Log.Info("Console registration failed: " + e.Message);
                _gaveUp = true;
            }
        }
    }
}
