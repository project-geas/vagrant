// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Wol.Engine.Display;
using Wol.Engine.Imaging;
using Wol.Games.Vagrant.Battle;
using Wol.Games.Vagrant.Installation;
using Wol.Games.Vagrant.Runtime;

namespace Wol.Games.Vagrant.Field;

/// <summary>
/// Godot-free host boundary for <see cref="FieldMenuController"/>, implemented by the thin Godot <c>FieldMenu</c> shell.
/// </summary>
public interface IFieldMenuHost
{
    FieldContent Content { get; }
    FieldInventory Inventory { get; }
    int[] Flags { get; }
    int[] ArtKills { get; }
    int AbilityPoints { get; }
    int AbilitiesReclaimed { get; }
    long PlayFrames { get; }
    int RoomScene { get; }
    int Zone { get; }
    int Map { get; }
    int EnteredMarker { get; }
    float CameraYaw { get; }
    int SavePoint { get; }
    int ContainerLocation { get; }
    int WorkshopKind { get; }
    bool Workshop { get; }
    bool BattleDrawn { get; }
    BattleFighter? Ashley { get; }
    IReadOnlyList<BattleFighter> StatusFighters();
    int[] ChainSlots { get; }
    int[] DefenseSlots { get; }
    bool IsActionPressed(string action);
    bool SettingsVisible { get; }
    void OpenSettings();
    bool CardsOpen { get; }
    void OpenCardsLoad(bool fadeOut);
    void OpenCardsSave(int location, bool access = false);
    int StepCards(Func<string, bool> pressed);
    void AfterCardLoaded(bool loaded);
    void CoverHud(bool hidden, bool window = false, bool banner = false);
    void DimField(float alpha);
    void MenuSound(int id);
    string SystemBoxText { get; set; }
    void OpenSystemBox(int lines, int header, bool centred);
    void Message(string text, int header = 0, int lines = 4, int frames = 90, bool centred = true);
    void Announce(int index, string arg);
    string ItemName(int id);
    bool HasAsset(string name);
    bool TeleportAvailable { get; }
    List<int> TeleportChoices { get; }
    bool CanTeleport(int destination);
    int TeleportCost(int destination);
    bool Teleport(int destination);
    string Cast(int spell, Action? onCast = null);
    string UseArt(int art);
    void ReclaimArt(int art);
    void ReclaimAbility(int id);
    void Equip(WeaponAssembly weapon);
    void Unequip();
    string Wear(JsonObject record, int? arm = null);
    void TakeOff(int limb);
    void Refit(WeaponAssembly holder, bool inUse);
    void OnRepaired(JsonObject record);
    void Acted(int action);
    void PlayConsumableEffect(int visual, bool seeTraps);
    BattleOutcome? UseBattleAction(int action);
    bool AimConsumable(JsonObject definition, Func<string> apply);
    int ChestCount();
    bool TakeFromChest(int index);
    List<GadgetBagEntry> ChestEntries();

    // Presentation sinks.
    ItemMenuController Items { get; }
    void ShowStatusModel(BattleFighter? fighter, bool isAshley);
    void ShowAshleyModel(bool visible);
    bool EnsureManualAtlas(string imageName);
}

/// <summary>
/// Portable field menu controller owning all menu navigation, workshop SETUP, container transfer,
/// gadget bag chest looting, status inspection, magic, break arts, battle abilities, reclaim, data,
/// score, and quick manual logic with zero Godot references.
/// </summary>
public sealed class FieldMenuController
{
    public const int MenuChange = 1, MenuSelect = 2, MenuLeave = 3, MenuInvalid = 4;
    public static readonly string[] Rows = { "Magic", "Break Arts", "Battle Abilities", "Items", "Status", "Map", "Data", "Options", "Score", "Quick Manual" };
    public const int Magic = 0, Arts = 1, Abilities = 2, Items = 3, Status = 4, Map = 5, Data = 6, Options = 7, Score = 8, Manual = 9, Container = 10, Chest = 11, Reclaim = 12;
    private const int ManualLines = 22;
    private const int ItemOptionsCategory = 7;
    private const int CardAccessFrames = 90;
    private static readonly int[] SlotLimbs = { 0, -3, 0, 1, 2, 3, 4, -1 };
    private static readonly int[] ShortcutClasses = { 1, 2, 0, 3 };

    private const int Assemble = WorkshopMenuState.Assemble, AttachGems = WorkshopMenuState.AttachGems,
        Disassemble = WorkshopMenuState.Disassemble, Rename = WorkshopMenuState.Rename,
        Repair = WorkshopMenuState.Repair, Combine = WorkshopMenuState.Combine;
    private const int BoxPicked = ContainerMenuState.PickedCategory;

    private readonly IFieldMenuHost _host;
    private readonly IScreenOverlay _menuOverlay;
    private readonly MapCanvasController _map;
    private readonly MenuListPresenter _listPresenter = new();
    private readonly GadgetBagPresenter _bagPresenter = new();
    private readonly DialogueConversion.FontSheet? _systemFont;
    private readonly OverlayLayer _listLayer;
    private readonly OverlayLayer _bagLayer;
    private readonly OverlayLayer _panelLayer;
    private bool _listVisible, _bagVisible;
    private readonly WeaponNamingState _naming = new();
    private readonly ReclaimState _reclaim = new();
    private readonly BreakArtsMenuState _arts = new();
    private readonly MagicMenuState _magic = new();
    private readonly ContainerMenuState _box = new();
    private readonly WorkshopMenuState _workshop = new();
    private readonly AbilitiesMenuState _abilities = new();
    private readonly StatusScreenState _status = new();

    private readonly HashSet<string> _chestHeld = new();
    private readonly List<object> _boxEntries = new();
    private readonly List<JsonObject?> _assemblyGems = new();

    private bool _visible;
    private int _row = Items, _page = -1, _cursor;
    private int _topic = -1, _scroll;
    private int _category = ItemOptionsCategory;
    private int _equip, _slot, _statPage;
    private int _itemAction = -1;
    private string _note = "", _actionRefusal = "", _learned = "";
    private bool _artsRefused, _shortcut, _loadingGame, _dataLoading, _bagDimmed, _hasChest, _chestLeaving;

    private JsonObject? _blade, _grip, _combineResult;
    private CombinePart? _combining, _combineSecond;
    private WeaponAssembly? _renaming, _setupTarget;
    private BattleFighter? _statusWho;

    public FieldMenuController(IFieldMenuHost host, IScreenOverlay menuOverlay, MapCanvasController map, HudLetteringLayout? lettering, float visibleLines, float pixelAspect, DialogueConversion.FontSheet? systemFont = null)
    {
        _host = host;
        _menuOverlay = menuOverlay;
        _map = map;
        _systemFont = systemFont;
        _listLayer = new() { VirtualWidth = 320f, VirtualHeight = visibleLines, PixelAspect = pixelAspect };
        _bagLayer = new() { VirtualWidth = 320f, VirtualHeight = visibleLines, PixelAspect = pixelAspect };
        _panelLayer = new() { VirtualWidth = 320f, VirtualHeight = visibleLines, PixelAspect = pixelAspect, Order = 2 };
        _listPresenter.Configure(lettering);
        _bagPresenter.Configure(lettering, GadgetBagWords.FromJson(host.Content.Data("gadget_bag")));
    }

    public string MapRoomName => _map.Visible ? _map.RoomName : "";

    private void RenderPanel(bool visible, List<string> lines, int manualTopic, int manualScroll)
    {
        if (!visible) { _menuOverlay.ClearLayer("menu_panel"); return; }
        _panelLayer.Clear();
        _panelLayer.Pin(OverlayPin.Center);
        const float px = 148f, py = 12f, pw = 166f, ph = 200f, lineH = 8.5f;
        _panelLayer.Rect(px, py, pw, ph, new Rgba32(10, 14, 22, 220));
        var white = new Rgba32(255, 255, 255, 255);
        for (int i = 0; i < lines.Count; i++)
            if (_systemFont != null)
                _systemFont.Draw(_panelLayer, "system_font", lines[i], px + 6f, py + 4f + i * lineH, scale: 8f / 12f);
            else
                _panelLayer.Text("system", lines[i], px + 6f, py + 12f + i * lineH, 8f, white);
        if (manualTopic >= 0 && (Content.Data("manual")?["topics"] as JsonArray)?[manualTopic] is JsonObject topic)
        {
            float scale = lineH / 13f;
            float top = manualScroll * 13f, bottom = (manualScroll + ManualLines) * 13f;
            if (topic["pictures"] is JsonArray pictures)
                foreach (var node in pictures)
                {
                    if (node is not JsonObject record) continue;
                    int y = Int(record, "y"), h = Int(record, "height");
                    if (y + h <= top || y >= bottom) continue;
                    string name = Str(record, "image");
                    if (!_host.EnsureManualAtlas(name)) continue;
                    int x = Int(record, "x"), w = Int(record, "width");
                    _panelLayer.Sprite($"manual_{name}", 0, 0, w, h, px + 6f + x * scale, py + 4f + (y - top) * scale, w * scale, h * scale);
                }
            if (topic["rules"] is JsonArray rules)
                foreach (var node in rules)
                {
                    if (node is not JsonObject record || record["from"] is not JsonArray from || record["to"] is not JsonArray to || record["colour"] is not JsonArray colour) continue;
                    int fy = from[1]?.GetValue<int>() ?? 0, ty = to[1]?.GetValue<int>() ?? 0;
                    if (Math.Max(fy, ty) < top || Math.Min(fy, ty) >= bottom) continue;
                    var col = new Rgba32((byte)(colour[0]?.GetValue<int>() ?? 0), (byte)(colour[1]?.GetValue<int>() ?? 0), (byte)(colour[2]?.GetValue<int>() ?? 0), 255);
                    var p0 = new System.Numerics.Vector2(px + 6f + (from[0]?.GetValue<int>() ?? 0) * scale, py + 4f + (fy - top) * scale);
                    var p1 = new System.Numerics.Vector2(px + 6f + (to[0]?.GetValue<int>() ?? 0) * scale, py + 4f + (ty - top) * scale);
                    _panelLayer.Polyline(new[] { p0, p1 }, new[] { col, col }, Math.Max(1f, scale));
                }
        }
        _menuOverlay.SetLayer("menu_panel", _panelLayer);
    }

    private void SetListVisible(bool visible)
    {
        _listVisible = visible;
        if (!visible) _menuOverlay.ClearLayer("menu_list");
        else { _listPresenter.Compose(_listLayer, "labels", "cursor", "digits", _systemFont != null ? "system_font" : "system", _systemFont); _menuOverlay.SetLayer("menu_list", _listLayer); }
    }

    private void SetList(MenuListPage p)
    {
        _listPresenter.Set(p.Entries, p.Chosen, p.Header, p.Help, p.Note, p.Prompt, p.Titled, p.Sub, p.Kinds, p.Cost, p.Icons, p.HeaderDimmed, p.Buttons, p.MoreAbove, p.MoreBelow);
        if (_listVisible) { _listPresenter.Compose(_listLayer, "labels", "cursor", "digits", _systemFont != null ? "system_font" : "system", _systemFont); _menuOverlay.SetLayer("menu_list", _listLayer); }
    }

    private void SetListPrompt(string[] rows, int cursor, (int X, int Y) prompt)
    {
        _listPresenter.Set(rows, cursor, prompt: prompt);
        if (_listVisible) { _listPresenter.Compose(_listLayer, "labels", "cursor", "digits", _systemFont != null ? "system_font" : "system", _systemFont); _menuOverlay.SetLayer("menu_list", _listLayer); }
    }

    private void SetBagVisible(bool visible)
    {
        _bagVisible = visible;
        if (!visible) _menuOverlay.ClearLayer("gadget_bag");
        else { _bagPresenter.Compose(_bagLayer, "labels", "cursor", _systemFont != null ? "system_font" : "system", _systemFont); _menuOverlay.SetLayer("gadget_bag", _bagLayer); }
    }

    private void SetBag(IReadOnlyList<GadgetBagEntry> entries, int cursor, int[] carried, bool focused)
    {
        _bagPresenter.Set(entries, cursor, carried, focused);
        if (_bagVisible) { _bagPresenter.Compose(_bagLayer, "labels", "cursor", _systemFont != null ? "system_font" : "system", _systemFont); _menuOverlay.SetLayer("gadget_bag", _bagLayer); }
    }

    public bool Open => _visible;
    public int Row => _row;
    public int Page => _page;
    public (int Stage, int Slot) StatusEquipment => (_status.EquipStage, _slot);
    public bool ContainerAccessing => _visible && _page == Container && _box.Stage == -2;
    public string ContainerCaution => !_visible || _page != Container ? "" : _box.Stage == -2 ? CardString(22) : _box.Stage == 3 ? CheckString(4) : "";

    private FieldInventory Inv => _host.Inventory;
    private FieldContent Content => _host.Content;

    private int _setup { get => _workshop.Stage; set => _workshop.Stage = value; }
    private int _setupCommand { get => _workshop.Command; set => _workshop.Command = value; }
    private int _setupKind { get => _workshop.Kind; set => _workshop.Kind = value; }
    private int _setupCursor { get => _workshop.Cursor; set => _workshop.Cursor = value; }
    private string _setupNote { get => _workshop.Note; set => _workshop.Note = value; }

    private static string Str(JsonObject? obj, string key, string fallback = "") => obj?[key]?.GetValue<string>() ?? fallback;
    private static int Int(JsonObject? obj, string key, int fallback = 0) => obj?[key]?.GetValue<int>() ?? fallback;
    private JsonArray? Arr(string doc, string key) => ContentOrNull(doc)?[key] as JsonArray;
    private JsonObject? ContentOrNull(string doc) => Content.Data(doc);
    private string TextEntry(string doc, string key, int index, params string[] values) => RetailText.Entry(Arr(doc, key), index, values);

    private string CheckString(int index) => TextEntry("memory_card", "container_check", index);
    private string CardString(int index) => TextEntry("memory_card", "strings", index);
    private string BoxString(int index) => TextEntry("container_menu", "strings", index);
    private string SetupString(int index, params string[] values) => TextEntry("setup_menu", "list", index, values);
    private string ItemHelp(int index) => TextEntry("item_help", "list", index);
    private string NameString(int index, params string[] values) => TextEntry("name_menu", "strings", index, values);
    private string ItemMenuString(int index) => TextEntry("item_menu", "strings", index);

    private bool SetupGreyed(int command) => WorkshopMenuState.IsWorkshopOnly(command) && !_host.Workshop;

    private List<CombinePart> CombineList()
    {
        var list = Inv.Parts(null, includeSet: true);
        foreach (var entry in Inv.Equipment)
        {
            string kind = Str(entry, "kind");
            int cat = Int(entry["record"] as JsonObject, "category");
            if (kind is "armour" or "shield" && cat != 7) list.Add(new CombinePart(entry));
        }
        if (_combining != null) list.RemoveAll(part => JsonNode.DeepEquals(part.Entry, _combining.Entry) && part.Kind == _combining.Kind);
        if (_setupCommand == Combine && _setup is >= 7 and <= 9)
            list.RemoveAll(part => _setupKind == 0 ? part.Kind is not ("blade" or "blades")
                : part.Kind is not ("armour" or "shield")
                    || (Int(part.Record, "id") is >= 127 and <= 142) != (_setupKind == 1));
        return list;
    }

    private List<WeaponAssembly> GemHolders()
    {
        var list = Inv.Weapons();
        foreach (var entry in Inv.Equipment)
        {
            if (Str(entry, "kind") is not ("armour" or "shield")) continue;
            int id = Int(entry["record"] as JsonObject, "id");
            if (id is >= 127 and <= 142) list.Add(WeaponAssembly.ForShield(entry, _host.ItemName(id)));
        }
        return list;
    }

    private List<JsonObject> Armour()
    {
        var list = new List<JsonObject>();
        foreach (var entry in Inv.Equipment)
            if (Str(entry, "kind") is "armour" or "shield" && entry["record"] is JsonObject record) list.Add(record);
        return list;
    }

    private List<WeaponAssembly> SetupHolders() => _setupKind == 0 ? Inv.Weapons() : GemHolders().FindAll(h => h.IsShield);

    public void Show(bool open)
    {
        _visible = open;
        // The command menu opens on its first usable row: the retail's own frame (map4kfull/f_039) opens it
        // on MAGIC, with the leaf on the first row.
        if (open) _row = FirstUsable();
        if (!open) { _menuOverlay.ClearLayer("menu_panel"); _map.Visible = false; }
        if (_shortcut) _host.DimField(0);
        _shortcut = false;
        _itemAction = -1;
        _actionRefusal = "";
        _chestLeaving = false;
        _setup = -1;
        _setupTarget = null;
        _host.CoverHud(open);
        _page = -1;
        _note = "";
        RefreshPage();
    }

    public void OpenLoad()
    {
        Show(true);
        _page = Data;
        _loadingGame = true;
        _host.Items.Enter();
        _host.Items.MenuWordShown = (false);
        _host.ShowAshleyModel(false);
        _host.OpenCardsLoad(fadeOut: true);
        RefreshPage();
    }

    public void OpenChest()
    {
        Show(true);
        _host.CoverHud(true, window: true);
        _page = Chest;
        _chestHeld.Clear();
        foreach (string button in new[] { "ps_circle", "ps_cross", "ps_triangle", "ps_square" })
            if (_host.IsActionPressed(button)) _chestHeld.Add(button);
        _hasChest = true;
        _chestLeaving = false;
        _cursor = 0;
        RefreshPage();
    }

    public void OpenContainer()
    {
        Show(true);
        _page = Container;
        _box.Open();
        _cursor = _box.Cursor;
        RefreshPage();
    }

    public void OpenReclaim(int art, bool ability)
    {
        Show(true);
        _host.CoverHud(true, window: true, banner: true);
        _page = Reclaim;
        ApplyReclaim(_reclaim.Open(art, ability, Remaining));
        RefreshPage();
    }

    public string ShortcutName(int command) => FieldMenuPages.ShortcutName(Content, command, Inv.Spells);

    public bool ShortcutUsable(int command) => command switch
    {
        0 => true,
        1 or 2 => Usable(Abilities),
        3 => Usable(Arts) && _host.BattleDrawn,
        _ => ShortcutName(command).Length != 0,
    };

    public bool OpenShortcut(int command)
    {
        if (!ShortcutUsable(command)) return false;
        Show(true);
        _shortcut = true;
        _cursor = 0;
        _topic = -1;
        _abilities.Kind = -1;
        if (command == 0)
        {
            _page = Items;
            _category = 6;
            _host.Items.Enter();
            _host.ShowAshleyModel(true);
        }
        else
        {
            if (command is 1 or 2) { _page = Abilities; _cursor = command == 1 ? 1 : 0; }
            else if (command == 3) { _page = Arts; _arts.Category = Math.Max(1, _host.Ashley?.Category ?? 1); _arts.ViewingCategories = false; }
            else { _page = Magic; _magic.MagicClass = ShortcutClasses[command - 4]; }
            _host.CoverHud(true, window: true, banner: true);
            _host.DimField(0.5f);
        }
        RefreshPage();
        return true;
    }

    /// <summary>The command menu's first row the player can use: the retail opens the menu on it.</summary>
    private int FirstUsable()
    {
        for (int i = 0; i < Rows.Length; i++) if (Usable(i)) return i;
        return Items;
    }

    private bool Usable(int row) => row is Items or Status or Data or Options or Score
        || row == Manual && Content.Data("manual") != null
        || row == Map && _host.RoomScene > 0
        || row == Magic && (Inv.Spells.Count > 0 || _host.Flags[0xB5] != 0)
        || row == Arts && Inv.Arts.Count > 0
        || row == Abilities && Inv.Abilities.Count > 0;

    private List<int> Remaining(int kind)
    {
        var list = new List<int>();
        if (Arr("battle_abilities", kind == 0 ? "chain_unlocks" : "defense_unlocks") is { } unlocks)
            foreach (var node in unlocks)
                if (node?.GetValue<int>() is int id && !Inv.Abilities.Contains(id)) list.Add(id);
        return list;
    }

    private void ApplyReclaim(ReclaimResult result)
    {
        _cursor = _reclaim.Cursor;
        if (result.Sound == ReclaimSound.Change) _host.MenuSound(MenuChange);
        else if (result.Sound == ReclaimSound.Select) _host.MenuSound(MenuSelect);
        else if (result.Sound == ReclaimSound.Leave) _host.MenuSound(MenuLeave);
        if (result.ClearMessage) _host.SystemBoxText = "";
        var lines = Arr("battle_abilities", "unlock");
        switch (result.Event)
        {
            case ReclaimEvent.ShowArt:
            {
                var actions = Content.Data("spells")?["actions"] as JsonObject;
                string name = Str(actions?[result.Id.ToString()] as JsonObject, "name");
                int category = ReclaimState.ArtCategory(result.Id);
                string kind = lines != null && category < lines.Count ? Str(lines[category] as JsonObject, "text") : "";
                _host.ReclaimArt(result.Id);
                _host.Message(RetailText.Entry(lines, 0, kind, name), header: 3, lines: 4, frames: 0, centred: false);
                break;
            }
            case ReclaimEvent.ShowAllLearned:
                _host.Message(RetailText.Entry(lines, 16), header: 3, lines: 4, frames: 0, centred: false);
                break;
            case ReclaimEvent.ShowAbility:
                _host.ReclaimAbility(result.Id);
                _host.Message(RetailText.Entry(lines, 13, "", FieldMenuPages.AbilityName(Content, result.Id)), header: 3, lines: 4, frames: 0, centred: false);
                break;
            case ReclaimEvent.Close:
                Show(false);
                break;
        }
    }

    private void PlaySound(MenuSound sound)
    {
        if (sound == MenuSound.Change) _host.MenuSound(MenuChange);
        else if (sound == MenuSound.Select) _host.MenuSound(MenuSelect);
        else if (sound == MenuSound.Leave) _host.MenuSound(MenuLeave);
        else if (sound == MenuSound.Invalid) _host.MenuSound(MenuInvalid);
    }

    private int SpellCost(int spell) => FieldMenuPages.SpellCost(Content, spell);
    private bool SpellCastable(int spell) => _host.Ashley is { } ashley && ashley.Mp >= SpellCost(spell) && !ashley.Has(BattleStatus.Silence);
    private bool ArtUsable(int art) => _host.Ashley is { } ashley && BreakArtsMenuState.IsUsable(art, _host.BattleDrawn, ashley.Category, ashley.Hp, SpellCost(art));

    private List<int> Consumables()
    {
        var list = new List<int>();
        foreach (var (id, count) in Inv.Items) if (count > 0) list.Add(id);
        list.Sort();
        return list;
    }

    private GadgetBagEntry BagEntry(JsonObject entry) =>
        FieldInventory.BagEntry(entry, Arr("item_help", "list"), _host.ItemName);

    private ItemMenuRow WeaponRow(WeaponAssembly weapon)
    {
        var entry = BagEntry(new JsonObject
        {
            ["kind"] = "weapon",
            ["record"] = new JsonObject { ["name"] = weapon.Name, ["blade"] = weapon.Blade.DeepClone(), ["gems"] = FieldInventory.GemsOf(weapon).DeepClone() },
        });
        return new ItemMenuRow(entry.Name, -1, entry.Icon, entry.Help, entry.Material);
    }

    private ItemMenuRow ArmourRow(JsonObject record)
    {
        int id = Int(record, "id");
        var entry = BagEntry(new JsonObject { ["kind"] = id is >= 127 and <= 142 ? "shield" : "armour", ["record"] = record.DeepClone() });
        return new ItemMenuRow(entry.Name, -1, entry.Icon, entry.Help, entry.Material);
    }

    private List<JsonObject> CategoryEntries()
    {
        var list = new List<JsonObject>();
        foreach (var entry in Inv.Equipment)
            if (WorkshopRules.BagCategory(Str(entry, "kind")) == _category) list.Add(entry);
        return list;
    }

    private List<ItemMenuRow> CategoryRows()
    {
        var rows = new List<ItemMenuRow>();
        if (_category == ItemOptionsCategory)
        {
            rows.Add(new ItemMenuRow(ItemMenuString(8), -1, -1, ItemMenuString(9)));
            rows.Add(new ItemMenuRow(ItemMenuString(10), -1, -1, ItemMenuString(11)));
            return rows;
        }
        if (_category == 6)
        {
            foreach (int id in Consumables())
            {
                var entry = BagEntry(new JsonObject { ["kind"] = "item", ["id"] = id, ["count"] = Inv.Items[id] });
                rows.Add(new ItemMenuRow(entry.Name, entry.Count, -1, entry.Help));
            }
            return rows;
        }
        if (_category == 0)
        {
            foreach (var weapon in Inv.Weapons()) rows.Add(WeaponRow(weapon) with { Badge = Inv.Holds(weapon) ? 2 : 0 });
            return rows;
        }
        foreach (var held in CategoryEntries())
        {
            var entry = BagEntry(new JsonObject { ["kind"] = Str(held, "kind").TrimEnd('s'), ["record"] = held["record"]?.DeepClone() ?? new JsonObject() });
            rows.Add(new ItemMenuRow(entry.Name, -1, entry.Icon, entry.Help, entry.Material, Badge: Inv.Badge(held)));
        }
        return rows;
    }

    private ItemMenuRow SlotRow(int slot)
    {
        if (slot == 0)
        {
            foreach (var weapon in Inv.Weapons()) if (Inv.Holds(weapon)) return WeaponRow(weapon);
        }
        else if (Inv.EquippedArmour.TryGetValue(SlotLimbs[slot], out var worn) && worn.Count > 0) return ArmourRow(worn);
        return new ItemMenuRow(ItemMenuString(20), -1, -1, ItemMenuString(21));
    }

    private void ShowSlots(string header, bool strip)
    {
        var labels = new string[8];
        for (int i = 0; i < 8; i++) labels[i] = ItemMenuString(12 + i) is var line && line.IndexOf('/') is >= 0 and var at ? line[(at + 1)..] : line;
        var slots = new List<ItemMenuRow>(8);
        for (int i = 0; i < 8; i++) slots.Add(SlotRow(i));
        _host.Items.SetSlots(header, labels, slots, _slot, strip);
    }

    private List<object> SlotCandidates(int slot)
    {
        var list = new List<object>();
        if (slot == 0) { foreach (var weapon in Inv.Weapons()) if (!Inv.Holds(weapon)) list.Add(weapon); return list; }
        var (low, high) = slot switch { 1 => (127, 142), 4 => (143, 158), 5 => (159, 174), 6 => (175, 190), 7 => (207, 253), _ => (191, 206) };
        foreach (var piece in Armour())
        {
            int id = Int(piece, "id");
            if (id < low || id > high) continue;
            if (Inv.EquippedArmour.Values.Any(worn => JsonNode.DeepEquals(worn, piece))) continue;
            list.Add(piece);
        }
        return list;
    }

    private object? Worn(int slot)
    {
        if (slot == 0) { foreach (var weapon in Inv.Weapons()) if (Inv.Holds(weapon)) return weapon; return null; }
        return Inv.EquippedArmour.TryGetValue(SlotLimbs[slot], out var worn) && worn.Count > 0 ? worn : null;
    }

    private static EquipStatPiece ReadPiece(JsonObject? record)
    {
        if (record == null) return default;
        int Val(string k) => record[k]?.GetValue<int>() ?? 0;
        int[] ReadArr(string k, int n)
        {
            var v = new int[n];
            if (record[k] is JsonArray list)
                for (int i = 0; i < n && i < list.Count; i++) v[i] = list[i]?.GetValue<int>() ?? 0;
            return v;
        }
        var range = record["range"] as JsonArray;
        return new EquipStatPiece(Val("dp"), Val("max_dp"), Val("pp"), Val("max_pp"), Val("strength"), Val("intelligence"), Val("agility"),
            range != null && range.Count > 0 ? range[0]?.GetValue<int>() ?? 0 : 0, Val("cost"), ReadArr("classes", 6), ReadArr("affinities", 7), ReadArr("types", 3));
    }

    private ItemMenuStats SlotStats(int slot, object? thing)
    {
        var ashley = _host.Ashley;
        var acc = ReadPiece(Inv.EquippedArmour.GetValueOrDefault(-1));
        var worn = Worn(slot);
        if (slot == 0)
        {
            var w = thing as WeaponAssembly;
            var hw = worn as WeaponAssembly;
            return FieldMenuPages.ComputeSlotStats(Content, 0, _statPage, ashley?.Strength ?? 0, ashley?.Intelligence ?? 0, ashley?.Agility ?? 0, ashley?.Reach ?? 0, acc,
                ReadPiece(w?.Blade), ReadPiece(w?.Grip), ReadPiece(hw?.Blade), ReadPiece(hw?.Grip));
        }
        return FieldMenuPages.ComputeSlotStats(Content, slot, _statPage, ashley?.Strength ?? 0, ashley?.Intelligence ?? 0, ashley?.Agility ?? 0, ashley?.Reach ?? 0, acc,
            ReadPiece(thing as JsonObject), null, ReadPiece(worn as JsonObject), null);
    }

    // --- Container (MENUD) ---
    private static int BoxCategory(object thing) => thing is int ? 6 : WorkshopRules.BagCategory(Str((JsonObject)thing, "kind"));

    private List<int> BoxCandidates(int category)
    {
        var list = new List<int>();
        for (int index = 0; index < _boxEntries.Count; index++)
            if (BoxCategory(_boxEntries[index]) == category && !_box.Pending.Contains(index)) list.Add(index);
        return list;
    }

    private int[] BoxCounts(bool bag)
    {
        if (bag) return Inv.BagCounts();
        var counts = new int[7];
        foreach (var value in Inv.Stored) counts[WorkshopRules.BagCategory(Str(value, "kind"))]++;
        foreach (var (_, count) in Inv.StoredItems) if (count > 0) counts[6]++;
        return counts;
    }

    private List<object> ContainerList(int tab)
    {
        var list = new List<object>();
        if (tab == 0) foreach (var entry in Inv.Storable()) list.Add(entry);
        else foreach (var entry in Inv.Stored) list.Add(entry);
        var items = new List<int>(tab == 0 ? Inv.Items.Keys : Inv.StoredItems.Keys);
        items.Sort();
        foreach (int id in items) list.Add(id);
        return list;
    }

    private List<ItemMenuRow> BoxActions()
    {
        var rows = new List<ItemMenuRow>
        {
            new(BoxString(_box.Storing ? 33 : 31), -1, -1, BoxString(_box.Storing ? 34 : 32)),
            new(ItemHelp(671), -1, -1, ItemHelp(672)),
            new(ItemHelp(675), -1, -1, ItemHelp(676)),
        };
        if (_box.Refusal.Length > 0 && _box.ActionCursor >= 0 && _box.ActionCursor < rows.Count)
            rows[_box.ActionCursor] = rows[_box.ActionCursor] with { Help = _box.Refusal, Caution = true };
        return rows;
    }

    private string BoxDiscard(object thing)
    {
        if (thing is int id)
        {
            var store = _box.Storing ? Inv.Items : Inv.StoredItems;
            if (--store[id] <= 0) store.Remove(id);
            return "";
        }
        var entry = (JsonObject)thing;
        if (_box.Storing && Inv.IsWorn(entry)) return ItemHelp(664);
        if (_box.Storing && Inv.InSet(entry)) return ItemHelp(665);
        if (_box.Storing) Inv.Equipment.Remove(entry);
        else Inv.Stored.Remove(entry);
        return "";
    }

    private ItemMenuRow BoxRow(object thing)
    {
        if (thing is int id)
        {
            int count = (_box.Storing ? Inv.Items : Inv.StoredItems).GetValueOrDefault(id);
            var item = BagEntry(new JsonObject { ["kind"] = "item", ["id"] = id, ["count"] = count });
            return new ItemMenuRow(item.Name, count, -1, item.Help);
        }
        var entry = (JsonObject)thing;
        string kind = Str(entry, "kind");
        if (kind == "weapons")
            foreach (var weapon in Inv.Weapons())
                if (JsonNode.DeepEquals(weapon.Entry, entry)) return WeaponRow(weapon) with { Badge = _box.Storing && Inv.Holds(weapon) ? 2 : 0 };
        var shown = BagEntry(new JsonObject { ["kind"] = kind switch { "blades" => "blade", "grips" => "grip", _ => kind }, ["record"] = entry["record"]?.DeepClone() ?? new JsonObject() });
        return new ItemMenuRow(FieldInventory.EquipmentName(entry, _host.ItemName), -1, shown.Icon, shown.Help, shown.Material, Badge: _box.Storing ? Inv.Badge(entry) : 0);
    }

    private ItemMenuContainer BoxView((string, string, string, int)? confirm = null, string empty = "")
    {
        var data = Content.Data("container_menu");
        string[] Words(string key)
        {
            if (data?[key] is not JsonArray arr) return Array.Empty<string>();
            var res = new string[arr.Count];
            for (int i = 0; i < arr.Count; i++) res[i] = arr[i]?.GetValue<string>() ?? "";
            return res;
        }
        var boxLimits = new int[7];
        if (data?["limits"] is JsonArray limits)
            for (int i = 0; i < 7 && i < limits.Count; i++) boxLimits[i] = limits[i]?.GetValue<int>() ?? 0;
        return new ItemMenuContainer(Words("categories"), BoxCounts(true), WorkshopRules.BagLimits, BoxCounts(false), boxLimits,
            Str(data, "bag"), Str(data, "container"), Str(data, "slash", "/"), Str(data, "ok", "OK"), Words("buttons"), confirm, empty);
    }

    private bool StepContainer(Func<string, bool> pressed, int step)
    {
        _box.Cursor = _cursor;
        var result = _box.Step(pressed, step, CardAccessFrames, BoxCandidates, selected =>
        {
            var thing = _boxEntries[selected];
            string refusal = BoxDiscard(thing);
            if (refusal.Length > 0) return (refusal, false);
            bool removed = thing is not int id || (_box.Storing ? Inv.Items : Inv.StoredItems).GetValueOrDefault(id) == 0;
            if (removed) _boxEntries.RemoveAt(selected);
            return ("", removed);
        });
        _cursor = _box.Cursor;
        PlaySound(result.Sound);
        if (result.DiscardSound) _host.MenuSound(28);
        if (result.ClearSystemBox) _host.SystemBoxText = "";
        switch (result.Action)
        {
            case ContainerAction.EnterAccess:
                _host.Items.Enter();
                _host.ShowAshleyModel(false);
                break;
            case ContainerAction.Close:
                Show(false);
                return false;
            case ContainerAction.OpenSave:
                _host.OpenCardsSave(_host.ContainerLocation);
                break;
            case ContainerAction.LoadEntries:
                _boxEntries.Clear();
                _boxEntries.AddRange(ContainerList(_box.Storing ? 0 : 1));
                break;
            case ContainerAction.CommitTransfer:
                foreach (int index in _box.Pending)
                {
                    var thing = _boxEntries[index];
                    if (thing is int id) Inv.MoveItems(id, _box.Storing);
                    else if (_box.Storing) Inv.Store((JsonObject)thing);
                    else Inv.Retrieve((JsonObject)thing);
                }
                _box.Pending.Clear();
                break;
        }
        return true;
    }

    private void DrawContainer()
    {
        if (_box.Stage is -2 or 3)
        {
            if (_box.Stage == -2) _host.Items.SetHeader(BoxString(0), CardString(22));
            else _host.Items.SetHeader(BoxString(0), CheckString(4), new[] { new ItemMenuRow(CheckString(1), -1, -1, ""), new ItemMenuRow(CheckString(2), -1, -1, "") }, _cursor);
            return;
        }
        if (_box.Stage == 0)
        {
            var rows = new List<ItemMenuRow> { new(BoxString(12), -1, -1, BoxString(13)), new(BoxString(14), -1, -1, BoxString(15)), new(BoxView().Ok, -1, -1, BoxString(1)) };
            _host.Items.SetContainerTop(BoxString(0), rows, _cursor, BoxView());
            return;
        }
        var counts = BoxCounts(_box.Storing);
        int[] limits = _box.Storing ? WorkshopRules.BagLimits : BoxView().BoxLimits;
        if (_box.Stage == 2)
        {
            var picked = _box.Pending.ConvertAll(index => BoxRow(_boxEntries[index]));
            _host.Items.SetContainerList(BoxString(_box.Storing ? 17 : 16), 7, BoxString(_box.Storing ? 26 : 25), $"{_box.Pending.Count}/{limits[6],3}", picked, 0,
                BoxView((BoxString(_box.Storing ? 11 : 10), BoxString(8).TrimStart('G'), BoxString(9).TrimStart('G'), _box.Confirm)));
            return;
        }
        if (_box.Category == BoxPicked)
        {
            _host.Items.SetContainerList(BoxString(_box.Storing ? 17 : 16), BoxPicked, BoxString(_box.Storing ? 26 : 25), $"{_box.Pending.Count}/{limits[6],3}",
                _box.Pending.ConvertAll(index => BoxRow(_boxEntries[index])), _cursor, BoxView(empty: BoxString(_box.Storing ? 30 : 29)));
            return;
        }
        var candidates = BoxCandidates(_box.Category);
        _host.Items.SetContainerList(BoxString(_box.Storing ? 17 : 16), _box.Category, BoxString(18 + _box.Category), $"{counts[_box.Category]}/{limits[_box.Category],3}",
            candidates.ConvertAll(index => BoxRow(_boxEntries[index])), _cursor, BoxView(empty: BoxString(_box.Storing ? 28 : 27)), _box.ActionCursor >= 0 ? BoxActions() : null, Math.Max(0, _box.ActionCursor));
    }

    // --- Workshop SETUP (MENUC) ---
    private (List<string> Headers, List<ItemMenuRow> Rows, bool Icons) SetupPage()
    {
        var rows = new List<ItemMenuRow>();
        var headers = new List<string> { SetupString(0) };
        bool icons = false;
        switch (_setup)
        {
            case 0:
                for (int c = 0; c < 6; c++)
                    rows.Add(SetupGreyed(c) ? new ItemMenuRow(SetupString(1 + 2 * c), -1, -1, SetupString(50), Greyed: true, Caution: true) : new ItemMenuRow(SetupString(1 + 2 * c), -1, -1, SetupString(2 + 2 * c)));
                break;
            case 1:
                headers.Add(SetupString(1 + 2 * _setupCommand));
                rows.Add(new ItemMenuRow(SetupString(28), -1, -1, SetupString(_setupCommand == AttachGems ? 29 : 37)));
                rows.Add(new ItemMenuRow(SetupString(30), -1, -1, SetupString(_setupCommand == AttachGems ? 31 : 38)));
                break;
            case 2:
            {
                icons = true;
                headers = new List<string> { SetupString(_setupCommand switch { AttachGems => 32 + _setupKind, Disassemble => 41 + _setupKind, _ => 7 }) };
                foreach (var holder in SetupHolders())
                {
                    var row = holder.IsShield ? ArmourRow(holder.Entry["record"] as JsonObject ?? new JsonObject()) : WeaponRow(holder);
                    if (_setupCommand == AttachGems)
                    {
                        int slots = FieldInventory.GemSlots(holder);
                        row = slots == 0
                            ? row with { Help = SetupString(59 + 2 * _setupKind), Greyed = true, Caution = true }
                            : row with { Help = SetupString(58 + 2 * _setupKind, slots.ToString()), Caution = true };
                    }
                    else row = row with { Help = SetupString(_setupCommand == Rename ? 23 : 26 + _setupKind) };
                    rows.Add(row);
                }
                break;
            }
            case 3:
                icons = true;
                headers = new List<string> { SetupString(32 + _setupKind) };
                foreach (var gem in Inv.Gems())
                {
                    var entry = BagEntry(new JsonObject { ["kind"] = "gem", ["record"] = gem["record"]?.DeepClone() ?? new JsonObject() });
                    rows.Add(new ItemMenuRow(entry.Name, -1, entry.Icon, entry.Help, entry.Material));
                }
                break;
            case 4:
            {
                if (_setupCommand == Repair)
                {
                    headers.Add(SetupString(9));
                    foreach (int word in new[] { 34, 35 }) rows.Add(new ItemMenuRow(SetupString(word), -1, -1, SetupString(45), Caution: true));
                    break;
                }
                headers = new List<string> { SetupString(41 + _setupKind) };
                bool held = _setupTarget != null && _setupKind == 0 && Inv.Holds(_setupTarget);
                string question = SetupString(_setupKind == 0 ? (held ? 40 : 39) : 43);
                rows.Add(new ItemMenuRow(SetupString(34), -1, -1, question, Caution: true));
                rows.Add(new ItemMenuRow(SetupString(35), -1, -1, question, Caution: true));
                break;
            }
            case 5:
                headers.Add(SetupString(9));
                break;
            case 6:
                headers.Add(SetupString(11));
                for (int i = 0; i < 3; i++) rows.Add(new ItemMenuRow(SetupString(70 + i), -1, -1, SetupString(73 + i)));
                break;
            case 7:
            case 8:
                icons = true;
                headers = new List<string> { SetupString(82 + _setupKind) };
                foreach (var part in CombineList())
                {
                    var record = part.Record;
                    var item = BagEntry(new JsonObject { ["kind"] = part.Kind.TrimEnd('s'), ["record"] = record.DeepClone() });
                    bool refused = !FieldInventory.Works(Content.Data("combining"), _host.WorkshopKind, record);
                    int badge = part.Assembly != null ? (Inv.Holds(part.Assembly) ? 2 : 1) : Inv.Badge(part.Entry);
                    rows.Add(new ItemMenuRow(item.Name, -1, item.Icon, SetupString(refused ? 20 + _setupKind : 76 + _setupKind), item.Material, Greyed: refused, Caution: refused, Badge: badge));
                }
                break;
            case 9:
                headers = new List<string> { SetupString(79 + _setupKind), _combineResult == null ? "" : FieldInventory.EquipmentName(_combineResult, _host.ItemName) };
                bool undo = _combining != null && (_combining.Assembly != null || Inv.Badge(_combining.Entry) != 0)
                    || _combineSecond != null && (_combineSecond.Assembly != null || Inv.Badge(_combineSecond.Entry) != 0);
                foreach (int word in new[] { 34, 35, 85 }) rows.Add(new ItemMenuRow(SetupString(word), -1, -1, undo ? SetupString(86) : "", Caution: undo));
                break;
            case 10:
                headers = new List<string> { SetupString(62) };
                foreach (var (entry, empty, help) in new[] { (_blade, 14, 54), (_grip, 15, 55) })
                {
                    GadgetBagEntry? item = entry == null ? null : BagEntry(entry);
                    rows.Add(new ItemMenuRow(item?.Name ?? SetupString(empty), -1, item?.Icon ?? -1, SetupString(help), item?.Material ?? -1));
                }
                foreach (var gem in _assemblyGems)
                {
                    GadgetBagEntry? item = gem == null ? null : BagEntry(gem);
                    rows.Add(new ItemMenuRow(item?.Name ?? SetupString(16), -1, item?.Icon ?? -1, SetupString(56), item?.Material ?? -1));
                }
                rows.Add(new ItemMenuRow(NameString(9), -1, -1, SetupString(57), Greyed: _blade == null || _grip == null));
                break;
            case 11:
            case 12:
            case 13:
                headers = new List<string> { SetupString(_setup == 11 ? 63 : _setup == 12 ? 65 : 67) };
                icons = true;
                var entries = _setup == 13 ? Inv.Gems() : Inv.Parts(null, grips: _setup == 12).ConvertAll(p => p.Entry);
                foreach (var entry in entries)
                {
                    if (_setup == 13 && _assemblyGems.Exists(g => g != null && JsonNode.DeepEquals(g, entry))) continue;
                    var item = BagEntry(entry);
                    bool material = _setup == 11 && !FieldInventory.Works(Content.Data("combining"), _host.WorkshopKind, entry["record"] as JsonObject ?? new JsonObject());
                    bool fits = _setup == 11 ? _grip == null || FieldInventory.Fits(entry, _grip) : _setup != 12 || _blade == null || FieldInventory.Fits(_blade, entry);
                    rows.Add(new ItemMenuRow(item.Name, -1, item.Icon, SetupString(material ? 20 : !fits ? _setup == 11 ? 19 : 18 : _setup == 11 ? 64 : _setup == 12 ? 66 : 68), item.Material, Greyed: material || !fits, Caution: material || !fits));
                }
                break;
            case 14:
                headers = new List<string> { SetupString(62) };
                foreach (int word in new[] { 34, 35, 36 }) rows.Add(new ItemMenuRow(SetupString(word), -1, -1, SetupString(69), Caution: true));
                break;
        }
        if (_setupNote.Length > 0 && _setupCursor < rows.Count) rows[_setupCursor] = rows[_setupCursor] with { Help = _setupNote, Caution = false };
        return (headers, rows, icons);
    }

    private bool StepSetup(Func<string, bool> pressed, int step)
    {
        var (_, rows, _) = SetupPage();
        var result = _workshop.Step(
            pressed, step, rows.Count, i => rows[i].Greyed,
            _blade != null, _grip != null, _assemblyGems.Count,
            Inv.BagCounts()[0] >= WorkshopRules.BagLimits[0], SetupString(51),
            () => SetupHolders().IndexOf(_setupTarget!));
        PlaySound(result.Sound);
        if (result.RepairSound) _host.MenuSound(13);
        if (result.CycleStatPage) _statPage = (_statPage + 1) % 3;
        switch (result.Event)
        {
            case WorkshopEvent.Closed:
                _cursor = 1;
                _host.ShowAshleyModel(true);
                break;
            case WorkshopEvent.ClearAssembly:
                _blade = _grip = null;
                _assemblyGems.Clear();
                break;
            case WorkshopEvent.ClearBlade:
                _blade = null;
                break;
            case WorkshopEvent.ClearGrip:
                _grip = null;
                _assemblyGems.Clear();
                break;
            case WorkshopEvent.ClearGemSlot:
                _assemblyGems[result.Index] = null;
                break;
            case WorkshopEvent.PickBlade:
                _blade = Inv.Parts(null)[result.Index].Entry;
                break;
            case WorkshopEvent.PickGrip:
            {
                _grip = Inv.Parts(null, grips: true)[result.Index].Entry;
                int slots = Int(_grip["record"] as JsonObject, "gem_slots");
                while (_assemblyGems.Count > slots) _assemblyGems.RemoveAt(_assemblyGems.Count - 1);
                while (_assemblyGems.Count < slots) _assemblyGems.Add(null);
                break;
            }
            case WorkshopEvent.PickGem:
                _assemblyGems[_workshop.AssemblySlot - 2] = Inv.Gems().FindAll(g => !_assemblyGems.Exists(selected => selected != null && JsonNode.DeepEquals(selected, g)))[result.Index];
                break;
            case WorkshopEvent.CommitAssemble:
            {
                var bladeRec = _blade!["record"] as JsonObject ?? new JsonObject();
                Inv.Assemble(_blade!, _grip!, _host.ItemName);
                var weapon = Inv.Weapons().Find(w => JsonNode.DeepEquals(w.Blade, bladeRec))!;
                foreach (var gem in _assemblyGems) if (gem != null) Inv.Attach(weapon, gem, _host.ItemName, _host.Refit);
                _blade = _grip = null;
                _assemblyGems.Clear();
                NameWeapon(weapon, assembled: true);
                break;
            }
            case WorkshopEvent.ClearCombineFirst:
                _combining = _combineSecond = null;
                _combineResult = null;
                break;
            case WorkshopEvent.ClearCombineSecond:
                _combineSecond = null;
                _combineResult = null;
                break;
            case WorkshopEvent.PickCombineFirst:
                _combining = CombineList()[result.Index];
                break;
            case WorkshopEvent.PreviewCombineSecond:
                _combineSecond = CombineList()[result.Index];
                _setupNote = Inv.Combine(Content.Data("combining"), _host.WorkshopKind, _host.HasAsset, _host.ItemName, _combining!, _combineSecond, out _combineResult, commit: false, _host.Unequip, _host.TakeOff, _host.Refit);
                if (_combineResult != null) { _setup = 9; _setupCursor = 1; _setupNote = ""; }
                else _host.MenuSound(MenuInvalid);
                break;
            case WorkshopEvent.CommitCombine:
                _setupNote = Inv.Combine(Content.Data("combining"), _host.WorkshopKind, _host.HasAsset, _host.ItemName, _combining!, _combineSecond!, out _, commit: true, _host.Unequip, _host.TakeOff, _host.Refit);
                _combining = _combineSecond = null;
                _combineResult = null;
                break;
            case WorkshopEvent.PickTarget:
                _setupTarget = SetupHolders()[result.Index];
                break;
            case WorkshopEvent.ClearTarget:
                _setupTarget = null;
                break;
            case WorkshopEvent.RenameTarget:
                NameWeapon(SetupHolders()[result.Index]);
                _setupTarget = null;
                break;
            case WorkshopEvent.AttachGem:
                _setupNote = Inv.Attach(_setupTarget!, Inv.Gems()[result.Index], _host.ItemName, _host.Refit);
                _setupTarget = null;
                break;
            case WorkshopEvent.RepairAll:
                Inv.RepairAll(_host.ItemName, _host.OnRepaired);
                break;
            case WorkshopEvent.Disassemble:
                if (_setupKind == 0) _setupNote = Inv.Disassemble(_setupTarget!, _host.ItemName, null, _host.Unequip, _host.Refit);
                else
                {
                    while (Inv.Detach(_setupTarget!, _host.ItemName, _host.Refit) is var taken && taken.StartsWith("The ", StringComparison.Ordinal)) _setupNote = taken;
                    if (_setupNote.Length == 0) _setupNote = SetupString(25);
                }
                _setupTarget = null;
                break;
        }
        RefreshPage();
        return true;
    }

    private List<ItemMenuRow> ItemActions()
    {
        var rows = new List<ItemMenuRow>();
        if (_category == 6)
            foreach (int word in new[] { 667, 671, 673, 675 }) rows.Add(new ItemMenuRow(ItemHelp(word), -1, -1, ItemHelp(word + 1)));
        else
        {
            var entries = CategoryEntries();
            bool inSet = _cursor < entries.Count && Inv.InSet(entries[_cursor]);
            rows.Add(inSet ? new ItemMenuRow(ItemHelp(669), -1, -1, ItemHelp(670)) : new ItemMenuRow(ItemHelp(669), -1, -1, ItemHelp(677), Greyed: true, Caution: true));
            rows.Add(new ItemMenuRow(ItemHelp(671), -1, -1, ItemHelp(672)));
            rows.Add(new ItemMenuRow(ItemHelp(675), -1, -1, ItemHelp(676)));
        }
        if (_actionRefusal.Length > 0 && _itemAction >= 0 && _itemAction < rows.Count) rows[_itemAction] = rows[_itemAction] with { Help = _actionRefusal, Caution = true };
        return rows;
    }

    private void EquipmentAction()
    {
        var entries = CategoryEntries();
        if (_cursor >= entries.Count) { _itemAction = -1; return; }
        var entry = entries[_cursor];
        switch (_itemAction)
        {
            case 0:
            {
                if (!Inv.InSet(entry)) { _host.MenuSound(MenuInvalid); return; }
                _host.MenuSound(MenuSelect);
                var weapons = Inv.Weapons();
                var record = entry["record"] as JsonObject ?? new JsonObject();
                bool isBlade = Str(entry, "kind") == "blades";
                int found = weapons.FindIndex(weapon => JsonNode.DeepEquals(isBlade ? weapon.Blade : weapon.Grip, record));
                _itemAction = -1;
                if (found < 0) return;
                _category = 0;
                _cursor = found;
                return;
            }
            case 1:
                if (Inv.IsWorn(entry)) { _actionRefusal = ItemHelp(664); _host.MenuSound(MenuInvalid); return; }
                if (Inv.InSet(entry)) { _actionRefusal = ItemHelp(665); _host.MenuSound(MenuInvalid); return; }
                _host.MenuSound(28);
                Inv.Equipment.Remove(entry);
                _itemAction = -1;
                _cursor = Math.Min(_cursor, Math.Max(0, CategoryEntries().Count - 1));
                return;
            default:
                _host.MenuSound(MenuSelect);
                _itemAction = -1;
                return;
        }
    }

    private void NameWeapon(WeaponAssembly weapon, bool assembled = false)
    {
        _renaming = weapon;
        _naming.Begin(assembled ? "" : weapon.Name);
        _host.ShowAshleyModel(false);
    }

    private void StepName(Func<string, bool> pressed)
    {
        string fallback = _host.ItemName(Int(_renaming!.Blade, "id"));
        var (outcome, sound) = _naming.Step(pressed, NameString(13).Split('\n'), fallback);
        if (sound == WeaponNamingSound.Change) _host.MenuSound(MenuChange);
        else if (sound == WeaponNamingSound.Select) _host.MenuSound(MenuSelect);
        else if (sound == WeaponNamingSound.Leave) _host.MenuSound(MenuLeave);
        if (outcome == WeaponNamingOutcome.Confirmed)
        {
            _note = Inv.Rename(_renaming!, _naming.Candidate);
            _renaming = null;
        }
        else if (outcome == WeaponNamingOutcome.Cancelled)
            _renaming = null;
        RefreshPage();
    }

    private bool StepMagic(Func<string, bool> pressed, int step)
    {
        _magic.Cursor = _cursor;
        var result = _magic.Step(
            pressed, step,
            _host.Flags[0xB5] != 0,
            _host.TeleportAvailable,
            _host.SavePoint,
            _host.TeleportChoices,
            c => FieldMenuPages.ClassSpells(Content, c, Inv.Spells),
            SpellCastable);
        _cursor = _magic.Cursor;
        PlaySound(result.Sound);
        switch (result.Action)
        {
            case MagicAction.LeavePage:
                _page = -1;
                _host.CoverHud(true);
                break;
            case MagicAction.Teleport:
                if (!_host.Teleport(result.TargetId)) _host.MenuSound(MenuInvalid);
                else { _host.MenuSound(MenuSelect); Show(false); return false; }
                break;
            case MagicAction.CastSpell:
                _note = _host.Cast(result.TargetId);
                if (_note.Length == 0) { Show(false); return false; }
                break;
        }
        RefreshPage();
        return true;
    }

    private bool StepArts(Func<string, bool> pressed, int step)
    {
        _arts.Cursor = _cursor;
        var result = _arts.Step(pressed, step, Inv.Arts, ArtUsable);
        _cursor = _arts.Cursor;
        PlaySound(result.Sound);
        if (result.Action == ArtsAction.UseArt)
        {
            _note = _host.UseArt(result.ArtId);
            if (_note.Length == 0) { Show(false); return false; }
        }
        else if (result.Action == ArtsAction.LeavePage)
        {
            _page = -1;
            _host.CoverHud(true);
        }
        RefreshPage();
        return true;
    }

    private void StepData(Func<string, bool> pressed, int step)
    {
        if (step != 0) { _cursor = 1 - _cursor; _host.MenuSound(MenuChange); }
        if (pressed("ps_circle"))
        {
            if (_cursor == 0 && _host.SavePoint == 0) { _host.MenuSound(MenuInvalid); return; }
            _host.MenuSound(MenuSelect);
            if (_cursor == 0) _host.OpenCardsSave(_host.SavePoint, access: true);
            else { _dataLoading = true; _host.OpenCardsLoad(fadeOut: true); }
        }
        else if (pressed("ps_triangle") || pressed("ps_cross")) { _page = -1; _host.MenuSound(MenuLeave); }
    }

    /// <summary>
    /// The retail's question when the player ends a chest that still holds things: YES leaves it, NO stays
    /// (m_014, g_0194). The chest's list loses the cursor while the question stands.
    /// </summary>
    private bool StepChestPrompt(Func<string, bool> pressed, int step)
    {
        if (step != 0) { _cursor = (_cursor + step + 2) % 2; _host.MenuSound(MenuChange); }
        if (pressed("ps_circle"))
        {
            if (_cursor == 0)
            {
                _chestLeaving = false;
                _hasChest = false;
                _host.SystemBoxText = "";
                Show(false);
                return false;
            }
            _chestLeaving = false;
            _host.SystemBoxText = "";
            _host.MenuSound(MenuLeave);
        }
        else if (pressed("ps_triangle") || pressed("ps_cross"))
        {
            _chestLeaving = false;
            _host.SystemBoxText = "";
            _host.MenuSound(MenuLeave);
        }
        RefreshPage();
        return true;
    }

    private string Use(int id)
    {
        if (_host.Ashley is not { } ashley) return "";
        var definition = Content.Data("consumables")?[id.ToString()] as JsonObject;
        if (definition == null || definition.Count == 0) return $"The {_host.ItemName(id)} cannot be used here.";
        if (definition["grimoire"]?.GetValue<bool>() ?? false) return Read(id, Int(definition, "action"));
        _host.Acted(Int(definition, "action"));
        bool seeing = definition["effects"] is JsonArray effects && effects.Count > 0 && Int(effects[0] as JsonObject, "effect") == 33;
        _host.PlayConsumableEffect(Int(definition, "visual"), seeing);
        int hp = ashley.Hp, mp = ashley.Mp, risk = ashley.Risk;
        uint status = ashley.Status;
        var outcome = _host.UseBattleAction(Int(definition, "action"));
        if (--Inv.Items[id] <= 0) Inv.Items.Remove(id);
        return FieldMenuPages.DescribeConsumableOutcome(_host.ItemName(id), ashley, hp, mp, risk, status, outcome);
    }

    private string Read(int id, int action)
    {
        action = MagicMenuState.GrimoireSpell(action, Inv.Spells);
        var spells = Content.Data("spells")?["actions"] as JsonObject;
        string name = Str(spells?[action.ToString()] as JsonObject, "name", $"spell {action}");
        if (Inv.Spells.Contains(action)) return $"{name} is already known.";
        Inv.Spells.Add(action);
        if (--Inv.Items[id] <= 0) Inv.Items.Remove(id);
        _learned = name;
        return "";
    }

    private BattleFighter? StatusWho => _statusWho != null && _host.StatusFighters().Contains(_statusWho) ? _statusWho : _host.Ashley;

    private bool StepStatus(Func<string, bool> pressed)
    {
        var who = StatusWho;
        var fighters = _host.StatusFighters();
        int limbCount = who != null ? FieldMenuPages.StatusLimbs(Content, who).Count : 0;
        int iconCount = who != null ? who.StatusIcons().Count : 0;
        var step = _status.Step(
            pressed,
            _host.IsActionPressed,
            hasFighter: who != null,
            isAshley: who != null && who == _host.Ashley,
            limbCount: limbCount,
            iconCount: iconCount,
            fighterCount: fighters.Count,
            currentSlot: _slot,
            currentStatPage: _statPage,
            hasWornInSlot: s => Worn(s) != null,
            indexOfLimb: idx => who!.IndexOfLimb(idx));

        if (step.Sound == StatusScreenSound.Change) _host.MenuSound(MenuChange);
        else if (step.Sound == StatusScreenSound.Select) _host.MenuSound(MenuSelect);
        else if (step.Sound == StatusScreenSound.Leave) _host.MenuSound(MenuLeave);
        else if (step.Sound == StatusScreenSound.Invalid) _host.MenuSound(MenuInvalid);

        if (step.NewSlot is { } ns) _slot = ns;
        if (step.NewStatPage is { } np) _statPage = np;
        if (step.ResetChosenFromSlot && _host.Ashley is { } owner)
            _status.Chosen = Math.Clamp(owner.ShownLimb(SlotLimbs[_slot]), 0, Math.Max(0, FieldMenuPages.StatusLimbs(Content, owner).Count - 1));
        if (step.TurnYaw != 0 || step.TurnPitch != 0) _host.Items.TurnModel(step.TurnYaw, step.TurnPitch);
        if (step.FighterDelta != 0 && who != null && fighters.Count > 1)
        {
            int at = 0;
            for (int i = 0; i < fighters.Count; i++) if (fighters[i] == who) { at = i; break; }
            var next = fighters[(at + (step.FighterDelta > 0 ? 1 : fighters.Count - 1)) % fighters.Count];
            _statusWho = next;
            _host.ShowStatusModel(next, next == _host.Ashley);
            _status.Chosen = Math.Min(_status.Chosen, Math.Max(0, FieldMenuPages.StatusLimbs(Content, next).Count - 1));
        }
        if (step.Action == StatusScreenAction.CloseMenu) { Show(false); return false; }
        if (step.Action == StatusScreenAction.LeavePage) { _page = -1; _host.ShowAshleyModel(false); }
        RefreshPage();
        return true;
    }

    public bool Step(Func<string, bool> pressed)
    {
        if (!_visible) return false;
        if (_page == Chest && _chestHeld.Count > 0)
        {
            _chestHeld.RemoveWhere(button => !_host.IsActionPressed(button));
            var input = pressed;
            pressed = button => !_chestHeld.Contains(button) && input(button);
        }
        if (_host.SettingsVisible) return true;
        if (_renaming != null) { StepName(pressed); return true; }
        if (_page == Options) { _page = -1; RefreshPage(); return true; }
        if (_host.CardsOpen)
        {
            if (_host.StepCards(pressed) is var result && result != 0)
            {
                if (_loadingGame) { _loadingGame = false; _host.AfterCardLoaded(result > 0); Show(false); return false; }
                if (_dataLoading) { _dataLoading = false; if (result > 0) { _host.AfterCardLoaded(true); Show(false); return false; } RefreshPage(); return true; }
                if (_page == Data) { RefreshPage(); return true; }
                if (_page == Container) { Show(false); return false; }
                _page = -1;
            }
            RefreshPage();
            return true;
        }
        int step = (pressed("ps_down") ? 1 : 0) - (pressed("ps_up") ? 1 : 0);
        if (_page < 0 && _shortcut) { Show(false); return false; }
        if (_page < 0)
        {
            int was = _row;
            if (step != 0) do _row = (_row + step + Rows.Length) % Rows.Length; while (!Usable(_row));
            if (_row != was) { _host.MenuSound(MenuChange); _artsRefused = false; }
            bool refuse = pressed("ps_circle") && _row == Arts && !_host.BattleDrawn && !(_artsRefused && _host.SystemBoxText.Length > 0);
            if (pressed("ps_circle") && !refuse) _host.MenuSound(MenuSelect);
            else if (pressed("ps_triangle") || pressed("ps_cross")) _host.MenuSound(MenuLeave);
            if (refuse)
            {
                _host.MenuSound(MenuInvalid);
                var text = Content.Data("battle_text");
                string reason = Str((text?["menu_reasons"] as JsonArray)?[2] as JsonObject, "text");
                _host.Message(RetailText.Fill(text?["menu_refusal"] as JsonObject, new[] { reason }), header: 1, lines: 4, frames: 90, centred: false);
                _artsRefused = true;
                RefreshPage();
                return true;
            }
            if (pressed("ps_circle") && _row == Arts && _artsRefused) { _host.SystemBoxText = ""; _artsRefused = false; }
            if (pressed("ps_circle") && _row == Magic) { _magic.MagicClass = -1; _host.CoverHud(true, window: true); }
            if (pressed("ps_circle") && _row == Arts) { _arts.Category = Math.Max(1, _host.Ashley?.Category ?? 1); _arts.ViewingCategories = false; _host.CoverHud(true, window: true); }
            if (pressed("ps_circle"))
            {
                _page = _row; _cursor = 0; _note = ""; _topic = -1; _abilities.Kind = -1;
                if (_page == Abilities) _host.CoverHud(true, window: true);
                if (_page == Data) { _cursor = 0; _host.Items.Enter(); _host.ShowAshleyModel(false); }
                if (_page == Options) _host.OpenSettings();
                if (_page == Items) { _category = ItemOptionsCategory; _host.Items.Enter(); _host.ShowAshleyModel(true); }
                if (_page == Map && Content.Data("map_menu") != null) _map.Open(Content, _host.RoomScene, _host.Zone, _host.Map, Inv.Visited, _host.EnteredMarker, 0, _host.CameraYaw);
                if (_page == Status && Content.Data("status_menu") != null) { _status.Open(); _statusWho = null; _host.Items.Enter(); _host.ShowAshleyModel(true); }
            }
            else if (pressed("ps_triangle") || pressed("ps_cross")) { Show(false); return false; }
        }
        else if (_page == Items && _equip > 0)
        {
            if (_equip == 1)
            {
                if (step != 0) { _slot = (_slot + step + 8) % 8; _host.MenuSound(MenuChange); }
                if (pressed("ps_circle")) { _equip = 2; _cursor = 0; _host.MenuSound(MenuSelect); }
                else if (pressed("ps_triangle") || pressed("ps_cross")) { _equip = 0; _cursor = 0; _host.MenuSound(MenuLeave); }
            }
            else
            {
                var candidates = SlotCandidates(_slot);
                int count = candidates.Count + 1;
                if (step != 0 && count > 1) { _cursor = (_cursor + step + count) % count; _host.MenuSound(MenuChange); }
                if (pressed("ps_square")) _statPage = (_statPage + 1) % 3;
                if (pressed("ps_circle"))
                {
                    _host.MenuSound(_slot is 0 or 1 ? (_cursor == 0 ? 0x22 : 0x21) : MenuSelect);
                    if (_cursor > 0)
                    {
                        var choice = candidates[_cursor - 1];
                        if (_slot == 0) _host.Equip((WeaponAssembly)choice);
                        else _host.Wear((JsonObject)choice, _slot is 2 or 3 ? SlotLimbs[_slot] : null);
                    }
                    _equip = 1;
                }
                else if (pressed("ps_triangle") || pressed("ps_cross")) { _equip = 1; _host.MenuSound(MenuLeave); }
            }
        }
        else if (_page == Data) StepData(pressed, step);
        else if (_page == Map && Content.Data("map_menu") != null)
        {
            int left = _map.Step(Content, _host.RoomScene, _host.Zone, _host.Map, Inv.Visited, _host.EnteredMarker, pressed, _host.IsActionPressed, _host.CameraYaw, _host.MenuSound);
            if (left == 2) { Show(false); return false; }
            if (left == 1) _page = -1;
        }
        else if (_page == Status && Content.Data("status_menu") != null) { if (!StepStatus(pressed)) return false; }
        else if (_page == Reclaim) { _reclaim.Cursor = _cursor; ApplyReclaim(_reclaim.Step(pressed, step, Remaining)); }
        else if (_page == Abilities)
        {
            _abilities.Cursor = _cursor;
            var (leave, sound) = _abilities.Step(pressed, step, k => AbilitiesMenuState.KindAbilities(k, Inv.Abilities), Inv.ChainButtons, Inv.DefenseButtons);
            _cursor = _abilities.Cursor;
            PlaySound(sound);
            if (leave) { _page = -1; _host.CoverHud(true); }
        }
        else if (_page == Items && _setup >= 0) return StepSetup(pressed, step);
        else if (_page == Items)
        {
            if (_itemAction >= 0 && !pressed("ps_circle"))
            {
                int actions = ItemActions().Count;
                if (step != 0) { _itemAction = (_itemAction + step + actions) % actions; _actionRefusal = ""; _host.MenuSound(MenuChange); }
                if (pressed("ps_triangle") || pressed("ps_cross")) { _itemAction = -1; _actionRefusal = ""; _host.MenuSound(MenuLeave); }
                RefreshPage();
                return true;
            }
            int across = (pressed("ps_right") || pressed("ps_r1") ? 1 : 0) - (pressed("ps_left") || pressed("ps_l1") ? 1 : 0);
            if (across != 0) { _category = (_category + across + 8) % 8; _cursor = 0; _host.MenuSound(MenuChange); }
            var rows = CategoryRows();
            if (rows.Count > 1 && step != 0) { _cursor = (_cursor + step + rows.Count) % rows.Count; _host.MenuSound(MenuChange); }
            if (pressed("ps_circle") && rows.Count > 0)
            {
                bool equipmentAction = _category is 1 or 2 or 5 && _itemAction >= 0;
                if (!equipmentAction) _host.MenuSound(_category == 6 && _itemAction is 1 or 2 ? 28 : MenuSelect);
                if (equipmentAction) EquipmentAction();
                else if (_category is 1 or 2 or 5) { _itemAction = 0; _actionRefusal = ""; }
                else if (_category == ItemOptionsCategory)
                {
                    if (_cursor == 0) { _equip = 1; _slot = 0; }
                    else { _setup = 0; _setupCursor = 0; _setupNote = ""; _host.ShowAshleyModel(false); }
                    _cursor = 0;
                }
                else if (_category == 6 && _itemAction < 0) _itemAction = 0;
                else if (_category == 6 && _itemAction != 0)
                {
                    var items = Consumables();
                    if (_cursor < items.Count && _itemAction is 1 or 2)
                    {
                        int id = items[_cursor];
                        if (_itemAction == 2 || --Inv.Items[id] <= 0) Inv.Items.Remove(id);
                        _cursor = Math.Min(_cursor, Math.Max(0, Consumables().Count - 1));
                    }
                    _itemAction = -1;
                }
                else if (_category == 6)
                {
                    _itemAction = -1;
                    var items = Consumables();
                    if (_cursor < items.Count)
                    {
                        int id = items[_cursor];
                        var definition = Content.Data("consumables")?[id.ToString()] as JsonObject ?? new JsonObject();
                        bool grimoire = definition["grimoire"]?.GetValue<bool>() ?? false;
                        _learned = "";
                        Show(false);
                        if (grimoire)
                        {
                            int spell = MagicMenuState.GrimoireSpell(Int(definition, "action"), Inv.Spells);
                            if (!Inv.Spells.Contains(spell) && _host.Cast(spell, () => Read(id, spell)).Length == 0) return false;
                            _note = Use(id);
                            if (_learned.Length > 0) _host.Announce(23, _learned);
                            else if (_note.Length > 0) _host.Message(_note, centred: false);
                            return false;
                        }
                        if (!_host.AimConsumable(definition, () => Use(id)))
                        {
                            string note = Use(id);
                            if (definition.ContainsKey("name")) _host.Announce(27, Str(definition, "name"));
                            else if (note.Length > 0) _host.Message(note, centred: false);
                        }
                        return false;
                    }
                }
            }
            else if (pressed("ps_triangle") || pressed("ps_cross")) { _page = -1; _host.MenuSound(MenuLeave); }
        }
        else
        {
            if (_page == Chest && _hasChest)
            {
                if (_chestLeaving) return StepChestPrompt(pressed, step);
                int count = _host.ChestCount();
                if (count > 1 && step != 0) { _cursor = (_cursor + step + count) % count; _host.MenuSound(MenuChange); }
                if (pressed("ps_circle") && count > 0)
                    _host.MenuSound(_host.TakeFromChest(Math.Min(_cursor, count - 1)) ? 13 : MenuInvalid);
                else if (pressed("ps_square"))
                {
                    int before = count;
                    for (int i = 0; i < _host.ChestCount();) if (!_host.TakeFromChest(i)) i++;
                    _host.MenuSound(_host.ChestCount() < before ? 13 : MenuInvalid);
                }
                else if (pressed("ps_triangle") || pressed("ps_cross"))
                {
                    // The retail asks before it leaves a chest that still holds things (m_014).
                    _chestLeaving = true;
                    _cursor = 0;
                    _host.MenuSound(MenuLeave);
                    RefreshPage();
                    return true;
                }
                count = _host.ChestCount();
                if (count == 0) { _hasChest = false; Show(false); return false; }
                _cursor = Math.Min(_cursor, count - 1);
                RefreshPage();
                return true;
            }
            if (_page == Container) { bool open = StepContainer(pressed, step); RefreshPage(); return open; }
            if (_page == Manual)
            {
                var topics = Arr("manual", "topics");
                int topicCount = topics?.Count ?? 0;
                if (_topic < 0)
                {
                    if (step != 0 && topicCount > 0) _cursor = (_cursor + step + topicCount) % topicCount;
                    if (pressed("ps_circle")) { _topic = _cursor; _scroll = 0; }
                    else if (pressed("ps_triangle") || pressed("ps_cross")) _page = -1;
                }
                else
                {
                    int lineCount = ((topics?[_topic] as JsonObject)?["lines"] as JsonArray)?.Count ?? 0;
                    _scroll = Math.Clamp(_scroll + step, 0, Math.Max(0, lineCount - ManualLines));
                    if (pressed("ps_triangle") || pressed("ps_cross")) _topic = -1;
                }
                RefreshPage();
                return true;
            }
            if (_page == Magic && Content.Data("magic_menu") != null) return StepMagic(pressed, step);
            if (_page == Arts) return StepArts(pressed, step);
            if (_page == Magic && pressed("ps_circle") && Inv.Spells.Count > 0)
            {
                _note = _host.Cast(Inv.Spells[Math.Min(_cursor, Inv.Spells.Count - 1)]);
                if (_note.Length == 0) { Show(false); return false; }
            }
            else if (pressed("ps_triangle") || pressed("ps_cross")) { _page = -1; _note = ""; }
        }
        RefreshPage();
        return true;
    }

    public void RefreshPage()
    {
        bool reclaimList = _visible && _page == Reclaim && _reclaim.Stage is 1 or 2;
        bool artsList = _visible && _page == Arts && Content.Data("break_arts") != null;
        bool magicList = _visible && _page == Magic && Content.Data("magic_menu") != null;
        artsList |= magicList;
        SetListVisible(_visible && (_page < 0 || _page == Abilities) || reclaimList || artsList);
        bool itemMenu = _visible && _page == Items;
        if (!itemMenu && _page != Items && _page != Container && _page != Status) _host.ShowAshleyModel(false);
        if (_page == Chest || _bagDimmed) { _bagDimmed = _visible && _page == Chest; _host.DimField(_bagDimmed ? 0.55f : 0); }
        bool asking = _visible && _page == Container && _box.Stage == -1;
        bool statusPage = _visible && _page == Status && Content.Data("status_menu") != null;
        bool itemsVisible = itemMenu || statusPage || _visible && (_renaming != null || _page == Container && !asking || _page == Data || _host.CardsOpen);
        _host.Items.Visible = (itemsVisible);

        if (asking)
        {
            SetListVisible(true);
            SetListPrompt(new[] { CheckString(1), CheckString(2) }, _cursor, (194, 148));
            if (_host.SystemBoxText.Length == 0) { _host.OpenSystemBox(4, 1, centred: false); _host.SystemBoxText = CheckString(0); }
        }
        if (statusPage && _host.Ashley != null)
        {
            if (_status.EquipStage == 0) _host.Items.SetStatus(FieldMenuPages.BuildStatusScreen(Content, StatusWho!, StatusWho == _host.Ashley, _status));
            else if (_status.EquipStage == 1) ShowSlots(StatusWho?.Name ?? ItemMenuString(12 + _slot), strip: false);
            else _host.Items.SetList(ItemMenuString(12 + _slot), new List<ItemMenuRow> { SlotRow(_slot) }, 0, SlotStats(_slot, Worn(_slot)));
        }
        if (_visible && _page == Data && !_host.CardsOpen && Content.Data("memory_card") != null)
        {
            var (dataHeader, dataRows, playLabel, playTime) = FieldMenuPages.BuildDataPage(Content, _host.PlayFrames);
            _host.Items.SetData(dataHeader, dataRows, _cursor, playLabel, playTime);
        }
        var commands = Arr("battle_text", "menu");
        if (_visible && _host.CardsOpen)
        {
            string dataTitle = commands != null && Data < commands.Count ? Str(commands[Data] as JsonObject, "text", "DATA") : "DATA";
            _host.Items.SetHeader(_loadingGame ? "" : _page == Container ? BoxString(0) : dataTitle);
        }
        else if (_visible && _page == Container) DrawContainer();
        else if (itemsVisible && _page != Data && !statusPage && _renaming == null)
        {
            string header = commands != null && Items < commands.Count ? Str(commands[Items] as JsonObject, "text", "ITEMS") : "ITEMS";
            int carried = _category < 7 ? Inv.BagCounts()[_category] : 0;
            string count = _category < 7 ? $"{carried}/{WorkshopRules.BagLimits[_category],3}" : "";
            if (_setup >= 0)
            {
                var (headers, setupRows, icons) = SetupPage();
                ItemMenuStats? stats = null;
                JsonObject? record = _setup == 9 ? _combineResult?["record"] as JsonObject
                    : _setup is 7 or 8 && _setupCursor < CombineList().Count ? CombineList()[_setupCursor].Record : null;
                if (record != null)
                {
                    stats = _setupKind == 0 ? SlotStats(0, new WeaponAssembly(record, new JsonObject(), "", new JsonObject()))
                        : SlotStats(_setupKind == 1 ? 1 : Int(record, "category") switch { 2 => 2, 3 => 4, 4 => 5, _ => 6 }, record);
                }
                if (_setup is >= 10 and <= 14)
                    stats = SlotStats(0, new WeaponAssembly(_blade?["record"] as JsonObject ?? new JsonObject(), _grip?["record"] as JsonObject ?? new JsonObject(), "", new JsonObject()));
                _host.Items.SetSetup(headers, setupRows, _setupCursor, icons, _setupCommand == Repair && _setup == 4 ? 146 : -1, _setup == 5 ? SetupString(46) : "", stats, _setup == 10);
            }
            else if (_equip == 1) ShowSlots(ItemMenuString(12 + _slot), strip: true);
            else if (_equip == 2)
            {
                var candidates = SlotCandidates(_slot);
                var rows = new List<ItemMenuRow> { SlotRow(_slot) };
                foreach (var candidate in candidates) rows.Add(_slot == 0 ? WeaponRow((WeaponAssembly)candidate) : ArmourRow((JsonObject)candidate));
                object? chosen = _cursor > 0 && _cursor <= candidates.Count ? candidates[_cursor - 1] : Worn(_slot);
                _host.Items.SetList(ItemMenuString(12 + _slot), rows, _cursor, SlotStats(_slot, chosen));
            }
            else _host.Items.Set(header, _category, ItemMenuString(_category), count, CategoryRows(), _cursor, true, _itemAction >= 0 ? ItemActions() : null, Math.Max(0, _itemAction));
        }
        if (_renaming != null)
            _host.Items.SetNaming(new ItemMenuNaming(_naming.Value, _naming.Caret, NameString(13).Split('\n'),
                new[] { NameString(9), NameString(10), NameString(11), NameString(12) }, _naming.Column, _naming.Row, _naming.Command,
                NameString(5, _naming.Candidate), new[] { NameString(6), NameString(7), NameString(8) }, _naming.Answer));
        bool bagVisible = _visible && _page == Chest && _hasChest;
        SetBagVisible(bagVisible);
        if (!_visible) return;
        if (bagVisible) SetBag(_host.ChestEntries(), _cursor, Inv.BagCounts(), !_chestLeaving);
        if (_chestLeaving)
        {
            SetListVisible(true);
            SetListPrompt(new[] { CheckString(1), CheckString(2) }, _cursor, (194, 148));
            _host.OpenSystemBox(4, 1, centred: false);
            _host.SystemBoxText = Str(Content.Data("gadget_bag"), "leave");
        }

        bool abilityList = _page == Abilities;
        bool panel = _renaming == null && _page >= 0 && !statusPage && !(_page == Map && Content.Data("map_menu") != null) && _page != Chest && _page != Container && _page != Data && _page != Reclaim && !artsList && _page != Items && !abilityList;
        if (_page < 0)
            SetList(FieldMenuPages.BuildCommandList(Content, _row, _host.BattleDrawn, Usable));
        else if (magicList)
            SetList(FieldMenuPages.BuildMagicPage(Content, _magic.MagicClass, _cursor, _magic.Scroll, _shortcut, _host.Flags, _host.TeleportAvailable, _host.TeleportChoices, _host.CanTeleport, _host.TeleportCost, Inv.Spells, SpellCastable));
        else if (artsList)
            SetList(FieldMenuPages.BuildArtsPage(Content, _arts.Category, _arts.ViewingCategories, _cursor, _shortcut, _host.BattleDrawn, _host.Ashley?.Category ?? 0, Inv.Arts, _host.ArtKills, ArtUsable));
        else if (reclaimList)
            SetList(FieldMenuPages.BuildReclaimPage(Content, _reclaim.Stage, _reclaim.Kind, _cursor, _reclaim.Reclaimable));
        else if (abilityList && Content.Data("battle_abilities") != null)
            SetList(FieldMenuPages.BuildAbilitiesPage(Content, _abilities.Kind, _cursor, _shortcut, Inv.Abilities, Inv.ChainButtons, Inv.DefenseButtons, _host.AbilitiesReclaimed, _host.AbilityPoints));
        _map.Visible = _visible && _page == Map;

        var lines = new List<string>();
        if (_page < 0)
            for (int i = 0; i < Rows.Length; i++) lines.Add((i == _row ? "> " : "  ") + Rows[i] + (Usable(i) ? "" : "  (not yet)"));
        else if (_page == Magic)
        {
            lines.Add("Magic");
            var spells = Content.Data("spells")?["actions"] as JsonObject;
            for (int i = 0; i < Inv.Spells.Count; i++)
            {
                var spell = spells?[Inv.Spells[i].ToString()] as JsonObject;
                lines.Add((i == _cursor ? "> " : "  ") + $"{Str(spell, "name", "?")}  MP {Int(spell, "cost")}");
            }
        }
        else if (_page == Arts)
        {
            lines.Add("Break Arts");
            var spells = Content.Data("spells")?["actions"] as JsonObject;
            for (int i = 0; i < Inv.Arts.Count; i++)
            {
                var art = spells?[Inv.Arts[i].ToString()] as JsonObject;
                lines.Add((i == _cursor ? "> " : "  ") + $"{Str(art, "name", "?")}  HP {Int(art, "cost")}");
            }
        }
        else if (_page == Abilities)
        {
            string Name(int id) => id == 0 ? "-" : Str(Content.Data("abilities")?[id.ToString()] as JsonObject, "name", $"action {id}");
            string[] buttons = { "Circle", "Triangle", "Square" };
            lines.Add("Chain Abilities");
            for (int i = 0; i < 3; i++) lines.Add($"  {buttons[i],-9} {Name(_host.ChainSlots[i])}");
            lines.Add("Defense Abilities");
            for (int i = 0; i < 3; i++) lines.Add($"  {buttons[i],-9} {Name(_host.DefenseSlots[i])}");
        }
        else if (_page == Map)
        {
            var names = Arr("area_names", "list");
            int scene = _map.Scene;
            string areaTitle = names != null && scene >= 0 && scene < names.Count ? names[scene]?.GetValue<string>() ?? "Map" : "Map";
            lines.Add(areaTitle + (MapCanvasRoom.VisitedAreas(Content, _host.RoomScene, Inv.Visited).Count > 1 ? "   (Square: next area)" : ""));
            lines.Add(_map.RoomName);
        }
        else if (_page == Score)
            lines.AddRange(FieldMenuPages.BuildScoreLines(_host.Flags, Inv.Visited.Count, Inv.Arts.Count));
        else if (_page == Data) lines.Add("Data");
        else if (_page == Manual)
        {
            var topics = Arr("manual", "topics");
            if (_topic < 0 && topics != null)
            {
                lines.Add("Quick Manual");
                for (int i = 0; i < topics.Count; i++) lines.Add((i == _cursor ? "> " : "  ") + $"{i + 1,2}. {FieldMenuPages.TopicName(Str(topics[i] as JsonObject, "title"))}");
            }
            else if (topics != null && _topic >= 0 && _topic < topics.Count && (topics[_topic] as JsonObject)?["lines"] is JsonArray text)
            {
                for (int i = _scroll; i < text.Count && i < _scroll + ManualLines; i++) lines.Add(text[i]?.GetValue<string>() ?? "");
                if (text.Count > ManualLines) lines.Add($"   ({_scroll + 1}-{Math.Min(text.Count, _scroll + ManualLines)} of {text.Count})");
            }
        }
        if (_note.Length > 0) { lines.Add(""); lines.Add(_note); }
        RenderPanel(panel, lines, _page == Manual && _topic >= 0 ? _topic : -1, _scroll);
    }
}
