// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using Wol.Engine.Display;
using Wol.Engine.Flow;
using Wol.Engine.Host;
using Wol.Engine.Imaging;
using Wol.Engine.PS1;
using Wol.Engine.World;
using Wol.Games.Vagrant.Audio;
using Wol.Games.Vagrant.Battle;
using Wol.Games.Vagrant.Installation;
using Wol.Games.Vagrant.Runtime;

namespace Wol.Games.Vagrant.Field;

/// <summary>
/// 100% Godot-free field gameplay controller hosted directly by <see cref="VagrantApp"/> over
/// <see cref="IGameHost"/> and <see cref="IPortableFieldPresentation"/> (parallel to Saga's <c>FieldMapState</c>).
/// Drives room loading, actors, events, real-time battle, menus, effects, weather, traps, crates, audio, and endings.
/// </summary>
public sealed class VagrantFieldController : IFieldHost, IFieldEventHost, IFieldMenuHost, IFieldBattleHost<FieldActor>, IRoomConditionContext, IFlowPresentation<EventCommand>, IDisposable
{
    public const float VisibleLines = 224f;
    public const float PixelAspect = 2.3125f * 3f / 4f / 1.99f;
    public const int AnnounceFrames = 120;
    public const uint EffectLayer = 1u << 19;
    private static readonly string[] BattleButtons =
    {
        "ps_circle", "ps_cross", "ps_left", "ps_right", "ps_triangle", "ps_square",
        "ps_up", "ps_down", "ps_l1", "ps_r1", "ps_l2", "ps_r2", "ps_start", "ps_select",
    };

    private readonly IGameHost _host;
    private readonly FieldContent _content;
    private readonly Action<Func<ResultsPresenter, long>?, int, int, Func<JsonObject?>?, Action<int>?> _onEnding;
    private readonly Action _onReturnToTitle;

    private PortableStageMount _stage;
    private IPortableFieldPresentation _field;
    private bool _stageLoaded;
    private readonly IScreenOverlay _hudOverlay;
    private readonly IScreenOverlay _menuOverlay;
    private readonly IScreenOverlay _itemOverlay;
    private readonly IScreenOverlay _mapOverlay;
    private readonly IScreenOverlay _cardOverlay;
    private readonly IScreenOverlay _cardBannerOverlay;
    private readonly IScreenOverlay _systemOverlay;
    private readonly IScreenOverlay _minimapOverlay;
    private readonly IScreenOverlay _battleHudOverlay;
    private readonly IModelPreviewStage _previewStage;

    private readonly FieldSession _session = new();
    private readonly EventInterpreter _events;
    private readonly FieldEventPresenter _eventPresenter;
    private readonly FieldMenuController _menu;
    private readonly ItemMenuController _menuItems;
    private readonly MemoryCardController<JsonObject> _menuCards;
    private readonly SystemBoxPresenter _systemBox;
    private readonly MinimapPresenter _minimap;
    private readonly HudLetteringLayout? _lettering;
    private readonly VagrantSoundDriver _driver;
    private readonly VibrationDriver _vibration;

    public readonly GameplayCamera Gameplay = new();
    private readonly RoomCollision _collision = new();
    private readonly RoomMechanics _mechanics = new();
    private readonly RoomCrates _crates = new();
    private readonly RoomConditions _conditions = new();
    private readonly PaletteTransforms _palettes = new();
    private readonly WeatherState _rain = new();
    private readonly RoomTraps _traps = new();
    private readonly WeaponTrails _trails = new();
    public readonly PlayRecord Record = new();
    public readonly FieldInventory Inventory = new();

    public readonly Dictionary<string, FieldActor> Actors = new(StringComparer.Ordinal);
    public FieldActor? Player => Actors.GetValueOrDefault("slot:0");
    public FieldBattleController<FieldActor>? Battle { get; private set; }
    private FieldPlayer? _control;

    public int Zone { get; private set; }
    public int Map { get; private set; }
    public JsonObject? RoomDocument { get; private set; }
    public bool Controlled { get; private set; }
    public bool HudShown { get; private set; }
    public long PlayFrames { get; private set; }
    public int SavePoint { get; private set; }
    public int ContainerLocation { get; private set; } = 0x40;
    public int WorkshopKind => RoomDocument?["workshop"]?.GetValue<int>() ?? 0;
    public bool Workshop => FieldSession.IsWorkshopRoom(_content, RoomDocument, Zone, Map);
    public int EnteredMarker { get; private set; } = -1;
    public uint Options { get; set; } = 0xFF;
    public int FrameStep { get; set; } = 2;
    public int ActClock { get; set; }
    public int BattleClock { get; set; }
    public int Mending { get; set; }

    private bool _oddFrame;
    private bool _lookAround;
    private bool _cutaway = true;
    private float _roomNear = -1f;
    private float _eventNear = 64f, _eventFar = 4096f;
    private (int X, int Z) _tile = (-1, -1);
    private (int X, int Z, float Facing, int Level) _arrival = (4, 2, 2048, 0);
    private JsonObject? _door;
    private int _messageFrames;
    private bool _inventoryLoaded;
    private readonly HashSet<int> _hiddenGroups = new();
    private (string Name, bool FirstPerson, int Mask)[]? _roomGroups;
    private readonly List<FieldEffect> _effects = new();
    private readonly HashSet<string> _manualAtlases = new(StringComparer.Ordinal);
    private readonly List<JsonObject> _dropped = new();
    private readonly Dictionary<FieldActor, (int Frames, Vector3 Light)> _fading = new();
    private JsonObject? _menuChest;
    private FieldEffect? _eventEffect;
    private bool _reclaimCheck;
    private string _musicAsset = "";
    private float _musicLevel = 1f;
    private bool _disposed;
    private (int[][] Records, Vector3 Colour)? _lightMap;
    private Dictionary<(int, int), List<(int Y, Vector3 Color)>>? _floorLight;
    public static readonly Vector3 AshleyGlow = new(0.3f, 1.3f, 2.0f);

    public VagrantFieldController(
        IGameHost host,
        FieldContent content,
        int startZone,
        int startMap,
        JsonObject? pendingSave,
        Action<Func<ResultsPresenter, long>?, int, int, Func<JsonObject?>?, Action<int>?> onEnding,
        Action onReturnToTitle)
    {
        _host = host;
        _content = content;
        _onEnding = onEnding;
        _onReturnToTitle = onReturnToTitle;
        _events = new EventInterpreter(this);
        _eventPresenter = new FieldEventPresenter(this);
        _vibration = new VibrationDriver((w, s) => _host.SetJoyVibration(w, s, 0.1f));
        _driver = new VagrantSoundDriver(_host.CreatePs1AudioSandbox, _host.CreatePcmAudioOutput(VagrantSoundDriver.SampleRate, 0.15f));
        try
        {
            _driver.Boot(
                _content.Read("SLUS_010.40"),
                _content.Read("SOUND/WAVE0000.DAT"),
                _content.Read("SOUND/WAVE0005.DAT"),
                _content.Read("SOUND/WAVE0200.DAT"),
                _content.Read("SE/EFFECT00.DAT"));
        }
        catch (Exception error) when (error is IOException or InvalidDataException) { }
        _lettering = _content.Data("hud")?["font"] is JsonObject lbl
            ? new HudLetteringLayout(ReadIntArray(lbl["widths"] as JsonArray), ReadIntArray(lbl["columns"] as JsonArray), ReadIntArray(lbl["kerning"] as JsonArray))
            : null;

        _stage = _host.CreateStageMount("Field", inSubViewport: false);
        _field = _stage.Field;
        _hudOverlay = _host.CreateScreenOverlay("FieldHud", 5);
        _battleHudOverlay = _host.CreateScreenOverlay("BattleHud", 6);
        _minimapOverlay = _host.CreateScreenOverlay("Minimap", 7);
        _systemOverlay = _host.CreateScreenOverlay("SystemBox", 8);
        _menuOverlay = _host.CreateScreenOverlay("FieldMenu", 9);
        _itemOverlay = _host.CreateScreenOverlay("ItemMenu", 10);
        _mapOverlay = _host.CreateScreenOverlay("FieldMap", 10);
        _cardOverlay = _host.CreateScreenOverlay("MemoryCard", 11);
        _cardBannerOverlay = _host.CreateScreenOverlay("MemoryCardBanner", 12);
        _previewStage = _host.CreateModelPreviewStage("PreviewStage", 10, 640, 576, 2f * MathF.Atan(128f / 512f) * (180f / MathF.PI), 0.05f, 4096f / MapConversion.UnitsPerMetre, _itemOverlay, "stage");

        BindOverlayAtlas(_systemOverlay, "labels", "hud_labels");
        _systemBox = new SystemBoxPresenter(_systemOverlay, 240f, PixelAspect);

        BindOverlayAtlas(_minimapOverlay, "cursor", "hud_cursor");

        BindOverlayAtlas(_menuOverlay, "labels", "hud_labels");
        BindOverlayAtlas(_menuOverlay, "cursor", "hud_cursor");

        BindOverlayAtlas(_itemOverlay, "backdrop", "item_menu_backdrop");
        BindOverlayAtlas(_itemOverlay, "menu_page", "hud_page_848");
        BindOverlayAtlas(_itemOverlay, "chosen_icons", "hud_page_976");
        BindOverlayAtlas(_itemOverlay, "icons", "hud_page_992");
        BindOverlayAtlas(_itemOverlay, "arrows_live", "hud_page_896");
        BindOverlayAtlas(_itemOverlay, "arrows_idle", "hud_page_912");
        BindOverlayAtlas(_itemOverlay, "button", "hud_page_944");
        BindOverlayAtlas(_itemOverlay, "elements", "hud_page_1008");
        BindOverlayAtlas(_itemOverlay, "grey_cursor", "hud_page_928");
        BindOverlayAtlas(_itemOverlay, "labels", "hud_labels");
        bool hasItemDigits = BindOverlayAtlas(_itemOverlay, "digits", "hud_digits");
        BindOverlayAtlas(_itemOverlay, "cursor", "hud_cursor");
        _menuItems = new ItemMenuController(_itemOverlay, _previewStage, _lettering, hasItemDigits, text => text.Length * 6f);

        bool hasMapBg = _content.Data("map_menu") != null && BindOverlayAtlas(_mapOverlay, "backdrop", "map_backdrop");
        BindOverlayAtlas(_mapOverlay, "buttons", "hud_page_944");
        BindOverlayAtlas(_mapOverlay, "cursor", "hud_cursor");
        BindOverlayAtlas(_mapOverlay, "icons", "hud_page_848");
        BindOverlayAtlas(_mapOverlay, "ashley_icon", "hud_page_976");
        BindOverlayAtlas(_mapOverlay, "labels", "hud_labels");
        BindOverlayAtlas(_mapOverlay, "compass_rim", "hud_second_960_222");
        BindOverlayAtlas(_mapOverlay, "compass_north", "hud_second_960_221");
        BindOverlayAtlas(_mapOverlay, "compass_mark", "hud_second_1008_220");
        BindOverlayAtlas(_mapOverlay, "compass_mark_lit", "hud_second_976_222");
        BindOverlayAtlas(_mapOverlay, "compass_needle", "hud_second_992_222");
        var map = new MapCanvasController(_mapOverlay, VisibleLines, PixelAspect, v => { if (!v) _mapOverlay.ClearLayer("map"); });
        map.Configure(_content, hasMapBg, _lettering);

        BindOverlayAtlas(_cardOverlay, "labels", "hud_labels");
        BindOverlayAtlas(_cardOverlay, "cursor", "hud_cursor");
        BindOverlayAtlas(_cardOverlay, "buttons", "hud_page_944");
        BindOverlayAtlas(_cardOverlay, "icons", "hud_page_848");
        BindOverlayAtlas(_cardBannerOverlay, "labels", "hud_labels");
        string savesRoot = VagrantApp.SavesRootOverride ?? Path.Combine(_host.UserDataRoot, "saves");
        var cardStrings = _content.Data("memory_card")?["strings"] as JsonArray;
        _menuCards = new MemoryCardController<JsonObject>(
            _cardOverlay, _cardBannerOverlay, cardStrings, false,
            readSlot: (card, slot, text) =>
            {
                var file = SaveCardStore.ReadCard(savesRoot, card, slot);
                if (file == null) return null;
                int loc = file["location"]?.GetValue<int>() ?? 0;
                var summary = new MemoryCardSlotSummary(
                    loc, text(loc + 41),
                    file["map_percent"]?.GetValue<int>() ?? 0,
                    file["save_count"]?.GetValue<int>() ?? 0,
                    file["clear_count"]?.GetValue<int>() ?? 0,
                    file["frames"]?.GetValue<long>() ?? 0,
                    file["hp"]?.GetValue<int>() ?? 0,
                    file["max_hp"]?.GetValue<int>() ?? 0,
                    file["mp"]?.GetValue<int>() ?? 0,
                    file["max_mp"]?.GetValue<int>() ?? 0);
                return (file["generation"]?.GetValue<int>() ?? 0, summary, file);
            },
            writeSlot: (card, slot, location, saveData) => SaveGame(savesRoot, card, slot, location));
        _menuCards.Sound = MenuSound;

        _minimap = new MinimapPresenter(_minimapOverlay, _minimapOverlay, VisibleLines, PixelAspect);
        _menu = new FieldMenuController(this, _menuOverlay, map, _lettering, VisibleLines, PixelAspect);

        _host.SetStageLayout(showVideo: false, show2DScreen: false, showNotice: false, showFrame: false, showField: true, showScenePicture: false);
        _stage.SetVisible(true);

        if (pendingSave != null) Resume(pendingSave);
        else
        {
            HudShown = (startZone, startMap) != (1, 0);
            LoadRoom(startZone, startMap);
        }
    }

    private bool BindOverlayAtlas(IScreenOverlay overlay, string id, string asset)
    {
        try
        {
            var img = _content.Image(asset);
            if (img == null) return false;
            overlay.RegisterAtlas(id, img);
            return true;
        }
        catch { return false; }
    }

    public void Process(double delta)
    {
        if (_disposed || RoomDocument == null) return;
        _driver.Advance(delta);
        foreach (var actor in Actors.Values)
            actor.ProjectAsRetail(Gameplay.Projection, 4096f);
        _field.UpdateRoomNearFaces(
            Gameplay.Projection, 4096f, 64f, MapConversion.UnitsPerMetre, false,
            Ps1GteProjection.Project, Ps1GteProjection.GpuDrops);
        ApplyCamera();
        ShowRoomGroups();
        _field.AdvancePresentation();
    }

    public void PhysicsProcess(double delta)
    {
        if (_disposed || RoomDocument == null) return;
        _menuItems.Step();
        PlayFrames++;
        Record.PlayFrames = PlayFrames;
        _oddFrame = !_oddFrame;
        if (_host.IsActionJustPressed("ps_select")) _session.ZoomPressed = true;
        foreach (string button in BattleButtons)
            if (_host.IsActionJustPressed(button)) _session.Presses.Add(button);
        EventButtons pressed = EventButtons.None;
        if (_host.IsActionJustPressed("ps_circle")) pressed |= EventButtons.Circle;
        if (_host.IsActionJustPressed("ps_cross")) pressed |= EventButtons.Cross;
        if (_host.IsActionJustPressed("ps_triangle")) pressed |= EventButtons.Triangle;
        if (_host.IsActionJustPressed("ps_square")) pressed |= EventButtons.Square;
        if (_host.IsActionJustPressed("ps_l1")) pressed |= EventButtons.L1;
        if (_host.IsActionJustPressed("ps_r1")) pressed |= EventButtons.R1;
        if (_host.IsActionJustPressed("ps_l2")) pressed |= EventButtons.L2;
        if (_host.IsActionJustPressed("ps_r2")) pressed |= EventButtons.R2;
        if (pressed != EventButtons.None) _events.PressButtons(pressed);
        if (_events.Loaded && _events.Skippable && !Controlled && (_events.SkipRequested || _host.IsActionJustPressed("ps_start")))
        {
            _events.Skip();
            _events.Step();
        }
        if (_oddFrame)
        {
            if (_events.Loaded) StepEvent();
            _rain.Step();
            _rain.PresentTo(_field, MapConversion.UnitsPerMetre, EffectLayer);
            _vibration.Step();
            _mechanics.StepPlatforms(Player, null, (group, pos) => _field.SetActorPosition(group.ToString(), Vector3.Transform(pos, FieldActor.RetailSpaceMatrix)));
            _session.StepControl(this);
            StepMessage();
            if (!Controlled)
            {
                Battle?.StepNumbers();
                Battle?.StepScripted();
            }
            foreach (var actor in Actors.Values)
            {
                RunClipScript(actor);
                actor.StepSounds();
                if (!actor.Tinted) Light(actor, actor.ParentActor != null ? actor.ParentActor.Light : FloorLight(actor));
                actor.Apply();
                PlaceShadow(actor);
            }
            FadeTheDead();
            StepCrates();
            StepEffects();
            _minimap.Step30Hz();
            _minimap.Set(Controlled && HudShown && !_menu.Open && !_session.ShortcutOpen && Battle?.Paused != true && Battle?.Hud?.Acting != true && !_lookAround, Gameplay.Yaw, Battle?.Drawn == true);
        }
    }

    private void RunClipScript(FieldActor actor)
    {
        string clip = _field.ActorCurrentAnimation(actor.Id);
        if (clip.Length == 0) clip = actor.AssignedClip;
        if (clip.Length == 0) return;
        var def = _content.Character($"character_{actor.Character:X2}")?.Definition;
        var (nextClip, weaponOut) = ActorClipScript.StepScriptFromJson(def, clip, actor.ClipFrame(clip), Controlled, ref actor.ScriptClip, ref actor.ScriptFrame);
        if (weaponOut is { } shown) actor.WeaponOut = shown;
        if (nextClip != null) actor.Animate(nextClip, 0);
    }

    private int _playerHp = -1, _playerMp = -1;
    private bool _playerDrawn;
    private readonly Dictionary<string, string> _sounds = new(StringComparer.Ordinal);

    private int[] LimbBones(int character)
    {
        var arr = _content.Character($"character_{character:X2}")?.Definition["limb_bones"] as JsonArray;
        return ReadIntArray(arr);
    }

    private int[] LimbParts(int character)
    {
        var arr = _content.Character($"character_{character:X2}")?.Definition["limb_parts"] as JsonArray;
        return ReadIntArray(arr);
    }

    public void LoadRoom(int zone, int map, bool resume = false, bool continueEvent = false)
    {
        if (Battle?.Ashley is { } carried)
        {
            _playerHp = carried.Hp;
            _playerMp = carried.Mp;
            _playerDrawn = Battle.Drawn;
        }
        Zone = zone;
        Map = map;
        string key = $"field_z{zone:d3}_m{map:d2}";
        RoomDocument = _content.Data(key);
        if (RoomDocument == null) return;

        Battle?.Clear();
        Battle = null;
        foreach (var e in _effects) e.Dispose();
        _effects.Clear();
        _eventEffect = null;
        _fading.Clear();
        Actors.Clear();
        _hiddenGroups.Clear();
        _roomGroups = null;
        _lightMap = null;
        _floorLight = null;
        _session.ResetRoom();

        if (_stageLoaded)
        {
            var prevStage = _stage;
            var prevField = _field;
            _stage = _host.CreateStageMount("VagrantField", inSubViewport: false);
            _field = _stage.Field;
            _field.SetScreenPicturesOverMask(EffectLayer);
            if (!resume) _field.CarryScreenPicturesFrom(prevField);
            _stage.SetVisible(true);
            prevStage.Dispose();
        }
        else
        {
            _stageLoaded = true;
            _field.SetScreenPicturesOverMask(EffectLayer);
        }

        var (portableDoc, textures, roomFaces) = BuildPortableField(RoomDocument);
        _field.LoadField(portableDoc, textures);
        _field.PrepareEnvironment();
        _field.SetRoomNearFaces(roomFaces);
        _field.CameraScriptMode = true;
        _collision.LoadFromJson(RoomDocument);
        _mechanics.LoadPlatformsFromJson(RoomDocument["platforms"] as JsonArray, _arrival.Level);
        _crates.LoadFromJson(RoomDocument["crates"] as JsonArray, id => _field.HasActor(id), i => _events.Flags[i], (id, v) => _field.SetActorVisible(id, v), (x, z) => _collision.TileFloor(x, z), crate => _field.SetActorPosition(crate.Id, Vector3.Transform(crate.Centre, FieldActor.RetailSpaceMatrix)));
        _conditions.LoadFromJson(RoomDocument["conditions"] as JsonArray);
        _traps.LoadFromJson(RoomDocument, out _, out _);
        LoadInventory();
        Inventory.Visited.Add((zone, map));

        Battle = new FieldBattleController<FieldActor>(this, BuildBattleHud());
        Battle.ShowHud(HudShown);
        Battle.Assign(Inventory.Abilities, Inventory.ChainButtons, Inventory.DefenseButtons);
        Battle.Felled += (felled, action) =>
        {
            Record.RecordKill(felled.Class, felled.MaxHp, action, Battle.Ashley?.Category);
            if (FieldInventory.RollDrop(felled.Drops, felled.DropItems, n => Random.Shared.Next(n)) is { } loot)
                _dropped.Add(loot);
            _reclaimCheck = true;
        };
        Battle.AshleyActed += () => _reclaimCheck = true;
        Spawn("slot:0", 0, _arrival.X, _arrival.Z);
        if (Player is { } ashley)
        {
            ashley.Facing = _arrival.Facing;
            ashley.Visible = false;
            ashley.Animate("base_" + FieldPlayer.Idle, 0);
            ashley.Apply();
            var ashleyStats = _content.Data("player") ?? new JsonObject();
            var combatant = Battle.Enlist(ashley, ashleyStats, false, false, false, LimbBones(0), LimbParts(0));
            combatant.OwnWeapon = Inventory.Unarmed ? "" : (Inventory.EquippedWeapon == null
                ? ashleyStats["weapon"]?["asset"]?.GetValue<string>() ?? ""
                : Inventory.EquippedWeapon.Blade["asset"]?.GetValue<string>() ?? "");
            Arm(combatant, combatant.OwnWeapon);
            if (Inventory.EquippedArmour.TryGetValue(-3, out var carriedShield))
                Arm(combatant, carriedShield["asset"]?.GetValue<string>() ?? "", shield: true);
            if (_playerHp >= 0) { combatant.Hp = _playerHp; combatant.Mp = _playerMp; }
            if (_playerDrawn) Battle.SetWeapon(ashley.Id, 1);
            if (Inventory.EquippedWeapon != null)
                Battle.EquipWeapon(combatant, Inventory.EquippedWeapon.Blade, Inventory.EquippedWeapon.Grip, Inventory.EquippedWeapon.Entry.Count > 0 ? FieldInventory.GemsOf(Inventory.EquippedWeapon) : null);
            foreach (var (limb, record) in Inventory.EquippedArmour)
                FieldBattleController<FieldActor>.EquipArmour(combatant, limb, record);
            if (_playerHp < 0) { combatant.Hp = combatant.MaxHp; combatant.Mp = combatant.MaxMp; }
            _control = new FieldPlayer(ashley, FloorAt, Stairs) { Crowded = Battle.Crowded, Ceiling = _collision.CeilingAt };
            Gameplay.Place(ashley.MapPosition);
            _field.CameraEye = Vector3.Transform(Gameplay.Eye, FieldActor.RetailSpaceMatrix);
            _field.CameraTarget = Vector3.Transform(Gameplay.LookAt, FieldActor.RetailSpaceMatrix);
            _field.SetCameraPerspective(MathF.Atan(VisibleLines / 2f / 512f) * 360f / MathF.PI, 0.05f, 100f);
        }
        SpawnRoomActors();
        string entryEvent = $"event_z{zone:d3}_m{map:d2}";
        if (resume)
        {
            _events.Unload();
            Controlled = true;
        }
        else if (continueEvent)
            Controlled = false;
        else if (StartEvent(entryEvent))
            Controlled = false;
        else
            Controlled = true;
    }

    private BattleHudController? BuildBattleHud()
    {
        var hudData = _content.Data("hud");
        if (hudData == null) return null;
        BindOverlayAtlas(_battleHudOverlay, "digits", "hud_digits");
        BindOverlayAtlas(_battleHudOverlay, "labels", "hud_labels");
        bool banner = hudData.ContainsKey("battle_mode") && BindOverlayAtlas(_battleHudOverlay, "banner", "hud_battle_mode");
        bool emotes = hudData.ContainsKey("emotes") && BindOverlayAtlas(_battleHudOverlay, "emotes", "hud_emotes");
        bool pointer = BindOverlayAtlas(_battleHudOverlay, "pointer", "hud_page_976");
        bool cue = hudData.ContainsKey("chain_cue") && BindOverlayAtlas(_battleHudOverlay, "cue", "hud_chain_cue");
        bool statusPage = BindOverlayAtlas(_battleHudOverlay, "statuses", "hud_cursor");
        bool noticePage = BindOverlayAtlas(_battleHudOverlay, "notices", "hud_page_848");
        return new BattleHudController(_battleHudOverlay, () => _host.ViewportSize, _lettering, banner, emotes, pointer, cue, statusPage, noticePage);
    }

    private (PortableFieldDocument Doc, Dictionary<string, RasterImage> Textures, List<(string ActorId, int[][] Faces)> Faces) BuildPortableField(JsonObject doc)
    {
        var textures = new Dictionary<string, RasterImage>(StringComparer.Ordinal);
        if (doc["textures"] is JsonObject texObj)
            foreach (var (texKey, texVal) in texObj)
            {
                string? assetName = texVal?.GetValue<string>();
                if (assetName != null && _content.Image(assetName) is { } img) textures[texKey] = img;
            }
        var models = new List<PortableModel>();
        var modelFaces = new List<int[][]>();
        if (doc["models"] is JsonArray modArr)
            foreach (var m in modArr)
            {
                var surfaces = new List<PortableSurface>();
                var facesList = new List<int[]>();
                if (m?["blocks"] is JsonArray blocks)
                    foreach (var blk in blocks)
                        if (blk?["groups"] is JsonArray groups)
                            foreach (var grp in groups)
                            {
                                if (grp is not JsonObject g) continue;
                                var verts = ReadVec3Array(g["vertices"] as JsonArray);
                                if (verts.Length == 0) continue;
                                string texName = g["texture"]?.GetValue<string>() ?? "";
                                if (texName.Length > 0 && !textures.ContainsKey(texName) && _content.Image(texName) is { } texImg)
                                    textures[texName] = texImg;
                                var uvs = ReadVec2Array((g["uv"] ?? g["uvs"]) as JsonArray);
                                var indices = ReadIntArray(g["indices"] as JsonArray);
                                var faces = ReadIntArray(g["faces"] as JsonArray);
                                if (faces.Length > 0) facesList.Add(faces);
                                float gain = g["colour_gain"]?.GetValue<float>() ?? 1f;
                                var colours = ReadVec4Array(g["colors"] as JsonArray, gain);
                                var orderCorners = ReadFloatArray(g["order_corners"] as JsonArray);
                                string? cull = g["cull"]?.GetValue<string>();
                                bool unshaded = g["unshaded"]?.GetValue<bool>() ?? (g["unlit"]?.GetValue<bool>() ?? false);
                                surfaces.Add(new PortableSurface
                                {
                                    TextureName = texName,
                                    Blend = g["blend"]?.GetValue<string>() ?? "mix",
                                    Cull = cull,
                                    DoubleSided = cull == "disabled" || (g["double_sided"]?.GetValue<bool>() ?? false),
                                    Unlit = unshaded,
                                    Unshaded = unshaded,
                                    AlphaCutout = g["alpha_cutout"]?.GetValue<bool>() ?? false,
                                    Positions = verts,
                                    Uvs = uvs,
                                    FloatColours = colours.Length > 0 ? colours : null,
                                    OrderCorners = orderCorners.Length > 0 ? orderCorners : null,
                                    Indices = indices,
                                });
                            }
                models.Add(new PortableModel { Surfaces = surfaces });
                modelFaces.Add(facesList.ToArray());
            }
        var objects = new List<PortableSceneObject>();
        var roomFaces = new List<(string, int[][])>();
        if (doc["objects"] is JsonArray objArr)
            foreach (var o in objArr)
            {
                if (o is not JsonObject item) continue;
                int modelIdx = item["model"]?.GetValue<int>() ?? -1;
                string id = item["id"] is JsonValue idv && idv.TryGetValue(out int idn) ? idn.ToString() : item["id"]?.ToString() ?? "0";
                var pos = ReadVec3(item["position"] as JsonArray);
                objects.Add(new PortableSceneObject(id, modelIdx, pos, Vector3.Zero, Vector3.One, true));
                if (modelIdx >= 0 && modelIdx < modelFaces.Count && modelFaces[modelIdx].Length > 0)
                    roomFaces.Add((id, modelFaces[modelIdx]));
            }
        return (new PortableFieldDocument { Models = models, Objects = objects }, textures, roomFaces);
    }

    private void SpawnRoomActors()
    {
        if (RoomDocument?["room_actors"] is not JsonArray records) return;
        var reserved = new HashSet<int>();
        foreach (var node in records)
            if (node is JsonObject r && (r["slot"]?.GetValue<int>() ?? 0) is var named and not 0) reserved.Add(named);
        for (int i = 0; i < records.Count; i++)
        {
            if (records[i] is not JsonObject entry || (entry["hidden"]?.GetValue<bool>() ?? false)) continue;
            if (!FieldSession.ShouldSpawnRoomActor(
                entry["scene_test"]?.GetValue<int>() ?? 0, entry["flag_test"]?.GetValue<int>() ?? 0, entry["flag_value"]?.GetValue<int>() ?? 0,
                entry["stat_test"]?.GetValue<int>() ?? 0, entry["stat_value"]?.GetValue<int>() ?? 0, _events.Flags)) continue;
            int slotNum = FieldSession.AllocateRoomActorSlot(entry["slot"]?.GetValue<int>() ?? 0, reserved, Actors.ContainsKey);
            if (slotNum >= 10) break;
            string slot = $"slot:{slotNum}";
            bool virtualActor = entry["virtual"]?.GetValue<bool>() ?? false;
            int character = entry["character"]?.GetValue<int>() ?? 0;
            var tile = entry["tile"] as JsonArray;
            int tx = tile?[0]?.GetValue<int>() ?? (entry["x"]?.GetValue<int>() ?? 0);
            int tz = tile?[1]?.GetValue<int>() ?? (entry["z"]?.GetValue<int>() ?? 0);
            if (!Spawn(slot, character, tx, tz, virtualActor) || !Actors.TryGetValue(slot, out var actor)) continue;
            actor.Facing = entry["facing"]?.GetValue<float>() ?? 0f;
            if (virtualActor) continue;
            actor.Flags = 0x47;
            actor.Visible = true;
            int stance = entry["stance"]?.GetValue<int>() ?? 0;
            bool hostile = stance == 2;
            var stats = entry["stats"] as JsonObject ?? new JsonObject();
            var combatant = Battle!.Enlist(actor, stats, hostile, entry["marked"]?.GetValue<bool>() ?? false, hostile, LimbBones(actor.Character), LimbParts(actor.Character), stance);
            combatant.OwnWeapon = stats["weapon"]?["asset"]?.GetValue<string>() ?? "";
            Arm(combatant, combatant.OwnWeapon);
            if (stats["shield"] is JsonObject enemyShield)
                Arm(combatant, enemyShield["asset"]?.GetValue<string>() ?? "", shield: true);
            combatant.Drops = stats["drops"] as JsonObject;
            combatant.DropItems = entry["items"] as JsonArray;
        }
    }

    private bool Spawn(string reference, int character, int tileX, int tileZ, bool virtualActor = false)
    {
        var pos = new Vector3(tileX * 128 + 64, 0, tileZ * 128 + 64);
        pos.Y = FloorAt(pos) ?? 0;
        if (virtualActor || character == 127)
        {
            var vActor = new FieldActor(reference, character) { Presentation = _field, Visible = false, Flags = 0 };
            vActor.MapPosition = pos;
            Actors[reference] = vActor;
            return true;
        }
        string asset = $"character_{character:X2}";
        var ch = _content.Character(asset);
        if (ch is not { } loaded) return false;
        int head = loaded.Definition["head_bone"]?.GetValue<int>() ?? -1;
        if (!_field.SpawnCompiledModel(reference, asset, loaded.Model, head)) return false;
        var actor = new FieldActor(reference, character)
        {
            Presentation = _field,
            LoadAnimationSet = LoadActorAnimationSet,
            Visible = reference != "slot:0",
            Flags = 3,
            ShadowRadius = loaded.Definition["shadow"]?.GetValue<int>() ?? 0,
            RoomLit = loaded.Definition["room_lit"]?.GetValue<bool>() ?? true,
        };
        actor.MapPosition = pos;
        Actors[reference] = actor;
        return true;
    }

    private void Arm(FieldBattleController<FieldActor>.Combatant combatant, string asset, bool shield = false)
    {
        var def = _content.Character($"character_{combatant.Actor.Character:X2}")?.Definition;
        int bone = def?[shield ? "shield_bone" : "weapon_bone"]?.GetValue<int>() ?? -1;
        if (asset.Length == 0 || bone < 0)
        {
            _field.AttachCompiledEquipment(combatant.Actor.Id, bone, "", Array.Empty<byte>(), shield, Matrix4x4.Identity, false);
            return;
        }
        try
        {
            byte[] model = _content.Weapon(asset);
            _field.AttachCompiledEquipment(combatant.Actor.Id, bone, asset, model, shield, FieldActor.InverseRetailSpaceMatrix, combatant.Drawn);
        }
        catch (Exception error) when (error is IOException or InvalidDataException) { }
    }

    private void LoadActorAnimationSet(FieldActor actor, string set)
    {
        try
        {
            var clips = _content.AnimationSet(actor.Character, set);
            if (clips.Count > 0) _field.AddCompiledAnimationClips(actor.Id, clips);
        }
        catch { }
    }

    private void LoadInventory()
    {
        if (!_inventoryLoaded)
        {
            _inventoryLoaded = true;
            if (_content.Data("inventory") is { } inv) Inventory.LoadInitial(inv);
        }
        Inventory.EnsureDefaultWeapon();
    }

    private bool SaveGame(string savesRoot, int card, int slot, int location)
    {
        if (Player is not { } ashley || Battle?.Ashley is not { } fighter) return false;
        Record.PlayFrames = PlayFrames;
        var pos = ashley.MapPosition;
        int tileX = (int)MathF.Floor(pos.X / 128f);
        int tileZ = (int)MathF.Floor(pos.Z / 128f);
        var save = SaveCardStore.BuildSave(
            Zone, Map, tileX, tileZ, ashley.Facing,
            i => i >= 0 && i < _events.Flags.Length ? _events.Flags[i] : 0,
            Inventory, Record, fighter, Battle.Drawn, HudShown, Options,
            Gameplay.Yaw, Gameplay.Distance, MapPercent());
        if (SaveCardStore.WriteCard(savesRoot, card, slot, location, save) <= 0) return false;
        Record.SaveCount = save["save_count"]?.GetValue<int>() ?? Record.SaveCount;
        Record.RunSaveCount = save["run_save_count"]?.GetValue<int>() ?? Record.RunSaveCount;
        return true;
    }

    private void Resume(JsonObject save)
    {
        _inventoryLoaded = true;
        var state = SaveCardStore.RestoreSave(save, _events.Flags, Inventory, Record);
        PlayFrames = Record.PlayFrames;
        _playerHp = state.PlayerHp;
        _playerMp = state.PlayerMp;
        _playerDrawn = state.PlayerDrawn;
        HudShown = state.HudShown;
        Options = state.Options;
        Gameplay.Yaw = state.Yaw;
        Gameplay.Distance = Gameplay.TargetDistance = state.Distance;
        _arrival = (state.TileX, state.TileZ, state.Facing, 0);
        LoadRoom(state.Zone, state.Map, resume: true);
    }

    private int MapPercent() => Math.Min(100, Inventory.Visited.Count * 100 / Math.Max(1, _content.Data("area_names")?["rooms"]?.AsArray().Count ?? 1));

    private void ApplyCamera()
    {
        var frame = Gameplay.ComputeCameraFrame(
            Controlled, false, _eventNear, _eventFar, false,
            VisibleLines, MapConversion.UnitsPerMetre,
            null, _lookAround, Player?.MapPosition, _session.LookYaw, _session.LookPitch, GameplayCamera.LookHeight);
        _field.SetOrderingTable(MapConversion.UnitsPerMetre * frame.OrderScale, 1 / 12f, 1 / 16f, 1 / 4f, 1, 4 / (MapConversion.UnitsPerMetre * frame.OrderScale), 2046);
        if (frame.PixelCut != _roomNear)
        {
            _roomNear = frame.PixelCut;
            _field.SetFieldNearCut(frame.PixelCut);
            int count = (RoomDocument?["room_groups"] as JsonArray)?.Count ?? 0;
            for (int g = 0; g < count; g++) _field.SetModelOrder(g.ToString(), false);
        }
        if (Controlled)
        {
            if (_field.CameraAnchor.Length > 0) _field.SetCameraAnchor("");
            _field.StopCameraPoints();
            _field.CameraEye = Vector3.Transform(frame.Eye, FieldActor.RetailSpaceMatrix);
            _field.CameraTarget = Vector3.Transform(frame.Target, FieldActor.RetailSpaceMatrix);
            _field.SetCameraPerspective(frame.FovDegrees, frame.Near, frame.Far);
        }
    }

    private void ShowRoomGroups()
    {
        if (_field.GetCameraView() is not { } cam) return;
        var back = Vector3.TransformNormal(cam.Forward, FieldActor.InverseRetailSpaceMatrix);
        int octant = (int)(((MathF.Round(MathF.Atan2(back.X, -back.Z) / (MathF.PI / 4f)) % 8) + 8) % 8);
        if (_roomGroups == null && RoomDocument?["room_groups"] is JsonArray groups)
        {
            _roomGroups = new (string, bool, int)[groups.Count];
            for (int i = 0; i < groups.Count; i++)
                _roomGroups[i] = (i.ToString(), groups[i]?["first_person"]?.GetValue<bool>() ?? false, groups[i]?["mask"]?.GetValue<int>() ?? 0xFF);
        }
        if (_roomGroups == null) return;
        for (int g = 0; g < _roomGroups.Length; g++)
        {
            var (name, _, mask) = _roomGroups[g];
            if (_field.HasActor(name))
                _field.SetActorVisible(name, !_hiddenGroups.Contains(g) && (!_cutaway || (mask & (1 << octant)) != 0));
        }
    }

    private void StepMessage()
    {
        if (_messageFrames > 0 && --_messageFrames == 0) _systemBox.Text = "";
    }

    public void MenuSound(int id) => _driver.PlayResident(id, -1, 64, 127);

    public float? FloorAt(Vector3 point) => _collision.FloorAt(point, _mechanics.PlatformTop, _crates.CrateTop);
    public bool Stairs(Vector3 point) => _collision.Stairs(point);

    private static Vector3 ReadVec3(JsonArray? a) => a is { Count: >= 3 } ? new(a[0]?.GetValue<float>() ?? 0, a[1]?.GetValue<float>() ?? 0, a[2]?.GetValue<float>() ?? 0) : Vector3.Zero;
    private static Vector3[] ReadVec3Array(JsonArray? a)
    {
        if (a == null) return Array.Empty<Vector3>();
        var res = new Vector3[a.Count / 3];
        for (int i = 0; i < res.Length; i++)
            res[i] = new(a[i * 3]?.GetValue<float>() ?? 0, a[i * 3 + 1]?.GetValue<float>() ?? 0, a[i * 3 + 2]?.GetValue<float>() ?? 0);
        return res;
    }
    private static Vector2[] ReadVec2Array(JsonArray? a)
    {
        if (a == null) return Array.Empty<Vector2>();
        var res = new Vector2[a.Count / 2];
        for (int i = 0; i < res.Length; i++)
            res[i] = new(a[i * 2]?.GetValue<float>() ?? 0, a[i * 2 + 1]?.GetValue<float>() ?? 0);
        return res;
    }
    private static Vector4[] ReadVec4Array(JsonArray? a, float gain = 1f)
    {
        if (a == null) return Array.Empty<Vector4>();
        var res = new Vector4[a.Count / 4];
        for (int i = 0; i < res.Length; i++)
            res[i] = new((a[i * 4]?.GetValue<float>() ?? 0) * gain, (a[i * 4 + 1]?.GetValue<float>() ?? 0) * gain, (a[i * 4 + 2]?.GetValue<float>() ?? 0) * gain, a[i * 4 + 3]?.GetValue<float>() ?? 1f);
        return res;
    }
    private static float[] ReadFloatArray(JsonArray? a)
    {
        if (a == null) return Array.Empty<float>();
        var res = new float[a.Count];
        for (int i = 0; i < res.Length; i++) res[i] = a[i]?.GetValue<float>() ?? 0;
        return res;
    }
    private static int[] ReadIntArray(JsonArray? a)
    {
        if (a == null) return Array.Empty<int>();
        var res = new int[a.Count];
        for (int i = 0; i < res.Length; i++) res[i] = a[i]?.GetValue<int>() ?? 0;
        return res;
    }

    // --- IFieldHost ---
    bool IFieldHost.Controlled { get => Controlled; set => Controlled = value; }
    bool IFieldHost.Settled => _events.Loaded && !_events.MainActive && !_events.ChainPending && !_events.TransitionPending && _door == null;
    bool IFieldHost.HasPlayer => Player != null;
    bool IFieldHost.HasControl => _control != null;
    bool IFieldHost.PlayerBusy => _control?.Busy == true;
    bool IFieldHost.CarryingCrate => _crates.Carrying;
    bool IFieldHost.DoorActive => _door != null;
    bool IFieldHost.LidWaiting => false;
    bool IFieldHost.MenuOpen => _menu.Open;
    bool IFieldHost.EventChainPending => _events.ChainPending;
    bool IFieldHost.GameplayCameraInEvent => false;
    bool IFieldHost.BattleBusy => Battle?.Busy == true;
    bool IFieldHost.BattleDrawn => Battle?.Drawn == true;
    bool IFieldHost.BattleGameOver => Battle?.GameOver == true;
    bool IFieldHost.HasGameOverEvent => _content.Data("event_gameover") != null;
    bool IFieldHost.HasBattle => Battle != null;
    BattleFighter? IFieldHost.Ashley => Battle?.Ashley;
    Vector3 IFieldHost.PlayerPosition => Player?.MapPosition ?? Vector3.Zero;
    bool IFieldHost.OddFrame => _oddFrame;
    (int X, int Z) IFieldHost.LastTile { get => _tile; set => _tile = value; }
    int IFieldHost.SavePoint { set => SavePoint = value; }
    void IFieldHost.StepDoor()
    {
        if (_door == null) return;
        var areaRoom = FieldSession.FindAreaRoom(_content, RoomDocument, Zone, Map, Zone, Map);
        var (destZone, destMap, dx, dz, facing, destLevel, _, _, _) = FieldSession.ResolveDoor(_door, Zone, areaRoom);
        _door = null;
        _arrival = (dx, dz, facing, destLevel);
        LoadRoom(destZone, destMap);
        _field.SetScreenFade(ScreenFadeMode.Subtract, 1f, -8f / 255f / 2f);
    }
    void IFieldHost.OpenGameOverLoad() { _field.ClearScreenPictures(); _menu.OpenLoad(); }
    void IFieldHost.EnterPlayerControl()
    {
        if (Player is not { } ashley) return;
        _field.StopCameraPoints();
        _field.SetCameraAnchor("");
        _minimap.SetRooms(RoomDocument?["minimap"] as JsonArray, Inventory.Visited, flag => _events.Flags[flag] != 0, -1);
        ashley.Visible = true;
        foreach (var actor in Actors.Values) actor.WeaponOut = null;
        _control = new FieldPlayer(ashley, FloorAt, Stairs)
        {
            Set = Battle?.Drawn == true && Battle.Ashley != null ? Battle.Ashley.BattleSet : "base",
            Crowded = Battle != null ? Battle.Crowded : null,
            Ceiling = _collision.CeilingAt,
        };
        Gameplay.Place(ashley.MapPosition);
        Controlled = true;
    }
    bool IFieldHost.StepMenu(Func<string, bool> pressed) => _menu.Step(pressed);
    void IFieldHost.FreezeActors(bool frozen) { foreach (var id in Actors.Keys) _field.SetActorAnimationSpeed(id, frozen ? 0f : 1f); }
    void IFieldHost.OpenMenu() => _menu.Show(true);
    void IFieldHost.StepGameplayCameraInEvent() { }
    void IFieldHost.StepMessage() => StepMessage();
    void IFieldHost.StepAfterLid() { }
    void IFieldHost.OfferDrops()
    {
        if (_dropped.Count == 0 || _menu.Open || Battle == null || Battle.Busy) return;
        _menuChest = FieldInventory.CollectDrops(_dropped);
        foreach (var id in Actors.Keys) _field.SetActorAnimationSpeed(id, 0f);
        _menu.OpenChest();
    }
    void IFieldHost.CheckReclaim()
    {
        if (!_reclaimCheck || _menu.Open || Battle == null || Battle.Busy || !Controlled) return;
        _reclaimCheck = false;
        int category = Battle.Ashley?.Category ?? 0;
        var thresholds = _content.Data("break_arts")?["thresholds"] as JsonArray;
        int art = Record.ArtDue(category, Inventory.Arts, (cat, rank) =>
            thresholds != null && cat >= 0 && cat < thresholds.Count && thresholds[cat] is JsonArray row && rank >= 0 && rank < row.Count
                ? row[rank]?.GetValue<int>() ?? int.MaxValue : int.MaxValue);
        var reqs = ReadIntArray(_content.Data("abilities")?["requirements"] as JsonArray);
        bool ability = reqs.Length > 0 && Record.AbilityDue(reqs);
        if (art >= 0 || ability) _menu.OpenReclaim(art, ability);
    }
    bool IFieldHost.StepShortcuts() =>
        _session.StepShortcuts(
            _host.IsActionPressed("ps_l2") && HudShown && !_lookAround && Battle is { Busy: false, Paused: false } && _control is { Busy: false },
            _menu.ShortcutName, _menu.ShortcutUsable,
            () => _control!.Halt(),
            frozen => { foreach (var id in Actors.Keys) _field.SetActorAnimationSpeed(id, frozen ? 0f : 1f); },
            _ => { },
            (names, usable, frame) => Battle?.Hud?.Shortcuts(names, usable, frame),
            MenuSound, i => _menu.OpenShortcut(i));
    void IFieldHost.SetLookAround(bool on) => _lookAround = on;
    Vector2 IFieldHost.ReadStick() => new(_host.GetAxis("ps_left", "ps_right"), _host.GetAxis("ps_up", "ps_down"));
    bool IFieldHost.ReadWalkHeld() => _host.IsActionPressed("ps_r2");
    int IFieldHost.ReadCameraTurn() => (_host.IsActionPressed("ps_l1") ? 1 : 0) - (_host.IsActionPressed("ps_r1") ? 1 : 0);
    void IFieldHost.HaltPlayer() => _control?.Halt();
    void IFieldHost.Interact()
    {
        if (Player is not { } ashley) return;
        var pos = ashley.MapPosition;
        int quadrant = (int)MathF.Floor(((ashley.Facing + 512f) % 4096f + 4096f) % 4096f / 1024f) & 3;
        int x = (int)MathF.Floor(pos.X / 128f) + (quadrant == 1 ? 1 : quadrant == 3 ? -1 : 0);
        int z = (int)MathF.Floor(pos.Z / 128f) + (quadrant == 0 ? -1 : quadrant == 2 ? 1 : 0);
        var nearest = FieldSession.FindInteractableActor(ashley, pos, ashley.Facing, Actors.Values,
            a => a.Flags, a => a.MapPosition, p => ashley.FacingToward(p));
        if (nearest != null)
        {
            if (_conditions.Evaluate(Zone, Map, 0x04, this, participants: (ashley.Id, nearest.Id)) is { } ev) StartEvent(ev);
            if (!Controlled || _events.ChainPending) return;
        }
        if (_conditions.Evaluate(Zone, Map, 0x04, this, interaction: (x, z)) is { } tileEv) StartEvent(tileEv);
        if (!Controlled || _events.ChainPending) return;
        if (MoveCrate(ashley, x, z)) return;
        if (RoomDocument?["locks"] is JsonArray locks)
        {
            foreach (var node in locks)
            {
                if (node is not JsonObject record || record["tile"] is not JsonArray tile || tile.Count < 2) continue;
                int tx = tile[0]?.GetValue<int>() ?? -1, tz = tile[1]?.GetValue<int>() ?? -1, span = record["kind"]?.GetValue<int>() ?? 0;
                var second = FieldSession.LockSecondTile(tx, tz, span);
                if (((tx, tz) != (x, z) && second != (x, z)) || (record["opened"]?.GetValue<bool>() ?? false)) continue;
                if (!FieldSession.TryUnlock(record["lock"]?.GetValue<int>() ?? 0, record["key"]?.GetValue<int>() ?? 0, true, Inventory,
                    i => i >= 0 && i < _events.Flags.Length ? _events.Flags[i] : 0,
                    (i, v) => { if (i >= 0 && i < _events.Flags.Length) _events.Flags[i] = v; },
                    id => FieldInventory.ItemName(_content, id),
                    (idx, args) => FieldSession.RetailMessage(_content, idx, args), out string msg))
                {
                    if (msg.Length > 0) { _systemBox.Open(4, 0, true); _systemBox.Text = msg; _messageFrames = 90; }
                    MenuSound(FieldMenuController.MenuInvalid);
                    return;
                }
                if (msg.Length > 0) { _systemBox.Open(4, 0, true); _systemBox.Text = msg; _messageFrames = 90; }
                record["lock"] = 0;
                record["opened"] = true;
                for (int part = 0; part < (span is >= 4 and <= 7 ? 2 : 1); part++)
                {
                    int dx = part == 0 ? 0 : span == 5 ? 1 : span == 7 ? -1 : 0;
                    int dz = part == 0 ? 0 : span == 4 ? -1 : span == 6 ? 1 : 0;
                    _collision.ToggleTileBlock(tx + dx, tz + dz);
                }
                return;
            }
        }
        if (RoomDocument?["chests"] is JsonArray chests)
        {
            foreach (var node in chests)
            {
                if (node is not JsonObject chest || chest["tile"] is not JsonArray tile || tile.Count < 2) continue;
                int index = chest["index"]?.GetValue<int>() ?? 0;
                if ((tile[0]?.GetValue<int>() ?? -1) != x || (tile[1]?.GetValue<int>() ?? -1) != z) continue;
                if (index < 0x40 && _events.Flags[0x3C0 + index] != 0) continue;
                if ((chest["facing"]?.GetValue<int>() ?? 0) / 1024 != quadrant) continue;
                if (index >= 0x40) { ContainerLocation = index; _menu.OpenContainer(); return; }
                if ((chest["lock"]?.GetValue<int>() ?? 0) != 0 && !FieldSession.TryUnlock(chest["lock"]?.GetValue<int>() ?? 0, chest["key"]?.GetValue<int>() ?? 0, false, Inventory,
                    i => i >= 0 && i < _events.Flags.Length ? _events.Flags[i] : 0,
                    (i, v) => { if (i >= 0 && i < _events.Flags.Length) _events.Flags[i] = v; },
                    id => FieldInventory.ItemName(_content, id),
                    (idx, args) => FieldSession.RetailMessage(_content, idx, args), out string msg))
                {
                    if (msg.Length > 0) { _systemBox.Open(4, 0, true); _systemBox.Text = msg; _messageFrames = 90; }
                    return;
                }
                chest["lock"] = 0;
                if (FieldInventory.ChestContents(chest).Count == 0) { _events.Flags[0x3C0 + index] = 1; return; }
                _menuChest = chest;
                foreach (var id in Actors.Keys) _field.SetActorAnimationSpeed(id, 0f);
                _menu.OpenChest();
                return;
            }
        }
    }
    void IFieldHost.StepBattle(Func<string, bool> pressed) { if (_control != null) Battle?.Step(_control, pressed); }
    void IFieldHost.StartGameOverEvent() => StartEvent("event_gameover");
    void IFieldHost.ShowGameOverNotice() => _systemBox.Text = "GAME OVER";
    void IFieldHost.StepPlayerLocomotion(float pace, Vector2 stick, bool walk, bool jump)
    {
        if (_control == null) return;
        _control.Pace = pace;
        _control.Step(stick.LengthSquared() > 0.01f ? Gameplay.Heading(stick) : null, walk, jump);
    }
    void IFieldHost.StepGameplayCamera(int turn, bool zoomPressed) { if (Player is { } p) Gameplay.Step(p.MapPosition, turn, zoomPressed); }
    void IFieldHost.StepTimer() { }
    public bool StartEvent(string eventName)
    {
        if (_content.Data(eventName)?["events"] is not JsonArray events) return false;
        _events.Flags[172] = Battle?.Drawn == true ? 1 : 0;
        if (Controlled)
        {
            _events.Flags[175] = (int)(Gameplay.Yaw / 512) & 7;
            _events.Flags[176] = Gameplay.TargetDistance == GameplayCamera.Near ? 0 : 1;
        }
        Controlled = false;
        _events.Load(eventName, events);
        _events.Start();
        return true;
    }

    private IEnumerable<FieldActor> Targets(string selector)
    {
        if (selector == "all") return Actors.Values;
        if (selector.StartsWith("char:", StringComparison.Ordinal) && int.TryParse(selector["char:".Length..], out int ch))
            return Actors.Values.Where(a => a.Character == ch);
        return ResolveActor(selector) is { } one ? new[] { one } : Array.Empty<FieldActor>();
    }

    private FieldActor? ResolveActor(string selector)
    {
        if (string.IsNullOrEmpty(selector)) return null;
        if (Actors.TryGetValue(selector, out var direct)) return direct;
        if (selector == "0" || selector == "player") return Player;
        if (selector.StartsWith("char:", StringComparison.Ordinal) && int.TryParse(selector["char:".Length..], out int ch))
            return Actors.Values.FirstOrDefault(a => a.Character == ch);
        if (selector.StartsWith("slot:", StringComparison.Ordinal)) return Actors.GetValueOrDefault(selector);
        if (int.TryParse(selector, out int slot)) return Actors.GetValueOrDefault($"slot:{slot}");
        return null;
    }

    private void StepEvent()
    {
        if (!_events.Loaded) return;
        _events.Step();
        if (_events.TakeRoomTransition() is { } pending)
        {
            var room = pending.Room;
            _arrival = (room.TileX, room.TileZ, room.Facing, room.Level);
            LoadRoom(room.Zone == 0 ? Zone : room.Zone, room.Map, resume: false, continueEvent: room.ContinueEvent);
            if (pending.Receipt is { } completed) _events.Complete(completed);
            return;
        }
        if (_events.TakeChainedEvent() is { } chain) StartEvent(chain);
    }

    private void Glow(FieldActor actor, float amount, Vector3 tint)
    {
        amount = Math.Clamp(amount, 0f, 1f);
        if (actor.Glow == amount && actor.GlowTint == tint) return;
        actor.Glow = amount;
        actor.GlowTint = tint;
        var light = actor.Light;
        actor.Light = -Vector3.One;
        Light(actor, light.X < 0 ? new Vector3(128, 128, 128) : light);
    }

    private void Light(FieldActor actor, Vector3 color)
    {
        if (actor.Light == color) return;
        actor.Light = color;
        var tint = Vector3.Lerp(Vector3.One, actor.GlowTint, actor.Glow);
        _field.SetActorLight(actor.Id, new Vector3(color.X / 128f * tint.X, color.Y / 128f * tint.Y, color.Z / 128f * tint.Z));
    }

    private Vector3 FloorLight(FieldActor actor)
    {
        if (!actor.RoomLit) return new Vector3(128, 128, 128);
        var position = actor.MapPosition;
        if (_lightMap == null && RoomDocument?["light_map"] is JsonObject map && map["records"] is JsonArray records && map["colour"] is JsonArray colour)
        {
            var recs = new int[records.Count][];
            for (int i = 0; i < records.Count; i++)
                recs[i] = ReadIntArray(records[i] as JsonArray);
            _lightMap = (recs, new Vector3(
                colour[0]?.GetValue<float>() ?? 128f,
                colour[1]?.GetValue<float>() ?? 128f,
                colour[2]?.GetValue<float>() ?? 128f));
        }
        if (_lightMap is var (lightRecords, lightColour))
        {
            int x = (int)position.X, z = (int)position.Z;
            foreach (var r in lightRecords)
            {
                if (r.Length < 19) continue;
                if (x < r[0] || x > r[2] || z < r[1] || z > r[3]) continue;
                static long Nclip(long ax, long ay, long bx, long by, long cx, long cy) =>
                    ax * by + bx * cy + cx * ay - ax * cy - bx * ay - cx * by;
                long whole = Nclip(r[4], r[5], r[8], r[9], r[6], r[7]);
                if (whole <= 0) continue;
                long w0 = Nclip(x, z, r[8], r[9], r[6], r[7]);
                if (w0 < 0) continue;
                long w2 = Nclip(x, z, r[6], r[7], r[4], r[5]);
                if (w2 < 0) continue;
                long w1 = whole - w0 - w2;
                if (w1 < 0) continue;
                float Mix(int channel) => (r[10 + channel] * w0 + r[13 + channel] * w1 + r[16 + channel] * w2) / (float)whole;
                return new Vector3(Mix(0), Mix(1), Mix(2));
            }
            return lightColour;
        }
        if (RoomDocument?.ContainsKey("light_map") == true) return new Vector3(128, 128, 128);
        if (_floorLight == null)
        {
            _floorLight = new();
            if (RoomDocument?["floor_light"] is JsonArray entries)
            {
                foreach (var value in entries)
                {
                    if (value is not JsonArray entry || entry.Count < 6) continue;
                    var key = (entry[0]?.GetValue<int>() ?? 0, entry[1]?.GetValue<int>() ?? 0);
                    if (!_floorLight.TryGetValue(key, out var list)) _floorLight[key] = list = new();
                    list.Add((entry[2]?.GetValue<int>() ?? 0, new Vector3(
                        entry[3]?.GetValue<float>() ?? 64f,
                        entry[4]?.GetValue<float>() ?? 64f,
                        entry[5]?.GetValue<float>() ?? 64f)));
                }
            }
        }
        var tile = ((int)MathF.Floor(position.X / 128f), (int)MathF.Floor(position.Z / 128f));
        if (!_floorLight.TryGetValue(tile, out var floors) || floors.Count == 0) return new Vector3(64, 64, 64);
        var best = floors[0];
        foreach (var floor in floors)
            if (MathF.Abs(floor.Y - position.Y) < MathF.Abs(best.Y - position.Y)) best = floor;
        return best.Color;
    }

    private bool MoveCrate(FieldActor ashley, int frontX, int frontZ)
    {
        var rolls = RoomDocument?["crate_rolls"] as JsonArray;
        var result = _crates.Interact(
            ashley, frontX, frontZ, FloorAt,
            p => _collision.FloorHeight(p, _mechanics.PlatformTop, _crates.CrateTop),
            rolls == null ? null : (orient, dir) =>
                orient >= 0 && orient < rolls.Count && rolls[orient] is JsonArray row && dir < row.Count
                    ? row[dir]?.GetValue<int>() ?? orient : orient);
        if (result.Action == CrateAction.None) return false;
        if (result.Crate is { } crate)
        {
            if (result.Broke) _field.SetActorVisible(crate.Id, false);
            else if (!crate.Carried) _field.SetActorPosition(crate.Id, Vector3.Transform(crate.Centre, FieldActor.RetailSpaceMatrix));
        }
        if (result.SoundEffect > 0) MenuSound(result.SoundEffect);
        return true;
    }

    private void StepCrates()
    {
        if (_crates.Carried is { } held && Player is { } ashley)
            _field.SetActorPosition(held.Id, Vector3.Transform(ashley.MapPosition + new Vector3(0f, -160f, 0f), FieldActor.RetailSpaceMatrix));
        _crates.Step(
            _content.CrateRepulsionSteps(),
            _content.CrateCollapseSteps(),
            (crate, _) => _field.SetActorPosition(crate.Id, Vector3.Transform(crate.Centre, FieldActor.RetailSpaceMatrix)),
            (crate, down, _) => _field.SetActorPosition(crate.Id, Vector3.Transform(crate.Centre + new Vector3(0f, down, 0f), FieldActor.RetailSpaceMatrix)),
            crate => _field.SetActorVisible(crate.Id, false),
            crate => _field.SetActorPosition(crate.Id, Vector3.Transform(crate.Centre, FieldActor.RetailSpaceMatrix)),
            (_, sound) => MenuSound(sound));
    }

    private void FadeTheDead()
    {
        if (Battle == null) return;
        foreach (var fighter in Battle.Combatants.Values)
        {
            var actor = fighter.Actor;
            if (!fighter.Dead || fighter.Marked || fighter == Battle.Ashley || !actor.Visible) continue;
            if (!_fading.TryGetValue(actor, out var fade))
            {
                if (_field.ActorCurrentAnimation(actor.Id).Length > 0 && _field.ActorAnimationPosition(actor.Id) + 0.05 < _field.ActorAnimationLength(actor.Id))
                    continue;
                fade = (0, actor.Tinted ? actor.Light : FloorLight(actor));
            }
            int frames = fade.Frames + 1;
            _fading[actor] = (frames, fade.Light);
            var (lit, done) = PaletteTransforms.StepDeathFade(fade.Light, frames);
            actor.Tinted = true;
            Light(actor, lit);
            if (done)
            {
                actor.Visible = false;
                actor.Flags &= ~1;
                actor.Apply();
                _fading.Remove(actor);
            }
        }
    }

    private FieldEffect? SpawnEffect(string asset, FieldActor? caster, FieldActor? target, int mode = 0, bool armed = false)
    {
        var data = _content.Data(asset);
        if (data == null || caster == null) return null;
        var atlas = data["atlas"]?.GetValue<string>() is { Length: > 0 } atlasName ? _content.Image(atlasName) : null;
        var source = new EffectEntity { Actor = caster, Point = caster.MapPosition };
        var targets = new List<EffectEntity>();
        if (target != null) targets.Add(new EffectEntity { Actor = target, Point = target.MapPosition });
        var fx = new FieldEffect(data, atlas, source, targets, texture: name => _content.Image(name), armed: armed)
        {
            Content = _content,
            Presentation = _field,
            Mode = mode,
            Projection = Gameplay.Projection,
            Slot = slot => Actors.GetValueOrDefault($"slot:{slot}"),
            Bystanders = () => Actors.Values,
            Camera = () => (Gameplay.Eye, Gameplay.LookAt, Gameplay.Projection),
        };
        _effects.Add(fx);
        return fx;
    }

    private void StepEffects()
    {
        for (int i = _effects.Count - 1; i >= 0; i--)
        {
            var fx = _effects[i];
            fx.Tick();
            if (fx.Finished || fx.Disposed)
            {
                fx.Dispose();
                _effects.RemoveAt(i);
            }
        }
    }

    private void PlaceShadow(FieldActor actor)
    {
        if (actor.ShadowRadius <= 0) return;
        if (!actor.Visible || !actor.ShadowShown || actor.ParentActor != null)
        {
            _field.PlaceSlopedActorShadow(actor.Id, Matrix4x4.Identity, 0f, false);
            return;
        }
        var at = actor.MapPosition;
        var (scale, slopeX, slopeZ, floorY, alpha) = FieldGeometryHelpers.ComputeShadow(
            at, actor.ShadowRadius, actor.Light, p => FloorAt(p) ?? p.Y);
        var basis = new Matrix4x4(
            scale, slopeX * scale, 0f, 0f,
            0f, scale, 0f, 0f,
            0f, slopeZ * scale, scale, 0f,
            at.X, floorY, at.Z, 1f);
        _field.PlaceSlopedActorShadow(actor.Id, basis * FieldActor.RetailSpaceMatrix, alpha, true);
    }

    void IFlowPresentation<EventCommand>.Present(in PresentationReceipt receipt, in EventCommand command)
    {
        if (command.Field is ActorCommand actorCmd)
        {
            var actor = ResolveActor(actorCmd.Actor);
            if (actor == null)
            {
                if (actorCmd is ActorWait) _events.Complete(receipt);
                return;
            }
            if (actorCmd is ActorWait wait && (wait.Activity & ActorActivity.Routing) != 0 && Battle?.Scripted(actor.Id) == true)
            {
                _events.WaitFor(receipt, () => Battle?.Scripted(actor.Id) != true);
                return;
            }
            var resolved = actorCmd with { Actor = actor.Id };
            if (command.PlaceActorOnFloor)
            {
                Vector3 Grounded(Vector3 dest)
                {
                    var retail = Vector3.Transform(dest, FieldActor.InverseRetailSpaceMatrix);
                    retail.Y = FloorAt(retail) ?? retail.Y;
                    return Vector3.Transform(retail, FieldActor.RetailSpaceMatrix);
                }
                resolved = resolved switch
                {
                    ActorWalkTo walk => walk with { Destination = Grounded(walk.Destination) },
                    ActorGlide glide => glide with { Destination = Grounded(glide.Destination) },
                    _ => resolved,
                };
            }
            if (resolved is ActorClip clip && !actor.HasClip(clip.Clip))
            {
                if (!clip.Clip.StartsWith("base_", StringComparison.Ordinal) || !actor.HasClip("base_0")) return;
                resolved = clip with { Clip = "base_0" };
            }
            var r = receipt;
            if (!_field.PresentCommand(r, resolved, done => _events.Complete(done)))
                _events.Complete(r);
            return;
        }
        if (command.Field is EventDialogueCommand dialogue)
        {
            PresentDialogue(receipt, dialogue);
            return;
        }
        if (command.Field is EventRuleCommand rule) { _eventPresenter.PresentRule(receipt, rule); return; }
        if (command.Field is EventWorldCommand world)
        {
            if (world is RoomCutaway cutaway) { _cutaway = cutaway.Enabled; return; }
            _eventPresenter.PresentWorld(receipt, world);
            return;
        }
        if (command.Field is EventActorCommand eventActor) { _eventPresenter.PresentEventActor(receipt, eventActor, out _); return; }
        if (command.Field is EventAudioCommand audio) { _eventPresenter.PresentAudio(receipt, audio); return; }
        if (command.Field is CameraLens lens)
        {
            if (lens.Near) _eventNear = lens.Distance; else _eventFar = lens.Distance;
            return;
        }
        if (command.Field is CameraPitch pitch) { Gameplay.Pitch = pitch.Pitch; return; }
        if (command.Field is CameraReturn handoff)
        {
            if (!handoff.Automatic && !handoff.Immediate)
            {
                if (handoff.Yaw >= 0) Gameplay.Yaw = handoff.Yaw;
                if (handoff.Distance > 0) Gameplay.Distance = Gameplay.TargetDistance = handoff.Distance;
            }
            if (Player is { } p) { Gameplay.Place(p.MapPosition); p.Visible = true; }
            Controlled = true;
            return;
        }
        if (command.Field is CameraGuide guide)
        {
            var resolved = guide;
            if (guide.Actor.Length != 0)
            {
                if (ResolveActor(guide.Actor) is not { } target) return;
                resolved = guide with { Actor = target.Id };
            }
            var r = receipt;
            if (!_field.PresentCommand(r, resolved, done => _events.Complete(done)))
                _events.Complete(r);
            return;
        }
        if (command.Field is CameraAnchorTo anchor)
        {
            var r = receipt;
            if (!_field.PresentCommand(r, anchor with { Actor = ResolveActor(anchor.Actor)?.Id ?? "" }, done => _events.Complete(done)))
                _events.Complete(r);
            return;
        }
        if (command.Field is { } fieldCmd)
        {
            var r = receipt;
            if (!_field.PresentCommand(r, fieldCmd, done => _events.Complete(done)))
                _events.Complete(r);
            return;
        }
        _events.Complete(receipt);
    }

    private void PresentDialogue(in PresentationReceipt receipt, EventDialogueCommand command)
    {
        switch (command)
        {
            case DialogueOpen show:
                if (show.Text == null)
                {
                    _field.CloseDialogue("box" + show.Box);
                    return;
                }
                var geom = show.Fit(show.Layout);
                if ((geom.Flags & 15) == 4)
                {
                    _messageFrames = 0;
                    _systemBox.Open(Math.Max(1, (geom.Height - 4) / DialogueConversion.LineHeight), (geom.Flags >> 8) & 15);
                    _systemBox.Text = show.Text.Text;
                }
                else
                {
                    _field.OpenDialogue("box" + show.Box, show.Text.Text, new PortableDialogueStyle(
                        new Vector2(geom.X, geom.Y), new Vector2(geom.Width, geom.Height),
                        ShowPortrait: false, Wrap: false));
                }
                if (show.Awaited)
                {
                    _events.ClearButtons();
                    _events.WaitFor(receipt, () => _events.IsButtonPressed(EventButtons.Circle | EventButtons.Cross));
                }
                break;
            case DialogueClose close:
                _systemBox.Text = "";
                for (int i = 0; i < 8; i++)
                    if (close.Box < 0 || close.Box == i) _field.CloseDialogue("box" + i);
                break;
            case DialogueSkipped skipped:
                _systemBox.Text = "";
                for (int i = 0; i < 8; i++) _field.CloseDialogue("box" + i);
                if (skipped.StopMusic && _driver.MusicPlaying) _driver.Stop();
                break;
            default:
                _events.Complete(receipt);
                break;
        }
    }

    void IFlowPresentation<EventCommand>.Cancel(in PresentationReceipt receipt) { }

    void IFieldHost.CheckConditions(int kind)
    {
        if (_events.Loaded) return;
        if (_conditions.Evaluate(Zone, Map, kind, this) is { } eventName) StartEvent(eventName);
    }
    int IFieldHost.PlatformLevelUnderPlayer() => Player != null ? _mechanics.PlatformUnder(Player.MapPosition) : 0;
    long IFieldHost.TileAttributes(int x, int z, int level) => _collision.TileAttributes(x, z);
    void IFieldHost.StepOnTrap((int X, int Z) tile)
    {
        if (_traps.StepOn(tile.X, tile.Z, false, Player != null) is not { } hit) return;
        if (hit.IsSavePoint) { SavePoint = hit.SavePointLocation; return; }
        if (Battle != null) Battle.Trap(hit.TrapActionId, 0, RoomDocument?["trap_level"]?.GetValue<int>() ?? 0);
    }
    void IFieldHost.EnterDoor((int X, int Z) tile, int level)
    {
        if (FieldSession.FindDoor(RoomDocument, tile, level, _events.Flags) is not { } d) return;
        _door = d;
        Controlled = false;
    }
    bool IFieldHost.HasFloorSupportUnderPlayer() => Player != null && FloorAt(Player.MapPosition) != null;
    void IFieldHost.FallInPit() { if (Player is { } p) p.MapPosition = new Vector3(_arrival.X * 128 + 64, FloorAt(new Vector3(_arrival.X * 128 + 64, 0, _arrival.Z * 128 + 64)) ?? 0, _arrival.Z * 128 + 64); }

    // --- IFieldMenuHost ---
    FieldContent IFieldMenuHost.Content => _content;
    FieldInventory IFieldMenuHost.Inventory => Inventory;
    int[] IFieldMenuHost.Flags => _events.Flags;
    int[] IFieldMenuHost.ArtKills => Record.ArtKills;
    int IFieldMenuHost.AbilityPoints => Record.AbilityPoints;
    int IFieldMenuHost.AbilitiesReclaimed => Record.AbilitiesReclaimed;
    long IFieldMenuHost.PlayFrames => PlayFrames;
    int IFieldMenuHost.RoomScene => RoomDocument?["scene"]?.GetValue<int>() ?? -1;
    int IFieldMenuHost.Zone => Zone;
    int IFieldMenuHost.Map => Map;
    int IFieldMenuHost.EnteredMarker => EnteredMarker;
    float IFieldMenuHost.CameraYaw => Gameplay.Yaw;
    int IFieldMenuHost.SavePoint => SavePoint;
    int IFieldMenuHost.ContainerLocation => ContainerLocation;
    int IFieldMenuHost.WorkshopKind => WorkshopKind;
    bool IFieldMenuHost.Workshop => Workshop;
    bool IFieldMenuHost.BattleDrawn => Battle?.Drawn == true;
    BattleFighter? IFieldMenuHost.Ashley => Battle?.Ashley;
    IReadOnlyList<BattleFighter> IFieldMenuHost.StatusFighters() => Battle?.Combatants.Values.Where(c => c == Battle.Ashley || (c.Hostile && !c.Dead && c.Actor.Visible)).Cast<BattleFighter>().ToList() ?? new List<BattleFighter>();
    int[] IFieldMenuHost.ChainSlots => Battle?.ChainSlots ?? Inventory.ChainButtons;
    int[] IFieldMenuHost.DefenseSlots => Battle?.DefenseSlots ?? Inventory.DefenseButtons;
    bool IFieldMenuHost.IsActionPressed(string action) => _host.IsActionPressed(action);
    bool IFieldMenuHost.SettingsVisible => _host.SettingsOpen;
    void IFieldMenuHost.OpenSettings()
    {
        var raw = FieldSession.BuildOptionsMenuToggles(_content, () => Options, v => Options = v);
        var toggles = raw?.ConvertAll(t => new PortableToggleOption(t.Name, t.Description, t.OnLabel, t.OnDesc, t.OffLabel, t.OffDesc, t.Value, t.OnChanged));
        _host.OpenSettings(toggles);
    }
    bool IFieldMenuHost.CardsOpen => _menuCards.Open;
    void IFieldMenuHost.OpenCardsLoad(bool fadeOut) => _menuCards.OpenLoad(fadeOut);
    void IFieldMenuHost.OpenCardsSave(int location, bool access) => _menuCards.OpenSave(location, access);
    int IFieldMenuHost.StepCards(Func<string, bool> pressed) => _menuCards.Step(pressed);
    void IFieldMenuHost.AfterCardLoaded(bool loaded) { if (loaded && _menuCards.Loaded != null) Resume(_menuCards.Loaded); }
    void IFieldMenuHost.CoverHud(bool hidden, bool window, bool banner) => Battle?.CoverHud(hidden, window, banner);
    void IFieldMenuHost.DimField(float alpha) { }
    void IFieldMenuHost.MenuSound(int id) => MenuSound(id);
    string IFieldMenuHost.SystemBoxText { get => _systemBox.Text; set => _systemBox.Text = value; }
    void IFieldMenuHost.OpenSystemBox(int lines, int header, bool centred) => _systemBox.Open(lines, header, centred);
    void IFieldMenuHost.Message(string text, int header, int lines, int frames, bool centred) { _systemBox.Open(lines, header, centred); _systemBox.Text = text; _messageFrames = frames; }
    void IFieldMenuHost.Announce(int index, string arg) { _systemBox.Open(3, 3, true); _systemBox.Text = arg; _messageFrames = AnnounceFrames; }
    string IFieldMenuHost.ItemName(int id) => FieldInventory.ItemName(_content, id);
    bool IFieldMenuHost.HasAsset(string name) => _content.Data(name) != null || _content.Image(name) != null;
    bool IFieldMenuHost.TeleportAvailable => FieldInventory.TeleportAvailable(_events.Flags, SavePoint);
    List<int> IFieldMenuHost.TeleportChoices => FieldInventory.TeleportChoices(_events.Flags);
    bool IFieldMenuHost.CanTeleport(int destination) => FieldInventory.CanTeleport(_events.Flags, SavePoint, destination, Battle?.Ashley, FieldInventory.TeleportCost(_content, Zone, Map, destination));
    int IFieldMenuHost.TeleportCost(int destination) => FieldInventory.TeleportCost(_content, Zone, Map, destination);
    bool IFieldMenuHost.Teleport(int destination) { if (!Controlled || Battle?.Ashley is not { } a) return false; a.Mp -= FieldInventory.TeleportCost(_content, Zone, Map, destination); _door = FieldSession.TeleportDoor(_content, destination, a.Actor.Facing); Controlled = false; return true; }
    string IFieldMenuHost.Cast(int spell, Action? onCast) => Battle != null && _control != null ? Battle.Cast(spell, _control, onCast) : "Not now.";
    string IFieldMenuHost.UseArt(int art) => Battle != null && _control != null ? Battle.Art(art, _control) : "Not now.";
    void IFieldMenuHost.ReclaimArt(int art) { if (!Inventory.Arts.Contains(art)) Inventory.Arts.Add(art); }
    void IFieldMenuHost.ReclaimAbility(int id) { if (!Inventory.Abilities.Contains(id)) Inventory.Abilities.Add(id); Record.AbilitiesReclaimed++; Battle?.Assign(Inventory.Abilities, Inventory.ChainButtons, Inventory.DefenseButtons); }
    void IFieldMenuHost.Equip(WeaponAssembly weapon)
    {
        Inventory.EquippedWeapon = weapon;
        Inventory.Unarmed = false;
        if (Battle?.Ashley is not { } a) return;
        Battle.EquipWeapon(a, weapon.Blade, weapon.Grip, weapon.Entry.Count > 0 ? FieldInventory.GemsOf(weapon) : null);
        if (a.Category is 4 or 6 or 7 or 8 or 9) ((IFieldMenuHost)this).TakeOff(-3);
        if (_control != null && Battle.Drawn) _control.Set = a.BattleSet;
        a.OwnWeapon = weapon.Blade["asset"]?.GetValue<string>() ?? "";
        Arm(a, a.OwnWeapon);
        Battle.ShowWeapons();
    }
    void IFieldMenuHost.Unequip()
    {
        Inventory.EquippedWeapon = null;
        Inventory.Unarmed = true;
        if (Battle?.Ashley is not { } a) return;
        Battle.EquipWeapon(a, new JsonObject { ["category"] = 10, ["damage_type"] = 1 }, new JsonObject());
        if (_control != null && Battle.Drawn) _control.Set = a.BattleSet;
        a.OwnWeapon = "";
        Arm(a, "");
        Battle.ShowWeapons();
    }
    string IFieldMenuHost.Wear(JsonObject record, int? arm)
    {
        int id = record["id"]?.GetValue<int>() ?? 0;
        string name = FieldInventory.ItemName(_content, id);
        int limb = Inventory.ResolveArmourLimb(record, arm);
        if (limb == -2) return $"The {name} cannot be worn.";
        if (limb == -3 && Battle?.Ashley?.Category is 4 or 6 or 7 or 8 or 9) return "A shield cannot be used with a two-handed weapon.";
        Inventory.EquippedArmour[limb] = record;
        if (Battle?.Ashley is { } a)
        {
            FieldBattleController<FieldActor>.EquipArmour(a, limb, record);
            if (limb == -3) { Arm(a, record["asset"]?.GetValue<string>() ?? "", shield: true); Battle.ShowWeapons(); }
        }
        return $"Ashley put on the {name}.";
    }
    void IFieldMenuHost.TakeOff(int limb)
    {
        if (!Inventory.EquippedArmour.Remove(limb) || Battle?.Ashley is not { } a) return;
        FieldBattleController<FieldActor>.EquipArmour(a, limb, new JsonObject());
        if (limb == -3) { Arm(a, "", shield: true); Battle.ShowWeapons(); }
    }
    void IFieldMenuHost.Refit(WeaponAssembly holder, bool inUse)
    {
        if (!inUse || Battle?.Ashley is not { } a) return;
        Battle.EquipWeapon(a, holder.Blade, holder.Grip, holder.Entry.Count > 0 ? FieldInventory.GemsOf(holder) : null);
        a.OwnWeapon = holder.Blade["asset"]?.GetValue<string>() ?? "";
        Arm(a, a.OwnWeapon);
        Battle.ShowWeapons();
    }
    void IFieldMenuHost.OnRepaired(JsonObject record) { }
    void IFieldMenuHost.Acted(int action) => Record.Acted(action, _events.Flags);
    void IFieldMenuHost.PlayConsumableEffect(int visual, bool seeTraps) { }
    BattleOutcome? IFieldMenuHost.UseBattleAction(int action) => Battle?.UseAction(action);
    bool IFieldMenuHost.AimConsumable(JsonObject definition, Func<string> apply) => Battle?.Ashley is { } a && Battle.AimAt(new() { (a, new() { -1 }) }, null, (_, _) => Battle.UseItem(definition, () => apply()), definition);
    int IFieldMenuHost.ChestCount() => _menuChest == null ? 0 : FieldInventory.ChestContents(_menuChest).Count;
    bool IFieldMenuHost.TakeFromChest(int index)
    {
        if (_menuChest == null) return false;
        var contents = FieldInventory.ChestContents(_menuChest);
        if (index < 0 || index >= contents.Count || contents[index] is not JsonObject entry) return false;
        string kind = entry["kind"]?.GetValue<string>() ?? "";
        if (kind == "item")
        {
            int id = entry["id"]?.GetValue<int>() ?? 0, count = entry["count"]?.GetValue<int>() ?? 1;
            int space = 99 - Inventory.Items.GetValueOrDefault(id);
            if (space <= 0) return false;
            int take = Math.Min(count, space);
            Inventory.Items[id] = Inventory.Items.GetValueOrDefault(id) + take;
            if (take >= count) contents.RemoveAt(index);
            else entry["count"] = count - take;
        }
        else if (entry["record"] is JsonObject rec)
        {
            Inventory.Equipment.Add((JsonObject)rec.DeepClone());
            contents.RemoveAt(index);
        }
        else return false;
        if (contents.Count == 0 && _menuChest["index"] is JsonValue iv && iv.TryGetValue(out int chestIdx) && chestIdx >= 0 && chestIdx < 0x40)
            _events.Flags[0x3C0 + chestIdx] = 1;
        return true;
    }
    List<GadgetBagEntry> IFieldMenuHost.ChestEntries()
    {
        var list = new List<GadgetBagEntry>();
        if (_menuChest == null) return list;
        var help = _content.Data("item_help")?["list"] as JsonArray;
        foreach (var node in FieldInventory.ChestContents(_menuChest))
            if (node is JsonObject obj) list.Add(FieldInventory.BagEntry(obj, help, id => FieldInventory.ItemName(_content, id)));
        return list;
    }
    ItemMenuController IFieldMenuHost.Items => _menuItems;
    void IFieldMenuHost.ShowAshleyModel(bool visible) { if (visible && Player != null) _previewStage.ShowActorCopy(_field, Player.Id, $"{Battle?.Ashley?.BattleSet ?? "battle"}_1"); else _previewStage.Clear(); _menuItems.UpdateStageCamera(); }
    void IFieldMenuHost.ShowStatusModel(BattleFighter? fighter, bool isAshley) { if (fighter is FieldBattleController<FieldActor>.Combatant c) _previewStage.ShowActorCopy(_field, c.Actor.Id, isAshley ? $"{c.BattleSet}_1" : $"{c.Set}_{FieldPlayer.Idle}"); else _previewStage.Clear(); _menuItems.UpdateStageCamera(); }
    bool IFieldMenuHost.EnsureManualAtlas(string imageName)
    {
        if (_manualAtlases.Contains(imageName)) return true;
        if (!BindOverlayAtlas(_menuOverlay, $"manual_{imageName}", imageName)) return false;
        _manualAtlases.Add(imageName);
        return true;
    }

    // --- IFieldBattleHost<FieldActor> ---
    FieldContent IFieldBattleHost<FieldActor>.Content => _content;
    JsonObject? IFieldBattleHost<FieldActor>.RoomDocument => RoomDocument;
    IPortableFieldPresentation? IFieldBattleHost<FieldActor>.Presentation => _field;
    int[] IFieldBattleHost<FieldActor>.Flags => _events.Flags;
    HashSet<int> IFieldBattleHost<FieldActor>.Mastered => Inventory.Mastered;
    uint IFieldBattleHost<FieldActor>.Options => Options;
    bool IFieldBattleHost<FieldActor>.Controlled => Controlled;
    bool IFieldBattleHost<FieldActor>.Carrying => _crates.Carrying;
    int IFieldBattleHost<FieldActor>.MaxChain { get => Record.MaxChain; set => Record.MaxChain = value; }
    (int Width, int Depth) IFieldBattleHost<FieldActor>.Tiles => (_collision.TileColumns, _collision.TileRows);
    bool IFieldBattleHost<FieldActor>.TrapsCleared => false;
    float IFieldBattleHost<FieldActor>.ViewportHeight => _host.ViewportSize.Y;
    float IFieldBattleHost<FieldActor>.VisibleLines => VisibleLines;
    int IFieldBattleHost<FieldActor>.AnnounceFrames => AnnounceFrames;
    Matrix4x4 IFieldBattleHost<FieldActor>.RetailSpaceMatrix => FieldActor.RetailSpaceMatrix;
    GameplayCamera IFieldBattleHost<FieldActor>.Gameplay => Gameplay;
    SystemBoxPresenter IFieldBattleHost<FieldActor>.SystemBox => _systemBox;
    int[] IFieldBattleHost<FieldActor>.SwingSounds => Array.Empty<int>();
    IEnumerable<(string Id, int Kind, int X, int Z, float Bottom, bool Resting)> IFieldBattleHost<FieldActor>.CrateObjects => _crates.Objects;
    IEnumerable<(string Id, int X, int Z, float Bottom)> IFieldBattleHost<FieldActor>.Crates => _crates.All.Select(c => (c.Id, c.X, c.Z, c.Bottom));
    IEnumerable<Vector3> IFieldBattleHost<FieldActor>.PlatformPoints => _mechanics.Platforms.Select((_, i) => _mechanics.PlatformState(i)?.Now ?? Vector3.Zero);
    int IFieldBattleHost<FieldActor>.PlatformCount => _mechanics.Platforms.Count;
    (Vector3 Now, Vector3 Bound, int Waited, bool Off)? IFieldBattleHost<FieldActor>.PlatformState(int index) => _mechanics.PlatformState(index);
    int IFieldBattleHost<FieldActor>.PlatformUnder(Vector3 pos) => _mechanics.PlatformUnder(pos);
    bool IFieldBattleHost<FieldActor>.Solid(Vector3 pos) => _collision.Solid(pos);
    short IFieldBattleHost<FieldActor>.Sample(int x, int z) => _collision.Sample(x, z);
    long IFieldBattleHost<FieldActor>.TileAttributes(int x, int z) => _collision.TileAttributes(x, z);
    short IFieldBattleHost<FieldActor>.TileFloor(int x, int z) => _collision.TileFloor(x, z);
    int IFieldBattleHost<FieldActor>.CeilingAt(int x, int z) => _collision.CeilingAt(x, z);
    int IFieldBattleHost<FieldActor>.TileZone(int x, int z) => _collision.TileZone(x, z);
    uint IFieldBattleHost<FieldActor>.ZoneLink(int fromZone, int toZone) => _collision.ZoneLink(fromZone, toZone);
    bool IFieldBattleHost<FieldActor>.Perceived(int x, int z) => true;
    bool IFieldBattleHost<FieldActor>.HasAsset(string name) => _content.Data(name) != null;
    void IFieldBattleHost<FieldActor>.SetWeaponVisible(string actorId, bool weaponVisible, bool shieldVisible) => _field.SetActorEquipmentVisible(actorId, weaponVisible, shieldVisible);
    void IFieldBattleHost<FieldActor>.ClearArmedModels(string actorId) => _field.ClearActorEquipment(actorId);
    void IFieldBattleHost<FieldActor>.SetStatusText(string text, bool visible) { }
    void IFieldBattleHost<FieldActor>.SetHudOverlayVisible(bool visible) { if (!visible) _battleHudOverlay.ClearLayer("battle_hud"); }
    void IFieldBattleHost<FieldActor>.SetActorsFrozen(bool frozen) { foreach (var id in Actors.Keys) _field.SetActorAnimationSpeed(id, frozen ? 0f : 1f); }
    void IFieldBattleHost<FieldActor>.DimRoom(bool dim) => _field.SetRoomDim(dim, _crates.All.Select(c => c.Id));
    void IFieldBattleHost<FieldActor>.LightCrate(string? id, float pulse) { }
    void IFieldBattleHost<FieldActor>.GlowAshley(float amount) { if (Player is { } ashley) Glow(ashley, amount, AshleyGlow); }
    void IFieldBattleHost<FieldActor>.Attacked() { if (Battle?.Ashley is { } a) Record.Attacked(a.Category); }
    void IFieldBattleHost<FieldActor>.CountKill() { _reclaimCheck = true; }
    void IFieldBattleHost<FieldActor>.CountAbilityPoint(bool chain)
    {
        var reqs = ReadIntArray(_content.Data("abilities")?["requirements"] as JsonArray);
        Record.CountAbilityPoint(chain, _events.Flags[2], reqs, _events.Flags);
        _reclaimCheck = true;
    }
    void IFieldBattleHost<FieldActor>.Acted(int action) => Record.Acted(action, _events.Flags);
    void IFieldBattleHost<FieldActor>.Grow(int stat, int by, bool fill) => Inventory.Grow(Battle?.Ashley, stat, by, fill);
    void IFieldBattleHost<FieldActor>.Message(string text, int header, int lines, int frames, bool centred) { _systemBox.Open(lines, header, centred); _systemBox.Text = text; _messageFrames = frames; }
    void IFieldBattleHost<FieldActor>.Announce(int kind, string name)
    {
        if (FieldSession.Announcement(_content, kind, name) is { } a)
        {
            _systemBox.Open(3, a.Header, true);
            _systemBox.Text = a.Text;
            _messageFrames = a.Frames;
        }
        else { _systemBox.Open(3, 3, true); _systemBox.Text = name; _messageFrames = AnnounceFrames; }
    }
    string IFieldBattleHost<FieldActor>.RetailMessage(int index) => FieldSession.RetailMessage(_content, index);
    void IFieldBattleHost<FieldActor>.PlayActorSound(FieldActor actor, string sound)
    {
        try
        {
            if (_content.Sound(sound) is not { } s) return;
            if (s.Bank != null) _driver.PlaySound(s.BankName, s.Bank, s.Id, -1, 64, 127);
            else _driver.PlayResident(s.Id, -1, 64, 127);
        }
        catch { }
    }
    FieldEffect? IFieldBattleHost<FieldActor>.PlayEffect(int id, FieldActor caster, FieldActor? target) =>
        SpawnEffect($"effect_{id}", caster, target);
    FieldEffect? IFieldBattleHost<FieldActor>.PlayResident(int id, FieldActor caster, FieldActor? target, int bone, int mode) =>
        SpawnEffect($"effect_r{id}", caster, target, mode: mode);
    void IFieldBattleHost<FieldActor>.BreakCrate(string id)
    {
        if (_crates.Break(id) == null) return;
        try
        {
            if (_content.Sound("effect_50_p128") is not { } s) return;
            if (s.Bank != null) _driver.PlaySound(s.BankName, s.Bank, s.Id, -1, 64, 127);
            else _driver.PlayResident(s.Id, -1, 64, 127);
        }
        catch { }
    }
    void IFieldBattleHost<FieldActor>.Materialise(FieldActor actor, bool appear) => actor.Visible = appear;
    bool IFieldBattleHost<FieldActor>.Materialising(FieldActor actor) => false;
    FieldActor? IFieldBattleHost<FieldActor>.CreateCrateActor(string id) => _field.HasActor(id) ? new FieldActor(id, -1) { Presentation = _field } : null;
    void IFieldBattleHost<FieldActor>.OnBattleClear() { }

    // --- IFieldEventHost ---
    FieldInventory IFieldEventHost.Inventory => Inventory;
    PlayRecord IFieldEventHost.Record => Record;
    EventInterpreter IFieldEventHost.Events => _events;
    RoomMechanics IFieldEventHost.Mechanics => _mechanics;
    RoomCollision IFieldEventHost.Collision => _collision;
    int IFieldEventHost.Zone => Zone;
    int IFieldEventHost.Map => Map;
    bool IFieldEventHost.HudShown { get => HudShown; set => HudShown = value; }
    int IFieldEventHost.EnteredMarker { set => EnteredMarker = value; }
    bool IFieldEventHost.Unmapped { set { } }
    bool IFieldEventHost.GameEnded { set { } }
    int IFieldEventHost.FlagValue(int index) => index >= 0 && index < _events.Flags.Length ? _events.Flags[index] : 0;
    void IFieldEventHost.SetFlag(int index, int value) { if (index >= 0 && index < _events.Flags.Length) _events.Flags[index] = value; }
    void IFieldEventHost.Complete(in PresentationReceipt receipt) => _events.Complete(receipt);
    void IFieldEventHost.WaitFor(in PresentationReceipt receipt, Func<bool> done) { if (done()) _events.Complete(receipt); }
    void IFieldEventHost.Vibrate(byte[]? envelope) { if (envelope != null) _vibration.Start(envelope, 0); else _vibration.Stop(); }
    void IFieldEventHost.ShowHud(bool shown) { HudShown = shown; Battle?.ShowHud(shown); }
    int IFieldEventHost.HostileCount() => Battle?.HostileCount() ?? 0;
    void IFieldEventHost.SuspendEnemies(bool suspended) { if (Battle != null) foreach (var c in Battle.Combatants.Values) if (c != Battle.Ashley) c.Suspended = suspended; }
    void IFieldEventHost.AssignAbilities() => Battle?.Assign(Inventory.Abilities, Inventory.ChainButtons, Inventory.DefenseButtons);
    void IFieldEventHost.ForgetEnemies(int zone, int map) { }
    void IFieldEventHost.LoadOverlay(int overlay)
    {
        if (JsonNode.Parse(_content.Overlay(overlay).ToJsonString())?["layers"] is not JsonArray layers) return;
        var built = new List<(RasterImage Image, Rgba32? Fill)>(layers.Count);
        foreach (var node in layers)
        {
            if (node is not JsonObject layer || layer["image"]?.GetValue<string>() is not { } imageName) continue;
            if (_content.Image(imageName) is not { } img) continue;
            int fill = layer["fill"]?.GetValue<int>() ?? 0;
            built.Add((img, fill == 0 ? null : TitleConversion.ToColor((ushort)fill, false)));
        }
        _field.LoadScreenPictures(built);
    }
    bool IFieldEventHost.OpenResults(in PresentationReceipt receipt) => false;
    void IFieldEventHost.RunEnding() => _onEnding(null, MapPercent(), Record.TitleCount, null, MenuSound);
    void IFieldEventHost.SetPlatformEnabled(int platform, bool on) { if (platform < _mechanics.Platforms.Count) _mechanics.Platforms[platform].Off = !on; }
    void IFieldEventHost.SetRoomGroupHidden(int group, bool hidden) { if (hidden) _hiddenGroups.Add(group); else _hiddenGroups.Remove(group); }
    void IFieldEventHost.SwapRoomGroups(int first, int second) { _roomGroups = null; }
    void IFieldEventHost.SetWeatherDrift(bool on) => _rain.Drifting = on;
    void IFieldEventHost.SetWeather(int type, int intensity, int direction, int strength, int frames) => _rain.Set(type, intensity, direction, strength, frames);
    void IFieldEventHost.PlayEventEffect(int effect, string actor) =>
        _eventEffect = SpawnEffect($"effect_{effect}", ResolveActor(actor) ?? Player, null, armed: true);
    void IFieldEventHost.StartEventEffectPart(int part) => _eventEffect?.StartPart(part);
    bool IFieldEventHost.AllEffectsIdle() => _effects.TrueForAll(e => e.Idle);
    void IFieldEventHost.StopAllEffects() { foreach (var e in _effects) e.Dispose(); _effects.Clear(); }
    void IFieldEventHost.SetSkyVisible(bool visible) { }
    void IFieldEventHost.SetSkyOffset(Vector2 offset) { }
    void IFieldEventHost.SetSkyParallax(Vector2 parallax) { }
    bool IFieldEventHost.SpawnActor(string actor, int character, int tileX, int tileZ, bool virtualActor) => Spawn(actor, character, tileX, tileZ, virtualActor);
    void IFieldEventHost.SetActorFlags(string selector, int flags, int weapon)
    {
        foreach (var a in Targets(selector))
        {
            a.Flags = flags;
            a.Visible = (flags & 3) == 3;
            _field.SetActorAnimationSpeed(a.Id, (flags & 4) != 0 ? 1f : 0f);
            a.ShadowShown = (flags & 0x40) != 0;
            if ((weapon & 2) == 0) a.WeaponOut = (weapon & 1) != 0;
        }
        Battle?.ShowWeapons();
    }
    void IFieldEventHost.SetNonPlayerActorsShown(bool shown) { foreach (var a in Actors.Values) { if (a.Id == "slot:0" || a.Character == 0) continue; a.Flags = shown ? a.Flags | 1 : a.Flags & ~1; a.Visible = (a.Flags & 3) == 3; } }
    void IFieldEventHost.SetActorLook(string selector, int speed, Vector3? point, string? target) { foreach (var a in Targets(selector)) { a.LookSpeed = speed; a.LookPointValue = point; a.LookTargetActor = target != null ? ResolveActor(target) : null; } }
    bool IFieldEventHost.DeleteActors(string selector)
    {
        foreach (var a in Targets(selector).ToList())
        {
            if (a.Id == "slot:1") continue;
            Actors.Remove(a.Id);
            _field.RemoveActor(a.Id);
        }
        return true;
    }
    void IFieldEventHost.AttachActor(string actor, string target, int bone) { if (ResolveActor(actor) is { } a) { a.ParentActor = ResolveActor(target); a.ParentBone = bone; } }
    void IFieldEventHost.TintActor(string actor, Vector3 color)
    {
        if (ResolveActor(actor) is not { } a) return;
        a.Tinted = color != Vector3.Zero;
        if (a.Tinted) Light(a, color);
    }
    void IFieldEventHost.SetActorTrail(string actor, int part, bool on) { }
    void IFieldEventHost.CollapseActors(string selector, bool animate) { foreach (var a in Targets(selector)) if (Battle?.Combatants.TryGetValue(a.Id, out var c) == true) c.Dead = true; }
    (int X, int Z)? IFieldEventHost.ActorTile(string actor) => ResolveActor(actor) is { } a ? ((int)MathF.Floor(a.MapPosition.X / 128f), (int)MathF.Floor(a.MapPosition.Z / 128f)) : null;
    (float Distance, float Facing)? IFieldEventHost.MeasureActors(string actor, string target) =>
        ResolveActor(actor) is { } a && ResolveActor(target) is { } t ? (Vector3.Distance(a.MapPosition, t.MapPosition), a.FacingToward(t.MapPosition)) : null;
    void IFieldEventHost.SetActorWeaponModel(string selector, bool own, string asset)
    {
        foreach (var armed in Targets(selector))
            if (Battle != null && Battle.Combatants.TryGetValue(armed.Id, out var holder))
                Arm(holder, own ? holder.OwnWeapon : asset);
        Battle?.ShowWeapons();
    }
    void IFieldEventHost.FaceActorToActor(string actor, string target, float speed) { if (ResolveActor(actor) is { } a && ResolveActor(target) is { } t) a.TurnTo(a.FacingToward(t.MapPosition), 0, speed); }
    void IFieldEventHost.MaterialiseActor(string actor, bool reappear) { if (ResolveActor(actor) is { } a) a.Visible = reappear; }
    void IFieldEventHost.RedrawPlayerWeapon(in PresentationReceipt receipt, bool drawn, int set) { Battle?.SetWeapon("slot:0", drawn ? 1 : 0); _events.Complete(receipt); }
    void IFieldEventHost.WalkActorPath(string actor, int x, int z, bool snap) { if (ResolveActor(actor) is not { } a) return; if (snap) a.MapPosition = new Vector3(x, FloorAt(new Vector3(x, a.MapPosition.Y, z)) ?? a.MapPosition.Y, z); else Battle?.ScriptedWalk(a.Id, x, z); }
    void IFieldEventHost.FaceActorToTile(string actor, int tileX, int tileZ, float speed) { if (ResolveActor(actor) is { } a) a.TurnTo(a.FacingToward(new Vector3(tileX * 128 + 64, a.MapPosition.Y, tileZ * 128 + 64)), 0, speed); }
    void IFieldEventHost.SetActorsWeaponMode(string selector, int mode) { foreach (var a in Targets(selector)) Battle?.SetWeapon(a.Id, mode); }
    void IFieldEventHost.RestoreActor(string actor) { if (ResolveActor(actor) is { } a && Battle?.Combatants.TryGetValue(a.Id, out var c) == true) Battle.Restore(c, 0); }
    void IFieldEventHost.SetActorsDefeated(string selector, bool defeated) { foreach (var a in Targets(selector)) if (Battle?.Combatants.TryGetValue(a.Id, out var c) == true) c.Dead = defeated; }
    bool IFieldEventHost.MusicPlaying => _driver.MusicPlaying;
    string IFieldEventHost.MusicAsset => _musicAsset;
    void IFieldEventHost.StartMusic(string asset, int volume, int? fadeInFrames)
    {
        _musicAsset = asset;
        _musicLevel = volume / 127f;
        if (_content.Music(asset) is { } m) _driver.PlayMusic(m.Sequence, m.Bank, volume);
    }
    void IFieldEventHost.FadeMusicVolume(int volume, int frames) => _musicLevel = volume / 127f;
    void IFieldEventHost.StopMusic(string? asset, bool waitForFade, in PresentationReceipt receipt) { _musicAsset = ""; _driver.Stop(); _events.Complete(receipt); }
    void IFieldEventHost.HaltMusic() { _musicAsset = ""; _driver.Stop(); }
    void IFieldEventHost.SnapshotMusic() => _driver.Snapshot();
    int IFieldEventHost.MusicBar => _driver.MusicBar;
    void IFieldEventHost.PlaySound(string asset, int volume, int group)
    {
        try
        {
            if (_content.Sound(asset) is not { } s) return;
            int useGroup = group >= 0 ? group : s.Group;
            _sounds[asset] = asset;
            if (s.Bank != null) _driver.PlaySound(s.BankName, s.Bank, s.Id, useGroup, s.Pan, volume);
            else _driver.PlayResident(s.Id, useGroup, s.Pan, volume);
        }
        catch { }
    }
    void IFieldEventHost.StopAllSounds() { _driver.StopAllSounds(); _sounds.Clear(); }
    void IFieldEventHost.StopSoundGroup(int group, bool release) { if (release) _driver.ReleaseEventBank(); else _driver.StopSounds(group); }
    void IFieldEventHost.StopResidentSound(int residentId) => _driver.StopSound("", null, residentId);
    void IFieldEventHost.StopSound(string sound)
    {
        if (!_sounds.Remove(sound, out var p)) return;
        try { if (_content.Sound(p) is { } s) _driver.StopSound(s.BankName, s.Bank, s.Id); }
        catch { }
    }
    void IFieldEventHost.SlideSoundGroup(int group, bool pan, int value, int frames) => _driver.SlideGroup(group, pan, value, frames);
    void IFieldEventHost.SlideSound(string sound, bool pan, int value, int frames)
    {
        if (!_sounds.TryGetValue(sound, out var p)) return;
        try { if (_content.Sound(p) is { } s) _driver.SlideSound(s.BankName, s.Bank, s.Id, pan, value, frames); }
        catch { }
    }
    void IFieldEventHost.SetReverb(int value) => _driver.Reverb(value);
    void IFieldEventHost.SetAmbientHeld(bool held) { }
    void IFieldEventHost.MixActorSounds(string selector, int mode, int pan, int volume, int frames) { if (Actors.TryGetValue(selector, out var a)) a.MixSounds(mode, pan, volume, frames, 64, 127); }
    void IFieldEventHost.PlayRandomActorSound(string selector, IReadOnlyList<int> sounds) { if (sounds.Count > 0) _driver.PlayResident(sounds[Random.Shared.Next(sounds.Count)], -1, 64, 127); }

    // --- IRoomConditionContext ---
    int[] IRoomConditionContext.Flags => _events.Flags;
    (int X, int Z) IRoomConditionContext.AshleyTile => Player is { } p ? ((int)MathF.Floor(p.MapPosition.X / 128f), (int)MathF.Floor(p.MapPosition.Z / 128f)) : (0, 0);
    bool IRoomConditionContext.StandingStill => _control is not { Busy: true };
    int IRoomConditionContext.HostileCount => Battle?.HostileCount() ?? 0;
    string IRoomConditionContext.ResolveActor(int value) => value == 0 ? "slot:0" : $"slot:{value}";
    bool IRoomConditionContext.IsActorVisible(string id) => Actors.TryGetValue(id, out var a) && a.Visible;
    int? IRoomConditionContext.HitPointPercent(string id) => Battle?.HitPointPercent(id);
    bool IRoomConditionContext.IsActorMarked(string id) => Battle?.Combatants.TryGetValue(id, out var c) == true && c.Marked;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Battle?.Clear();
        foreach (var e in _effects) e.Dispose();
        _effects.Clear();
        _driver.Dispose();
        _stage.SetVisible(false);
    }
}
