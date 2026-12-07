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
    /// <summary>
    /// How wide a cell of the console's screen is shown for its height. The screen is 320 columns by 224 lines
    /// (BATTLE.PRG 0x800761A8 shows lines 0 to 223, with the projection's centre 112 lines down at 0x8007A60C),
    /// and it fills a television's 4:3 face, so a cell is 14/15 as wide as it is high. Retail's own footage agrees
    /// once its uploader's 16:9 stretch is undone: a cell shows 2.0 video pixels wide to 2.143 high. The HUD, the
    /// menus, the mini-map and the battle HUD stand on this grid; the dialogue and the system box do not (see
    /// <see cref="DialoguePixelAspect"/>).
    /// </summary>
    public const float PixelAspect = 14f / 15f;
    /// <summary>
    /// How wide a cell of the game's own 2D work is shown for its height. The console draws that work narrower
    /// than its screen: the speech balloon's paper tile repeats every 64 screen columns at 0.8715 of the screen's
    /// own column pitch (the footage's autocorrelation of the tile texture), and the dialogue, the system box and
    /// the balloon stand on it.
    /// </summary>
    public const float DialoguePixelAspect = 2.3125f * 3f / 4f / 1.99f;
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
    private sealed class ActiveBalloon
    {
        public int Box;
        public DialogueBoxLayout Layout;
        public DialogueBalloonMesh Mesh = null!;
        public string Text = "";
        public bool Centered;
        public int TopPadding;
        public int Age;
        public int OpenFrames;
        public float Shade = 1f;
    }

    private readonly Dictionary<int, ActiveBalloon> _balloons = new();
    private readonly OverlayLayer _balloonLayer = new() { Order = 0, VirtualWidth = 320f, VirtualHeight = VisibleLines, PixelAspect = DialoguePixelAspect };
    private readonly OverlayLayer _dimLayer = new() { Order = -1, VirtualWidth = 320f, VirtualHeight = VisibleLines, PixelAspect = 1f };
    private JsonObject? _scriptBalloons;
    private string? _litCrate;
    private RasterImage? _trailAtlas;
    private Vector4[] _trailStrips = Array.Empty<Vector4>();
    private RasterImage? _trapPanelImage;
    private Vector4[] _trapPanelTiles = Array.Empty<Vector4>();
    private bool _trailAtlasRegistered;
    private bool _trapPanelRegistered;
    private const string TrailKey = "trails";
    private const string TrapPanelKey = "trap_panels";
    private const float TrapPanelPull = 32f / MapConversion.UnitsPerMetre;
    private bool TrapsCleared => _events.Flags[32] != 0 || _events.Flags[64] != 0;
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
    private readonly IScreenOverlay _dialogueOverlay;
    private readonly IModelPreviewStage _previewStage;

    private readonly FieldSession _session = new();
    private readonly EventInterpreter _events;
    private readonly FieldEventPresenter _eventPresenter;
    private readonly FieldMenuController _menu;
    private readonly ItemMenuController _menuItems;
    private readonly MemoryCardController<JsonObject> _menuCards;
    private readonly SystemBoxPresenter _systemBox;
    private readonly MinimapPresenter _minimap;
    private readonly FieldHudPresenter _fieldHud;
    private readonly HudLetteringLayout? _lettering;
    private readonly DialogueConversion.FontSheet? _dialogueFont;
    private readonly RasterImage? _paper;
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
    private bool _hideFirstPerson;
    private bool _cutaway = true;
    private float _roomNear = -1f;
    private float _eventNear = 64f, _eventFar = 4096f;
    private (int X, int Z) _tile = (-1, -1);
    private (int X, int Z, float Facing, int Level) _arrival = (4, 2, 2048, 0);
    private bool _arrivalHalf;
    private int[]? _swingSounds;
    private JsonObject? _door;
    private int _messageFrames;
    private bool _inventoryLoaded;
    private readonly HashSet<int> _hiddenGroups = new();
    private (string Name, bool FirstPerson, int Mask)[]? _roomGroups;
    private readonly List<FieldEffect> _effects = new();
    private readonly HashSet<string> _manualAtlases = new(StringComparer.Ordinal);
    private readonly List<JsonObject> _dropped = new();
    private readonly Dictionary<FieldActor, (int Frames, Vector3 Light)> _fading = new();
    private readonly Dictionary<FieldActor, (int Mode, int Frames, bool Tinted, Vector3 Light)> _materialising = new();
    private readonly Dictionary<string, int> _roomActorIndex = new(StringComparer.Ordinal);
    private (int Lid, int Other, Action Then)? _afterLid;
    private readonly List<TextureFrameAnim> _textureFrames = new();
    private sealed class TextureFrameAnim
    {
        public string Texture = "";
        public RasterImage BaseImage = null!;
        public RasterImage Strip = null!;
        public int X, Y, W, H, Frames, TicksPerFrame, Counter, Current;
    }
    private ResultsPresenter? _results;
    private IPs1ScreenHost? _resultsScreen;
    private IScreenOverlay? _resultsOverlay;
    private bool _resultsActive;
    private int _resultsDimFrames;
    private float _dimAlpha;
    private const float ResultsDim = 0.72f;
    private bool _unmapped;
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
            ? new HudLetteringLayout(ReadIntArray(lbl["widths"] as JsonArray), ReadIntArray(lbl["columns"] as JsonArray), ReadIntArray(lbl["kerning"] as JsonArray), PixelAspect)
            : null;

        // The room is drawn into the host's picture target (the console's screen shape, four times its
        // grid) and the host stretches that target over the 4:3 frame, so the room keeps all 320 columns
        // and the screen's own layers land on the picture's console lines, as they do on the console.
        _stage = _host.CreateStageMount("Field", inSubViewport: true);
        _field = _stage.Field;
        _hudOverlay = _host.CreateScreenOverlay("FieldHud", 5);
        _battleHudOverlay = _host.CreateScreenOverlay("BattleHud", 6);
        _minimapOverlay = _host.CreateScreenOverlay("Minimap", 7);
        _dialogueOverlay = _host.CreateScreenOverlay("FieldDialogue", 7);
        _systemOverlay = _host.CreateScreenOverlay("SystemBox", 8);
        _menuOverlay = _host.CreateScreenOverlay("FieldMenu", 9);
        _itemOverlay = _host.CreateScreenOverlay("ItemMenu", 10);
        _mapOverlay = _host.CreateScreenOverlay("FieldMap", 10);
        _cardOverlay = _host.CreateScreenOverlay("MemoryCard", 11);
        _cardBannerOverlay = _host.CreateScreenOverlay("MemoryCardBanner", 12);
        _previewStage = _host.CreateModelPreviewStage("PreviewStage", 10, 640, 576, 2f * MathF.Atan(128f / 512f) * (180f / MathF.PI), 0.05f, 4096f / MapConversion.UnitsPerMetre, _itemOverlay, "stage");

        BindOverlayAtlas(_hudOverlay, "labels", "hud_labels");
        BindOverlayAtlas(_hudOverlay, "digits", "hud_digits");
        BindOverlayAtlas(_systemOverlay, "labels", "hud_labels");
        // The screen's own font stands on the screen's grid, so a glyph is a cell's shape shorter in rows than it
        // is wide; the balloon's font stands on the dialogue's narrower pitch and keeps its own shape.
        var systemFont = _content.Data("system_font") is JsonObject sf && BindOverlayAtlas(_systemOverlay, "system_font", "system_font_image")
            ? new DialogueConversion.FontSheet(sf, PixelAspect)
            : null;
        _systemBox = new SystemBoxPresenter(_systemOverlay, VisibleLines, PixelAspect, fontSheet: systemFont);
        _dialogueFont = _content.Data("dialogue_font") is JsonObject df && BindOverlayAtlas(_dialogueOverlay, "dialogue_font", "dialogue_font_image")
            ? new DialogueConversion.FontSheet(df)
            : null;
        _paper = _content.Image("dialogue_paper");
        BindOverlayAtlas(_dialogueOverlay, "dialogue_paper", "dialogue_paper");

        BindOverlayAtlas(_minimapOverlay, "cursor", "hud_cursor");

        BindOverlayAtlas(_menuOverlay, "labels", "hud_labels");
        BindOverlayAtlas(_menuOverlay, "cursor", "hud_cursor");
        BindOverlayAtlas(_menuOverlay, "digits", "hud_digits");
        if (systemFont != null) BindOverlayAtlas(_menuOverlay, "system_font", "system_font_image");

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
        if (systemFont != null) BindOverlayAtlas(_itemOverlay, "system_font", "system_font_image");
        _menuItems = new ItemMenuController(_itemOverlay, _previewStage, _lettering, hasItemDigits, text => systemFont != null ? systemFont.Measure(text) : text.Length * 6f, systemFont, PixelAspect);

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
        if (systemFont != null) BindOverlayAtlas(_mapOverlay, "system_font", "system_font_image");
        var map = new MapCanvasController(_mapOverlay, VisibleLines, PixelAspect, v => { if (!v) _mapOverlay.ClearLayer("map"); });
        map.Configure(_content, hasMapBg, _lettering, systemFont);

        BindOverlayAtlas(_cardOverlay, "labels", "hud_labels");
        BindOverlayAtlas(_cardOverlay, "cursor", "hud_cursor");
        BindOverlayAtlas(_cardOverlay, "buttons", "hud_page_944");
        BindOverlayAtlas(_cardOverlay, "icons", "hud_page_848");
        BindOverlayAtlas(_cardOverlay, "digits", "hud_digits");
        BindOverlayAtlas(_cardOverlay, "words", "hud_page_848");
        BindOverlayAtlas(_cardOverlay, "pictures", "memory_card_pictures");
        if (systemFont != null) BindOverlayAtlas(_cardOverlay, "system_font", "system_font_image");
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
            writeSlot: (card, slot, location, saveData) => SaveGame(savesRoot, card, slot, location),
            systemFont: systemFont);
        _menuCards.Sound = MenuSound;

        _minimap = new MinimapPresenter(_minimapOverlay, _minimapOverlay, VisibleLines, PixelAspect);
        _fieldHud = new FieldHudPresenter(_hudOverlay, VisibleLines, PixelAspect);
        _fieldHud.Configure(_lettering);
        _menu = new FieldMenuController(this, _menuOverlay, map, _lettering, VisibleLines, PixelAspect, systemFont);

        _host.SetStageLayout(showVideo: false, show2DScreen: false, showNotice: false, showFrame: true, showField: true, showScenePicture: true);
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

    private float EventProjection => _field.GetCameraView() is { } cam && cam.FovDegrees > 0.1f
        ? VisibleLines / 2f / MathF.Tan(cam.FovDegrees * MathF.PI / 360f)
        : Gameplay.Projection;

    public void Process(double delta)
    {
        if (_disposed || RoomDocument == null) return;
        _driver.Advance(delta);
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
        StepChoice();
        if (_events.Loaded && _events.Skippable && !Controlled && (_events.SkipRequested || _host.IsActionJustPressed("ps_start")))
        {
            _events.Skip();
            _events.Step();
        }
        if (_oddFrame)
        {
            foreach (var actor in Actors.Values)
            {
                RunClipScript(actor);
                RunClipMovement(actor);
                RunClipSounds(actor);
                actor.StepSounds();
                if (!actor.Tinted) Light(actor, actor.ParentActor != null ? actor.ParentActor.Light : FloorLight(actor));
                actor.Apply();
                PlaceShadow(actor);
            }
            if (!Controlled)
            {
                Battle?.StepNumbers();
                Battle?.StepScripted();
            }
            FadeTheDead();
            StepMaterialising();
            if (_events.Loaded) StepEvent();
            if (_disposed) return;
            _rain.Step();
            _rain.PresentTo(_field, MapConversion.UnitsPerMetre, EffectLayer);
            _vibration.Step();
            _mechanics.StepPlatforms(Player, null, (group, pos) => _field.SetActorPosition(group.ToString(), Vector3.Transform(pos, FieldActor.RetailSpaceMatrix)));
            StepSwings();
            StepGroupScripts();
            _session.StepControl(this);
            StepMessage();
            StepCrates();
            StepEffects();
            if (_trails.ActiveCount > 0) StepTrails();
            StepTrapPanels();
            StepTextureFrames();
            _palettes.Step(ShowPalette);
            StepResults();
            StepBalloons();
            _minimap.Step30Hz();
            _minimap.Set(Controlled && HudShown && !_menu.Open && !_session.ShortcutOpen && Battle?.Paused != true && Battle?.Hud?.Acting != true && !_lookAround, Gameplay.Yaw, Battle?.Drawn == true);
            // Retail shows the field's HP, MP and RISK block while the party walks, and hides it while an
            // event runs; the battle HUD draws the same block while an enemy is drawn. A menu that stands over
            // the field leaves the block up: the command list (f_057, s_0248), the magic page (s_0461) and the
            // chest's window (g_0193, m_014) all show it, and the pages that fill the screen cover it with
            // their own black.
            var ashley = Battle?.Ashley;
            _fieldHud.Set(
                Controlled && HudShown && _balloons.Count == 0 && !_session.ShortcutOpen
                    && Battle?.Drawn != true && Battle?.Paused != true && Battle?.Hud?.Acting != true && !_lookAround,
                ashley?.Hp ?? 0, ashley?.MaxHp ?? 0, ashley?.Mp ?? 0, ashley?.MaxMp ?? 0, ashley?.Risk ?? 0,
                ashley?.Limbs);
        }
        if (_disposed) return;
        _field.AdvancePresentation();
        ApplyCamera();
        ShowRoomGroups();
        bool staged = _field.CameraScriptMode && !Controlled;
        float projection = staged ? EventProjection : Gameplay.Projection;
        float far = staged ? _eventFar : 4096f;
        float near = staged ? _eventNear : 64f;
        _field.UpdateRoomNearFaces(
            projection, far, near, MapConversion.UnitsPerMetre, _hideFirstPerson,
            Ps1GteProjection.Project, Ps1GteProjection.GpuDrops);
        foreach (var actor in Actors.Values)
        {
            if (actor.ParentActor != null) actor.Apply();
            actor.ProjectAsRetail(projection, far);
        }
    }

    private void RunClipMovement(FieldActor actor)
    {
        string clip = _field.ActorCurrentAnimation(actor.Id);
        if (clip.Length > 0) actor.AssignedClip = clip;
        else clip = actor.AssignedClip;
        if (clip.Length == 0) return;
        var def = _content.Character($"character_{actor.Character:X2}")?.Definition;
        var delta = ActorClipScript.StepMovementFromJson(def, clip, actor.ClipFrame(clip), ref actor.MoveClip, ref actor.MoveFrame);
        if (delta != Vector3.Zero) actor.MapPosition += delta;
    }

    private void RunClipSounds(FieldActor actor)
    {
        if (!actor.Visible) return;
        string clip = _field.ActorCurrentAnimation(actor.Id);
        if (clip.Length == 0) clip = actor.AssignedClip;
        if (clip.Length == 0) return;
        var def = _content.Character($"character_{actor.Character:X2}")?.Definition;
        ActorClipScript.CollectSoundsFromJson(def, clip, actor.ClipFrame(clip), actor.MapPosition.Y,
            ref actor.SoundClip, ref actor.SoundFrame, n => Random.Shared.Next(n),
            sound => PlayActorSound(actor, $"c{actor.Character:X2}_{sound}_p128"));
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
    private readonly List<string> _heldAmbience = new();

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

    public void LoadRoom(int zone, int map, bool resume = false, bool continueEvent = false, bool reloadZone = false)
    {
        if (reloadZone || zone != Zone) _events.BeginZone(resume);
        _events.BeginRoom(resume, continueEvent);
        if (Battle?.Ashley is { } carried)
        {
            RememberEnemies();
            _playerHp = carried.Hp;
            _playerMp = carried.Mp;
            _playerDrawn = Battle.Drawn;
        }
        Zone = zone;
        Map = map;
        string key = $"field_z{zone:d3}_m{map:d2}";
        RoomDocument = _content.Data(key)?.DeepClone() as JsonObject;
        if (RoomDocument == null) return;

        Battle?.Clear();
        Battle = null;
        foreach (var e in _effects) e.Dispose();
        _effects.Clear();
        _trails.Clear();
        _palettes.Clear();
        _mechanics.Clear();
        _textureFrames.Clear();
        _trailAtlasRegistered = false;
        _trapPanelRegistered = false;
        _eventEffect = null;
        _fading.Clear();
        _materialising.Clear();
        _heldAmbience.Clear();
        _afterLid = null;
        if (_resultsActive)
        {
            _resultsActive = false;
            if (_resultsScreen != null) { _resultsScreen.Clear(); _resultsScreen.Visible = false; }
            _resultsOverlay?.ClearLayer("results_prompt");
            ((IFieldMenuHost)this).DimField(0f);
        }
        _unmapped = false;
        _cutaway = true;
        _lookAround = false;
        _hideFirstPerson = false;
        _roomNear = -1f;
        _eventNear = 64f;
        _eventFar = 4096f;
        _rain.Clear();
        EnteredMarker = -1;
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
            _stage = _host.CreateStageMount("VagrantField", inSubViewport: true);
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
        _field.SetScreenBackground(new Rgba32(0, 0, 0, 255));
        LoadTextureFrames(RoomDocument, textures);
        if (!continueEvent)
        {
            _balloons.Clear();
            _dialogueOverlay.ClearLayer("balloons");
            _session.ClearChoice();
        }
        _litCrate = null;
        _field.PrepareEnvironment();
        _field.SetRoomNearFaces(roomFaces);
        _field.CameraScriptMode = true;
        _collision.LoadFromJson(RoomDocument);
        _mechanics.LoadSwingsFromJson(RoomDocument["swings"] as JsonArray, RoomDocument["chests"] as JsonArray, i => i >= 0 && i < _events.Flags.Length ? _events.Flags[i] : 0);
        _mechanics.LoadGroupScriptsFromJson(RoomDocument["group_scripts"] as JsonArray, group =>
        {
            string id = group.ToString();
            if (!_field.HasActor(id)) return null;
            var p = Vector3.Transform(_field.ActorPosition(id), FieldActor.InverseRetailSpaceMatrix) * 16f;
            return new IntVector3((int)MathF.Round(p.X), (int)MathF.Round(p.Y), (int)MathF.Round(p.Z));
        });
        _mechanics.LoadPlatformsFromJson(RoomDocument["platforms"] as JsonArray, _arrival.Level);
        foreach (var platform in _mechanics.Platforms) if (platform.Off) _hiddenGroups.Add(platform.Group);
        _crates.LoadFromJson(RoomDocument["crates"] as JsonArray, id => _field.HasActor(id), i => _events.Flags[i], (id, v) => _field.SetActorVisible(id, v), (x, z) => _collision.TileCentreHeight(x, z), crate => _field.SetActorPosition(crate.Id, Vector3.Transform(crate.Centre, FieldActor.RetailSpaceMatrix)));
        _conditions.LoadFromJson(RoomDocument["conditions"] as JsonArray);
        _rain.LoadRoomFromJson(RoomDocument["weather"] as JsonObject);
        FieldSession.LoadRoomMetadata(RoomDocument, Gameplay, _events);
        _traps.LoadFromJson(RoomDocument, out string? trapTexKey, out _trapPanelTiles);
        _trapPanelImage = trapTexKey != null && textures.TryGetValue(trapTexKey, out var trapImg) ? trapImg : null;
        LoadInventory();
        Inventory.Visited.Add((zone, map));

        Battle = new FieldBattleController<FieldActor>(this, BuildBattleHud());
        Battle.ShowHud(HudShown);
        Battle.Assign(Inventory.Abilities, Inventory.ChainButtons, Inventory.DefenseButtons);
        Battle.Felled += (felled, action) =>
        {
            Record.RecordKill(felled.Class, felled.MaxHp, action, Battle.Ashley?.Category);
            _reclaimCheck = true;
        };
        Battle.Defeated += defeated =>
        {
            if (FieldInventory.RollDrop(defeated.Drops, defeated.DropItems, n => Random.Shared.Next(n)) is { } loot)
                _dropped.Add(loot);
            ((IFieldHost)this).CheckConditions(0x08);
        };
        Battle.AshleyActed += () => _reclaimCheck = true;
        Spawn("slot:0", 0, _arrival.X, _arrival.Z);
        if (Player is { } ashley)
        {
            if (_arrival.Level >= 2 && _arrival.Level - 2 < _mechanics.Platforms.Count)
            {
                var platform = _mechanics.Platforms[_arrival.Level - 2];
                ashley.MapPosition = platform.Position + new Vector3(0f, platform.Top, 0f);
                _field.SetActorPosition(platform.Group.ToString(), Vector3.Transform(platform.Position, FieldActor.RetailSpaceMatrix));
            }
            if (_arrivalHalf)
            {
                bool alongX = (int)(_arrival.Facing / 1024f) % 2 == 0;
                var nudged = ashley.MapPosition + (alongX ? new Vector3(64f, 0f, 0f) : new Vector3(0f, 0f, 64f));
                ashley.MapPosition = nudged with { Y = FloorHeight(nudged) };
                _arrivalHalf = false;
            }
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
            else if (Inventory.Unarmed)
                Battle.EquipWeapon(combatant, new JsonObject { ["category"] = 10, ["damage_type"] = 1 }, new JsonObject());
            foreach (var (limb, record) in Inventory.EquippedArmour)
                FieldBattleController<FieldActor>.EquipArmour(combatant, limb, record);
            combatant.Strength += Inventory.Gains[0];
            combatant.Intelligence += Inventory.Gains[1];
            combatant.Agility += Inventory.Gains[2];
            combatant.MaxHp += Inventory.Gains[3];
            combatant.MaxMp += Inventory.Gains[4];
            if (_playerHp < 0) { combatant.Hp = combatant.MaxHp; combatant.Mp = combatant.MaxMp; }
            _control = new FieldPlayer(ashley, FloorAt, Stairs) { Crowded = Battle.Crowded, Ceiling = _collision.CeilingAt };
            Gameplay.Place(ashley.MapPosition);
            _field.CameraEye = Vector3.Transform(Gameplay.Eye, FieldActor.RetailSpaceMatrix);
            _field.CameraTarget = Vector3.Transform(Gameplay.LookAt, FieldActor.RetailSpaceMatrix);
            _field.SetCameraPerspective(2f * MathF.Atan(VisibleLines / 2f / 512f) * 360f / MathF.PI, 0.05f, 100f);
        }
        SpawnRoomActors();
        string entryEvent = $"event_z{zone:d3}_m{map:d2}";
        if (resume)
        {
            _events.Unload();
            ((IFieldHost)this).EnterPlayerControl();
        }
        else if (continueEvent)
            Controlled = false;
        else if (StartEvent(entryEvent))
            Controlled = false;
        else
            ((IFieldHost)this).EnterPlayerControl();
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
        return new BattleHudController(_battleHudOverlay, () => _host.ViewportSize, _lettering, PixelAspect, banner, emotes, pointer, cue, statusPage, noticePage);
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
        var bgLayers = new List<PortableBackgroundLayerSpec>();
        if (doc["background_layers"] is JsonArray bgArr)
            foreach (var bg in bgArr)
            {
                if (bg is not JsonObject layer || layer["texture"]?.GetValue<string>() is not { Length: > 0 } bgTex) continue;
                var refSize = layer["reference_size"] as JsonArray;
                var pixSize = layer["pixel_size"] as JsonArray;
                bgLayers.Add(new PortableBackgroundLayerSpec
                {
                    Resource = bgTex,
                    Texture = bgTex,
                    Enabled = true,
                    ReferenceSize = refSize is { Count: >= 2 } ? new Vector2(refSize[0]?.GetValue<float>() ?? 320f, refSize[1]?.GetValue<float>() ?? 224f) : new Vector2(320f, 224f),
                    PixelSize = pixSize is { Count: >= 2 } ? new Vector2(pixSize[0]?.GetValue<float>() ?? 256f, pixSize[1]?.GetValue<float>() ?? 256f) : new Vector2(256f, 256f),
                    Distance = layer["distance"]?.GetValue<float>() ?? 64f,
                    Height = layer["height"]?.GetValue<float>() ?? 10f,
                    Turns = layer["turns"]?.GetValue<float>() ?? 1f,
                });
            }
        return (new PortableFieldDocument { Models = models, Objects = objects, BackgroundLayers = bgLayers }, textures, roomFaces);
    }

    private void LoadTextureFrames(JsonObject doc, Dictionary<string, RasterImage> textures)
    {
        _textureFrames.Clear();
        if (doc["texture_frames"] is not JsonArray arr) return;
        foreach (var node in arr)
        {
            if (node is not JsonObject f) continue;
            string? texKey = f["texture"]?.GetValue<string>();
            string? stripKey = f["strip"]?.GetValue<string>();
            if (texKey == null || stripKey == null || !textures.TryGetValue(texKey, out var baseImg) || !textures.TryGetValue(stripKey, out var stripImg)) continue;
            if (f["rect"] is not JsonArray rect || rect.Count < 4) continue;
            int frames = f["frames"]?.GetValue<int>() ?? 0;
            int ticks = Math.Max(2, f["ticks_per_frame"]?.GetValue<int>() ?? 2);
            if (frames <= 1) continue;
            var mutable = new RasterImage(baseImg.Width, baseImg.Height);
            mutable.CopyFrom(baseImg, 0, 0, baseImg.Width, baseImg.Height, 0, 0);
            _textureFrames.Add(new TextureFrameAnim
            {
                Texture = texKey,
                BaseImage = mutable,
                Strip = stripImg,
                X = rect[0]?.GetValue<int>() ?? 0,
                Y = rect[1]?.GetValue<int>() ?? 0,
                W = rect[2]?.GetValue<int>() ?? 0,
                H = rect[3]?.GetValue<int>() ?? 0,
                Frames = frames,
                TicksPerFrame = ticks,
            });
        }
    }

    private void StepTextureFrames()
    {
        for (int i = 0; i < _textureFrames.Count; i++)
        {
            var anim = _textureFrames[i];
            anim.Counter += 2;
            if (anim.Counter < anim.TicksPerFrame) continue;
            anim.Counter -= anim.TicksPerFrame;
            anim.Current = (anim.Current + 1) % anim.Frames;
            anim.BaseImage.CopyFrom(anim.Strip, 0, anim.H * anim.Current, anim.W, anim.H, anim.X, anim.Y);
            _field.UpdateTexture(anim.Texture, anim.BaseImage);
        }
    }

    private void TransformPalette(string target, int op, Vector3 delta, int fade) =>
        ShowPalette(target, _palettes.Transform(target, op, delta, fade));

    private void ShowPalette(string target, PaletteState palette)
    {
        if (target == "sky") return;
        float r = Math.Clamp(palette.Scale + palette.Grey * 0.5f + palette.Offset.X, 0f, 2f);
        float g = Math.Clamp(palette.Scale + palette.Grey * 0.5f + palette.Offset.Y, 0f, 2f);
        float b = Math.Clamp(palette.Scale + palette.Grey * 0.5f + palette.Offset.Z, 0f, 2f);
        if (target == "room")
        {
            _field.SetFieldLight(new Rgba32((byte)Math.Clamp(r * 255f, 0f, 255f), (byte)Math.Clamp(g * 255f, 0f, 255f), (byte)Math.Clamp(b * 255f, 0f, 255f), 255), Actors.Keys);
            return;
        }
        bool identity = MathF.Abs(palette.Scale - 1f) < 0.001f && palette.Grey < 0.001f && palette.Offset.LengthSquared() < 0.0001f;
        if (Actors.ContainsKey(target) || _field.HasActor(target))
            _field.SetActorTint(target, new Vector3(r, g, b), !identity);
    }

    private void RememberEnemies()
    {
        if (_session.FindRoomEnemyMemory(Zone, Map) is not { } states || Battle == null) return;
        foreach (var (reference, index) in _roomActorIndex)
            if (Battle.Combatants.TryGetValue(reference, out var c) && c.Hostile && (states.Count < 8 || states.ContainsKey(index)))
            {
                var limbs = new int[c.Limbs.Count];
                for (int i = 0; i < limbs.Length; i++) limbs[i] = c.Limbs[i].Hp;
                states[index] = new FieldSession.RememberedEnemy(c.Hp, c.Mp, limbs, c.Actor.MapPosition, c.Actor.Facing, c.Dead, Battle.Bearing(c));
            }
    }

    private void SpawnRoomActors()
    {
        _roomActorIndex.Clear();
        var remembered = _session.EnterRoomEnemyMemory(Zone, Map);
        if (RoomDocument?["room_actors"] is not JsonArray records) return;
        var reserved = new HashSet<int>();
        foreach (var node in records)
            if (node is JsonObject r && (r["slot"]?.GetValue<int>() ?? 0) is var named and not 0) reserved.Add(named);
        for (int i = 0; i < records.Count; i++)
        {
            if (records[i] is not JsonObject entry || (entry["hidden"]?.GetValue<bool>() ?? false)) continue;
            remembered.TryGetValue(i, out var state);
            if (state?.Dead == true) continue;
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
            _roomActorIndex[slot] = i;
            if (state != null)
            {
                combatant.Hp = Math.Min(state.Hp, combatant.MaxHp);
                combatant.Mp = Math.Min(state.Mp, combatant.MaxMp);
                for (int k = 0; k < state.Limbs.Length && k < combatant.Limbs.Count; k++) combatant.Limbs[k].Hp = state.Limbs[k];
                actor.MapPosition = state.Position;
                actor.Facing = state.Facing;
            }
            Battle.Restore(combatant, state?.Standing ?? -1);
            combatant.OwnWeapon = stats["weapon"]?["asset"]?.GetValue<string>() ?? "";
            Arm(combatant, combatant.OwnWeapon);
            if (stats["shield"] is JsonObject enemyShield)
                Arm(combatant, enemyShield["asset"]?.GetValue<string>() ?? "", shield: true);
            combatant.Drops = stats["drops"] as JsonObject;
            combatant.DropItems = entry["items"] as JsonArray;
            actor.Animate($"{combatant.Set}_{FieldPlayer.Idle}", 0);
            actor.Apply();
        }
    }

    private bool Spawn(string reference, int character, int tileX, int tileZ, bool virtualActor = false)
    {
        if (Actors.TryGetValue(reference, out var replaced))
        {
            Battle?.RemoveActor(replaced.Id);
            _roomActorIndex.Remove(replaced.Id);
            Actors.Remove(replaced.Id);
            foreach (var other in Actors.Values)
                if (other.ParentActor == replaced) other.ParentActor = null;
        }
        _field.RemoveActor(reference);
        var pos = new Vector3(tileX * 128 + 64, 0, tileZ * 128 + 64);
        pos.Y = FloorHeight(pos);
        if (virtualActor || character == 127)
        {
            var vActor = new FieldActor(reference, character) { Presentation = _field, Visible = false, Flags = 1 };
            vActor.MapPosition = pos;
            Actors[reference] = vActor;
            return true;
        }
        string asset = $"character_{character:X2}";
        var ch = _content.Character(asset);
        if (ch is not { } loaded) return false;
        int head = loaded.Definition["head_skeleton_bone"]?.GetValue<int>() ?? loaded.Definition["head_bone"]?.GetValue<int>() ?? -1;
        if (!_field.SpawnCompiledModel(reference, asset, loaded.Model, head)) return false;
        var actor = new FieldActor(reference, character)
        {
            Presentation = _field,
            LoadAnimationSet = LoadActorAnimationSet,
            Visible = false,
            Flags = 0,
            ShadowRadius = loaded.Definition["shadow"]?.GetValue<int>() ?? 0,
            RoomLit = loaded.Definition["room_lit"]?.GetValue<bool>() ?? true,
        };
        actor.MapPosition = pos;
        Actors[reference] = actor;
        if (!actor.Animate("base_" + FieldPlayer.Idle, 0)) actor.Animate("rest", 0);
        actor.Apply();
        return true;
    }

    private void Arm(FieldBattleController<FieldActor>.Combatant combatant, string asset, bool shield = false)
    {
        var def = _content.Character($"character_{combatant.Actor.Character:X2}")?.Definition;
        int bone = def?[shield ? "shield_skeleton_bone" : "weapon_skeleton_bone"]?.GetValue<int>()
            ?? def?[shield ? "shield_bone" : "weapon_bone"]?.GetValue<int>()
            ?? -1;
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
        (Vector3 Eye, Vector3 Target, float Projection)? effectView = null;
        foreach (var effect in _effects)
            if (effect.View is { } v) { effectView = v; break; }
        bool eventCamera = _field.CameraScriptMode;
        var frame = Gameplay.ComputeCameraFrame(
            Controlled, eventCamera, _eventNear, _eventFar, _hideFirstPerson,
            VisibleLines, MapConversion.UnitsPerMetre,
            effectView, _lookAround, Player?.MapPosition, _session.LookYaw, _session.LookPitch, GameplayCamera.LookHeight);
        _field.SetOrderingTable(MapConversion.UnitsPerMetre * frame.OrderScale, 1 / 12f, 1 / 16f, 1 / 4f, 1, 4 / (MapConversion.UnitsPerMetre * frame.OrderScale), 2046);
        if (frame.PixelCut != _roomNear)
        {
            _roomNear = frame.PixelCut;
            _field.SetFieldNearCut(frame.PixelCut);
            int count = (RoomDocument?["room_groups"] as JsonArray)?.Count ?? 0;
            for (int g = 0; g < count; g++) _field.SetModelOrder(g.ToString(), _hideFirstPerson);
        }
        if (Controlled)
        {
            if (_field.CameraAnchor.Length > 0) _field.SetCameraAnchor("");
            _field.StopCameraPoints();
            _field.CameraEye = Vector3.Transform(frame.Eye, FieldActor.RetailSpaceMatrix);
            _field.CameraTarget = Vector3.Transform(frame.Target, FieldActor.RetailSpaceMatrix);
            _field.SetCameraPerspective(frame.FovDegrees, frame.Near, frame.Far);
            return;
        }
        if (eventCamera && _field.GetCameraView() is { } cam)
            _field.SetCameraPerspective(cam.FovDegrees, frame.Near, frame.Far);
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
            var (name, firstPerson, mask) = _roomGroups[g];
            if (_field.HasActor(name))
                _field.SetActorVisible(name, !_hiddenGroups.Contains(g) && !(_hideFirstPerson && firstPerson) && (!_cutaway || (mask & (1 << octant)) != 0));
        }
    }

    private void StepMessage()
    {
        if (_messageFrames > 0 && --_messageFrames == 0) _systemBox.Text = "";
    }

    public void MenuSound(int id) { if (!_disposed) _driver.PlayResident(id, -1, 64, 127); }

    public float? FloorAt(Vector3 point) => _collision.FloorAt(point, _mechanics.PlatformTop, _crates.CrateTop);
    public float FloorHeight(Vector3 point) => _collision.FloorHeight(point, _mechanics.PlatformTop, _crates.CrateTop);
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
    bool IFieldHost.LidWaiting => _afterLid != null;
    bool IFieldHost.MenuOpen => _menu.Open;
    bool IFieldHost.EventChainPending => _events.ChainPending;
    bool IFieldHost.GameplayCameraInEvent => _events.GameplayCameraInEvent;
    bool IFieldHost.BattleBusy => Battle?.Busy == true;
    bool IFieldHost.BattleDrawn => Battle?.Drawn == true;
    bool IFieldHost.BattleGameOver => Battle?.GameOver == true;
    bool IFieldHost.HasGameOverEvent => _content.Data("event_evt0000") != null;
    bool IFieldHost.HasBattle => Battle != null;
    BattleFighter? IFieldHost.Ashley => Battle?.Ashley;
    Vector3 IFieldHost.PlayerPosition => Player?.MapPosition ?? Vector3.Zero;
    bool IFieldHost.OddFrame => _oddFrame;
    (int X, int Z) IFieldHost.LastTile { get => _tile; set => _tile = value; }
    int IFieldHost.SavePoint { set => SavePoint = value; }
    void IFieldHost.StepDoor()
    {
        if (_door == null) return;
        if ((_door["walk_in"]?.GetValue<bool>() ?? false) && _control != null && Player is { } walker)
            _control.Step(walker.Facing, true);
        if (_field.ScreenFadeLevel < 1f) return;
        var areaRoom = FieldSession.FindAreaRoom(_content, RoomDocument, Zone, Map, Zone, Map);
        var d = FieldSession.ResolveDoor(_door, Zone, areaRoom);
        _door = null;
        _arrival = (d.DestX, d.DestZ, d.Facing, d.DestLevel);
        _arrivalHalf = d.Half;
        LoadRoom(d.Zone, d.Map);
        EnteredMarker = d.EnteredMarker;
        _field.SetScreenFade(ScreenFadeMode.Subtract, 1f, -8f / 255f / 2f);
    }
    void IFieldHost.OpenGameOverLoad() { _field.ClearScreenPictures(); _menu.OpenLoad(); }
    void IFieldHost.EnterPlayerControl()
    {
        if (Player is not { } ashley) return;
        if (!_unmapped) Inventory.Visited.Add((Zone, Map));
        _field.StopCameraPoints();
        _field.SetCameraAnchor("");
        _minimap.SetRooms(RoomDocument?["minimap"] as JsonArray, Inventory.Visited, flag => _events.Flags[flag] != 0, EnteredMarker);
        ashley.Visible = true;
        foreach (var actor in Actors.Values) actor.WeaponOut = null;
        _control = new FieldPlayer(ashley, FloorAt, Stairs)
        {
            Set = Battle?.Drawn == true && Battle.Ashley != null ? Battle.Ashley.BattleSet : "base",
            Crowded = Battle != null ? Battle.Crowded : null,
            Ceiling = _collision.CeilingAt,
        };
        Gameplay.Place(ashley.MapPosition);
        if (!_events.MainActive && !_events.ChainPending && !_events.TransitionPending)
            _events.Unload();
        Controlled = true;
    }
    bool IFieldHost.StepMenu(Func<string, bool> pressed) => _menu.Step(pressed);
    void IFieldHost.FreezeActors(bool frozen) { foreach (var id in Actors.Keys) _field.SetActorAnimationSpeed(id, frozen ? 0f : 1f); }
    void IFieldHost.OpenMenu() => _menu.Show(true);
    void IFieldHost.StepGameplayCameraInEvent() { if (Player is { } p) Gameplay.Step(p.MapPosition, 0, false); }
    void IFieldHost.StepMessage() => StepMessage();
    void IFieldHost.StepAfterLid()
    {
        if (_afterLid is not { } pending) return;
        if (_mechanics.IsAnimationRunning(pending.Lid, pending.Other)) return;
        _afterLid = null;
        pending.Then();
    }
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
        var reqs = ReadIntArray(_content.Data("battle_abilities")?["requirements"] as JsonArray);
        bool ability = reqs.Length > 0 && Record.AbilityDue(reqs);
        if (art >= 0 || ability)
        {
            if (Player is { } ashley) SpawnEffect(20, ashley, ashley);
            _menu.OpenReclaim(art, ability);
        }
    }
    bool IFieldHost.StepShortcuts() =>
        _session.StepShortcuts(
            _host.IsActionPressed("ps_l2") && HudShown && !_lookAround && Battle is { Busy: false, Paused: false } && _control is { Busy: false },
            _menu.ShortcutName, _menu.ShortcutUsable,
            () => _control!.Halt(),
            frozen => { foreach (var id in Actors.Keys) _field.SetActorAnimationSpeed(id, frozen ? 0f : 1f); },
            ((IFieldMenuHost)this).DimField,
            (names, usable, frame) => Battle?.Hud?.Shortcuts(names, usable, frame),
            MenuSound, i => _menu.OpenShortcut(i));
    void IFieldHost.SetLookAround(bool on) { _lookAround = on; _hideFirstPerson = on; }
    Vector2 IFieldHost.ReadStick() => new(_host.GetAxis("ps_left", "ps_right"), _host.GetAxis("ps_up", "ps_down"));
    bool IFieldHost.ReadWalkHeld() => _host.IsActionPressed("ps_r2");
    int IFieldHost.ReadCameraTurn() => (_host.IsActionPressed("ps_l1") ? 1 : 0) - (_host.IsActionPressed("ps_r1") ? 1 : 0);
    void IFieldHost.HaltPlayer() => _control?.Halt();
    private static (int X, int Z, int Quadrant) Front(FieldActor ashley)
    {
        var pos = ashley.MapPosition;
        int quadrant = (int)MathF.Floor(((ashley.Facing + 512f) % 4096f + 4096f) % 4096f / 1024f) & 3;
        int x = (int)MathF.Floor(pos.X / 128f) + (quadrant == 1 ? -1 : quadrant == 3 ? 1 : 0);
        int z = (int)MathF.Floor(pos.Z / 128f) + (quadrant == 0 ? -1 : quadrant == 2 ? 1 : 0);
        return (x, z, quadrant);
    }

    void IFieldHost.Interact()
    {
        if (Player is not { } ashley) return;
        var pos = ashley.MapPosition;
        var (x, z, quadrant) = Front(ashley);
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
                int link = record["linked"]?.GetValue<int>() ?? -1;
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
                ((IFieldEventHost)this).PlaySound("effect_29_p128", 127, 0);
                ((IFieldEventHost)this).PlaySound("effect_30_p128", 127, 0);
                // Lock 0 means unlocked, not physically open (0x80073b9c). Byte 9 names the room animation that
                // opens the door, not a geometry group (0x8008bf98); the collision changes once that animation
                // ends (0x8008c200). A linked leaf stands open with it.
                var paired = link >= 0 && link < locks.Count && locks[link] is JsonObject linked && (linked["enabled"]?.GetValue<bool>() ?? false)
                    ? linked : null;
                int doorAnim = record["object"]?.GetValue<int>() ?? -1;
                int pairedAnim = paired?["object"]?.GetValue<int>() ?? -1;
                if (doorAnim >= 0) _mechanics.OpenLid(doorAnim, false);
                if (pairedAnim >= 0) _mechanics.OpenLid(pairedAnim, false);
                void OpenDoorCollision()
                {
                    foreach (var opened in paired == null ? new[] { record } : new[] { record, paired })
                    {
                        opened["opened"] = true;
                        if (opened["tile"] is not JsonArray at || at.Count < 2) continue;
                        int kind = opened["kind"]?.GetValue<int>() ?? 0;
                        int ox = at[0]?.GetValue<int>() ?? 0, oz = at[1]?.GetValue<int>() ?? 0;
                        for (int part = 0; part < (kind is >= 4 and <= 7 ? 2 : 1); part++)
                        {
                            int dx = part == 0 ? 0 : kind == 5 ? 1 : kind == 7 ? -1 : 0;
                            int dz = part == 0 ? 0 : kind == 4 ? -1 : kind == 6 ? 1 : 0;
                            _collision.ToggleTileBlock(ox + dx, oz + dz);
                        }
                    }
                }
                if (doorAnim >= 0)
                {
                    _control?.Halt();
                    _afterLid = (doorAnim, pairedAnim, OpenDoorCollision);
                }
                else OpenDoorCollision();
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
                if (index >= 0x40)
                {
                    ContainerLocation = index;
                    if (chest["object"]?.GetValue<int>() is int boxLid && boxLid >= 0)
                    {
                        _control?.Halt();
                        _mechanics.OpenLid(boxLid, false);
                        _afterLid = (boxLid, -1, () => _menu.OpenContainer());
                    }
                    else _menu.OpenContainer();
                    return;
                }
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
                if (FieldInventory.ChestContents(chest).Count == 0)
                {
                    _events.Flags[0x3C0 + index] = 1;
                    if (chest["object"]?.GetValue<int>() is int emptyLid && emptyLid >= 0) _mechanics.OpenLid(emptyLid, false);
                    return;
                }
                void OpenChestBag()
                {
                    _menuChest = chest;
                    foreach (var id in Actors.Keys) _field.SetActorAnimationSpeed(id, 0f);
                    _menu.OpenChest();
                }
                if (chest["object"]?.GetValue<int>() is int chestLid && chestLid >= 0)
                {
                    _control?.Halt();
                    _mechanics.OpenLid(chestLid, false);
                    _afterLid = (chestLid, -1, OpenChestBag);
                }
                else OpenChestBag();
                return;
            }
        }
    }
    void IFieldHost.StepBattle(Func<string, bool> pressed) { if (_control != null) Battle?.Step(_control, pressed); }
    void IFieldHost.StartGameOverEvent() => StartEvent("event_evt0000");
    void IFieldHost.ShowGameOverNotice() => _systemBox.Text = "GAME OVER";
    void IFieldHost.StepPlayerLocomotion(float pace, Vector2 stick, bool walk, bool jump)
    {
        if (_control == null) return;
        _control.Pace = pace;
        _control.Step(stick.LengthSquared() > 0.01f ? Gameplay.Heading(stick) : null, walk, jump);
        if (_crates.Carried is { } carried && Player is { } p)
            _field.SetActorPosition(carried.Id, Vector3.Transform(p.MapPosition + new Vector3(0f, -260f, 0f), FieldActor.RetailSpaceMatrix));
    }
    void IFieldHost.StepGameplayCamera(int turn, bool zoomPressed) { if (Player is { } p) Gameplay.Step(p.MapPosition, turn, zoomPressed); }
    void IFieldHost.StepTimer() { if (_events.StepTimer()) ((IFieldHost)this).CheckConditions(0x10); }
    public bool StartEvent(string eventName)
    {
        var eventData = _content.Data(eventName);
        if (eventData?["events"] is not JsonArray events) return false;
        _scriptBalloons = eventData["balloons"] as JsonObject;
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
        if (selector == "side:4")
            return Actors.Values.Where(a => Battle != null && Battle.Combatants.TryGetValue(a.Id, out var f) && f.Side == 4);
        if (selector.StartsWith("char:", StringComparison.Ordinal) && int.TryParse(selector["char:".Length..], out int ch))
            return Actors.Values.Where(a => a.Character == ch);
        return ResolveActor(selector) is { } one ? new[] { one } : Array.Empty<FieldActor>();
    }

    private FieldActor? ResolveActor(string selector)
    {
        if (string.IsNullOrEmpty(selector)) return null;
        if (Actors.TryGetValue(selector, out var direct)) return direct;
        if (selector == "0" || selector == "player") return Player;
        if (selector.StartsWith("id:", StringComparison.Ordinal) && int.TryParse(selector["id:".Length..], out int idCh))
            return Actors.Values.FirstOrDefault(a => a.Character == idCh) ?? Actors.GetValueOrDefault("slot:1");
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
            _arrivalHalf = room.HalfStep;
            LoadRoom(room.Zone == 0 ? Zone : room.Zone, room.Map, resume: false, continueEvent: room.ContinueEvent, reloadZone: room.Zone != 0);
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
            _field.SetActorPosition(held.Id, Vector3.Transform(ashley.MapPosition + new Vector3(0f, -260f, 0f), FieldActor.RetailSpaceMatrix));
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

    private void StepMaterialising()
    {
        if (_materialising.Count == 0) return;
        foreach (var actor in _materialising.Keys.ToArray())
        {
            var state = _materialising[actor];
            if (!Actors.ContainsValue(actor)) { _materialising.Remove(actor); continue; }
            var palette = _palettes.GetOrCreate(actor.Id);
            var light = state.Tinted ? state.Light : actor.ParentActor != null ? actor.ParentActor.Light : FloorLight(actor);
            var step = PaletteTransforms.StepMaterialise(palette, state.Mode, state.Frames, light);
            if (step.SetTinted) actor.Tinted = true;
            if (step.Done)
            {
                if (step.HideActor) actor.Visible = false;
                _palettes.Remove(actor.Id);
                actor.Tinted = state.Tinted;
                Light(actor, light);
                actor.Apply();
                _materialising.Remove(actor);
                continue;
            }
            if (step.Light is { } lit) Light(actor, lit);
            _materialising[actor] = state with { Mode = step.Mode, Frames = step.Frames };
        }
    }

    private FieldEffect? SpawnEffect(int id, FieldActor? caster, FieldActor? target, bool fromOrigin = false, int resident = -1, int bone = -1, int mode = 0, Vector3? point = null)
    {
        if ((id <= 0 && resident < 0) || caster == null) return null;
        var data = _content.Data($"effect_{id:d3}");
        if (data == null) return null;
        var atlas = data["atlas"]?.GetValue<string>() is { Length: > 0 } atlasName ? _content.Image(atlasName) : null;
        var source = fromOrigin ? new EffectEntity { Point = Vector3.Zero } : new EffectEntity { Actor = caster };
        var targets = new List<EffectEntity> { point is { } pt ? new EffectEntity { Point = pt } : new EffectEntity { Actor = target ?? caster, Bone = bone } };
        var fx = new FieldEffect(data, atlas, source, targets, resident >= 0 ? resident * 3 : 0, name => _content.Image(name), armed: fromOrigin)
        {
            Content = _content,
            Presentation = _field,
            Mode = mode,
            Projection = Gameplay.Projection,
            Slot = slot => Actors.GetValueOrDefault($"slot:{slot}"),
            Bystanders = () => Actors.Values,
            Camera = () => Controlled
                ? (Gameplay.Eye, Gameplay.LookAt, Gameplay.Projection)
                : (Vector3.Transform(_field.CameraEye, FieldActor.InverseRetailSpaceMatrix),
                   Vector3.Transform(_field.CameraTarget, FieldActor.InverseRetailSpaceMatrix),
                   Gameplay.Projection),
            Sound = (soundKey, _) => ((IFieldEventHost)this).PlaySound(soundKey, 127, 128),
            ActorSound = (actor, number) =>
            {
                if (actor is FieldActor fa)
                    PlayActorSound(fa, $"c{fa.Character:X2}_{number}_p128");
            },
            Sequence = seqId => { if (_content.EffectSequence(seqId) is { } seq) _driver.PlaySequence(seq); },
            SequenceEnded = () => _driver.StopSequence(),
            Trail = (actor, part, style, on) => SetTrail(actor as FieldActor, part, style, on),
            RevealTrap = pos =>
            {
                if (_traps.MarkSeen(pos, TrapsCleared) is { } revealed)
                    Battle?.MarkTrap(revealed.X, revealed.Z);
            },
            HoldPlatforms = frames => { if (_mechanics.Platforms.Count > 0) _mechanics.PlatformHold = frames; },
            Rumble = envelope => _vibration.Start(envelope, 1),
            ColourShift = (actor, operation, change, fade) => TransformPalette((actor as FieldActor)?.Id ?? "room", operation, change, fade),
            SkyShift = (operation, change, fade) => TransformPalette("sky", operation, change, fade),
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
            at, actor.ShadowRadius, actor.Light, FloorHeight);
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
                if (receipt.Awaited || actorCmd is ActorWait) _events.Complete(receipt);
                return;
            }
            if (actorCmd is ActorWait wait && (wait.Activity & ActorActivity.Routing) != 0 && Battle?.Scripted(actor.Id) == true)
            {
                _events.WaitFor(receipt, () => Battle?.Scripted(actor.Id) != true);
                return;
            }
            // A held actor's clip does not advance, so it never ends: a wait for its animation also ends once a
            // script holds it. Zone 10's opening scene holds character 3 from a thread 40 ticks after it starts;
            // when the message before the next thread is dismissed at once, that hold lands while the next thread
            // waits on the actor's clip, and the scene stopped there.
            if (actorCmd is ActorWait animated && (animated.Activity & ActorActivity.Animating) != 0)
                _events.WaitFor(receipt, () => actor.PoseHeld && (_field.ActorActivity(actor.Id) & animated.Activity & ~ActorActivity.Animating) == 0);
            var resolved = actorCmd with { Actor = actor.Id };
            if (command.PlaceActorOnFloor)
            {
                Vector3 Grounded(Vector3 dest)
                {
                    var retail = Vector3.Transform(dest, FieldActor.InverseRetailSpaceMatrix);
                    retail.Y = FloorHeight(retail);
                    return Vector3.Transform(retail, FieldActor.RetailSpaceMatrix);
                }
                resolved = resolved switch
                {
                    ActorWalkTo walk => walk with { Destination = Grounded(walk.Destination) },
                    ActorGlide glide => glide with { Destination = Grounded(glide.Destination) },
                    _ => resolved,
                };
            }
            if (resolved is ActorClip clip)
            {
                if (!actor.HasClip(clip.Clip))
                {
                    if (!clip.Clip.StartsWith("base_", StringComparison.Ordinal) || !actor.HasClip("base_0"))
                    {
                        if (receipt.Awaited) _events.Complete(receipt);
                        return;
                    }
                    resolved = clip = clip with { Clip = "base_0" };
                }
                if (!clip.Queue) actor.AssignedClip = clip.Clip;
            }
            if (!_field.HasActor(actor.Id))
            {
                if (resolved is ActorGlide glide)
                {
                    var dest = Vector3.Transform(glide.Destination, FieldActor.InverseRetailSpaceMatrix);
                    actor.MapPosition = glide.Relative ? actor.MapPosition + dest : dest;
                }
                else if (resolved is ActorWalkTo walk)
                {
                    var dest = Vector3.Transform(walk.Destination, FieldActor.InverseRetailSpaceMatrix);
                    actor.MapPosition = walk.Relative ? actor.MapPosition + dest : dest;
                    if (walk.Heading is { } h) actor.Facing = ((-h * 4096f / MathF.Tau) % 4096f + 4096f) % 4096f;
                }
                else if (resolved is ActorTurn turn)
                {
                    actor.Facing = ((-turn.Heading * 4096f / MathF.Tau) % 4096f + 4096f) % 4096f;
                }
                _events.Complete(receipt);
                return;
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
            if (world is RoomFirstPerson firstPerson) { _hideFirstPerson = firstPerson.Enabled; return; }
            if (world is PaletteTransform palette)
            {
                if (palette.Scope is "room" or "sky") TransformPalette(palette.Scope, palette.Op, palette.Delta, palette.Fade);
                else foreach (var actor in Targets(palette.Actor)) TransformPalette(actor.Id, palette.Op, palette.Delta, palette.Fade);
                return;
            }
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
            if (Player is { } p)
            {
                Gameplay.Place(p.MapPosition);
                _field.SetCameraAnchor("");
                _field.StopCameraPoints();
                _field.CameraTarget = Vector3.Transform(Gameplay.LookAt, FieldActor.RetailSpaceMatrix);
                _field.CameraEye = Vector3.Transform(Gameplay.Eye, FieldActor.RetailSpaceMatrix);
            }
            return;
        }
        if (command.Field is CameraGuide guide)
        {
            var resolved = guide;
            if (guide.Actor.Length != 0)
            {
                if (ResolveActor(guide.Actor) is not { } target)
                {
                    if (receipt.Awaited) _events.Complete(receipt);
                    return;
                }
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
                    _balloons.Remove(show.Box);
                    RedrawBalloons();
                    _field.CloseDialogue("box" + show.Box);
                    if (receipt.Awaited) _events.Complete(receipt);
                    return;
                }
                var geom = show.Layout;
                if (geom.Anchor is { } anchor && ResolveActor(anchor) is { } speaker)
                {
                    geom = AnchorDialogueBox(geom, speaker);
                    _events.PositionDialogueBox(show.Box, geom.X, geom.Y);
                }
                geom = show.Fit(geom);
                if ((geom.Flags & 15) == 4)
                {
                    _messageFrames = 0;
                    _systemBox.Open(Math.Max(1, (geom.Height - 4) / DialogueConversion.LineHeight), (geom.Flags >> 8) & 15, show.Centered);
                    _systemBox.Text = show.Text.Text;
                }
                else if ((geom.Flags & 15) is 1 or 5 or 7 && BuildBalloonMesh(geom) is { } mesh)
                {
                    _field.CloseDialogue("box" + show.Box);
                    _balloons[show.Box] = new ActiveBalloon
                    {
                        Box = show.Box,
                        Layout = geom,
                        Mesh = mesh,
                        Text = show.Text.Text,
                        Centered = show.Centered,
                        TopPadding = show.TopPadding(geom.Height),
                        Age = 0,
                        OpenFrames = mesh.OpenFrames,
                        Shade = 1f,
                    };
                    RedrawBalloons();
                }
                else
                {
                    _balloons.Remove(show.Box);
                    RedrawBalloons();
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
                    if (close.Box < 0 || close.Box == i)
                    {
                        _balloons.Remove(i);
                        _field.CloseDialogue("box" + i);
                    }
                RedrawBalloons();
                if (receipt.Awaited) _events.Complete(receipt);
                break;
            case DialogueDuration duration:
                if (receipt.Awaited) _events.Complete(receipt);
                break;
            case DialogueChoose choice:
                if (!_session.BeginChoice(receipt, choice.Mask, choice.InitialIndex,
                        box => _balloons.ContainsKey(box), _events.DialogueBoxY, ShowChoice))
                    _events.CompleteDialogueChoice(receipt, null);
                break;
            case DialogueSkipped skipped:
                _systemBox.Text = "";
                _balloons.Clear();
                RedrawBalloons();
                for (int i = 0; i < 8; i++) _field.CloseDialogue("box" + i);
                if (skipped.StopMusic && _driver.MusicPlaying) _driver.Stop();
                if (receipt.Awaited) _events.Complete(receipt);
                break;
            default:
                _events.Complete(receipt);
                break;
        }
    }

    private DialogueBoxLayout AnchorDialogueBox(DialogueBoxLayout geometry, FieldActor speaker)
    {
        if (_field.GetCameraView() is not { } cam) return geometry;
        Vector2 Project320(Vector3 retailPos)
        {
            var w = Vector3.Transform(retailPos, FieldActor.RetailSpaceMatrix);
            var d = w - cam.Position;
            float z = Vector3.Dot(d, cam.Forward);
            if (z < 0.05f) z = 0.05f;
            float tanHalf = MathF.Tan(cam.FovDegrees * MathF.PI / 360f);
            float ndcY = Vector3.Dot(d, cam.Up) / (z * tanHalf);
            float ndcX = Vector3.Dot(d, cam.Right) / (z * tanHalf * (320f * DialoguePixelAspect / VisibleLines));
            return new Vector2((ndcX + 1f) * 160f, (1f - ndcY) * VisibleLines * 0.5f);
        }
        int width = geometry.Width, height = geometry.Height;
        var top = Project320(speaker.MapPosition + new Vector3(0, -210, 0));
        float x = top.X - width * 0.5f;
        float y = top.Y - height - 8f;
        if (y < 4f) y = Project320(speaker.MapPosition).Y + 8f;
        return geometry with
        {
            X = (int)Math.Clamp(x, 4f, 320f - width - 4f),
            Y = (int)Math.Clamp(y, 4f, VisibleLines - height - 4f),
        };
    }

    private DialogueBalloonMesh? BuildBalloonMesh(DialogueBoxLayout geometry)
    {
        int flags = geometry.Flags;
        var balloonJson = _content.Data("dialogue_balloons");
        int type = flags & 15;
        int number = type == 1 ? 0 : type == 5 ? 2 : (flags >> 8) & 15;
        var shapesJson = balloonJson?["shapes"] as JsonArray;
        JsonObject? shapeJson = shapesJson != null && number < shapesJson.Count
            ? shapesJson[number] as JsonObject
            : _scriptBalloons?[number.ToString()] as JsonObject;
        return FieldGeometryHelpers.BuildBalloon(shapeJson, flags, geometry.Width, geometry.Height, geometry.OpenFrames);
    }

    private void StepBalloons()
    {
        if (_balloons.Count == 0) return;
        bool dirty = false;
        foreach (var b in _balloons.Values)
            if (b.Age <= b.OpenFrames) { b.Age++; dirty = true; }
        if (dirty) RedrawBalloons();
    }

    private void ShowChoice(List<int> boxes, int cursor)
    {
        for (int i = 0; i < boxes.Count; i++)
            if (_balloons.TryGetValue(boxes[i], out var b)) b.Shade = i == cursor ? 1f : 0.55f;
        RedrawBalloons();
    }

    private void StepChoice()
    {
        if (_session.StepChoice(_host.IsActionJustPressed, ShowChoice) is not var (id, boxes, cursor)) return;
        foreach (int box in boxes)
            if (_balloons.TryGetValue(box, out var b)) b.Shade = 1f;
        RedrawBalloons();
        _events.CompleteDialogueChoice(id, cursor);
    }

    private void RedrawBalloons()
    {
        _balloonLayer.Clear();
        if (_balloons.Count == 0) { _dialogueOverlay.ClearLayer("balloons"); return; }
        _balloonLayer.Pin(OverlayPin.Center);
        static bool ValidTri(Vector2 a, Vector2 b, Vector2 c)
        {
            float cross = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
            float maxSq = MathF.Max(Vector2.DistanceSquared(a, b), MathF.Max(Vector2.DistanceSquared(b, c), Vector2.DistanceSquared(c, a)));
            return maxSq > 1f && cross * cross > 0.25f * maxSq;
        }
        foreach (var b in _balloons.Values)
        {
            float t = b.OpenFrames > 0 ? Math.Clamp(b.Age / (float)b.OpenFrames, 0.05f, 1f) : 1f;
            var origin = new Vector2(b.Layout.X, b.Layout.Y);
            var centre = new Vector2(b.Layout.Width * 0.5f, b.Layout.Height * 0.5f);
            var pts = new Vector2[b.Mesh.Points.Length];
            var shadowPts = new Vector2[b.Mesh.Points.Length];
            for (int i = 0; i < pts.Length; i++)
            {
                pts[i] = origin + centre + (b.Mesh.Points[i] - centre) * t;
                shadowPts[i] = pts[i] + new Vector2(2f, 2f);
            }
            var shadowCol = new Rgba32(0, 0, 0, 255);
            var edgeCol = new Rgba32((byte)(32 * b.Shade), (byte)(32 * b.Shade), (byte)(36 * b.Shade), 255);
            foreach (var face in b.Mesh.Faces)
            {
                if (face.Length >= 3 && ValidTri(shadowPts[face[0]], shadowPts[face[1]], shadowPts[face[2]]))
                    _balloonLayer.Polygon(new[] { shadowPts[face[0]], shadowPts[face[1]], shadowPts[face[2]] }, shadowCol);
                if (face.Length >= 4 && ValidTri(shadowPts[face[1]], shadowPts[face[3]], shadowPts[face[2]]))
                    _balloonLayer.Polygon(new[] { shadowPts[face[1]], shadowPts[face[3]], shadowPts[face[2]] }, shadowCol);
            }
            // The console filled the shape with the disc's paper tile, repeated every 64 screen pixels, so each face
            // is cut from the paper and the mottling shows through it.
            var paperTint = new Vector4(b.Shade, b.Shade, b.Shade, 1f);
            foreach (var face in b.Mesh.Faces)
            {
                if (face.Length >= 3 && ValidTri(pts[face[0]], pts[face[1]], pts[face[2]]))
                    Paper(pts[face[0]], pts[face[1]], pts[face[2]]);
                if (face.Length >= 4 && ValidTri(pts[face[1]], pts[face[3]], pts[face[2]]))
                    Paper(pts[face[1]], pts[face[3]], pts[face[2]]);
            }
            var edgeCols = new[] { edgeCol, edgeCol };
            foreach (var (from, to) in b.Mesh.Edges)
                if (from < pts.Length && to < pts.Length)
                    _balloonLayer.Polyline(new[] { pts[from], pts[to] }, edgeCols, 1f);

            void Paper(Vector2 a, Vector2 c, Vector2 d)
            {
                if (_paper == null)
                {
                    _balloonLayer.Polygon(new[] { a, c, d }, new Rgba32((byte)(206 * b.Shade), (byte)(206 * b.Shade), (byte)(208 * b.Shade), 255));
                    return;
                }
                // The overlay draws a quad from its first, second, fourth and third points, so the triangle's last
                // point is repeated and the paper's uvs follow the screen.
                _balloonLayer.Quad("dialogue_paper", new[] { a, c, d, d },
                    new[] { Uv(a), Uv(c), Uv(d), Uv(d) },
                    new[] { paperTint, paperTint, paperTint, paperTint });
            }
            Vector2 Uv(Vector2 point) => new(point.X / _paper!.Width, point.Y / _paper!.Height);

            if (t >= 0.85f && b.Text.Length > 0)
            {
                var tint = new Vector4(b.Shade, b.Shade, b.Shade, 1f);
                var ink = new Rgba32((byte)(24 * b.Shade), (byte)(20 * b.Shade), (byte)(16 * b.Shade), 255);
                var lines = b.Text.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i];
                    if (line.Length == 0) continue;
                    if (_dialogueFont != null)
                    {
                        float tx = b.Centered
                            ? origin.X + MathF.Max(5f, MathF.Floor((b.Layout.Width - _dialogueFont.Measure(line)) * 0.5f))
                            : origin.X + 6f;
                        float ty = origin.Y + b.TopPadding + i * DialogueConversion.LineHeight;
                        _dialogueFont.Draw(_balloonLayer, "dialogue_font", line, tx, ty, tint);
                    }
                    else
                    {
                        float tx = b.Centered
                            ? origin.X + MathF.Max(5f, (b.Layout.Width - line.Length * 6f) * 0.5f)
                            : origin.X + 6f;
                        float ty = origin.Y + b.TopPadding + (i + 1) * DialogueConversion.LineHeight - 2f;
                        _balloonLayer.Text("system", line, tx, ty, 12, ink);
                    }
                }
            }
        }
        _dialogueOverlay.SetLayer("balloons", _balloonLayer);
    }

    void IFlowPresentation<EventCommand>.Cancel(in PresentationReceipt receipt)
    {
        if (_session.CancelChoice(receipt) is { } cancelled)
        {
            foreach (int box in cancelled)
                if (_balloons.TryGetValue(box, out var b)) b.Shade = 1f;
            RedrawBalloons();
        }
    }

    void IFieldHost.CheckConditions(int kind)
    {
        if (_events.MainActive) return;
        if (_conditions.Evaluate(Zone, Map, kind, this) is { } eventName) StartEvent(eventName);
    }
    int IFieldHost.PlatformLevelUnderPlayer() => Player != null && _mechanics.PlatformUnder(Player.MapPosition) is >= 0 and int plat ? plat + 2 : 0;
    long IFieldHost.TileAttributes(int x, int z, int level) =>
        level >= 2 ? (level - 2 < _mechanics.Platforms.Count ? _mechanics.Platforms[level - 2].Attributes : 0) : _collision.TileAttributes(x, z);
    void IFieldHost.StepOnTrap((int X, int Z) tile)
    {
        if (_traps.StepOn(tile.X, tile.Z, TrapsCleared, Battle?.Ashley != null) is not { } hit) return;
        if (hit.IsSavePoint) { SavePoint = hit.SavePointLocation; return; }
        if ((_content.Data("trap_actions")?[hit.TrapType.ToString()] as JsonObject) is not { Count: > 0 } action) return;
        ((IFieldBattleHost<FieldActor>)this).Announce(22 + (action["kind"]?.GetValue<int>() ?? 0), action["name"]?.GetValue<string>() ?? "");
        Battle?.Trap(hit.TrapActionId, action["visual"]?.GetValue<int>() ?? 0, RoomDocument?["trap_level"]?.GetValue<int>() ?? 0);
    }
    void IFieldHost.EnterDoor((int X, int Z) tile, int level)
    {
        if (FieldSession.FindDoor(RoomDocument, tile, level, _events.Flags) is not { } d) return;
        _door = d;
        Controlled = false;
        _field.SetScreenFade(ScreenFadeMode.Subtract, 0f, 8f / 255f / 2f);
    }
    bool IFieldHost.HasFloorSupportUnderPlayer() =>
        Player != null && (_mechanics.PlatformTop(Player.MapPosition) != null || _crates.CrateTop(Player.MapPosition) != null);
    void IFieldHost.FallInPit()
    {
        if (Battle?.Ashley is not { } ashley || Player is not { } p) return;
        Battle.Strike(ashley, Math.Min(20, ashley.Hp));
        if (ashley.Dead) return;
        if (_arrival.Level >= 2 && _arrival.Level - 2 < _mechanics.Platforms.Count)
        {
            var platform = _mechanics.Platforms[_arrival.Level - 2];
            p.MapPosition = platform.Position + new Vector3(0f, platform.Top + RoomMechanics.PlatformDip[platform.Dip], 0f);
        }
        else
        {
            var pos = new Vector3(_arrival.X * 128 + 64, 0f, _arrival.Z * 128 + 64);
            p.MapPosition = pos with { Y = FloorAt(pos) ?? 0f };
        }
        p.Facing = _arrival.Facing;
    }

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
    void IFieldMenuHost.DimField(float alpha)
    {
        _dimLayer.Clear();
        if (alpha <= 0.001f) { _dimAlpha = 0f; _menuOverlay.ClearLayer("dim"); return; }
        _dimAlpha = alpha;
        _dimLayer.Pin(OverlayPin.Stretch);
        _dimLayer.Rect(0, 0, 320, VisibleLines, new Rgba32(0, 0, 0, (byte)Math.Clamp(alpha * 255f, 0f, 255f)));
        _menuOverlay.SetLayer("dim", _dimLayer);
    }
    void IFieldMenuHost.MenuSound(int id) => MenuSound(id);
    string IFieldMenuHost.SystemBoxText { get => _systemBox.Text; set => _systemBox.Text = value; }
    void IFieldMenuHost.OpenSystemBox(int lines, int header, bool centred) => _systemBox.Open(lines, header, centred);
    void IFieldMenuHost.Message(string text, int header, int lines, int frames, bool centred) { _systemBox.Open(lines, header, centred); _systemBox.Text = text; _messageFrames = frames; }
    void IFieldMenuHost.Announce(int index, string arg)
    {
        if (FieldSession.Announcement(_content, index, arg) is { } a)
        {
            _systemBox.Open(3, a.Header, a.Centred);
            _systemBox.Text = a.Text;
            _messageFrames = a.Frames;
        }
        else { _systemBox.Open(3, 3, false); _systemBox.Text = arg; _messageFrames = AnnounceFrames; }
    }
    string IFieldMenuHost.ItemName(int id) => FieldInventory.ItemName(_content, id);
    private bool HasAsset(string name) =>
        name.StartsWith("character_", StringComparison.Ordinal) || name.StartsWith("weapon_", StringComparison.Ordinal)
            ? _content.HasModel(name)
            : _content.Data(name) != null || _content.Image(name) != null;

    bool IFieldMenuHost.HasAsset(string name) => HasAsset(name);
    bool IFieldMenuHost.TeleportAvailable => FieldInventory.TeleportAvailable(_events.Flags, SavePoint);
    List<int> IFieldMenuHost.TeleportChoices => FieldInventory.TeleportChoices(_events.Flags);
    bool IFieldMenuHost.CanTeleport(int destination) => FieldInventory.CanTeleport(_events.Flags, SavePoint, destination, Battle?.Ashley, FieldInventory.TeleportCost(_content, Zone, Map, destination));
    int IFieldMenuHost.TeleportCost(int destination) => FieldInventory.TeleportCost(_content, Zone, Map, destination);
    bool IFieldMenuHost.Teleport(int destination)
    {
        if (!Controlled || Battle?.Ashley is not { } a) return false;
        a.Mp -= FieldInventory.TeleportCost(_content, Zone, Map, destination);
        _door = FieldSession.TeleportDoor(_content, destination, a.Actor.Facing);
        Controlled = false;
        _field.SetScreenFade(ScreenFadeMode.Subtract, 0f, 8f / 255f / 2f);
        return true;
    }
    string IFieldMenuHost.Cast(int spell, Action? onCast)
    {
        if (Battle == null || _control == null || Player is not { } ashley) return "Not now.";
        if (FieldSession.TryFieldSpell(
            _content, spell, Battle.Ashley, i => FieldSession.RetailMessage(_content, i),
            visual =>
            {
                foreach (var (tx, tz) in _traps.RevealTargets(TrapsCleared))
                {
                    var centre = new Vector3(tx, 0f, tz);
                    centre.Y = FloorAt(centre) ?? 0f;
                    if (SpawnEffect(visual, ashley, null, point: centre) is { } fx) Battle.HideHudFor(fx);
                }
            },
            () => _mechanics.Platforms.Select(p => p.Position + new Vector3(0f, p.Top, 0f)).ToList(),
            (visual, point) => { if (SpawnEffect(visual, ashley, null, point: point) is { } fx) Battle.HideHudFor(fx); },
            cost => Unseal(ashley, cost),
            onCast) is { } handled)
            return handled;
        return Battle.Cast(spell, _control, onCast);
    }

    private string Unseal(FieldActor ashley, int cost)
    {
        if (Battle?.Ashley is not { } caster) return "Not now.";
        if (caster.Mp < cost) return "Not enough MP.";
        if (caster.Has(BattleStatus.Silence)) return "Ashley cannot cast while silenced.";
        var (x, z, quadrant) = Front(ashley);
        JsonObject? seal = null;
        bool breakable = false;
        if (RoomDocument?["locks"] is JsonArray locks)
        {
            foreach (var node in locks)
            {
                if (node is not JsonObject record || record["tile"] is not JsonArray tile || tile.Count < 2) continue;
                if ((tile[0]?.GetValue<int>() ?? -1) != x || (tile[1]?.GetValue<int>() ?? -1) != z) continue;
                seal = record;
                breakable = (record["lock"]?.GetValue<int>() ?? 0) is 2 or 3;
            }
        }
        if (RoomDocument?["chests"] is JsonArray chests)
        {
            foreach (var node in chests)
            {
                if (node is not JsonObject chest || chest["tile"] is not JsonArray tile || tile.Count < 2) continue;
                int index = chest["index"]?.GetValue<int>() ?? 0;
                if ((tile[0]?.GetValue<int>() ?? -1) != x || (tile[1]?.GetValue<int>() ?? -1) != z || (chest["facing"]?.GetValue<int>() ?? 0) / 1024 != quadrant) continue;
                seal = chest;
                breakable = (chest["lock"]?.GetValue<int>() ?? 0) is 2 or 3 && _events.Flags[0x3C0 + index] == 0;
            }
        }
        if (seal == null) return "There is no magic seal here.";
        caster.Mp -= cost;
        if (!breakable || !Battle.Unseals(caster))
        {
            var place = new Vector3(x * 128 + 64, 0, z * 128 + 64);
            place.Y = FloorAt(place) ?? 0;
            Battle.Number(null, "Miss", place);
            return "";
        }
        seal["lock"] = 0;
        ((IFieldEventHost)this).PlaySound("effect_63_p128", 127, 0);
        ((IFieldEventHost)this).PlaySound("effect_64_p128", 127, 0);
        return "";
    }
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
    void IFieldMenuHost.OnRepaired(JsonObject record)
    {
        if (Battle?.Ashley is not { } ashley) return;
        if (Inventory.EquippedWeapon is { } held && JsonNode.DeepEquals(held.Blade, record))
            Battle.EquipWeapon(ashley, held.Blade, held.Grip, held.Entry.Count > 0 ? FieldInventory.GemsOf(held) : null);
        foreach (var (limb, worn) in Inventory.EquippedArmour)
            if (JsonNode.DeepEquals(worn, record)) FieldBattleController<FieldActor>.EquipArmour(ashley, limb, worn);
    }
    void IFieldMenuHost.Acted(int action) => Record.Acted(action, _events.Flags);
    void IFieldMenuHost.PlayConsumableEffect(int visual, bool seeTraps)
    {
        if (Battle?.Ashley is not { } ashley) return;
        if (seeTraps)
        {
            foreach (var (tx, tz) in _traps.RevealTargets(TrapsCleared))
            {
                var centre = new Vector3(tx, 0f, tz);
                centre.Y = FloorAt(centre) ?? 0f;
                if (SpawnEffect(visual, ashley.Actor, null, point: centre) is { } fx)
                    Battle.HideHudFor(fx);
            }
        }
        else if (SpawnEffect(visual, ashley.Actor, ashley.Actor) is { } fx)
        {
            Battle.HideHudFor(fx);
        }
    }
    BattleOutcome? IFieldMenuHost.UseBattleAction(int action) => Battle?.UseAction(action);
    bool IFieldMenuHost.AimConsumable(JsonObject definition, Func<string> apply) => Battle?.Ashley is { } a && Battle.AimAt(new() { (a, new() { -1 }) }, null, (_, _) => Battle.UseItem(definition, () => apply()), definition);
    int IFieldMenuHost.ChestCount() => _menuChest == null ? 0 : FieldInventory.ChestContents(_menuChest).Count;
    bool IFieldMenuHost.TakeFromChest(int index)
    {
        if (_menuChest == null) return false;
        var contents = FieldInventory.ChestContents(_menuChest);
        if (index < 0 || index >= contents.Count || contents[index] is not JsonObject entry) return false;
        string kind = entry["kind"]?.GetValue<string>() ?? "";
        int category = WorkshopRules.BagCategory(kind);
        bool stacking = kind == "item" && Inventory.Items.GetValueOrDefault(entry["id"]?.GetValue<int>() ?? 0) > 0;
        if (!stacking && category >= 0 && category < WorkshopRules.BagLimits.Length && Inventory.BagCounts()[category] >= WorkshopRules.BagLimits[category]) return false;
        if (kind == "item")
        {
            int id = entry["id"]?.GetValue<int>() ?? 0, count = entry["count"]?.GetValue<int>() ?? 1;
            int space = 99 - Inventory.Items.GetValueOrDefault(id);
            if (space <= 0) return false;
            int take = Math.Min(count, space);
            Inventory.Items[id] = Inventory.Items.GetValueOrDefault(id) + take;
            if (id >= 458 && 0x1B6 + id < _events.Flags.Length) _events.Flags[0x1B6 + id] = 1;
            if (take >= count) contents.RemoveAt(index);
            else entry["count"] = count - take;
        }
        else if (entry["record"] is JsonObject rec)
        {
            Inventory.Equipment.Add(new JsonObject { ["kind"] = kind, ["record"] = rec.DeepClone() });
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
    bool IFieldBattleHost<FieldActor>.TrapsCleared => TrapsCleared;
    float IFieldBattleHost<FieldActor>.ViewportHeight => _host.ViewportSize.Y;
    float IFieldBattleHost<FieldActor>.VisibleLines => VisibleLines;
    int IFieldBattleHost<FieldActor>.AnnounceFrames => AnnounceFrames;
    Matrix4x4 IFieldBattleHost<FieldActor>.RetailSpaceMatrix => FieldActor.RetailSpaceMatrix;
    GameplayCamera IFieldBattleHost<FieldActor>.Gameplay => Gameplay;
    SystemBoxPresenter IFieldBattleHost<FieldActor>.SystemBox => _systemBox;
    int[] IFieldBattleHost<FieldActor>.SwingSounds => _swingSounds ??= _content.SwingSoundIds();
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
    bool IFieldBattleHost<FieldActor>.Perceived(int x, int z) => _collision.Perceived(x, z);
    bool IFieldBattleHost<FieldActor>.HasAsset(string name) => HasAsset(name);
    void IFieldBattleHost<FieldActor>.SetWeaponVisible(string actorId, bool weaponVisible, bool shieldVisible) => _field.SetActorEquipmentVisible(actorId, weaponVisible, shieldVisible);
    void IFieldBattleHost<FieldActor>.ClearArmedModels(string actorId) => _field.ClearActorEquipment(actorId);
    void IFieldBattleHost<FieldActor>.SetStatusText(string text, bool visible) { }
    void IFieldBattleHost<FieldActor>.SetHudOverlayVisible(bool visible) { if (!visible) _battleHudOverlay.ClearLayer("battle_hud"); }
    void IFieldBattleHost<FieldActor>.SetActorsFrozen(bool frozen) { foreach (var id in Actors.Keys) _field.SetActorAnimationSpeed(id, frozen ? 0f : 1f); }
    void IFieldBattleHost<FieldActor>.DimRoom(bool dim)
    {
        var keepLit = new List<string>(Actors.Count + _crates.All.Count);
        keepLit.AddRange(Actors.Keys);
        foreach (var c in _crates.All) keepLit.Add(c.Id);
        _field.SetFieldLight(dim ? new Rgba32(135, 140, 191, 255) : new Rgba32(255, 255, 255, 255), keepLit);
        if (!dim) foreach (var (target, palette) in _palettes.All) ShowPalette(target, palette);
    }
    void IFieldBattleHost<FieldActor>.LightCrate(string? id, float pulse)
    {
        if (_litCrate != null && _litCrate != id && _field.HasActor(_litCrate))
            _field.SetActorLight(_litCrate, Vector3.One);
        _litCrate = id;
        if (id != null && _field.HasActor(id))
            _field.SetActorLight(id, Vector3.One + new Vector3(0.4f, 0.9f, 0.7f) * pulse);
    }
    void IFieldBattleHost<FieldActor>.GlowAshley(float amount) { if (Player is { } ashley) Glow(ashley, amount, AshleyGlow); }
    void IFieldBattleHost<FieldActor>.Attacked() { if (Battle?.Ashley is { } a) Record.Attacked(a.Category); }
    void IFieldBattleHost<FieldActor>.CountKill() { _reclaimCheck = true; }
    void IFieldBattleHost<FieldActor>.CountAbilityPoint(bool chain)
    {
        var reqs = ReadIntArray(_content.Data("battle_abilities")?["requirements"] as JsonArray);
        Record.CountAbilityPoint(chain, _events.Flags[0x82], reqs, _events.Flags);
        _reclaimCheck = true;
    }
    void IFieldBattleHost<FieldActor>.Acted(int action) => Record.Acted(action, _events.Flags);
    void IFieldBattleHost<FieldActor>.Grow(int stat, int by, bool fill) => Inventory.Grow(Battle?.Ashley, stat, by, fill);
    void IFieldBattleHost<FieldActor>.Message(string text, int header, int lines, int frames, bool centred) { _systemBox.Open(lines, header, centred); _systemBox.Text = text; _messageFrames = frames; }
    void IFieldBattleHost<FieldActor>.Announce(int kind, string name)
    {
        if (FieldSession.Announcement(_content, kind, name) is { } a)
        {
            _systemBox.Open(3, a.Header, a.Centred);
            _systemBox.Text = a.Text;
            _messageFrames = a.Frames;
        }
        else { _systemBox.Open(3, 3, false); _systemBox.Text = name; _messageFrames = AnnounceFrames; }
    }
    string IFieldBattleHost<FieldActor>.RetailMessage(int index) => FieldSession.RetailMessage(_content, index);
    void IFieldBattleHost<FieldActor>.PlayActorSound(FieldActor actor, string sound) => PlayActorSound(actor, sound);
    FieldEffect? IFieldBattleHost<FieldActor>.PlayEffect(int id, FieldActor caster, FieldActor? target) =>
        SpawnEffect(id, caster, target);
    FieldEffect? IFieldBattleHost<FieldActor>.PlayResident(int id, FieldActor caster, FieldActor? target, int bone, int mode) =>
        id is 23 or 25 or 40 or 41 or >= 44 and <= 53
            ? SpawnEffect(0, target ?? caster, caster, false, id, bone, mode)
            : SpawnEffect(0, caster, target ?? caster, false, id, bone, mode);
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
    void IFieldBattleHost<FieldActor>.Materialise(FieldActor actor, bool appear) => ((IFieldEventHost)this).MaterialiseActor(actor.Id, appear);
    bool IFieldBattleHost<FieldActor>.Materialising(FieldActor actor) => _materialising.ContainsKey(actor);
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
    bool IFieldEventHost.Unmapped { set => _unmapped = value; }
    bool IFieldEventHost.GameEnded { set { } }
    int IFieldEventHost.FlagValue(int index) => index >= 0 && index < _events.Flags.Length ? _events.Flags[index] : 0;
    void IFieldEventHost.SetFlag(int index, int value) { if (index >= 0 && index < _events.Flags.Length) _events.Flags[index] = value; }
    void IFieldEventHost.Complete(in PresentationReceipt receipt) => _events.Complete(receipt);
    void IFieldEventHost.WaitFor(in PresentationReceipt receipt, Func<bool> done) => _events.WaitFor(receipt, done);
    void IFieldEventHost.Vibrate(byte[]? envelope) { if (envelope != null) _vibration.Start(envelope, 0); else _vibration.Stop(); }
    void IFieldEventHost.ShowHud(bool shown) { HudShown = shown; Battle?.ShowHud(shown); }
    int IFieldEventHost.HostileCount() => Battle?.HostileCount() ?? 0;
    void IFieldEventHost.SuspendEnemies(bool suspended) { if (Battle != null) foreach (var c in Battle.Combatants.Values) if (c != Battle.Ashley) c.Suspended = suspended; }
    void IFieldEventHost.AssignAbilities() => Battle?.Assign(Inventory.Abilities, Inventory.ChainButtons, Inventory.DefenseButtons);
    void IFieldEventHost.ForgetEnemies(int zone, int map) => _session.ForgetRoomEnemyMemory(zone, map);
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
    private bool OpenResults()
    {
        if (Battle?.Ashley is not { } ashley || _content.Data("results") is not { } tables) return false;
        if (_results == null)
        {
            _resultsScreen = _host.CreatePs1Screen("Results", 24);
            _resultsOverlay = _host.CreateScreenOverlay("ResultsPrompt", 25);
            if (_content.Image("hud_labels") is { } labels) _resultsOverlay.RegisterAtlas("labels", labels);
            _results = new ResultsPresenter(_resultsScreen, _resultsOverlay, VisibleLines, PixelAspect, v =>
            {
                if (_resultsScreen != null) _resultsScreen.Visible = v;
                if (!v) _resultsOverlay?.ClearLayer("results_prompt");
            })
            {
                Sound = MenuSound,
                StopSound = _ => _driver.StopSounds(-1),
            };
            _results.Configure(_content.Read("SMALL/RANK.DIS"), tables, _lettering);
        }
        Record.ApplyHealBonus();
        long score = _results.Reckon(Record.EnemyKills, Record.WeaponAttacks, Record.MaxChain, Record.Clears, Record.TimeTrials.Count, Record.Clears > 0 ? Record.BestClearMinutes : PlayFrames / 3600, Record.StreakScore, Record.OtherScore);
        string asset = FieldInventory.ResultsMusicAsset(_musicAsset);
        _events.SetMusicSlot(2, asset);
        ((IFieldEventHost)this).StartMusic(asset, 1, null);
        _results.Open((int)score, MapPercent(), Record.TitleCount, ashley.Strength, ashley.Intelligence, ashley.Agility);
        return true;
    }

    private JsonObject? BuildClearedSave()
    {
        if (Player is not { } ashley || Battle?.Ashley is not { } fighter) return null;
        Record.PlayFrames = PlayFrames;
        var pos = ashley.MapPosition;
        int tileX = (int)MathF.Floor(pos.X / 128f);
        int tileZ = (int)MathF.Floor(pos.Z / 128f);
        var save = SaveCardStore.BuildSave(
            Zone, Map, tileX, tileZ, ashley.Facing,
            i => i >= 0 && i < _events.Flags.Length ? _events.Flags[i] : 0,
            Inventory, Record, fighter, Battle.Drawn, HudShown, Options,
            Gameplay.Yaw, Gameplay.Distance, MapPercent());
        return SaveCardStore.ToClearedSave(save);
    }

    private void StepResults()
    {
        if (!_resultsActive || _results == null) return;
        if (_results.Showing)
        {
            ((IFieldMenuHost)this).DimField(ResultsDim * Math.Min(1f, ++_resultsDimFrames / 8f));
            bool circle = _events.IsButtonPressed(EventButtons.Circle);
            _events.ClearButtons(EventButtons.Circle);
            if (_results.Step(circle)) return;
            int stat = FieldInventory.BonusStatIndex(_results.Result.Stat);
            if (stat >= 0) Inventory.Grow(Battle?.Ashley, stat, _results.Result.Amount, true);
        }
        if (_dimAlpha > 0f) { ((IFieldMenuHost)this).DimField(Math.Max(0f, _dimAlpha - ResultsDim / 8f)); return; }
        _resultsActive = false;
    }

    bool IFieldEventHost.OpenResults(in PresentationReceipt receipt)
    {
        if (!OpenResults()) return false;
        _resultsActive = true;
        _resultsDimFrames = 0;
        _events.WaitFor(receipt, () => !_resultsActive);
        return true;
    }
    void IFieldEventHost.RunEnding()
    {
        Record.RecordClear(PlayFrames, MapPercent(), _events.Flags, Inventory.Arts, Inventory.Abilities);
        var clearedSave = BuildClearedSave();
        int mapPercent = MapPercent();
        int titles = Record.TitleCount;
        _driver.Stop();
        _driver.StopSounds(-1);
        _onEnding(
            screen => screen.Reckon(Record.EnemyKills, Record.WeaponAttacks, Record.MaxChain, Record.Clears, Record.TimeTrials.Count, Record.Clears > 0 ? Record.BestClearMinutes : PlayFrames / 3600, Record.StreakScore, Record.OtherScore),
            mapPercent,
            titles,
            () => clearedSave,
            MenuSound);
    }
    void IFieldEventHost.SetPlatformEnabled(int platform, bool on)
    {
        if (RoomDocument?["platforms"] is JsonArray platforms && platform >= 0 && platform < platforms.Count && platforms[platform]?["group"]?.GetValue<int>() is int group)
        {
            if (on) _hiddenGroups.Remove(group); else _hiddenGroups.Add(group);
        }
        if (platform >= 0 && platform < _mechanics.Platforms.Count) _mechanics.Platforms[platform].Off = !on;
    }
    void IFieldEventHost.SetRoomGroupHidden(int group, bool hidden) { if (hidden) _hiddenGroups.Add(group); else _hiddenGroups.Remove(group); }
    void IFieldEventHost.SwapRoomGroups(int first, int second)
    {
        bool fh = _hiddenGroups.Contains(first), sh = _hiddenGroups.Contains(second);
        if (sh) _hiddenGroups.Add(first); else _hiddenGroups.Remove(first);
        if (fh) _hiddenGroups.Add(second); else _hiddenGroups.Remove(second);
        if (RoomDocument?["room_groups"] is JsonArray groups && first >= 0 && second >= 0 && first < groups.Count && second < groups.Count)
        {
            var a = groups[first]?.DeepClone();
            var b = groups[second]?.DeepClone();
            groups[first] = b;
            groups[second] = a;
        }
        _roomGroups = null;
    }
    void IFieldEventHost.SetWeatherDrift(bool on) => _rain.Drifting = on;
    void IFieldEventHost.SetWeather(int type, int intensity, int direction, int strength, int frames) => _rain.Set(type, intensity, direction, strength, frames);
    void IFieldEventHost.PlayEventEffect(int effect, string actor)
    {
        if (_eventEffect is { Armed: true } prev && _effects.Remove(prev)) prev.Dispose();
        var s = ResolveActor(actor) ?? Player;
        _eventEffect = SpawnEffect(effect, s, s, fromOrigin: true);
    }
    void IFieldEventHost.StartEventEffectPart(int part) => _eventEffect?.StartPart(part);
    bool IFieldEventHost.AllEffectsIdle() => _effects.TrueForAll(e => e.Idle);
    void IFieldEventHost.StopAllEffects()
    {
        foreach (var e in _effects)
            if (e == _eventEffect && e.Armed) e.Clear(); else e.Dispose();
        _effects.RemoveAll(e => e != _eventEffect || !e.Armed);
        if (_eventEffect is { Armed: false }) _eventEffect = null;
    }
    void IFieldEventHost.SetSkyVisible(bool visible) => _field.SetBackgroundLayerEnabled("sky", visible);
    void IFieldEventHost.SetSkyOffset(Vector2 offset) { }
    void IFieldEventHost.SetSkyParallax(Vector2 parallax) { }
    bool IFieldEventHost.SpawnActor(string actor, int character, int tileX, int tileZ, bool virtualActor) => Spawn(actor, character, tileX, tileZ, virtualActor);
    void IFieldEventHost.SetActorFlags(string selector, int flags, int weapon)
    {
        foreach (var a in Targets(selector))
        {
            a.Flags = flags;
            a.Visible = (flags & 3) == 3;
            a.PoseHeld = (flags & 4) == 0;
            _field.SetActorAnimationSpeed(a.Id, a.PoseHeld ? 0f : 1f);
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
            RememberEnemies();
            Battle?.RemoveActor(a.Id);
            _roomActorIndex.Remove(a.Id);
            Actors.Remove(a.Id);
            foreach (var other in Actors.Values)
                if (other.ParentActor == a) other.ParentActor = null;
            _field.RemoveActor(a.Id);
        }
        return true;
    }
    void IFieldEventHost.AttachActor(string actor, string target, int bone)
    {
        if (ResolveActor(actor) is not { } a) return;
        float f = a.Facing;
        a.ParentActor = ResolveActor(target);
        a.Facing = f;
        a.ParentBone = bone;
        a.MapPosition = Vector3.Zero;
        a.MapAngles = Vector3.Zero;
    }
    void IFieldEventHost.TintActor(string actor, Vector3 color)
    {
        if (ResolveActor(actor) is not { } a) return;
        a.Tinted = color != Vector3.Zero;
        if (a.Tinted) Light(a, color);
    }
    private void SetTrail(FieldActor? actor, int part, int style, bool on)
    {
        if (!on) { _trails.EndAll(); return; }
        if (actor == null) return;
        if (_trailAtlas == null && _content.Data("effect_000") is { } resident)
        {
            var records = resident["records"] as JsonArray;
            var strips = resident["trails"] as JsonArray;
            _trailStrips = new Vector4[strips?.Count ?? 0];
            for (int i = 0; i < _trailStrips.Length; i++)
            {
                int recIndex = strips![i]?.GetValue<int>() ?? 0;
                if (records != null && recIndex < records.Count && (records[recIndex] as JsonObject)?["rect"] is JsonArray rect && rect.Count >= 4)
                    _trailStrips[i] = new Vector4(rect[0]?.GetValue<float>() ?? 0, rect[1]?.GetValue<float>() ?? 0, rect[2]?.GetValue<float>() ?? 0, rect[3]?.GetValue<float>() ?? 0);
            }
            if (resident["atlas"]?.GetValue<string>() is { } atlasName) _trailAtlas = _content.Image(atlasName);
        }
        var lengths = _content.Character($"character_{actor.Character:X2}")?.Definition["bone_lengths"] as JsonArray;
        float length = (part & 0xF0) == 0x40 ? actor.WeaponReach : lengths != null && part < lengths.Count ? lengths[part]?.GetValue<float>() ?? 0f : 0f;
        _trails.Add(actor.Id, part, length, style, _content.TrailColour(style % 10));
    }

    private void StepTrails()
    {
        if (_trailAtlas != null && !_trailAtlasRegistered)
        {
            _field.RegisterTexture("trail_atlas", _trailAtlas);
            _trailAtlasRegistered = true;
        }
        var size = _trailAtlas != null ? new Vector2(_trailAtlas.Width, _trailAtlas.Height) : Vector2.One;
        _trails.PresentTo(_field, TrailKey, _trailAtlas != null ? "trail_atlas" : null, size, _trailStrips,
            (actorId, part, length) =>
            {
                if (!Actors.TryGetValue(actorId, out var actor)) return null;
                var b = actor.BonePosition(part);
                var t = actor.BonePoint(part, new Vector3(-length, 0, 0));
                return (b, t);
            },
            MapConversion.UnitsPerMetre, EffectLayer);
    }

    private void StepTrapPanels()
    {
        if (_trapPanelImage != null && !_trapPanelRegistered)
        {
            _field.RegisterTexture("trap_panel", _trapPanelImage);
            _trapPanelRegistered = true;
        }
        var size = _trapPanelImage != null ? new Vector2(_trapPanelImage.Width, _trapPanelImage.Height) : Vector2.One;
        _traps.PresentPanelsTo(_field, TrapPanelKey, _trapPanelImage != null ? "trap_panel" : null,
            size, _trapPanelTiles, TrapsCleared, FloorAt, MapConversion.UnitsPerMetre, TrapPanelPull, EffectLayer);
    }

    private void StepSwings()
    {
        _mechanics.StepSwings(group => _field.HasActor(group.ToString()), swing =>
        {
            string id = swing.Group.ToString();
            if (!_field.HasActor(id)) return;
            float deg = swing.Angle * 360f / 4096f;
            var rotDeg = swing.Axis == "y" ? new Vector3(0, -deg, 0)
                : swing.Axis == "x" ? new Vector3(deg, 0, 0)
                : new Vector3(0, 0, -deg);
            _field.SetActorTransform(id, _field.ActorPosition(id), rotDeg, Vector3.One);
        });
    }

    private void StepGroupScripts()
    {
        _mechanics.StepGroupScripts(
            (x, y, z) => (int)_collision.FloorHeight(new Vector3(x, y, z), _mechanics.PlatformTop, _crates.CrateTop),
            (group, hidden) => { if (hidden) _hiddenGroups.Add(group); else _hiddenGroups.Remove(group); },
            sound => ((IFieldEventHost)this).PlaySound($"room{Zone:d3}{Map:d2}_{sound}_p128", 127, 0),
            sound => ((IFieldEventHost)this).StopSound($"room{Zone:d3}{Map:d2}_{sound}"),
            (group, position, rotation) =>
            {
                string id = group.ToString();
                if (!_field.HasActor(id)) return;
                float deg = 360f / 4096f;
                var pos = Vector3.Transform(position, FieldActor.RetailSpaceMatrix);
                var rotDeg = new Vector3(rotation.X * deg, -rotation.Y * deg, -rotation.Z * deg);
                _field.SetActorTransform(id, pos, rotDeg, Vector3.One);
            });
    }

    void IFieldEventHost.SetActorTrail(string actor, int part, bool on) => SetTrail(ResolveActor(actor), part, 0, on);
    void IFieldEventHost.CollapseActors(string selector, bool animate)
    {
        foreach (var a in Targets(selector))
        {
            if (a.Id == "slot:1") continue;
            FieldBattleController<FieldActor>.Combatant? c = null;
            Battle?.Combatants.TryGetValue(a.Id, out c);
            if (animate) a.Animate($"{c?.Set ?? "base"}_{FieldBattleController<FieldActor>.Death}", 6, once: true);
            if (c != null) c.Dead = true;
        }
    }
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
    void IFieldEventHost.MaterialiseActor(string actor, bool reappear)
    {
        if (ResolveActor(actor) is not { } a) return;
        var baseLight = a.Tinted ? a.Light : a.ParentActor != null ? a.ParentActor.Light : FloorLight(a);
        if (reappear) { a.Visible = true; a.Apply(); }
        _materialising[a] = (reappear ? 9 : 6, 0, a.Tinted, baseLight);
    }
    void IFieldEventHost.RedrawPlayerWeapon(in PresentationReceipt receipt, bool drawn, int set) { Battle?.SetWeapon("slot:0", drawn ? 1 : 0); _events.Complete(receipt); }
    void IFieldEventHost.WalkActorPath(string actor, int x, int z, bool snap) { if (ResolveActor(actor) is not { } a) return; if (snap) a.MapPosition = new Vector3(x, FloorHeight(new Vector3(x, a.MapPosition.Y, z)), z); else Battle?.ScriptedWalk(a.Id, x, z); }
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
    void IFieldEventHost.FadeMusicVolume(int volume, int frames) { _musicLevel = volume / 127f; _driver.Volume(volume); }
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
    private int PlacedPan(FieldActor speaker)
    {
        var world = Vector3.Transform(speaker.MapPosition, FieldActor.RetailSpaceMatrix);
        if (_field.IsBehindCamera(world)) return 128;
        var vp = _host.ViewportSize;
        if (vp.X <= 1f) return 128;
        var pos = _field.ProjectToScreen(world);
        return Math.Clamp((int)MathF.Round(pos.X / vp.X * 255f), 0, 255);
    }

    private void PlayActorSound(FieldActor speaker, string sound)
    {
        if (speaker.SoundMode == 2 || _content.Sound(sound) == null) return;
        int vol = speaker.SoundVolume != 0 ? speaker.SoundVolume : 127;
        int pan = speaker.SoundPan != 0 ? speaker.SoundPan : PlacedPan(speaker);
        ((IFieldEventHost)this).PlaySound(sound, vol, pan);
    }

    private string? FindById(int id)
    {
        foreach (var actor in Actors.Values) if (actor.Character == id) return actor.Id;
        return null;
    }

    void IFieldEventHost.SetAmbientHeld(bool held)
    {
        if (held)
        {
            foreach (var (n, k) in _sounds)
                if (n.StartsWith("resident_", StringComparison.Ordinal)) _heldAmbience.Add(k);
            _driver.StopSounds(2);
        }
        else
        {
            foreach (var k in _heldAmbience) ((IFieldEventHost)this).PlaySound(k, 127, 128);
            _heldAmbience.Clear();
        }
    }
    void IFieldEventHost.MixActorSounds(string selector, int mode, int pan, int volume, int frames)
    {
        foreach (var a in Targets(selector)) a.MixSounds(mode, pan, volume, frames, PlacedPan(a), 127);
    }
    void IFieldEventHost.PlayRandomActorSound(string selector, IReadOnlyList<int> sounds)
    {
        foreach (var a in Targets(selector))
        {
            var candidates = new List<string>();
            foreach (int n in sounds)
            {
                string k = $"c{a.Character:X2}_{n}_p128";
                if (_content.Sound(k) != null) candidates.Add(k);
            }
            if (candidates.Count > 0) PlayActorSound(a, candidates[Random.Shared.Next(candidates.Count)]);
        }
    }

    // --- IRoomConditionContext ---
    int[] IRoomConditionContext.Flags => _events.Flags;
    (int X, int Z) IRoomConditionContext.AshleyTile => Player is { } p ? ((int)MathF.Floor(p.MapPosition.X / 128f), (int)MathF.Floor(p.MapPosition.Z / 128f)) : (-1, -1);
    bool IRoomConditionContext.StandingStill => _control != null && !_control.Moving && Battle is not { Busy: true };
    int IRoomConditionContext.HostileCount => Battle?.HostileCount() ?? 0;
    string IRoomConditionContext.ResolveActor(int value) => (value & 0x1000) != 0 ? "slot:" + (value & 0x1F) : FindById(value) ?? "slot:1";
    bool IRoomConditionContext.IsActorVisible(string id) => Actors.TryGetValue(id, out var a) && a.Visible;
    int? IRoomConditionContext.HitPointPercent(string id) => Battle?.HitPointPercent(id);
    bool IRoomConditionContext.IsActorMarked(string id) => Battle?.Combatants.TryGetValue(id, out var c) == true && c.Marked;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Battle?.ShowHud(false);
        Battle?.Clear();
        foreach (var e in _effects) e.Dispose();
        _effects.Clear();
        if (_resultsScreen != null) { _resultsScreen.Clear(); _resultsScreen.Visible = false; }
        _resultsOverlay?.ClearLayer("results_prompt");
        _minimap.Set(false, 0f, false);
        _minimapOverlay.ClearLayer("minimap");
        _minimapOverlay.ClearLayer("minimap_frame");
        _battleHudOverlay.ClearLayer("battle_hud");
        _hudOverlay.ClearLayer("minimap");
        _hudOverlay.ClearLayer("minimap_frame");
        _menu.Show(false);
        ((IFieldMenuHost)this).DimField(0f);
        _dialogueOverlay.ClearLayer("balloons");
        _systemBox.Text = "";
        _driver.Dispose();
        _stage.SetVisible(false);
    }
}
