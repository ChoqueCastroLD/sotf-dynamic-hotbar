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
using GameInput = Sons.Input.InputSystem;
using Object = UnityEngine.Object;
using Types = Sons.Items.Core.Types;

namespace DynamicHotbar;

// The mouse wheel walks through the number key items, and a hotbar fades in while it does.
// Switching goes through the game's own hotkey call, so it behaves exactly like pressing the number.
static class Hotbar
{
    // Keys 1..9 then 0, as on the keyboard; the game stores key N at index N.
    static readonly int[] Order = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 0 };

    // Held items that use the wheel themselves (map zoom, tuning, reading), so it stays theirs.
    static readonly HashSet<int> WheelItems = new() { 529, 657, 412, 341, 637, 590, 486, 552, 589, 693 };

    const float Hold = 1.5f, FadeIn = 0.07f, FadeOut = 0.3f, Settle = 0.16f;
    const float Size = 64, Gap = 6, Pad = 8;
    // How long the picked slot stays lit while its item is on the way to the hand.
    const float PickTimeout = 1.5f;
    // The bar's counts and icons are refreshed on show, on inventory events, and at most this often otherwise.
    const float RefreshEvery = 0.2f;

    static GameObject _root;
    static CanvasGroup _group;
    static RectTransform _bar, _back;
    static TextMeshProUGUI _name;
    static RectTransform _nameBack;
    static int _nameId = int.MinValue;
    static readonly Slot[] Slots = new Slot[10];
    static float _alpha, _shownAt = -99, _pendingAt;
    static int _pending = -1, _sel = -1, _calling, _heldAtPick, _target = -1;
    static float _pickedAt;
    // Cached hotkey ids (right, left per key) the slots were laid out for, plus per-slot state from the last refresh.
    static readonly int[] _ids = new int[20], _seenIds = new int[20];
    static bool _laidOut, _dirty = true;
    static float _refreshedAt = -99;
    static readonly bool[] _have = new bool[10];
    static readonly HashSet<string> Seen = new();
    static LemonAction _tick;

    class Slot
    {
        public RectTransform Rt;
        public Image Back, Rim;
        public RawImage Icon;
        public TextMeshProUGUI Key, Count;
        public float Scale = 1;
        public int CountShown = -1;
    }

    public static void Boot()
    {
        new HarmonyLib.Harmony("DynamicHotbar").PatchAll(typeof(Hotbar).Assembly);
        GlobalEvents.OnUpdate.Subscribe(_tick = () => Safe(Tick));
        SdkEvents.OnSonsSceneInitialized.Subscribe(_ => Safe(() => { Hide(); _modsSearched = false; }));
    }

    static void Safe(Action a)
    {
        try { a(); }
        catch (Exception e) { if (Seen.Add(e.Message)) RLog.Error("[DynamicHotbar] " + e); }
    }

    static HotkeySaveData Data => ItemHotkeyController._instance ? ItemHotkeyController._instance._hotkeySaveData : null;

    static int Right(HotkeySaveData d, int i) => d.RightHandItemIds != null && i < d.RightHandItemIds.Count ? d.RightHandItemIds[i] : -1;
    static int Left(HotkeySaveData d, int i) => d.LeftHandItemIds != null && i < d.LeftHandItemIds.Count ? d.LeftHandItemIds[i] : -1;

    public static bool Trace;
    static void T(string m) { if (Trace) RLog.Msg("[DynamicHotbar] " + m); }

    static int Held => LocalPlayer.Inventory?.RightHandItem?._itemID ?? -1;

    static void Tick()
    {
        var inv = LocalPlayer.Inventory;
        if (!inv) { if (_alpha > 0) Hide(); _scroll = 0; return; }
        Hook(inv);
        var wheel = Mouse.current?.scroll.ReadValue().y ?? 0;
        if (wheel != 0)
        {
            if (CanWheel(inv)) Scroll(wheel);
            else { _scroll = 0; T("wheel refused held=" + Held); }
        }
        if (_pending >= 0 && Time.unscaledTime >= _pendingAt)
        {
            // Mid swing, mid draw, mid swap or lighting a torch: the highlight already moved; the item follows once the
            // hands are free and the game lets the right hand take it.
            if (!Ready(inv, Right(Data, _pending)) && Time.unscaledTime - _pendingAt < 1.5f) { }
            else Commit();
        }
        if (_quickArmed >= 0 || _quickStart >= 0) QuickHands(inv);
        if (_alpha > 0 || Time.unscaledTime - _shownAt < Hold) Animate(inv);
    }

    // Inventory events mark the bar's counts stale, so nothing is recounted while nothing changes.
    static PlayerInventory _hooked;

    static void Hook(PlayerInventory inv)
    {
        if (_hooked && _hooked.Pointer == inv.Pointer) return;
        _hooked = inv;
        _dirty = true;
        var dirty = (UnityEngine.Events.UnityAction<Sons.Inventory.ItemInstance, int>)((_, _) => _dirty = true);
        inv.OnItemAddedEvent.AddListener(dirty);
        inv.OnItemRemovedEvent.AddListener(dirty);
        inv.OnItemEquippedEvent.AddListener(dirty);
        inv.OnItemUnequippedEvent.AddListener(dirty);
    }

    // Smooth-scroll mice and touchpads send many small deltas: they add up, and one slot moves per full notch.
    // This Input System reports 120 per notch on Windows; newer ones normalise to 1. A delta of 20+ proves raw units.
    static float _scroll, _scrollAt;
    static bool _rawScroll;

    static void Scroll(float y)
    {
        var now = Time.unscaledTime;
        if (Mathf.Abs(y) >= 20) _rawScroll = true;
        if (now - _scrollAt > 0.4f || Mathf.Sign(y) != Mathf.Sign(_scroll)) _scroll = 0;
        _scrollAt = now;
        _scroll += y;
        var notch = _rawScroll ? 120f : 1f;
        while (Mathf.Abs(_scroll) >= notch * 0.95f)
        {
            var up = _scroll > 0;
            _scroll -= up ? notch : -notch;
            Step(up ? -1 : 1);
        }
        if (Mathf.Abs(_scroll) < notch * 0.05f) _scroll = 0;
    }

    // The wheel is ours only in plain first person play, with nothing in hand that scrolls on its own.
    // (Not LocalPlayer.IsConstructing: it is true whenever a stick, log or stone is in hand. Real building is caught by
    // the Construction and StructureCrafting input states.)
    static bool CanWheel(PlayerInventory inv)
    {
        if (inv.CurrentView != PlayerInventory.PlayerViews.World || Cursor.visible) return false;
        if (!LocalPlayer.IsInWorld || LocalPlayer.IsGliding || LocalPlayer.IsInGolfCart) return false;
        if (!GameAllowsHotkeys() || InWaterOrClimbing()) return false;
        if (WheelItems.Contains(Held) || OtherModHasWheel()) return false;
        return Data != null;
    }

    // Any input state that takes the keys or the wheel (chat, console, typing, radial menu, grab bag, building,
    // blueprint placement, cutscenes, vehicles, dialogs, game over) means the wheel isn't ours.
    static readonly InputState[] Blocking =
    {
        InputState.Locked, InputState.Menu, InputState.Inventory, InputState.Chat, InputState.Book, InputState.RadialWorld,
        InputState.GrabBag, InputState.Console, InputState.TextInput, InputState.Construction, InputState.StructureCrafting,
        InputState.GameOver, InputState.FirstDeath, InputState.InputBinding, InputState.ModalDialog, InputState.Cutscene,
        InputState.Vehicle, InputState.FreeCamera,
    };

    static bool GameAllowsHotkeys()
    {
        foreach (var s in Blocking) if (GameInput.GetState(s)) return false;
        if (Sons.Gui.PauseMenu.IsActive) return false;
        // The game's own number key action: when it is switched off, the number keys don't work, so neither does the wheel.
        var hotkey = GameInput.InputMapping?.ItemHotkey.Hotkey1;
        return hotkey == null || hotkey.enabled;
    }

    static bool Ready(PlayerInventory inv, int id) => HandsFree(inv) && inv.CanEquipItemInRightHand(id);

    static bool HandsFree(PlayerInventory inv) => !LocalPlayer.IsInMidAction && inv._currentEquipState == PlayerInventory.HandEquipState.Idle;

    static bool InWaterOrClimbing()
    {
        if (LocalPlayer.IsUnderwater) return true;
        var ac = LocalPlayer.AnimControl;
        return ac && (ac._isSwimming || ac.onRope || ac.cliffClimb);
    }

    // Other mods that own the mouse or the hands: Drones (piloting), Wingsuit (flying), Joyride (in a seat).
    // Looked up once per scene through reflection or AppDomain data, so there is no hard reference to any of them.
    static Func<bool> _drones, _wingsuit, _joyride;
    static bool _modsSearched;

    static bool OtherModHasWheel()
    {
        if (!_modsSearched)
        {
            _modsSearched = true;
            _drones = StaticFlag("Drones", "Drones.Pilot", "Fpv");
            _joyride = StaticFlag("Joyride", "Joyride.Rider", "Seated");
            _wingsuit = AppDomain.CurrentDomain.GetData("wingsuit.api") is Dictionary<string, object> api && api.TryGetValue("Flying", out var f) ? f as Func<bool> : null;
        }
        return Ask(_drones) || Ask(_wingsuit) || Ask(_joyride);
    }

    static bool Ask(Func<bool> f)
    {
        if (f == null) return false;
        try { return f(); }
        catch { return false; }
    }

    // A public static field or property of another mod: a bool is read as is, anything else counts when it isn't null.
    static Func<bool> StaticFlag(string assembly, string type, string member)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static;
        var t = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == assembly)?.GetType(type);
        if (t == null) return null;
        Func<object> get = t.GetField(member, flags) is { } fi ? () => fi.GetValue(null)
            : t.GetProperty(member, flags) is { } pi ? () => pi.GetValue(null) : null;
        if (get == null) return null;
        return () => get() is bool b ? b : get() != null;
    }

    // Only items the right hand can hold: a consumable on a number key would be eaten by the wheel.
    static readonly Dictionary<int, bool> HandItems = new();

    static bool IsHandItem(PlayerInventory inv, int id) => Wieldable(id) && inv.CanEquipItemInRightHand(id);

    // The item itself (not the hands right now): the bar lists these even while the hands are busy for a moment.
    static bool Wieldable(int id)
    {
        if (id <= 0) return false;
        if (!HandItems.TryGetValue(id, out var ok))
        {
            var data = ItemDatabaseManager.ItemById(id);
            var click = data?._uiData?._leftClick ?? ItemUiData.LeftClickCommands.none;
            ok = data != null && click is not (ItemUiData.LeftClickCommands.eat or ItemUiData.LeftClickCommands.drink or ItemUiData.LeftClickCommands.take)
                && !(data._type.HasFlag(Types.Edible) && !data._type.HasFlag(Types.Equippable));
            HandItems[id] = ok;
        }
        return ok;
    }

    static List<int> Usable(HotkeySaveData d, PlayerInventory inv)
    {
        var list = new List<int>(10);
        foreach (var i in Order)
        {
            var id = Right(d, i);
            if (id > 0 && (id == Held || inv.AmountOf(id, false, false) > 0) && Wieldable(id)) list.Add(i);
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
        if (slots.Count == 0) { T("step: nothing usable"); Show(-1); return; }
        var from = _pending >= 0 ? _pending : CurrentSlot(d);
        var at = slots.IndexOf(from);
        var next = at < 0 ? (dir > 0 ? slots[0] : slots[^1]) : slots[(at + dir + slots.Count) % slots.Count];
        if (slots.Count == 1 && Right(d, next) == Held) { Show(next); return; }
        _pending = next;
        _pendingAt = Time.unscaledTime + Settle;
        T($"step {dir} from={from} next={next} slots={string.Join(",", slots)}");
        Show(next);
    }

    // Quick scrolling only moves the highlight; the item comes out once the wheel rests for a moment.
    static void Commit()
    {
        var i = _pending;
        _pending = -1;
        var d = Data;
        var inv = LocalPlayer.Inventory;
        if (d == null || !inv) return;
        var id = Right(d, i);
        if (id == Held) return;
        // The game may have taken the wheel since the last notch (chat opened, a menu, a vehicle, a mod).
        if (!CanWheel(inv) || !HandsFree(inv) || !IsHandItem(inv, id))
        {
            T($"commit refused slot={i} id={id} can={CanWheel(inv)} free={HandsFree(inv)} mid={LocalPlayer.IsInMidAction} eq={inv._currentEquipState} hand={IsHandItem(inv, id)}");
            _sel = CurrentSlot(d);
            _target = _sel >= 0 ? Right(d, _sel) : -1;
            return;
        }
        T($"commit slot={i} id={id}");
        _calling++;
        try { ItemHotkeyController._instance.TriggerItemHotkey(i); }
        finally { _calling--; }
        ArmQuick(id);
    }

    // Quick hands: the arms put one item away and draw the next at double speed, then back to normal.
    // It starts with the hotkey, gives up if the held item hasn't changed within QuickWait (the game refused the swap),
    // and ends QuickTail after the new item is in hand, which covers the draw.
    const float QuickSpeed = 2f, QuickWait = 0.7f, QuickMax = 1.2f, QuickTail = 0.25f;
    static float _quickArmed = -1, _quickStart = -1, _quickChanged = -1;
    static int _quickFrom, _quickTarget;
    // The hand state is only trusted if it read Idle when the switch was asked for.
    static bool _quickStateOk;
    static Animator _quickAnim;

    static bool Busy(PlayerInventory inv) => _quickStateOk && inv && inv._currentEquipState != PlayerInventory.HandEquipState.Idle;

    static void ArmQuick(int target)
    {
        var inv = LocalPlayer.Inventory;
        _quickFrom = Held;
        _quickTarget = target;
        if (_quickStart >= 0) { _quickChanged = -1; _quickStart = Time.unscaledTime; return; }
        _quickArmed = Time.unscaledTime;
        _quickStateOk = inv && inv._currentEquipState == PlayerInventory.HandEquipState.Idle;
    }

    static void QuickHands(PlayerInventory inv, bool stop = false)
    {
        var now = Time.unscaledTime;
        if (_quickArmed >= 0)
        {
            // The game puts the old item away as soon as the hotkey fires, so the speed-up starts at once.
            _quickArmed = -1;
            if (stop) return;
            var an = LocalPlayer.Animator;
            if (!an || an.speed != 1) return;
            an.speed = QuickSpeed;
            _quickAnim = an;
            _quickStart = now;
            _quickChanged = -1;
        }
        if (_quickStart < 0) return;
        var done = stop || now - _quickStart > QuickMax;
        if (!done)
        {
            var held = Held;
            var busy = Busy(inv);
            if (_quickChanged < 0 && held == _quickTarget && !busy) _quickChanged = now;
            done = _quickChanged >= 0 && now - _quickChanged >= QuickTail
                || now - _quickStart > QuickWait && held == _quickFrom && !busy;
        }
        if (!done) return;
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
                var inv = LocalPlayer.Inventory;
                if (r > 0 && r != _heldAtPick && inv && IsHandItem(inv, r)) ArmQuick(r);
            });
        }
    }

    static void Show(int sel)
    {
        if (!_root) Build();
        if (_alpha <= 0) _dirty = true;
        _sel = sel;
        _shownAt = _pickedAt = Time.unscaledTime;
        _heldAtPick = Held;
        var d = Data;
        _target = sel >= 0 && d != null ? Right(d, sel) : -1;
    }

    static void Hide()
    {
        var inv = LocalPlayer.Inventory;
        if (_quickArmed >= 0 || _quickStart >= 0) QuickHands(inv, true);
        _alpha = 0;
        _shownAt = -99;
        _pending = -1;
        _scroll = 0;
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

        // The picked slot stays lit while its item comes out (the hand is empty for a moment in between);
        // it follows what is really in hand once the target arrives, something else is drawn, or it times out.
        var held = Held;
        if (_pending < 0 && _sel >= 0 && (held == _target || held > 0 && held != _heldAtPick || Time.unscaledTime - _pickedAt > PickTimeout))
        {
            _sel = CurrentSlot(d);
            _target = _sel >= 0 ? Right(d, _sel) : -1;
            _pickedAt = Time.unscaledTime - PickTimeout;
        }
        else if (_pending < 0 && _sel < 0 && Time.unscaledTime - _pickedAt > PickTimeout) _sel = CurrentSlot(d);

        if (_dirty || Time.unscaledTime - _refreshedAt >= RefreshEvery) Refresh(d, inv);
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
            s.Icon.color = _have[i] ? Color.white : new Color(1, 1, 1, 0.25f);
            s.Key.color = on ? new Color(1, 0.9f, 0.7f, 1) : new Color(1, 1, 1, 0.6f);
        }
        var selId = _sel >= 0 ? _ids[_sel * 2] : -1;
        if (selId != _nameId)
        {
            _nameId = selId;
            var title = selId > 0 ? ItemDatabaseManager.ItemById(selId)?._uiData?.GetTitleLocalized() ?? "" : "";
            _name.text = title;
            _nameBack.gameObject.SetActive(title.Length > 0);
            _nameBack.sizeDelta = new Vector2(_name.GetPreferredValues(title).x + 30, 34);
        }
    }

    // Reads the hotkeys and counts: on show, after an inventory event, or every RefreshEvery while the bar is up.
    static void Refresh(HotkeySaveData d, PlayerInventory inv)
    {
        _dirty = false;
        _refreshedAt = Time.unscaledTime;
        foreach (var i in Order)
        {
            _ids[i * 2] = Right(d, i);
            _ids[i * 2 + 1] = Left(d, i);
        }
        Layout();
        var held = Held;
        foreach (var i in Order)
        {
            var s = Slots[i];
            int r = _ids[i * 2], l = _ids[i * 2 + 1];
            _have[i] = r > 0 ? r == held || inv.AmountOf(r, false, false) > 0 : l > 0 && inv.AmountOf(l, true, false) > 0;
            var count = r > 0 ? inv.AmountOf(r, true, false) : 0;
            if (count != s.CountShown)
            {
                s.CountShown = count;
                s.Count.text = count > 1 ? count.ToString() : "";
            }
        }
    }

    // Only the keys that hold something get a slot, in keyboard order.
    static void Layout()
    {
        if (_laidOut && _ids.AsSpan().SequenceEqual(_seenIds)) return;
        _laidOut = true;
        _ids.CopyTo(_seenIds, 0);
        _nameId = int.MinValue;
        var shown = Order.Where(i => _ids[i * 2] > 0 || _ids[i * 2 + 1] > 0).ToList();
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
            var id = _ids[i * 2] > 0 ? _ids[i * 2] : _ids[i * 2 + 1];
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
