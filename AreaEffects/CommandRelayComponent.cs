// CommandRelayComponent.cs - ship module with slots for buffs that are broadcast to ships around it.
//
// The player picks one RelayBuff per slot in the fleet editor (CommandRelayPanel). The picks are part of the fleet
// file, so the server and every client load the same ones. CommandRelayEffect puts the buffs on the ships inside the
// EffectArea of this module.
//
// Save data: vanilla only accepts its own save classes in a fleet file, so the picks are packed into the single number
// of vanilla's DeceptionComponentData: 5 bits per slot, 0 = empty. That is why the limits are 6 slots and 31 buffs.
// Picks are checked every time they are read, on every machine: unknown buffs, and repeats while Allow Repeats is off,
// count as empty.

#nullable enable

using System;
using System.Collections.Generic;
using System.Reflection;
using AreaEffects;
using FleetEditor;
using Game;
using HarmonyLib;
using Ships;
using Ships.Serialization;
using UnityEngine;

namespace CommandRelays
{
    [RequireComponent(typeof(CommandRelayEffect))]
    public class CommandRelayComponent : HullComponent
    {
        public const int MaxSlots = 6;
        private const int BitsPerSlot = 5;
        private const int SlotMask = (1 << BitsPerSlot) - 1;

        /// <summary>Our own value, not in vanilla's enum. ShipEditorPane.GetSettingsPanelPrefab is patched to know it.</summary>
        public const SettingsPanelTypes PanelType = (SettingsPanelTypes)73410;

        [Header("Command Relay")]
        [Tooltip("How many buffs fit in this relay (1-6). The buffs themselves are RelayBuff components on this object or its children.")]
        [Range(1, MaxSlots)]
        [SerializeField]
        private int _slotCount = 4;

        [Tooltip("On: the same buff can go into several slots. Off: each buff once.")]
        [SerializeField]
        private bool _allowRepeats = false;

        [Tooltip("On: buffs in this relay that change the same stat get vanilla's stacking penalty (4x +20% = 20 / 38.4 / 52.9 / 62.5%). Off: they simply add up. Stats that vanilla itself never penalises always add up.")]
        [SerializeField]
        private bool _stackingPenalty = true;

        // Ship.FireHullSocketsChangedEvent is internal in vanilla; it refreshes stats and points in the editor.
        internal static readonly MethodInfo? FireSocketsChanged = AccessTools.Method(typeof(Ship), "FireHullSocketsChangedEvent");

        // The ship cost the fleet editor remembers (int?, private in vanilla). null = add it up again when it is needed.
        private static readonly FieldInfo? _cachedPointCost = AccessTools.Field(typeof(BaseHull), "_cachedPointCost");

        private int[] _picks = new int[0]; // buff id per slot, 0 = empty
        private RelayBuff[]? _buffs;

        public int SlotCount => Mathf.Clamp(_slotCount, 1, MaxSlots);
        public bool AllowRepeats => _allowRepeats;
        public bool StackingPenalty => _stackingPenalty;

        /// <summary>Goes up whenever the picks change.</summary>
        public int PicksVersion { get; private set; }

        public event Action? OnPicksChanged;

        /// <summary>All buffs this relay offers. Also works on the prefab.</summary>
        public IReadOnlyList<RelayBuff> Buffs
        {
            get
            {
                if (_buffs == null)
                {
                    RelayBuff[] all = GetComponentsInChildren<RelayBuff>(true);
                    foreach (RelayBuff buff in FillIds(all))
                    {
                        // Safe in a match: every machine has the same prefab, so all of them give out the same numbers.
                        Debug.LogWarning($"[CommandRelay] {name}: buff '{buff.name}' had no Id of its own and got {buff.Id}. Open the prefab in Unity and save it; otherwise saved fleets can point to another buff after the next change to the list.");
                    }
                    List<RelayBuff> valid = new List<RelayBuff>();
                    foreach (RelayBuff buff in all)
                    {
                        if (buff.Id == 0)
                        {
                            Debug.LogError($"[CommandRelay] {name}: more than {RelayBuff.MaxId} buffs; '{buff.name}' can't be used.");
                            continue;
                        }
                        valid.Add(buff);
                    }
                    _buffs = valid.ToArray();
                }
                return _buffs;
            }
        }

        /// <summary>
        /// Gives every buff without an Id of its own (1-31) a free one, in the order of the hierarchy. Of several buffs with
        /// the same Id the first keeps it. Buffs that find no free number get 0. Returns the buffs whose Id changed.
        /// </summary>
        private static List<RelayBuff> FillIds(RelayBuff[] buffs)
        {
            int[] ids = UniqueIds(Array.ConvertAll(buffs, buff => buff.Id));
            List<RelayBuff> changed = new List<RelayBuff>();
            for (int i = 0; i < buffs.Length; i++)
            {
                if (buffs[i].Id != ids[i])
                {
                    buffs[i].Id = ids[i];
                    changed.Add(buffs[i]);
                }
            }
            return changed;
        }

        private static int[] UniqueIds(int[] ids)
        {
            int[] result = new int[ids.Length];
            HashSet<int> used = new HashSet<int>();
            for (int i = 0; i < ids.Length; i++)
            {
                if (ids[i] >= 1 && ids[i] <= RelayBuff.MaxId && used.Add(ids[i]))
                {
                    result[i] = ids[i];
                }
            }
            int next = 1;
            for (int i = 0; i < ids.Length; i++)
            {
                if (result[i] != 0)
                {
                    continue;
                }
                while (used.Contains(next))
                {
                    next++;
                }
                if (next > RelayBuff.MaxId)
                {
                    break;
                }
                result[i] = next;
                used.Add(next);
            }
            return result;
        }

        public RelayBuff? GetBuff(int id)
        {
            if (id != 0)
            {
                foreach (RelayBuff buff in Buffs)
                {
                    if (buff.Id == id)
                    {
                        return buff;
                    }
                }
            }
            return null;
        }

        public int GetPickId(int slot) => slot >= 0 && slot < _picks.Length ? _picks[slot] : 0;

        public RelayBuff? GetPick(int slot) => GetBuff(GetPickId(slot));

        /// <summary>True if the buff may go into this slot (always, unless repeats are off and another slot has it).</summary>
        public bool CanPick(int slot, int id)
        {
            if (id == 0 || _allowRepeats)
            {
                return true;
            }
            for (int i = 0; i < _picks.Length; i++)
            {
                if (i != slot && _picks[i] == id)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>Fleet editor only.</summary>
        public void EditorSetPick(int slot, int id)
        {
            if (slot < 0 || slot >= SlotCount || (id != 0 && GetBuff(id) == null) || !CanPick(slot, id))
            {
                return;
            }
            int[] picks = new int[SlotCount];
            Array.Copy(_picks, picks, Mathf.Min(_picks.Length, picks.Length));
            picks[slot] = id;
            SetPicks(picks);
        }

        private void SetPicks(int[] picks)
        {
            _picks = picks;
            PicksVersion++;
            OnPicksChanged?.Invoke();

            // Editor: points and stats on screen. SkirmishGameManager only exists in battle scenes.
            if (SkirmishGameManager.Instance == null && Socket is HullSocket socket && socket.MyHull != null && socket.MyHull.MyShip != null)
            {
                Ship ship = socket.MyHull.MyShip;
                ShowEditorStats(ship);
                ForgetPointCost(ship);
                FireSocketsChanged?.Invoke(ship, null);
            }
        }

        // Don't call ship.GetPointCost() here: this also runs while a fleet is loading, when only some of the parts are fitted.
        // Vanilla would remember that too low cost and show it in the fleet total until the ship is selected.
        private static void ForgetPointCost(Ship ship)
        {
            if (_cachedPointCost != null)
            {
                _cachedPointCost.SetValue(ship.Hull, null);
            }
            else
            {
                ship.GetPointCost(); // field gone after a game update: the total can be too low after loading, but picks still update it
            }
        }

        // ---------------------------------------------------------------- stats shown in the fleet editor

        // Vanilla modules put their modifiers on the ship as soon as they are fitted, so the editor shows them. The relay
        // gives its buffs through the area, which only runs in a battle, so the editor needs this. Only the relay's own
        // ship, and only with Include Self: whether another ship is in range is not known before the battle.
        private Ship? _editorShip;
        private AreaStacking _editorStacking;
        private readonly List<string> _editorStats = new List<string>();

        private void ShowEditorStats(Ship ship)
        {
            ClearEditorStats();
            EffectArea area = GetComponent<EffectArea>();
            CommandRelayEffect effect = GetComponent<CommandRelayEffect>();
            if (area == null || effect == null || !area.IncludeSelf)
            {
                return;
            }
            _editorShip = ship;
            _editorStacking = effect.Stacking;
            foreach (StatModifier mod in BuildModifiers())
            {
                // The effect is the source, as in a battle: the module itself already uses vanilla's slot for its own mass.
                StrongestModifiers.Apply(ship, effect, mod, _editorStacking);
                _editorStats.Add(mod.StatName);
            }
        }

        /// <summary>Takes the fleet editor's preview of the buffs off the ship again.</summary>
        internal void ClearEditorStats()
        {
            CommandRelayEffect effect = GetComponent<CommandRelayEffect>();
            if (_editorShip != null && effect != null)
            {
                foreach (string stat in _editorStats)
                {
                    StrongestModifiers.Unapply(_editorShip, effect, stat, _editorStacking);
                }
            }
            _editorShip = null;
            _editorStats.Clear();
        }

        // Vanilla calls this when the module is taken out of its socket.
        protected override void SocketUnset()
        {
            ClearEditorStats();
            base.SocketUnset();
        }

        private static int Pack(int[] picks)
        {
            int packed = 0;
            for (int i = 0; i < picks.Length && i < MaxSlots; i++)
            {
                packed |= (picks[i] & SlotMask) << (i * BitsPerSlot);
            }
            return packed;
        }

        private int[] Unpack(int packed)
        {
            int[] picks = new int[SlotCount];
            HashSet<int> used = new HashSet<int>();
            for (int i = 0; i < picks.Length; i++)
            {
                int id = (packed >> (i * BitsPerSlot)) & SlotMask;
                if (GetBuff(id) != null && (used.Add(id) || _allowRepeats))
                {
                    picks[i] = id;
                }
            }
            return picks;
        }

        // ---------------------------------------------------------------- vanilla hooks

        protected override void Awake()
        {
            base.Awake();
            // RequireComponent only works when the component is added, not when the script of an existing module is swapped.
            if (GetComponent<CommandRelayEffect>() == null)
            {
                Debug.LogError($"[CommandRelay] {name}: Command Relay Effect is missing on this object, so the buffs do nothing. Add it to the prefab.");
            }
        }

        public override SettingsPanelTypes[] GetConfigPanels() => new[] { PanelType };

        public override ComponentSaveData GetSaveData()
        {
            return new DeceptionComponent.DeceptionComponentData { IdentityOption = Pack(_picks) };
        }

        public override void LoadSaveData(ComponentSaveData data)
        {
            base.LoadSaveData(data);
            if (data is DeceptionComponent.DeceptionComponentData saved)
            {
                SetPicks(Unpack(saved.IdentityOption));
            }
        }

        // Vanilla also calls this on the PREFAB, with the picks of a saved fleet in saveInfo.
        public override int GetPointCost(int existingCount, HullComponentCostCalculator? saveInfo = null)
        {
            int[] picks = saveInfo?.ComponentData is DeceptionComponent.DeceptionComponentData saved ? Unpack(saved.IdentityOption) : _picks;
            return base.GetPointCost(existingCount, saveInfo) + GetBuffCost(picks);
        }

        public override void GetPointCostBreakdown(int existingCount, HullComponentCostBreakdownCalculator breakdown)
        {
            base.GetPointCostBreakdown(existingCount, breakdown);
            breakdown.AddCost(CostBreakdownClass, GetBuffCost(_picks));
        }

        private int GetBuffCost(int[] picks)
        {
            int cost = 0;
            foreach (int id in picks)
            {
                RelayBuff? buff = GetBuff(id);
                if (buff != null)
                {
                    cost += buff.PointCost;
                }
            }
            return cost;
        }

        public override void GetFormattedStats(List<(string, string)> rows, bool full, int groupSize = 1)
        {
            base.GetFormattedStats(rows, full, groupSize);
            rows.Add(("$AREAEFFECTS_RELAY_SLOTS|Buff Slots|", SlotCount.ToString()));
            EffectArea area = GetComponent<EffectArea>();
            if (area != null)
            {
                rows.Add(("$AREAEFFECTS_RELAY_RANGE|Buff Range|", $"{area.Radius / 100f:0.##} km")); // 1 unit = 10 m
            }
        }

        // ---------------------------------------------------------------- merged modifiers

        /// <summary>
        /// The picks as one modifier per stat. Merged because vanilla keeps only one modifier per source and stat.
        /// The penalty is vanilla's own (StatValue.CalculateModifier): strongest first, each next one weaker.
        /// </summary>
        public List<StatModifier> BuildModifiers()
        {
            Dictionary<string, List<StatModifier>> byStat = new Dictionary<string, List<StatModifier>>();
            for (int i = 0; i < SlotCount; i++)
            {
                RelayBuff? buff = GetPick(i);
                if (buff == null)
                {
                    continue;
                }
                foreach (StatModifier mod in buff.Modifiers)
                {
                    if (string.IsNullOrEmpty(mod.StatName))
                    {
                        continue;
                    }
                    if (StatTable.GetStatInfo(mod.StatName, out string _) == null)
                    {
                        Debug.LogWarning($"[CommandRelay] {name}: buff '{buff.name}' uses unknown stat '{mod.StatName}'; ignored.");
                        continue;
                    }
                    if (!byStat.TryGetValue(mod.StatName, out List<StatModifier> list))
                    {
                        list = new List<StatModifier>();
                        byStat[mod.StatName] = list;
                    }
                    list.Add(mod);
                }
            }

            List<StatModifier> merged = new List<StatModifier>();
            foreach (KeyValuePair<string, List<StatModifier>> kv in byStat)
            {
                ShipStatAttribute stat = StatTable.GetStatInfo(kv.Key, out string _);
                bool penalty = _stackingPenalty && stat.StackingPenalty;
                List<StatModifier> list = kv.Value;

                float percent = 0f;
                list.Sort((a, b) => Mathf.Abs(b.Modifier).CompareTo(Mathf.Abs(a.Modifier)));
                for (int i = 0; i < list.Count; i++)
                {
                    percent += penalty ? list[i].ModifierWithPenalty(i, stat.StackingPenaltyFactor) : list[i].Modifier;
                }

                float literal = 0f;
                list.Sort((a, b) => Mathf.Abs(b.Literal).CompareTo(Mathf.Abs(a.Literal)));
                for (int i = 0; i < list.Count; i++)
                {
                    literal += penalty ? list[i].LiteralWithPenalty(i, stat.StackingPenaltyFactor) : list[i].Literal;
                }

                merged.Add(new StatModifier(kv.Key, literal, percent)); // vanilla limits percent to -100..+100%
            }
            return merged;
        }

#if UNITY_EDITOR
        // Unity editor only: runs when the component is added in the Inspector. ModuleLights is optional, remove it if unused.
        private void Reset()
        {
            if (GetComponent<ModuleLights>() == null)
            {
                gameObject.AddComponent<ModuleLights>();
            }
        }

        // Unity editor only: runs when the prefab is loaded or saved and when something here is changed. The check itself runs
        // a moment later, because Unity may still be loading the child objects. EditorCheck is passed as a method and not as
        // a lambda: the compiler can keep a lambda in a field of a UnityEditor type, and the game doesn't have that type.
        private void OnValidate()
        {
            UnityEditor.EditorApplication.delayCall += EditorCheck;
        }

        /// <summary>Unity editor only: gives new and duplicated buffs a free Id (unique Ids are never changed) and checks the setup.</summary>
        internal void EditorCheck()
        {
            if (this == null)
            {
                return; // deleted in the meantime
            }
            _buffs = null;
            RelayBuff[] all = GetComponentsInChildren<RelayBuff>(true);
            foreach (RelayBuff buff in FillIds(all))
            {
                UnityEditor.EditorUtility.SetDirty(buff);
                if (UnityEditor.PrefabUtility.IsPartOfPrefabInstance(buff))
                {
                    UnityEditor.PrefabUtility.RecordPrefabInstancePropertyModifications(buff); // else a nested prefab loses the Id again
                }
            }
            foreach (RelayBuff buff in all)
            {
                if (buff.Id == 0)
                {
                    Debug.LogError($"[CommandRelay] {name}: more than {RelayBuff.MaxId} buffs; '{buff.name}' can't be used.", buff);
                }
            }
            if (GetComponent<CommandRelayEffect>() == null)
            {
                Debug.LogWarning($"[CommandRelay] {name}: Command Relay Effect is missing, so the buffs do nothing. Add Component > Command Relay Effect on this object.", this);
            }
        }
#endif
    }
}
