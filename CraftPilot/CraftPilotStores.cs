// CraftPilotStores - cockpit stores page (512x512) + missile info table (512x128) for the local pilot, drawn as a
// screen overlay in the bottom-left corner while piloting (Wit 2026-12-18, TEST BUILD placement; the cockpit build
// will put the same page on an MFD). Client only, display only: nothing here changes gameplay.
// Design: piloting handoff section 13 and ClaudeCode\MockImages\tanto_combined.png.
//
// Art rule: vanilla sprites only; allowed operations rotate, scale, Image.color tint, UnityEngine.UI.Outline, text
// cloned from vanilla text. Plain Image rects with no sprite are used for the table background and the row highlight.
//
// Data sources (verified in ClaudeCode\Nebulous 2026-12-18):
//   Spacecraft.Silhouette (Sprite), Spacecraft.CurrentHealthPercentage, GameColors.StatusGradient (vanilla
//     CraftInfoBarSilhouette colours the silhouette with StatusGradient.Evaluate(CurrentHealthPercentage)).
//   CraftMissileComponent.MissileSlots (BaseCraftMissileSlot[]), BaseCraftMissileSlot.LoadedMissile (IMissile).
//     Clients get loads by SpacecraftMissileManager.RpcSetSlotMissile -> slot.SetLoad; after a launch the server calls
//     SetSlotMissileType(slot, null) for every peer, so a fired slot reads null on clients too.
//   Missile icon = IStorable.Icon (IMissile : IMunition : IStorable). Name = IMunition.MunitionDisplayName.
//   Summary = IMunition.GetWeaponSummary() (TMP rich text). Range = IMunition.MaxRange, speed = FlightSpeed; vanilla
//     shows distances as value x 10 m (ModularMissile stage rows), so both are shown x 10.
//   Groups: SpacecraftGroup.WeaponGroups (CraftWeaponGroup.Category, CurrentAmmoType). Key 1 = guns, keys 2.. = missile
//     types in vanilla group order (pilot fire groups, handoff section 9).
//   Gun: Spacecraft.Weapons (ICraftWeapon) with Category Gun: AmmoAvailable, MaxAmmo, Authorized;
//     CraftGunWeapon.Muzzles for the icon position.
//   Info-bar art: CraftInfoBar._weaponItemPrefab (private) -> CraftWeaponItem._gunIcon (Sprite), _ammoDisplay
//     (GameObject), _ammoDisplayFill / _ammoDisplayEmpty (Image), _mainText (TextMeshProUGUI, font source);
//     vanilla ammo colours: > 0.33 White, > 0.2 Yellow, else Red (CraftWeaponItem defaults).
//
// Unverified (marked in code): every vanilla silhouette and missile icon is drawn 45 degrees tilted like the Tanto
// and SDM/SSM files; slot visuals have renderers under the slot transform (fallback length by missile Size).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Game.InventoryManagement;
using HarmonyLib;
using Munitions;
using SmallCraft;
using SmallCraft.Components;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Utility;
using Utility.Localization;

namespace AndrakeCraftPilot
{
    internal sealed class CraftPilotStores : MonoBehaviour
    {
        // ---- layout (page pixels, origin top-left like the mock)
        private const float Page = 512f;
        private const float TableH = 128f;
        private const float Gap = 8f;
        private const float SilH = 385f;     // silhouette height on the page (max; wide craft get less)
        private const float MaxSilW = 470f;  // silhouette width limit (page 512 minus room for the outline)
        private const float SilTop = 58f;    // y of the nose
        private const float UiScale = 0.6f;  // whole display, on a 1080p reference screen
        private const float Margin = 16f;
        private const float SilhouetteTilt = 45f; // UNVERIFIED for craft other than the Tanto: files are drawn nose top-right
        private const float IconTilt = 45f;       // same turn as the mock (PIL rotate(45) = counter-clockwise = Unity +z).
                                                  // Was -45 in the first test: icons lay sideways and the fit used their
                                                  // thickness as length, so they came out huge. UNVERIFIED beyond SDM/SSM.
        private const int MaxRows = 6;
        private const float Refresh = 0.25f;

        private static readonly Color RowHighlight = new Color32(20, 60, 10, 255);
        private static readonly Color Dim = new Color32(110, 110, 110, 255);
        private static readonly Regex ColorTags = new Regex("</?color[^>]*>", RegexOptions.Compiled);

        private static CraftPilotStores _instance;

        // vanilla art
        private static bool _artResolved;
        private static Sprite _gunIcon;
        private static GameObject _ammoDisplayTemplate;
        private static string _fillPath, _emptyPath;
        private static TextMeshProUGUI _textTemplate;

        private RectTransform _root, _page, _icons, _table;
        private Image _silhouette;
        private Outline[] _silOutline;
        private Image _gun;
        private RectTransform _ammo;
        private Vector2 _ammoSize;
        private Image _ammoFill, _ammoEmpty;
        private TextMeshProUGUI _gunKey, _gunCount;
        private readonly List<GameObject> _iconObjects = new List<GameObject>();
        private readonly List<Row> _rows = new List<Row>();

        private Spacecraft _craft;
        private float _zn, _zt, _xw, _pz, _px, _gunZ;
        private readonly List<SlotInfo> _slots = new List<SlotInfo>();
        private readonly List<string> _types = new List<string>();          // missile SaveKey per group, index 0 = key 2
        private readonly Dictionary<string, IMissile> _typeMissile = new Dictionary<string, IMissile>();
        private readonly HashSet<int> _deselected = new HashSet<int>();      // group keys the pilot turned off
        private string _iconSignature;
        private float _nextRefresh;

        private sealed class SlotInfo
        {
            public BaseCraftMissileSlot Slot;
            public string TypeKey;  // first missile seen in the slot (kept after it is fired)
            public Vector3 Local;   // slot position in craft space
            public float Length;    // missile length in craft space (game units)
        }

        private sealed class Row
        {
            public RectTransform Rt;
            public Image Highlight;
            public TextMeshProUGUI Key, Name, Count, Summary, Range, Speed;
        }

        // ------------------------------------------------------------------ lifetime

        internal static void Tick()
        {
            Spacecraft craft = CraftPilotClient.Active ? CraftPilotClient.Craft : null;
            if (craft == null)
            {
                if (_instance != null) _instance.Bind(null);
                return;
            }
            if (_instance == null) Create();
            if (_instance != null) _instance.Bind(craft);
        }

        private static void Create()
        {
            ResolveArt();
            var go = new GameObject("CraftPilotStores", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
            DontDestroyOnLoad(go);
            Canvas canvas = go.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 50;
            CanvasScaler scaler = go.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 1f;
            _instance = go.AddComponent<CraftPilotStores>();
            _instance.Build();
        }

        private void Bind(Spacecraft craft)
        {
            if (craft == _craft)
            {
                if (craft != null && Time.unscaledTime >= _nextRefresh)
                {
                    _nextRefresh = Time.unscaledTime + Refresh;
                    Refreshing();
                }
                return;
            }
            _craft = craft;
            _root.gameObject.SetActive(craft != null);
            if (craft == null) return;

            _deselected.Clear();
            _types.Clear();        // missile types belong to the craft: nothing carried over from the last one
            _typeMissile.Clear();
            _iconSignature = null;
            Measure();
            LayoutSilhouette();
            _nextRefresh = 0f;
        }

        private void Update()
        {
            if (_craft == null) return;
            if (CraftPilotClient.KeysBlocked) return; // Esc menu, chat or a text field has the keyboard
            // Toggle missile groups with 2..9 (client-side selection; vanilla Authorized is never written).
            for (int key = 2; key <= 9; key++)
            {
                if (!Input.GetKeyDown(KeyCode.Alpha0 + key)) continue;
                if (key - 2 >= _types.Count) continue;
                if (!_deselected.Remove(key)) _deselected.Add(key);
                _iconSignature = null;
                _nextRefresh = 0f;
            }
        }

        // ------------------------------------------------------------------ vanilla art

        private static void ResolveArt()
        {
            if (_artResolved) return;
            _artResolved = true;
            try
            {
                Game.UI.CraftInfoBar bar = Resources.FindObjectsOfTypeAll<Game.UI.CraftInfoBar>().FirstOrDefault();
                GameObject prefab = bar != null ? AccessTools.Field(typeof(Game.UI.CraftInfoBar), "_weaponItemPrefab").GetValue(bar) as GameObject : null;
                Game.UI.CraftWeaponItem item = prefab != null ? prefab.GetComponent<Game.UI.CraftWeaponItem>() : null;
                if (item == null)
                {
                    Debug.LogWarning("[CraftPilot] Stores page: vanilla CraftWeaponItem prefab not found; gun icon, ammo bar and font fall back.");
                    return;
                }
                _gunIcon = AccessTools.Field(typeof(Game.UI.CraftWeaponItem), "_gunIcon").GetValue(item) as Sprite;
                _ammoDisplayTemplate = AccessTools.Field(typeof(Game.UI.CraftWeaponItem), "_ammoDisplay").GetValue(item) as GameObject;
                Image fill = AccessTools.Field(typeof(Game.UI.CraftWeaponItem), "_ammoDisplayFill").GetValue(item) as Image;
                Image empty = AccessTools.Field(typeof(Game.UI.CraftWeaponItem), "_ammoDisplayEmpty").GetValue(item) as Image;
                _textTemplate = AccessTools.Field(typeof(Game.UI.CraftWeaponItem), "_mainText").GetValue(item) as TextMeshProUGUI;
                if (_ammoDisplayTemplate != null)
                {
                    _fillPath = fill != null ? PathUnder(fill.transform, _ammoDisplayTemplate.transform) : null;
                    _emptyPath = empty != null ? PathUnder(empty.transform, _ammoDisplayTemplate.transform) : null;
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[CraftPilot] Stores page: reading vanilla info-bar art failed: " + e.Message);
            }
        }

        private static string PathUnder(Transform t, Transform root)
        {
            if (t == root) return "";
            var parts = new List<string>();
            for (Transform c = t; c != null && c != root; c = c.parent) parts.Insert(0, c.name);
            return string.Join("/", parts);
        }

        // ------------------------------------------------------------------ build (once)

        private void Build()
        {
            _root = NewRect("Root", (RectTransform)transform);
            _root.anchorMin = _root.anchorMax = Vector2.zero;
            _root.pivot = Vector2.zero;
            _root.sizeDelta = new Vector2(Page, Page + Gap + TableH);
            _root.anchoredPosition = new Vector2(Margin, Margin);
            _root.localScale = Vector3.one * UiScale;

            _page = TopLeftRect("Page", _root, 0f, 0f, Page, Page);
            _silhouette = NewImage("Silhouette", _page);
            _silhouette.color = Color.black;
            _silOutline = new[] { _silhouette.gameObject.AddComponent<Outline>(), _silhouette.gameObject.AddComponent<Outline>() };
            _icons = TopLeftRect("Stores", _page, 0f, 0f, Page, Page);

            _gun = NewImage("Gun", _page);
            _gun.sprite = _gunIcon;
            _gun.preserveAspect = true;
            SetTopLeft(_gun.rectTransform, 0f, 0f, 30f, 30f);
            _gunKey = NewText("GunKey", _page, 14f, TextAlignmentOptions.Right);
            _gunKey.text = "1";
            _gunCount = NewText("GunCount", _page, 14f, TextAlignmentOptions.Left);
            if (_ammoDisplayTemplate != null)
            {
                GameObject ammo = Instantiate(_ammoDisplayTemplate, _page, false);
                ammo.name = "Ammo";
                ammo.SetActive(true);
                _ammo = (RectTransform)ammo.transform;
                // The prefab's own size (its anchors are relative to the info-bar row, not to our page).
                Vector2 sz = ((RectTransform)_ammoDisplayTemplate.transform).rect.size;
                _ammoSize = sz.x > 1f && sz.y > 1f ? sz : new Vector2(80f, 14f);
                _ammo.anchorMin = _ammo.anchorMax = new Vector2(0f, 1f);
                _ammo.pivot = new Vector2(0f, 1f);
                _ammo.sizeDelta = _ammoSize;
                _ammoFill = _fillPath != null ? FindImage(ammo.transform, _fillPath) : null;
                _ammoEmpty = _emptyPath != null ? FindImage(ammo.transform, _emptyPath) : null;
            }

            _table = TopLeftRect("Table", _root, 0f, Page + Gap, Page, TableH);
            Image bg = NewImage("Background", _table);
            Stretch(bg.rectTransform);
            bg.color = Color.black;
            Outline border = bg.gameObject.AddComponent<Outline>();
            border.effectDistance = new Vector2(3f, 3f);
            for (int i = 0; i < MaxRows; i++) _rows.Add(NewRow(i));

            _root.gameObject.SetActive(false);
        }

        private Row NewRow(int i)
        {
            var r = new Row();
            float y = 8f + i * 19f;
            r.Rt = TopLeftRect("Row" + i, _table, 0f, y - 2f, Page, 18f);
            r.Highlight = NewImage("Highlight", r.Rt);
            SetTopLeft(r.Highlight.rectTransform, 6f, 0f, 500f, 18f);
            r.Highlight.color = RowHighlight;
            r.Key = Cell(r.Rt, "Key", 12f, 16f, true);
            r.Name = Cell(r.Rt, "Name", 30f, 75f, true);
            r.Count = Cell(r.Rt, "Count", 105f, 45f, false);
            r.Summary = Cell(r.Rt, "Summary", 150f, 205f, false);
            r.Range = Cell(r.Rt, "Range", 360f, 80f, false);
            r.Speed = Cell(r.Rt, "Speed", 440f, 70f, false);
            r.Rt.gameObject.SetActive(false);
            return r;
        }

        private TextMeshProUGUI Cell(RectTransform parent, string name, float x, float w, bool bold)
        {
            TextMeshProUGUI t = NewText(name, parent, 12f, TextAlignmentOptions.MidlineLeft);
            SetTopLeft(t.rectTransform, x, 0f, w, 18f);
            if (bold) t.fontStyle = FontStyles.Bold;
            t.overflowMode = TextOverflowModes.Ellipsis;
            return t;
        }

        // ------------------------------------------------------------------ measure the craft (once per craft)

        private void Measure()
        {
            Transform root = _craft.transform;
            _zn = float.MinValue; _zt = float.MaxValue; _xw = 0f;
            var slotTransforms = new HashSet<Transform>();
            _slots.Clear();
            foreach (CraftMissileComponent comp in _craft.GetComponentsInChildren<CraftMissileComponent>(true))
            {
                foreach (BaseCraftMissileSlot slot in comp.MissileSlots)
                {
                    if (slot == null) continue;
                    slotTransforms.Add(slot.transform);
                    _slots.Add(new SlotInfo { Slot = slot, Local = root.InverseTransformPoint(slot.transform.position), Length = -1f });
                }
            }

            foreach (Renderer r in _craft.GetComponentsInChildren<Renderer>(false))
            {
                if (!(r is MeshRenderer) && !(r is SkinnedMeshRenderer)) continue;
                if (UnderAny(r.transform, slotTransforms)) continue; // stores don't change the frame size
                Bounds b = r.bounds;
                foreach (Vector3 c in Corners(b))
                {
                    Vector3 l = root.InverseTransformPoint(c);
                    _zn = Mathf.Max(_zn, l.z); _zt = Mathf.Min(_zt, l.z); _xw = Mathf.Max(_xw, Mathf.Abs(l.x));
                }
            }
            if (_zn <= _zt) { _zn = 0.7f; _zt = -0.7f; _xw = 0.4f; } // nothing measured: Tanto-like frame
            _pz = SilH / (_zn - _zt);

            foreach (SlotInfo s in _slots)
            {
                float zMin = float.MaxValue, zMax = float.MinValue;
                foreach (Renderer r in s.Slot.GetComponentsInChildren<Renderer>(false))
                {
                    foreach (Vector3 c in Corners(r.bounds))
                    {
                        float z = root.InverseTransformPoint(c).z;
                        zMin = Mathf.Min(zMin, z); zMax = Mathf.Max(zMax, z);
                    }
                }
                if (zMax > zMin) s.Length = zMax - zMin;
            }

            _gunZ = _zn;
            foreach (CraftGunWeapon gun in _craft.GetComponentsInChildren<CraftGunWeapon>(true))
            {
                if (gun.Muzzles == null) continue;
                foreach (var m in gun.Muzzles)
                {
                    Component mc = m as Component;
                    if (mc != null) { _gunZ = root.InverseTransformPoint(mc.transform.position).z; break; }
                }
                break;
            }
        }

        private static bool UnderAny(Transform t, HashSet<Transform> roots)
        {
            for (Transform c = t; c != null; c = c.parent) if (roots.Contains(c)) return true;
            return false;
        }

        private static IEnumerable<Vector3> Corners(Bounds b)
        {
            Vector3 mn = b.min, mx = b.max;
            for (int i = 0; i < 8; i++)
                yield return new Vector3((i & 1) == 0 ? mn.x : mx.x, (i & 2) == 0 ? mn.y : mx.y, (i & 4) == 0 ? mn.z : mx.z);
        }

        private Vector2 P(float x, float z) => new Vector2(Page / 2f + x * _px, SilTop + (_zn - z) * _pz);

        // ------------------------------------------------------------------ silhouette

        private void LayoutSilhouette()
        {
            Sprite s = _craft.Silhouette;
            _silhouette.sprite = s;
            _silhouette.enabled = s != null;
            if (s == null) { _px = _pz; return; }

            // Height of the drawn craft after the tilt, from the sprite's own outline (tight sprites) or its rect.
            Fit(s, SilhouetteTilt, out Vector2 size, out Vector2 centre);
            // Fit inside SilH x MaxSilW (Wit 2026-12-18: wide modded silhouettes spilled off the page). If the width
            // limits it, the drawing gets shorter, so the craft-space scale (_pz) used for missile/gun positions follows.
            float k = Mathf.Min(SilH / size.y, MaxSilW / size.x);
            float drawnH = size.y * k;
            if (_zn > _zt) _pz = drawnH / (_zn - _zt);
            float silW = size.x * k;
            _px = _xw > 0.001f ? (silW / 2f) / _xw : _pz;
            PlaceSprite(_silhouette.rectTransform, s, SilhouetteTilt, k, centre, new Vector2(Page / 2f, SilTop + drawnH / 2f));
        }

        // Rotated bounding box of the sprite's opaque outline, in sprite units, relative to its pivot.
        private static void Fit(Sprite s, float tilt, out Vector2 size, out Vector2 centre)
        {
            Quaternion q = Quaternion.Euler(0f, 0f, tilt);
            Vector2[] v = s.vertices;
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            foreach (Vector2 p in v)
            {
                Vector3 r = q * p;
                minX = Mathf.Min(minX, r.x); maxX = Mathf.Max(maxX, r.x);
                minY = Mathf.Min(minY, r.y); maxY = Mathf.Max(maxY, r.y);
            }
            size = new Vector2(Mathf.Max(maxX - minX, 1e-4f), Mathf.Max(maxY - minY, 1e-4f));
            centre = new Vector2((minX + maxX) / 2f, (minY + maxY) / 2f);
        }

        // Puts the sprite so that its rotated outline centre lands on target (page px, y down), k = page px per sprite unit.
        private static void PlaceSprite(RectTransform rt, Sprite s, float tilt, float k, Vector2 centre, Vector2 target)
        {
            rt.anchorMin = rt.anchorMax = new Vector2(0f, 1f);
            Vector2 rectSize = s.rect.size / s.pixelsPerUnit;
            rt.pivot = new Vector2(s.pivot.x / s.rect.width, s.pivot.y / s.rect.height);
            rt.sizeDelta = rectSize * k;
            rt.localRotation = Quaternion.Euler(0f, 0f, tilt);
            // UI space: x right, y up. Target is y-down page space from the top-left corner.
            rt.anchoredPosition = new Vector2(target.x - centre.x * k, -target.y - centre.y * k);
        }

        // ------------------------------------------------------------------ refresh (4x per second)

        private void Refreshing()
        {
            // Health outline, vanilla gradient, two stacked Outlines for an even edge.
            Color hc = GameColors.StatusGradient.Evaluate(_craft.CurrentHealthPercentage);
            _silOutline[0].effectColor = _silOutline[1].effectColor = hc;
            _silOutline[0].effectDistance = new Vector2(4f, 4f);
            _silOutline[1].effectDistance = new Vector2(5.5f, 0f);

            UpdateTypes();
            UpdateIcons();
            UpdateGun();
            UpdateTable();
        }

        private void UpdateTypes()
        {
            foreach (SlotInfo s in _slots)
            {
                IMissile m = s.Slot != null ? s.Slot.LoadedMissile : null;
                if (m == null || s.TypeKey != null) continue;
                s.TypeKey = m.SaveKey;
                _typeMissile[m.SaveKey] = m;
            }

            // Vanilla group order first, then anything not grouped yet, in slot order.
            var order = new List<string>();
            SpacecraftGroup group = _craft.Group;
            if (group != null && group.WeaponGroups != null)
            {
                foreach (CraftWeaponGroup g in group.WeaponGroups)
                {
                    if (g == null || g.Category != CraftWeaponCategory.Missile || g.CurrentAmmoType == null) continue;
                    string key = g.CurrentAmmoType.SaveKey;
                    if (_typeMissile.ContainsKey(key) && !order.Contains(key)) order.Add(key);
                }
            }
            foreach (SlotInfo s in _slots)
                if (s.TypeKey != null && !order.Contains(s.TypeKey)) order.Add(s.TypeKey);

            if (!order.SequenceEqual(_types))
            {
                _types.Clear();
                _types.AddRange(order);
                _iconSignature = null;
            }
        }

        // Missile SaveKeys of the groups the pilot has ON, in key order 2..9 (RMB fires from the first usable one).
        internal static string[] EnabledMissileTypes()
        {
            if (_instance == null || _instance._craft == null) return new string[0];
            var list = new List<string>();
            for (int i = 0; i < _instance._types.Count && i < 8; i++)
                if (_instance.Selected(i + 2)) list.Add(_instance._types[i]);
            return list.ToArray();
        }

        private int KeyOf(string type) => _types.IndexOf(type) + 2;
        private bool Selected(int key) => !_deselected.Contains(key);

        private void UpdateIcons()
        {
            string sig = string.Join("|", _slots.Select(s => (s.Slot != null && s.Slot.LoadedMissile != null ? "1" : "0") + s.TypeKey))
                         + "#" + string.Join(",", _deselected) + "#" + string.Join(",", _types);
            if (sig == _iconSignature) return;
            _iconSignature = sig;

            foreach (GameObject go in _iconObjects) Destroy(go);
            _iconObjects.Clear();

            // Pass 1: what to draw where.
            var items = new List<IconItem>();
            foreach (SlotInfo s in _slots)
            {
                IMissile m = s.Slot != null ? s.Slot.LoadedMissile : null;
                if (m == null) continue; // fired: icon and number vanish
                Sprite icon = ((IStorable)m).Icon;
                // Wit 2026-12-18: own icon if the missile has one (legacy or not), else the vanilla stand-in by size.
                if (icon == null)
                {
                    icon = FallbackIcon(m.Size);
                    if (!_loggedFallbackUse)
                    {
                        _loggedFallbackUse = true;
                        Debug.Log($"[CraftPilot] Missile '{m.MunitionDisplayName}' (size {m.Size}, {m.GetType().Name}) has no icon; stand-in: {(icon != null ? icon.name : "NONE FOUND")}.");
                    }
                }
                if (icon == null) continue;

                float length = s.Length > 0f ? s.Length : FallbackLength(m.Size);
                Fit(icon, IconTilt, out Vector2 size, out Vector2 centre);
                // Wit 2026-12-18: never smaller than MinIconLength page px, so missiles on big craft stay readable.
                float k = Mathf.Max(length * _pz, MinIconLength) / size.y;
                items.Add(new IconItem
                {
                    Icon = icon, Key = KeyOf(s.TypeKey ?? m.SaveKey), K = k, Size = size, Centre = centre,
                    At = P(s.Local.x, s.Local.z), W = size.x * k, H = size.y * k,
                });
            }

            // Pass 2 (Wit 2026-12-18: internal bays put 6 slots almost on top of each other): slots in the same row
            // that are closer than an icon width are spread side by side, centred on where they really are.
            SpreadRows(items);

            // Pass 3: draw.
            foreach (IconItem it in items)
            {
                Image img = NewImage("Missile", _icons);
                img.sprite = it.Icon;
                img.color = Selected(it.Key) ? Color.white : Color.black;
                PlaceSprite(img.rectTransform, it.Icon, IconTilt, it.K, it.Centre, it.At);
                Outline o1 = img.gameObject.AddComponent<Outline>();
                o1.effectColor = GameColors.Green;
                o1.effectDistance = new Vector2(1.5f, 1.5f);
                Outline o2 = img.gameObject.AddComponent<Outline>();
                o2.effectColor = GameColors.Green;
                o2.effectDistance = new Vector2(2f, 0f);
                _iconObjects.Add(img.gameObject);

                TextMeshProUGUI label = NewText("Key", _icons, 14f, TextAlignmentOptions.Top);
                label.fontStyle = FontStyles.Bold;
                label.color = GameColors.Green;
                label.text = it.Key.ToString();
                SetTopLeft(label.rectTransform, it.At.x - 15f, it.At.y + it.H / 2f + 7f, 30f, 18f);
                _iconObjects.Add(label.gameObject);
            }
        }

        private sealed class IconItem
        {
            public Sprite Icon;
            public int Key;
            public float K, W, H;
            public Vector2 Size, Centre, At;
        }

        private const float IconGap = 6f;   // page px between spread icons
        private const float MinIconLength = 48f; // page px: smallest drawn missile length
        private const float RowBand = 12f;  // page px: slots within this height count as one row

        private static void SpreadRows(List<IconItem> items)
        {
            var rows = new List<List<IconItem>>();
            foreach (IconItem it in items.OrderBy(i => i.At.y))
            {
                List<IconItem> row = rows.Count > 0 ? rows[rows.Count - 1] : null;
                if (row != null && Mathf.Abs(row[0].At.y - it.At.y) <= RowBand) row.Add(it);
                else rows.Add(new List<IconItem> { it });
            }
            foreach (List<IconItem> row in rows)
            {
                if (row.Count < 2) continue;
                row.Sort((p, q) => p.At.x.CompareTo(q.At.x));
                float pitch = row.Max(i => i.W) + IconGap;
                bool crowded = false;
                for (int i = 1; i < row.Count; i++)
                    if (row[i].At.x - row[i - 1].At.x < pitch) { crowded = true; break; }
                if (!crowded) continue;
                float mid = row.Average(i => i.At.x);
                float y = row.Average(i => i.At.y);
                for (int i = 0; i < row.Count; i++)
                    row[i].At = new Vector2(mid + (i - (row.Count - 1) / 2f) * pitch, y);
            }
        }

        // Measured lengths (handoff section 15): size 1 ~0.26-0.40, size 2 0.60, size 3 0.94 game units.
        private static float FallbackLength(int size) => size >= 3 ? 0.94f : size == 2 ? 0.6f : 0.35f;

        private void UpdateGun()
        {
            uint have = 0, max = 0;
            bool any = false, authorized = false;
            IReadOnlyList<ICraftWeapon> weapons = _craft.Weapons;
            if (weapons != null)
            {
                foreach (ICraftWeapon w in weapons)
                {
                    if (w == null || w.Category != CraftWeaponCategory.Gun) continue;
                    any = true;
                    have += w.AmmoAvailable;
                    max += w.MaxAmmo;
                    authorized |= w.Authorized;
                }
            }
            _gun.gameObject.SetActive(any && _gun.sprite != null);
            _gunKey.gameObject.SetActive(any);
            _gunCount.gameObject.SetActive(any);
            if (_ammo != null) _ammo.gameObject.SetActive(any);
            if (!any) return;

            Vector2 at = P(0f, _gunZ);
            float bx = at.x - 15f;
            float by = Mathf.Min(Mathf.Max(4f, at.y - 30f), SilTop - 34f);
            SetTopLeft(_gun.rectTransform, bx, by, 30f, 30f);
            _gun.color = CraftPilotClient.GunsArmed ? GameColors.Green : GameColors.Gray; // armed by key 1; vanilla on/off colours

            _gunKey.color = GameColors.Green;
            SetTopLeft(_gunKey.rectTransform, bx - 28f, by + 6f, 20f, 18f);

            float pct = max > 0 ? (float)have / max : 0f;
            Color ammoColor = pct > 0.33f ? GameColors.ColorName.White.GetColor()
                : pct > 0.2f ? GameColors.ColorName.Yellow.GetColor() : GameColors.ColorName.Red.GetColor();
            float countX = bx + 38f;
            if (_ammo != null)
            {
                float w = _ammoSize.x, h = _ammoSize.y;
                float scale = 80f / w;
                _ammo.localScale = Vector3.one * scale;
                _ammo.anchoredPosition = new Vector2(bx + 38f, -(by + 15f - h * scale / 2f));
                if (_ammoFill != null) { _ammoFill.fillAmount = pct; _ammoFill.color = ammoColor; }
                if (_ammoEmpty != null) _ammoEmpty.gameObject.SetActive(have == 0);
                countX = bx + 38f + 80f + 6f;
            }
            _gunCount.color = ammoColor;
            _gunCount.text = have.ToString();
            SetTopLeft(_gunCount.rectTransform, countX, by + 6f, 80f, 18f);
        }

        private void UpdateTable()
        {
            // Next to fire (until the launch keys exist): first selected group with a missile left.
            int next = -1;
            foreach (string t in _types)
            {
                int key = KeyOf(t);
                if (Selected(key) && Loaded(t) > 0) { next = key; break; }
            }

            for (int i = 0; i < _rows.Count; i++)
            {
                Row r = _rows[i];
                bool show = i < _types.Count;
                r.Rt.gameObject.SetActive(show);
                if (!show) continue;

                string type = _types[i];
                int key = KeyOf(type);
                _typeMissile.TryGetValue(type, out IMissile m);
                int left = Loaded(type), total = _slots.Count(s => s.TypeKey == type);
                bool sel = Selected(key);
                bool usable = sel && left > 0;
                Color col = usable ? Color.white : Dim;

                r.Highlight.enabled = key == next;
                r.Key.color = GameColors.Green;
                r.Key.text = key.ToString();
                r.Name.color = col;
                r.Name.text = Designation(m);
                r.Count.color = col;
                r.Count.text = left + "/" + total;
                // GetWeaponSummary returns $TOKENs; vanilla text components localize them, our cloned text doesn't.
                string summary = m != null ? LocalizationCore.Localize(m.GetWeaponSummary() ?? "") : "";
                r.Summary.color = col;
                r.Summary.text = usable ? summary : ColorTags.Replace(summary ?? "", "");
                r.Range.color = col;
                r.Range.text = m != null ? FormatMetres(m.MaxRange * 10f) + " m" : "";
                r.Speed.color = col;
                r.Speed.text = m != null ? Mathf.RoundToInt(m.FlightSpeed * 10f) + " m/s" : "";
            }
        }

        private int Loaded(string type) => _slots.Count(s => s.TypeKey == type && s.Slot != null && s.Slot.LoadedMissile != null);

        // Wit 2026-12-18: a missile without an icon borrows a vanilla one by size: 1 = SGM-1, 2 = SGM-2, 3 = SGT-3.
        // Found once in Bundles.BundleManager.Instance.AllMunitions (verified) by the designation before the first
        // space... see FallbackIcon. Cached, misses included.
        private static readonly Dictionary<int, Sprite> _fallbackIcons = new Dictionary<int, Sprite>();
        private static bool _loggedFallbackUse;

        private static Sprite FallbackIcon(int size)
        {
            if (_fallbackIcons.TryGetValue(size, out Sprite cached)) return cached;
            string want = size >= 3 ? "SGT-3" : size == 2 ? "SGM-2" : "SGM-1";
            Sprite found = null, sameSizeStock = null;
            var seen = new List<string>();
            try
            {
                // SGM/SGT are modular missiles: their icons live on the missile BODIES
                // (BundleManager.AllMissileBodies, verified 2026-12-18), not in AllMunitions (legacy prefabs only;
                // the first lookup found no SGM there). Bodies first, then all munitions.
                var candidates = new List<IMunition>();
                foreach (Munitions.ModularMissiles.ModularMissile body in Bundles.BundleManager.Instance.AllMissileBodies)
                    if (body != null) candidates.Add(body);
                foreach (IMunition mun in Bundles.BundleManager.Instance.AllMunitions)
                    if (mun is IMissile) candidates.Add(mun);

                foreach (IMunition mun in candidates)
                {
                    string key = mun.SaveKey ?? "";
                    seen.Add(key);
                    Sprite icon = ((IStorable)mun).Icon;
                    if (icon == null) continue;
                    int slash = key.LastIndexOf('/');
                    string shown = LocalizationCore.Localize(mun.MunitionDisplayName ?? "");
                    string file = slash >= 0 ? key.Substring(slash + 1) : key;
                    if (shown.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0
                        || file.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        found = icon;
                        break;
                    }
                    if (sameSizeStock == null && key.StartsWith("Stock/") && mun is IMissile im && im.Size == size)
                        sameSizeStock = icon;
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[CraftPilot] Fallback missile icon lookup failed: " + e.Message);
            }
            if (found == null)
            {
                found = sameSizeStock; // any stock missile icon of that size beats nothing
                Debug.LogWarning($"[CraftPilot] No vanilla {want} icon by name for size {size}; using {(found != null ? found.name : "NONE")}. Keys seen: {string.Join(", ", seen)}");
            }
            _fallbackIcons[size] = found;
            return found;
        }

        private static string FirstWord(string n)
        {
            if (string.IsNullOrEmpty(n)) return "";
            n = n.Trim();
            int sp = n.IndexOf(' ');
            return sp > 0 ? n.Substring(0, sp) : n;
        }

        private static string Designation(IMissile m)
        {
            // MunitionDisplayName can be a $AMMONAME_.. token (seen 2026-12-18 on a legacy missile): localize first.
            string n = m != null ? LocalizationCore.Localize(m.MunitionDisplayName ?? "") : null;
            // Missiles with an empty _munitionName (e.g. ASM-29 Iltion, Wit 2026-12-18) give an unresolvable token:
            // fall back to the prefab's object name.
            if ((string.IsNullOrEmpty(n) || n.Contains("MISSING TOKEN") || n.StartsWith("$")) && m is Component c && c != null)
                n = c.gameObject.name.Replace("(Clone)", "").Trim();
            if (string.IsNullOrEmpty(n)) return "?";
            int sp = n.IndexOf(' ');
            return sp > 0 ? n.Substring(0, sp) : n;
        }

        private static string FormatMetres(float m)
        {
            // "6 150" like the mock: thousands separated by a space.
            return Mathf.RoundToInt(m).ToString("#,0", System.Globalization.CultureInfo.InvariantCulture).Replace(',', ' ');
        }

        // ------------------------------------------------------------------ UI helpers

        private static RectTransform NewRect(string name, RectTransform parent)
        {
            var go = new GameObject(name, typeof(RectTransform));
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            return rt;
        }

        private static RectTransform TopLeftRect(string name, RectTransform parent, float x, float y, float w, float h)
        {
            RectTransform rt = NewRect(name, parent);
            SetTopLeft(rt, x, y, w, h);
            return rt;
        }

        private static void SetTopLeft(RectTransform rt, float x, float y, float w, float h)
        {
            rt.anchorMin = rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.localRotation = Quaternion.identity;
            rt.sizeDelta = new Vector2(w, h);
            rt.anchoredPosition = new Vector2(x, -y);
        }

        private static void Stretch(RectTransform rt)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = rt.offsetMax = Vector2.zero;
        }

        private static Image NewImage(string name, RectTransform parent)
        {
            RectTransform rt = NewRect(name, parent);
            Image img = rt.gameObject.AddComponent<Image>();
            img.raycastTarget = false;
            return img;
        }

        private static TextMeshProUGUI NewText(string name, RectTransform parent, float size, TextAlignmentOptions align)
        {
            RectTransform rt = NewRect(name, parent);
            TextMeshProUGUI t = rt.gameObject.AddComponent<TextMeshProUGUI>();
            if (_textTemplate != null)
            {
                t.font = _textTemplate.font;
                t.fontSharedMaterial = _textTemplate.fontSharedMaterial;
            }
            t.fontSize = size;
            t.alignment = align;
            t.enableWordWrapping = false;
            t.richText = true;
            t.raycastTarget = false;
            return t;
        }

        private static Image FindImage(Transform root, string path)
        {
            Transform t = path.Length == 0 ? root : root.Find(path);
            return t != null ? t.GetComponent<Image>() : null;
        }
    }
}
