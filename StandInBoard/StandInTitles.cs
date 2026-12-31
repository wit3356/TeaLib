// StandInTitles - keeps all group titles of the big stand-in board at one text size: the size the tightest title needs.

using System.Collections.Generic;
using TMPro;
using UnityEngine;

namespace StandInBoard
{
    public class StandInTitles : MonoBehaviour
    {
        private const float MaxSize = 18f;
        private const float MinSize = 8f;

        private readonly List<TextMeshProUGUI> _titles = new List<TextMeshProUGUI>();
        private bool _dirty = true;

        internal void Add(TextMeshProUGUI title)
        {
            title.enableAutoSizing = false;
            title.fontSize = MaxSize;
            _titles.Add(title);
        }

        // The board is built while hidden, so its real size is only known once it is shown.
        private void OnEnable() => _dirty = true;

        private void OnRectTransformDimensionsChange() => _dirty = true;

        private void LateUpdate()
        {
            if (!_dirty) return;
            _dirty = false;

            float size = MaxSize;
            foreach (TextMeshProUGUI title in _titles)
            {
                title.fontSize = MaxSize;
                Vector2 needed = title.GetPreferredValues();
                Rect space = title.rectTransform.rect;
                if (needed.x <= 0f || needed.y <= 0f) continue;
                size = Mathf.Min(size, MaxSize * space.width / needed.x, MaxSize * space.height / needed.y);
            }
            size = Mathf.Max(MinSize, size);
            foreach (TextMeshProUGUI title in _titles) title.fontSize = size;
        }
    }
}
