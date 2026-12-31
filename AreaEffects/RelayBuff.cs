// RelayBuff.cs - one buff the player can put into a command relay slot.
//
// Add one RelayBuff per buff on child objects of the relay prefab (several on one object also work).
// The relay finds them by itself. A buff is a component and not an entry in a list on the relay, because the
// game leaves lists of a mod's own [Serializable] classes empty (Unity limitation for DLLs loaded while running).

#nullable enable

using System.Text;
using Ships;
using UnityEngine;

namespace CommandRelays
{
    public class RelayBuff : MonoBehaviour
    {
        public const int MaxId = 31; // 5 bits in the save data, 0 = empty slot

        [Tooltip("Number of this buff in saved fleets (1-31), unique inside one relay. Filled in automatically. Don't change it after release: saved fleets point to it.")]
        [Range(0, MaxId)]
        public int Id = 0;

        [Tooltip("Name shown to the player, e.g. $MYMOD_RELAY_ELEVATOR|Ammunition Elevator|")]
        public string DisplayName = "";

        [Tooltip("Text in the picker, e.g. $MYMOD_RELAY_ELEVATOR_DESC|Speeds up reloading.|")]
        [TextArea(2, 6)]
        public string Description = "";

        [Tooltip("Small square icon for the slot row and the picker.")]
        public Sprite? Icon;

        [Tooltip("Points added to the ship for every slot holding this buff.")]
        public int PointCost = 0;

        [Tooltip("Same fields as a hull component's Modifiers: stat name, flat literal, percent (-1..1; 0.2 = +20%). One entry per stat.")]
        public StatModifier[] Modifiers = new StatModifier[0];

        public string Title => string.IsNullOrEmpty(DisplayName) ? name : DisplayName;

        /// <summary>Description plus one line per stat, for the picker.</summary>
        public string GetDetails()
        {
            StringBuilder text = new StringBuilder();
            if (!string.IsNullOrEmpty(Description))
            {
                text.Append(Description).Append("\n\n");
            }
            foreach (StatModifier mod in Modifiers)
            {
                if (!string.IsNullOrEmpty(mod.StatName) && StatTable.GetStatInfo(mod.StatName, out string _) != null)
                {
                    text.Append(mod.ToString()).Append('\n');
                }
            }
            return text.ToString().TrimEnd();
        }

#if UNITY_EDITOR
        // Unity editor only: a new, pasted or duplicated buff asks the relay above it for an Id. A moment later, because a copy
        // may not have its parent yet while this runs. (Method and not a lambda, see CommandRelayComponent.OnValidate.)
        private void Reset()
        {
            UnityEditor.EditorApplication.delayCall += EditorAskForId;
        }

        private void OnValidate()
        {
            UnityEditor.EditorApplication.delayCall += EditorAskForId;
        }

        private void EditorAskForId()
        {
            if (this == null)
            {
                return; // deleted in the meantime
            }
            CommandRelayComponent[] relays = GetComponentsInParent<CommandRelayComponent>(true);
            if (relays.Length > 0)
            {
                relays[0].EditorCheck();
            }
        }
#endif
    }
}
