// VoicepackPreview - plays one random line when you pick a pack in a dropdown (like the old Voicepack Selector).
//
// Verified in the game decompile (0.6.2.6): GlobalSFX.PlayOneShotUI(AudioClip, float) plays on the UI source and does
// nothing if the clip or GlobalSFX instance is missing (UISFXPipe.TriggerSoundViaGlobal calls the same).
// Addressables packs are loaded with AssetAddress<T>.Load() and the handle is kept, so a clip is not released while it plays.

using System.Collections.Generic;
using Sound;
using UnityEngine;
using UnityEngine.ResourceManagement.AsyncOperations;
using Utility;

namespace AndrakeVoicepack
{
    internal static class VoicepackPreview
    {
        private static readonly Dictionary<string, AsyncOperationHandle<VoiceCallbackSet>> _loaded =
            new Dictionary<string, AsyncOperationHandle<VoiceCallbackSet>>();

        public static void PlayVoice(VoicepackEntry pack)
        {
            if (pack == null) return;
            if (pack.Asset != null)
            {
                Play(RandomVoiceClip(pack.Asset));
                return;
            }
            if (pack.Location == null) return;

            if (!_loaded.TryGetValue(pack.Id, out AsyncOperationHandle<VoiceCallbackSet> handle) || !handle.IsValid())
            {
                AssetAddress<VoiceCallbackSet> address = pack.Location.ToAddress<VoiceCallbackSet>();
                if (!address.IsValid) return;
                handle = address.Load();
                _loaded[pack.Id] = handle;
            }
            if (handle.IsDone) Play(RandomVoiceClip(handle.Result));
            else handle.Completed += op => Play(RandomVoiceClip(op.Result));
        }

        public static void PlayAnnouncer(AnnouncerEntry entry)
        {
            AnnouncerVoiceSet ann = entry?.Asset;
            if (ann == null) return;
            var clips = new List<AudioClip>();
            if (ann.TimeWarnings != null)
                foreach (AnnouncerVoiceSet.TimeHack hack in ann.TimeWarnings) clips.Add(hack.Line);
            Add(clips, ann.GenericObjective);
            if (ann.NumberedObjectives != null)
                foreach (AnnouncerVoiceSet.Objective o in ann.NumberedObjectives) Add(clips, o);
            Add(clips, ann.FriendlyFlagAction);
            Add(clips, ann.EnemyFlagAction);
            Play(Pick(clips));
        }

        private static AudioClip RandomVoiceClip(VoiceCallbackSet pack)
        {
            if (pack == null) return null;
            var clips = new List<AudioClip>();
            foreach (var field in typeof(VoiceCallbackSet).GetFields())
            {
                if (field.FieldType != typeof(VoiceCallbackLine)) continue;
                VoiceCallbackLine line = field.GetValue(pack) as VoiceCallbackLine;
                if (line == null) continue;
                Add(clips, VoicepackAccess.LineCalm(line));
                Add(clips, VoicepackAccess.LineTense(line));
                Add(clips, VoicepackAccess.LinePanicked(line));
            }
            return Pick(clips);
        }

        private static void Add(List<AudioClip> clips, AnnouncerVoiceSet.Objective o)
        {
            Add(clips, o.FriendlyCaptured); Add(clips, o.FriendlyCapturing); Add(clips, o.Contesting);
            Add(clips, o.EnemyCapturing); Add(clips, o.EnemyCaptured);
        }

        private static void Add(List<AudioClip> clips, AnnouncerVoiceSet.Flag f)
        {
            Add(clips, f.Taken); Add(clips, f.Captured); Add(clips, f.Dropped); Add(clips, f.Returned);
        }

        private static void Add(List<AudioClip> clips, AudioClip[] source)
        {
            if (source == null) return;
            foreach (AudioClip c in source) clips.Add(c);
        }

        private static AudioClip Pick(List<AudioClip> clips)
        {
            clips.RemoveAll(c => c == null);
            return clips.Count == 0 ? null : clips[Random.Range(0, clips.Count)];
        }

        private static void Play(AudioClip clip)
        {
            if (clip != null) GlobalSFX.PlayOneShotUI(clip);
        }
    }
}
