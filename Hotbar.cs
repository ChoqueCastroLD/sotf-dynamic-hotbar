using HarmonyLib;
using RedLoader;
using Sons.Items.Core;
using SonsSdk;
using TheForest.Items.Inventory;
using TheForest.Utils;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace DynamicHotbar;

// The mouse wheel walks through the number key items, and a hotbar fades in while it does.
// Switching goes through the game's own hotkey call, so it behaves exactly like pressing the number.
static class Hotbar
{
    // Keys 1..9 then 0, as on the keyboard; the game stores key N at index N.
    static readonly int[] Order = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 0 };

    // Held items that use the wheel themselves (map zoom, tuning, reading), so it stays theirs.
    static readonly HashSet<int> WheelItems = new() { 529, 657, 412, 341, 637, 590, 486, 552, 589, 693 };

    const float Hold = 1.5f, FadeIn = 0.07f, FadeOut = 0.3f, Settle = 0.08f;
    const float Size = 64, Gap = 6, Pad = 8;

    static GameObject _root;
    static CanvasGroup _group;
    static RectTransform _bar, _back;
    static TextMeshProUGUI _name;
    static RectTransform _nameBack;
    static string _nameShown = "";
    static readonly Slot[] Slots = new Slot[10];
    static float _alpha, _shownAt = -99, _pendingAt;
    static int _pending = -1, _sel = -1, _calling, _heldAtPick;
    static float _pickedAt;
    static string _layout = "";
    static readonly HashSet<string> Seen = new();
    static LemonAction _tick;

    class Slot
    {
        public RectTransform Rt;
        public Image Back, Rim;
        public RawImage Icon;
        public TextMeshProUGUI Key, Count;
        public float Scale = 1;
    }

    public static void Boot()
    {
        new HarmonyLib.Harmony("DynamicHotbar").PatchAll(typeof(Hotbar).Assembly);
        GlobalEvents.OnUpdate.Subscribe(_tick = () => Safe(Tick));
        SdkEvents.OnSonsSceneInitialized.Subscribe(_ => Safe(Hide));
    }

    static void Safe(Action a)
    {
        try { a(); }
        catch (Exception e) { if (Seen.Add(e.Message)) RLog.Error("[DynamicHotbar] " + e); }
    }

    static HotkeySaveData Data => ItemHotkeyController._instance ? ItemHotkeyController._instance._hotkeySaveData : null;

    static int Right(HotkeySaveData d, int i) => d.RightHandItemIds != null && i < d.RightHandItemIds.Count ? d.RightHandItemIds[i] : -1;
    static int Left(HotkeySaveData d, int i) => d.LeftHandItemIds != null && i < d.LeftHandItemIds.Count ? d.LeftHandItemIds[i] : -1;

    static int Held => LocalPlayer.Inventory?.RightHandItem?._itemID ?? -1;

    static void Tick()
    {
        var inv = LocalPlayer.Inventory;
        if (!inv) { if (_alpha > 0) Hide(); return; }
        var wheel = Mouse.current?.scroll.ReadValue().y ?? 0;
        if (wheel != 0 && CanWheel(inv)) Step(wheel < 0 ? 1 : -1);
        if (_pending >= 0 && Time.unscaledTime >= _pendingAt) Commit();
        if (_quickStart >= 0) QuickHands();
        if (_alpha > 0 || Time.unscaledTime - _shownAt < Hold) Animate(inv);
    }

    // The wheel is ours only in plain first person play, with nothing in hand that scrolls on its own.
    static bool CanWheel(PlayerInventory inv)
    {
        if (inv.CurrentView != PlayerInventory.PlayerViews.World || Cursor.visible) return false;
        if (!LocalPlayer.IsInWorld || LocalPlayer.IsInMidAction || LocalPlayer.IsConstructing || LocalPlayer.IsGliding || LocalPlayer.IsInGolfCart) return false;
        if (WheelItems.Contains(Held) || OtherModHasWheel()) return false;
        return Data != null;
    }

    // The Drones controller flies with the mouse; while a drone is being piloted, leave the wheel alone.
    static System.Reflection.FieldInfo _dronePilot;
    static bool _droneSearched;
    static bool OtherModHasWheel()
    {
        if (!_droneSearched)
        {
            _droneSearched = true;
            _dronePilot = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Drones")?.GetType("Drones.Pilot")
                ?.GetField("Fpv", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        }
        return _dronePilot?.GetValue(null) != null;
    }

    static List<int> Usable(HotkeySaveData d, PlayerInventory inv)
    {
        var list = new List<int>(10);
        foreach (var i in Order)
        {
            var id = Right(d, i);
            if (id > 0 && (id == Held || inv.AmountOf(id, false, false) > 0)) list.Add(i);
        }
        return list;
    }

    static int CurrentSlot(HotkeySaveData d)
    {
        var held = Held;
        if (held <= 0) return -1;
        foreach (var i in Order) if (Right(d, i) == held) return i;
        return -1;
    }

    static void Step(int dir)
    {
        var d = Data;
        var slots = Usable(d, LocalPlayer.Inventory);
        if (slots.Count == 0) { Show(-1); return; }
        var from = _pending >= 0 ? _pending : CurrentSlot(d);
        var at = slots.IndexOf(from);
        var next = at < 0 ? (dir > 0 ? slots[0] : slots[^1]) : slots[(at + dir + slots.Count) % slots.Count];
        if (slots.Count == 1 && Right(d, next) == Held) { Show(next); return; }
        _pending = next;
        _pendingAt = Time.unscaledTime + Settle;
        Show(next);
    }

    // Quick scrolling only moves the highlight; the item comes out once the wheel rests for a moment.
    static void Commit()
    {
        var i = _pending;
        _pending = -1;
        var d = Data;
        if (d == null || Right(d, i) == Held) return;
        _calling++;
        try { ItemHotkeyController._instance.TriggerItemHotkey(i); }
        finally { _calling--; }
        StartQuick();
    }

    // Quick hands: the arms put one item away and draw the next at double speed, then back to normal.
    const float QuickSpeed = 2f, QuickMax = 1.2f, QuickTail = 0.25f;
    static float _quickStart = -1, _quickChanged = -1;
    static int _quickFrom;
    static Animator _quickAnim;

    static void StartQuick()
    {
        var an = LocalPlayer.Animator;
        if (!an) return;
        if (_quickStart < 0)
        {
            if (an.speed != 1) return;
            an.speed = QuickSpeed;
        }
        _quickAnim = an;
        _quickFrom = Held;
        _quickStart = Time.unscaledTime;
        _quickChanged = -1;
    }

    static void QuickHands(bool stop = false)
    {
        var now = Time.unscaledTime;
        if (_quickChanged < 0 && Held != _quickFrom) _quickChanged = now;
        if (!stop && now - _quickStart < QuickMax && (_quickChanged < 0 || now - _quickChanged < QuickTail)) return;
        _quickStart = -1;
        if (_quickAnim && _quickAnim.speed == QuickSpeed) _quickAnim.speed = 1;
        _quickAnim = null;
    }

    // Number keys show the bar too.
    [HarmonyPatch(typeof(ItemHotkeyController), nameof(ItemHotkeyController.TriggerItemHotkey), typeof(int))]
    static class KeyPressed
    {
        static void Postfix(int index)
        {
            if (_calling > 0) return;
            Safe(() =>
            {
                _pending = -1;
                Show(index);
                var r = Data != null ? Right(Data, index) : -1;
                if (r > 0 && r != _heldAtPick) StartQuick();
            });
        }
    }

    static void Show(int sel)
    {
        if (!_root) Build();
        _sel = sel;
        _shownAt = _pickedAt = Time.unscaledTime;
        _heldAtPick = Held;
    }

    static void Hide()
    {
        if (_quickStart >= 0) QuickHands(true);
        _alpha = 0;
        _shownAt = -99;
        _pending = -1;
        if (_root) _root.SetActive(false);
    }

    static void Animate(PlayerInventory inv)
    {
        var d = Data;
        if (d == null || inv.CurrentView != PlayerInventory.PlayerViews.World || Cursor.visible) { Hide(); return; }
        var since = Time.unscaledTime - _shownAt;
        var target = since < Hold ? 1f : 0f;
        _alpha = Mathf.MoveTowards(_alpha, target, Time.unscaledDeltaTime / (target > _alpha ? FadeIn : FadeOut));
        if (!_root) return;
        if (_alpha <= 0) { _root.SetActive(false); return; }
        if (!_root.activeSelf) _root.SetActive(true);
        _group.alpha = _alpha;

        // The picked slot stays lit while its item comes out; after that the highlight follows what is really in hand.
        if (_pending < 0 && (Held != _heldAtPick || Time.unscaledTime - _pickedAt > 1.5f)) _sel = CurrentSlot(d);
        Layout(d, inv);
        var dt = Time.unscaledDeltaTime;
        foreach (var i in Order)
        {
            var s = Slots[i];
            if (!s.Rt.gameObject.activeSelf) continue;
            var on = i == _sel;
            s.Scale = Mathf.Lerp(s.Scale, on ? 1.12f : 1f, 1 - Mathf.Exp(-dt * 22));
            s.Rt.localScale = Vector3.one * s.Scale;
            s.Rim.color = on ? new Color(1, 0.93f, 0.78f, 0.95f) : new Color(1, 1, 1, 0.08f);
            s.Back.color = on ? new Color(0.2f, 0.18f, 0.15f, 0.9f) : new Color(0.06f, 0.06f, 0.06f, 0.72f);
            var r = Right(d, i);
            var have = r > 0 ? r == Held || inv.AmountOf(r, false, false) > 0 : Left(d, i) > 0;
            s.Icon.color = have ? Color.white : new Color(1, 1, 1, 0.25f);
            var count = r > 0 ? inv.AmountOf(r, true, false) : 0;
            s.Count.text = count > 1 ? count.ToString() : "";
            s.Key.color = on ? new Color(1, 0.9f, 0.7f, 1) : new Color(1, 1, 1, 0.6f);
        }
        var selId = _sel >= 0 ? Right(d, _sel) : -1;
        var title = selId > 0 ? ItemDatabaseManager.ItemById(selId)?._uiData?.GetTitleLocalized() ?? "" : "";
        if (title != _nameShown)
        {
            _nameShown = title;
            _name.text = title;
            _nameBack.gameObject.SetActive(title.Length > 0);
            _nameBack.sizeDelta = new Vector2(_name.GetPreferredValues(title).x + 30, 34);
        }
    }

    // Only the keys that hold something get a slot, in keyboard order.
    static void Layout(HotkeySaveData d, PlayerInventory inv)
    {
        var key = "";
        foreach (var i in Order) key += Right(d, i) + "," + Left(d, i) + ";";
        if (key == _layout) return;
        _layout = key;
        var shown = Order.Where(i => Right(d, i) > 0 || Left(d, i) > 0).ToList();
        var width = shown.Count * Size + Math.Max(0, shown.Count - 1) * Gap;
        _back.sizeDelta = new Vector2(width + Pad * 2, Size + Pad * 2);
        _back.gameObject.SetActive(shown.Count > 0);
        foreach (var i in Order) Slots[i].Rt.gameObject.SetActive(false);
        for (var n = 0; n < shown.Count; n++)
        {
            var i = shown[n];
            var s = Slots[i];
            s.Rt.gameObject.SetActive(true);
            s.Rt.anchoredPosition = new Vector2(-width / 2 + Size / 2 + n * (Size + Gap), 0);
            var id = Right(d, i) > 0 ? Right(d, i) : Left(d, i);
            SetIcon(s.Icon, id);
        }
    }

    // The game's own white item icons: they read best at this size and match the rest of the HUD.
    static void SetIcon(RawImage img, int id)
    {
        img.texture = ItemDatabaseManager.ItemById(id)?._uiData?._icon;
        img.enabled = img.texture;
    }

    static TMP_FontAsset _font;
    static TMP_FontAsset Font => _font ??= GameResources.GetFont("RobotoCondensed-Regular SDF") ?? GameResources.GetFont("Roboto-Regular SDF") ?? TMP_Settings.defaultFontAsset;

    static void Build()
    {
        _root = new GameObject("DynamicHotbar");
        Object.DontDestroyOnLoad(_root);
        var canvas = _root.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 25;
        var scaler = _root.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920, 1080);
        scaler.matchWidthOrHeight = 1;
        _group = _root.AddComponent<CanvasGroup>();
        _group.interactable = false;
        _group.blocksRaycasts = false;
        _group.alpha = 0;

        var round = Rounded(32, 9, false);
        var rim = Rounded(32, 9, true);
        _bar = Rect("Bar", _root.transform, new Vector2(0.5f, 0), new Vector2(0, 30 + Pad + Size / 2), Vector2.zero);
        _bar.pivot = new Vector2(0.5f, 0.5f);
        _back = Rect("Back", _bar, new Vector2(0.5f, 0.5f), Vector2.zero, Vector2.zero);
        var back = _back.gameObject.AddComponent<Image>();
        back.sprite = Rounded(48, 14, false);
        back.type = Image.Type.Sliced;
        back.color = new Color(0, 0, 0, 0.35f);
        back.raycastTarget = false;
        foreach (var i in Order)
        {
            var s = new Slot { Rt = Rect("Slot" + i, _bar, new Vector2(0.5f, 0.5f), Vector2.zero, new Vector2(Size, Size)) };
            s.Back = Img(s.Rt, round);
            s.Rim = Img(s.Rt, rim);
            s.Icon = Rect("Icon", s.Rt, new Vector2(0.5f, 0.5f), Vector2.zero, new Vector2(Size - 8, Size - 8)).gameObject.AddComponent<RawImage>();
            s.Icon.raycastTarget = false;
            s.Key = Text("Key", s.Rt, new Vector2(0, 1), new Vector2(6, -3), 15, TextAlignmentOptions.TopLeft);
            s.Key.text = i.ToString();
            s.Count = Text("Count", s.Rt, new Vector2(1, 0), new Vector2(-6, 3), 16, TextAlignmentOptions.BottomRight);
            Slots[i] = s;
        }
        _nameBack = Rect("NameBack", _bar, new Vector2(0.5f, 0.5f), new Vector2(0, Size / 2 + Pad + 24), new Vector2(100, 34));
        var nb = _nameBack.gameObject.AddComponent<Image>();
        nb.sprite = back.sprite;
        nb.type = Image.Type.Sliced;
        nb.color = new Color(0, 0, 0, 0.4f);
        nb.raycastTarget = false;
        _name = Text("Name", _bar, new Vector2(0.5f, 0.5f), new Vector2(0, Size / 2 + Pad + 24), 25, TextAlignmentOptions.Center);
        _name.outlineWidth = 0.22f;
        _root.SetActive(false);
    }

    static RectTransform Rect(string name, Transform parent, Vector2 anchor, Vector2 pos, Vector2 size)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        var rt = go.AddComponent<RectTransform>();
        rt.anchorMin = rt.anchorMax = rt.pivot = anchor;
        rt.anchoredPosition = pos;
        rt.sizeDelta = size;
        return rt;
    }

    static Image Img(RectTransform parent, Sprite sprite)
    {
        var rt = Rect("Img", parent, new Vector2(0.5f, 0.5f), Vector2.zero, Vector2.zero);
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        var img = rt.gameObject.AddComponent<Image>();
        img.sprite = sprite;
        img.type = Image.Type.Sliced;
        img.raycastTarget = false;
        return img;
    }

    static TextMeshProUGUI Text(string name, Transform parent, Vector2 anchor, Vector2 pos, float size, TextAlignmentOptions align)
    {
        var t = Rect(name, parent, anchor, pos, new Vector2(500, size * 1.3f)).gameObject.AddComponent<TextMeshProUGUI>();
        t.rectTransform.pivot = anchor;
        t.font = Font;
        t.fontSize = size;
        t.alignment = align;
        t.color = Color.white;
        t.enableWordWrapping = false;
        t.raycastTarget = false;
        t.outlineWidth = 0.15f;
        t.outlineColor = new Color32(0, 0, 0, 170);
        return t;
    }

    // A rounded square (or just its edge), nine-sliced so it scales cleanly.
    static Sprite Rounded(int size, int radius, bool edge)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
        var px = new Color32[size * size];
        float h = size / 2f;
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var q = new Vector2(Mathf.Max(Mathf.Abs(x + 0.5f - h) - (h - radius), 0), Mathf.Max(Mathf.Abs(y + 0.5f - h) - (h - radius), 0));
            var dist = q.magnitude - radius;
            var a = edge ? Mathf.Clamp01(1.6f - Mathf.Abs(dist + 1.6f)) : Mathf.Clamp01(0.5f - dist);
            px[y * size + x] = new Color32(255, 255, 255, (byte)(a * 255));
        }
        tex.SetPixels32(px);
        tex.Apply(false, true);
        var b = radius + 2;
        return Sprite.Create(tex, new UnityEngine.Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100, 0, SpriteMeshType.FullRect, new Vector4(b, b, b, b));
    }
}
