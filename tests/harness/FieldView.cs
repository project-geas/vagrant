// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using Wol.Engine;
using Wol.Engine.Display;
using Wol.Engine.Flow;
using Wol.Engine.Models;
using Wol.Engine.World;
using Wol.Games.Vagrant.Field;
using Wol.Games.Vagrant.Battle;
using Wol.Games.Vagrant.Runtime;
using GArray = Godot.Collections.Array;
using GDictionary = Godot.Collections.Dictionary;

namespace Wol.Games.Vagrant.Scenes.Field;

/// <summary>
/// Binds an installed room and its translated event to the shared engine's field presentation.
/// The room's polygons keep their retail per-vertex colours, which the PlayStation applies to texels at up to twice
/// their value; the converted document carries half that factor in display space and every material here restores it.
/// The room event's flows run in the shared flow runtime on the retail 30 Hz event clock; this view presents their
/// presentation commands for the event camera, actors, text boxes and fades.
/// </summary>
public partial class FieldView : Node3D, IScenePresentation, IFlowPresentation<EventCommand>, IRoomConditionContext, IFieldHost, IFieldEventHost, IFieldMenuHost, IFieldBattleHost<EventActor>
{
    private readonly FieldSession _session = new();
    private readonly FieldEventPresenter _eventPresenter;
    /// <summary>The room the view opens in (zone, map index); New Game begins in zone 1, map 0.</summary>
    [Export] public int StartZone { get; set; } = 1;
    [Export] public int StartMap { get; set; }
    /// <summary>Where Ashley stands as the first room opens (a tile, a facing, a half-tile nudge), as a door into it would put her; null for the room's default.</summary>
    public (int X, int Z, float Facing, bool Half)? StartAt { get; set; }

    public int Zone { get; private set; }
    public int Map { get; private set; }
    /// <summary>Every room presented so far, as "z001_m00", in order.</summary>
    public readonly List<string> Rooms = new();
    /// <summary>Every event flow started so far, in order: room events and chained event files.</summary>
    public readonly List<string> Events = new();
    /// <summary>Set when the story leaves the rooms this installation holds.</summary>
    public string EndOfContent { get; private set; } = "";

    public FieldScene Field { get; private set; } = null!;
    /// <summary>The installed field document.</summary>
    public GDictionary Document { get; private set; } = new();
    public JsonObject? RoomDocument { get; private set; }
    public string Failure { get; private set; } = "";
    /// <summary>
    /// Whether an event has placed the camera (the engine's eye and target then move as its commands say); until
    /// then the gameplay camera stays in charge. With it, the event's near clip and far-texture depth (ec, in map units).
    /// </summary>
    private bool _eventCamera => Field != null && Field.CameraScriptMode;
    private float _eventNear = 64, _eventFar = 4096;
    /// <summary>The retail default projection distance (GTE H): about a 35 degree horizontal view on the 320-pixel screen.</summary>
    public const float DefaultProjection = 512f;
    /// <summary>The event camera's projection distance (GTE H) as the engine's view now has it.</summary>
    private float EventProjection => VisibleLines / 2f / Mathf.Tan(Mathf.DegToRad(Field.Camera.Fov) / 2);
    /// <summary>The engine's eye and target, carried by any anchor, in retail map space.</summary>
    private Vector3 EventEye => EventActor.RetailSpace.AffineInverse() * (Field.CameraEye + Anchored);
    private Vector3 EventLookAt => EventActor.RetailSpace.AffineInverse() * (Field.CameraTarget + Anchored);
    private Vector3 Anchored => Field.CameraAnchor != "" && Field.Actors.TryGetValue(Field.CameraAnchor, out var anchor) ? anchor.Position : Vector3.Zero;
    /// <summary>The camera's idle bits as retail's wait tests them: 1 look-at, 2 eye, 4 roll, 8 projection, 0x80 shake.</summary>
    public int CameraIdle =>
        (Field.CameraTracks[(int)Wol.Engine.World.CameraPart.Target].Active ? 0 : 1) | (Field.CameraTracks[(int)Wol.Engine.World.CameraPart.Eye].Active ? 0 : 2)
        | (Field.CameraTracks[(int)Wol.Engine.World.CameraPart.Roll].Active ? 0 : 4) | (Field.CameraTracks[(int)Wol.Engine.World.CameraPart.Projection].Active ? 0 : 8)
        | 0x70 | (Field.CameraWaving ? 0 : 0x80);

    /// <summary>A retail easing curve: 0 even, 1 ease-out, 2 in and out, 3 ease-in; 4 to 7 the event's own (5f), the engine's script curves.</summary>
    public Wol.Engine.World.CameraEase Ease(int curve) => Field.ScriptCurve(curve);

    /// <summary>The engine's presentation ticks for retail event frames (30 a second).</summary>
    private int EventTicks(int frames) => (int)Math.Round(frames * Field.PresentationHz / 30);

    /// <summary>Stops the event camera's moves and puts its projection, roll and clip back as a room starts them.</summary>
    private void ResetEventCamera()
    {
        _eventNear = 64; _eventFar = 4096;
        if (Field == null) return;
        Field.SetCameraScriptMode(false);
        Field.StopCameraPoints();
        Field.SetCameraAnchor("");
        Field.SetCameraScalar(Wol.Engine.World.CameraPart.Roll, 0, 0);
        Field.ShakeCameraWave(0, 0, Vector3.Zero, Vector3.Zero, Wol.Engine.World.CameraShakeEnvelope.Steady, 0);
    }
    /// <summary>The field camera around Ashley once the events hand control back.</summary>
    public readonly GameplayCamera Gameplay = new();
    private readonly RoomCollision _collision = new();
    private readonly RoomMechanics _mechanics = new();
    private readonly RoomCrates _crates = new();
    private readonly RoomConditions _conditions = new();
    private readonly PaletteTransforms _palettes = new();
    public readonly PlayRecord Record = new();
    private readonly Dictionary<string, (Node3D Node, Vector3 RestPosition)> _crateNodes = new();
    private static Vector3 ToGodot(System.Numerics.Vector3 v) => new(v.X, v.Y, v.Z);
    private static System.Numerics.Vector3 ToNumeric(Vector3 v) => new(v.X, v.Y, v.Z);
    public float? FloorAt(System.Numerics.Vector3 point) => _collision.FloorAt(point, _mechanics.PlatformTop, _crates.CrateTop);
    public bool Stairs(System.Numerics.Vector3 point) => _collision.Stairs(point);
    /// <summary>Whether Ashley is under the player's control: no event runs and the camera is back on her.</summary>
    public bool Controlled { get; private set; }
    /// <summary>The player's actor, Ashley, in slot 0.</summary>
    public EventActor? Player => Actors.GetValueOrDefault("slot:0");
    public readonly Dictionary<string, EventActor> Actors = new();
    /// <summary>Characters the room event created that this installation has no rig for.</summary>
    public readonly List<int> MissingCharacters = new();
    /// <summary>Whether the room's music is playing.</summary>
    public bool MusicPlaying => _driver != null && _driver.MusicPlaying;
    /// <summary>Event frames since the room event started.</summary>
    public long EventFrame { get; private set; }

    /// <summary>Camera orbit around the room while no event drives the camera.</summary>
    public float Heading = Mathf.Pi * 0.25f, Pitch = 0.6f, Distance = 1f;
    private Vector3 _focus;

    private RetailContent _content = null!;
    /// <summary>The installed content.</summary>
    public RetailContent Content => _content;
    private FieldMenuController _menu = null!;
    public FieldMenuController Menu => _menu;
    private GodotScreenOverlay _menuOverlay = null!;
    private ItemMenuController _menuItems = null!;
    private GodotModelPreviewStage _previewStage = null!;
    private MemoryCardController<GDictionary> _menuCards = null!;
    private GameSettingsDialog _menuSettings = null!;
    private GDictionary? _menuChest;
    private readonly HashSet<string> _manualAtlases = new(StringComparer.Ordinal);
    public void OpenChestMenu(GDictionary chest) { _menuChest = chest; _menu.OpenChest(); }
    private readonly EventInterpreter _events;

    public FieldView() { _events = new(this); _eventPresenter = new FieldEventPresenter(this); }

    private Texture2D? _paper;
    private bool _oddFrame;
    /// <summary>
    /// The screen's fade as the last room's field left it, for the next. A field starts black and fades in (subtracting
    /// 8 a frame), as a room entered by a door does, unless its event takes the screen over (the opening fades in itself).
    /// </summary>
    private FieldScene? _previousField;
    private (Wol.Engine.World.ScreenFadeMode Mode, float Level, float Rate, bool Blank) _carriedFade = (Wol.Engine.World.ScreenFadeMode.Subtract, 1, -8 / 255f / 2, false);
    private readonly WeatherState _rain = new();
    private GodotPortableFieldPresentation? _portableField;
    public IPortableFieldPresentation? PortableField => _portableField;
    /// <summary>The game's own sound driver, playing the disc's sequences and banks live.</summary>
    private Audio.VagrantSoundDriver _driver = null!;

    /// <summary>The pad's vibration, stepped each frame of play.</summary>
    public readonly VibrationDriver Vibration = new(Wol.Engine.Controls.InputBindings.SetVibration);
    /// <summary>The sounds playing by name (without their pan), each with its full key.</summary>
    private readonly Dictionary<string, string> _sounds = new();
    /// <summary>The music's volume (0 to 1) as fades move it.</summary>
    private float _musicLevel = 1;
    /// <summary>Sounds from actors' own banks, playing at their actors.</summary>
    /// <summary>How far the screen has faded (0 clear, 1 whole), for the checks: the engine's fade.</summary>
    public float Fade => Field?.ScreenFadeLevel ?? 1;

    /// <summary>
    /// Fades the screen as retail does, subtracting a grey (adding a white with <paramref name="white"/>) in display
    /// values, by <paramref name="speed"/> 255ths an event frame toward black (out) or back (in); 3's "none" is at once.
    /// </summary>
    private void FadeScreen(bool fadeOut, float speed, bool white) =>
        Field.SetScreenFade(white ? Wol.Engine.World.ScreenFadeMode.Add : Wol.Engine.World.ScreenFadeMode.Subtract, Field.ScreenFadeLevel, (fadeOut ? 1 : -1) * speed / 255f / EventTicks(1));
    private bool _skyVisible = true;

    /// <summary>
    /// The frame plus the effects' display-space sum: both views are linear (the field draws 2D in HDR), and the
    /// second holds the frame's light plus the raw texels of every added sprite, so their difference is those texels'
    /// sum, which the PSX adds to the displayed colour.
    /// </summary>
    private Vector2 _skyOffset;
    /// <summary>The sky's parallax for the camera's yaw and pitch (7e; 4096 a pixel a unit of angle).</summary>
    private Vector2 _skyParallax = new(4096, 4096);

    private string _musicAsset = "";
    // Room geometry group state: the camera-direction cut-away, whether the groups drawn only in first-person view
    // are hidden (as they are in ordinary play), and groups a script hid.
    private bool _cutaway = true;
    /// <summary>
    /// Retail's switch at 0x800F19C8: while set, the room's groups marked 0x8000 are not drawn (the renderer 0x8009723C
    /// takes it as its second argument). A room load clears it (0x8008A09C), the first-person view sets it and leaving
    /// it clears it (0x80074580, 0x800745EC), and 62 sets it as the script says.
    /// </summary>
    private bool _hideFirstPerson;
    private float _roomNear = -1;
    private Tween? _musicFade;
    private readonly HashSet<int> _hiddenGroups = new();

    private ImageTexture? _frameOverlay;

    /// <summary>
    /// The screen effects module's glowing frame (GIM/SCREFF2.PRG 0x800f9fb8), added over the 320 by 224 screen: from
    /// each corner (white) in to a ring at 128 pixels from the centre (grey, 0xa0), and from there to 96 pixels (black),
    /// the ring 1.375 times as wide as it is high and swelling by up to an eighth four times round (0x800f9df8: the
    /// radius times 64 + |8 - ((i + 8) & 15)| over 64 at each of 64 steps).
    /// </summary>
    private static ImageTexture FrameOverlay() =>
        ImageTexture.CreateFromImage(PixelArtScaler.FromRaster(FieldGeometryHelpers.BuildFrameOverlayRaster()));

    private bool _zoomPressed { get => _session.ZoomPressed; set => _session.ZoomPressed = value; }
    private FieldPlayer? _control;
    /// <summary>The room's battle: Ashley and the characters the room placed.</summary>
    public FieldBattle? Battle { get; private set; }
    private CanvasLayer _hud = null!;

    /// <summary>The HUD layer's whole-window control, which what is laid out on the 320 by 240 screen stands in.</summary>
    public Control Screen { get; private set; } = null!;

    /// <summary>
    /// How wide a pixel of retail's 320 by 240 screen is shown, for its height. The PSX's 320-pixel mode does not
    /// fill a television's width: Episode 2's footage, undone from its 16:9 stretch, shows a screen pixel 2.3125 × 3/4
    /// video pixels wide to 1.99 high. Retail stretches its 3D view by 9/8 in screen pixels to make up for it
    /// (BATTLE.PRG 0x8007ACB0), so its rooms and characters are drawn true here; what it lays out on the screen
    /// itself (the HUD, menus, text, pictures) is drawn this much narrower than square.
    /// </summary>
    public const float PixelAspect = 2.3125f * 3 / 4 / 1.99f;

    /// <summary>How wide a cell of the console's screen is shown for its height (14/15, the screen's own grid).</summary>
    public const float GridPixelAspect = 14f / 15f;

    /// <summary>
    /// The lines of retail's 320 by 240 screen that the television shows. The field projects about line 112
    /// (BATTLE.PRG 0x8007A60C sets the GTE's screen offset to 160, 112) and its display shows 224 lines from the
    /// top of the frame (0x800761A8 sets both display environments' screen to 256 by 224 at line 8), so lines 0 to
    /// 223 are seen, 112 each side of the projection centre, and lines 224 to 239 never are. The window shows the
    /// same: the camera's vertical field of view spans these lines, and what is laid out on the screen is scaled to
    /// them, its top at the window's top.
    /// </summary>
    public const int VisibleLines = 224;

    /// <summary>
    /// Where the 320 by 240 screen lies in a window of <paramref name="size"/>: its scale (window pixels to a screen
    /// pixel, across and down, the across <see cref="PixelAspect"/> of the down), and how far right of the window's
    /// left edge a part laid out on the screen's left (0), middle (1) or right (2) stands. The screen fits the
    /// window's height, or its width when that is narrower.
    /// </summary>
    public static (Vector2 Unit, Vector2 Offset) Pin(Vector2 size, int side)
    {
        var unit = Unit(size);
        var spare = size - new Vector2(320, VisibleLines) * unit;
        return (unit, new Vector2(spare.X * side / 2, spare.Y / 2));
    }

    public static Vector2 Unit(Vector2 size)
    {
        float scale = Math.Min(size.X / 320, size.Y / VisibleLines);
        return new Vector2(scale, scale);
    }

    /// <summary>The render layer effects and rain are drawn on, so that they can be drawn over a picture laid over the room.</summary>
    public const uint EffectLayer = 1u << 19;
    private MinimapPresenter _minimap = null!;
    private FieldHudPresenter _fieldHud = null!;
    /// <summary>Ashley's hit and magic points, carried from room to room once she has fought.</summary>
    private int _playerHp = -1, _playerMp = -1;
    private bool _playerDrawn;
    /// <summary>Buttons newly pressed since the last 30 Hz step, for the battle.</summary>
    private HashSet<string> _presses => _session.Presses;
    private static readonly string[] BattleButtons = { "ps_circle", "ps_cross", "ps_left", "ps_right", "ps_triangle", "ps_square", "ps_up", "ps_down", "ps_l1", "ps_r1", "ps_l2", "ps_r2", "ps_start", "ps_select" };
    private bool _gameOverShown { get => _session.GameOverShown; set => _session.GameOverShown = value; }
    private bool _gameOverEvent { get => _session.GameOverEvent; set => _session.GameOverEvent = value; }

    /// <summary>Set once the game is over and its scene has played; the field then goes back to the title.</summary>
    public bool GameEnded { get; private set; }
    /// <summary>Keeps the field in place when the game ends (a test that holds the scene sets it).</summary>
    public bool KeepScene;
    /// <summary>The door Ashley is leaving by while the screen fades out, and the tile she was last on.</summary>
    private JsonObject? _door;
    private (int X, int Z) _tile = (-1, -1);
    /// <summary>Whether she walks on into the room she arrives in while the screen fades in.</summary>
    private bool _walkIn;
    /// <summary>The numbers messages print (1b), ten slots.</summary>
    /// <summary>The fade the next room change uses (6c): 0, 4 and 5 black, 1 white, 2 a wipe, 3 none, and levels a frame.</summary>
    private (int Effect, int Speed) _transitionFade = (0, 8);
    /// <summary>Where Ashley enters the next room: tile, facing and floor level. Levels 2 and up identify platforms.</summary>
    private (int X, int Z, float Facing, int Level) _arrival = (4, 2, 2048, 0);
    /// <summary>A door's half-tile nudge: 64 units along x when arriving facing ±z, along z facing ±x.</summary>
    private bool _arrivalHalf;
    /// <summary>
    /// The 1024 retail state flags (unsigned bytes), carried across events and rooms. They have one home, the event
    /// world, which story commands change and event conditions test; the field reads and writes the same table.
    /// </summary>
    public int[] Flags => _events.Flags;

    /// <summary>
    /// Where the memory cards are kept: a folder for each of the two slots, card1 and card2, each holding the five
    /// files a card has room for (file1.json to file5.json). The checks point it elsewhere.
    /// </summary>
    public static string SavesRoot = "user://saves";
    public static string CardFile(int card, int file) => $"{SavesRoot}/card{card}/file{file}.json";

    /// <summary>
    /// Keeps this process's saves apart under <paramref name="root"/>, in a folder of its own (by process id), so runs
    /// side by side do not empty each other's memory cards; folders left by processes no longer running are removed.
    /// </summary>
    public static void IsolateSaves(string root)
    {
        string shared = ProjectSettings.GlobalizePath(root);
        if (System.IO.Directory.Exists(shared))
            foreach (string folder in System.IO.Directory.GetDirectories(shared))
            {
                if (!int.TryParse(System.IO.Path.GetFileName(folder), out int pid) || pid == OS.GetProcessId()) continue;
                bool running;
                try { running = !System.Diagnostics.Process.GetProcessById(pid).HasExited; }
                catch (ArgumentException) { running = false; }
                if (!running) try { System.IO.Directory.Delete(folder, true); } catch (System.IO.IOException) { }
            }
        SavesRoot = $"{root}/{OS.GetProcessId()}";
        VagrantApp.SavesRootOverride = ProjectSettings.GlobalizePath(SavesRoot);
        ReleaseSaves();
    }

    /// <summary>Removes this process's saves (its folder under the root <see cref="IsolateSaves"/> gave).</summary>
    public static void ReleaseSaves()
    {
        string own = ProjectSettings.GlobalizePath(SavesRoot);
        if (System.IO.Directory.Exists(own)) try { System.IO.Directory.Delete(own, true); } catch (System.IO.IOException) { }
    }

    /// <summary>The time played, in frames at 60 a second; it runs while the field does.</summary>
    public long PlayFrames { get => Record.PlayFrames; private set => Record.PlayFrames = value; }
    /// <summary>How many times this game has been saved.</summary>
    public int SaveCount { get => Record.SaveCount; private set => Record.SaveCount = value; }
    /// <summary>Saves in this game (0x8006003a), separate from the lifetime card-header count.</summary>
    public int RunSaveCount { get => Record.RunSaveCount; private set => Record.RunSaveCount = value; }

    /// <summary>A saved game the title's Continue asks the next field to resume.</summary>
    public static GDictionary? PendingSave;
    /// <summary>The ending hands its cleared record to TITLE.PRG's save screens before the title loop.</summary>
    public static GDictionary? PendingClearSave
    {
        get => VagrantApp.PendingClearSave is { } obj ? Json.ParseString(obj.ToJsonString()).Obj as GDictionary : null;
        set => VagrantApp.PendingClearSave = value != null ? JsonNode.Parse(Json.Stringify(value)) as JsonObject : null;
    }

    private JsonObject? CharacterDef(int character) => _content.Field.Character($"character_{character:X2}")?.Definition;

    /// <summary>Redraws the characters shown as the Settings now choose.</summary>
    private void RedrawCharacters()
    {
        foreach (var actor in Actors.Values)
            if (actor.Character != 0x7F) CharacterQuality.Apply(actor.Node, CharacterDef(actor.Character)?["head_bone"]?.GetValue<int>() ?? -1);
    }

    public override void _ExitTree()
    {
        CharacterQuality.Changed -= RedrawCharacters;
        Vibration.Stop();
        _driver?.Dispose();
    }

    public override void _Ready()
    {
        _content = GetNode<RetailContent>("/root/RetailContent");
        CharacterQuality.Changed += RedrawCharacters;
        _driver = new Audio.VagrantSoundDriver(() => new Wol.Engine.Audio.GodotPs1AudioSandbox(), new Wol.Engine.Audio.PcmStreamOutput(this, Audio.VagrantSoundDriver.SampleRate, 0.15f));
        try
        {
            _content.Boot(_driver);
            // E000 supplies every ordinary hit/miss. Prepare its shared atlas while loading the field.
            var resident = _content.Field.Data("effect_000");
            if (resident?["atlas"]?.GetValue<string>() is { } atlasName) _content.Texture(atlasName);
        }
        catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException) { Fail(error.Message); }
        _hud = new CanvasLayer { Layer = 7, Name = "Hud" };
        AddChild(_hud);
        // The HUD, the system box and the menus are laid out on retail's 320 by 240 screen, scaled by the window's
        // height; in a wider window what stands on the left of it keeps to the window's left edge, what stands on
        // the right to its right edge, and what is in the middle stays centred (see Pin).
        Screen = new Control { Name = "Screen", MouseFilter = Control.MouseFilterEnum.Ignore };
        Screen.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _hud.AddChild(Screen);
        var minimapFrame = new GodotScreenOverlay { Name = "MinimapFrame", Material = new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.Add } };
        var minimapArea = new GodotScreenOverlay { Name = "MinimapArea", ClipContents = true, TextureFilter = Control.TextureFilterEnum.Nearest };
        if (_content.Has("hud_cursor")) minimapArea.RegisterTexture("cursor", _content.ScreenTexture("hud_cursor"));
        Screen.AddChild(minimapFrame);
        Screen.AddChild(minimapArea);
        void PlaceMinimap()
        {
            var (unit, offset) = Pin(Screen.Size, 1);
            minimapArea.Position = offset + new Vector2(MinimapState.AreaX, MinimapState.AreaY) * unit;
            minimapArea.Size = new Vector2(MinimapState.AreaWidth, MinimapState.AreaHeight) * unit;
        }
        Screen.Resized += PlaceMinimap;
        PlaceMinimap();
        _minimap = new MinimapPresenter(minimapArea, minimapFrame, VisibleLines, GridPixelAspect);
        var fieldHudOverlay = new GodotScreenOverlay { Name = "FieldHud" };
        if (_content.Has("hud_labels")) fieldHudOverlay.RegisterTexture("labels", _content.ScreenTexture("hud_labels", true));
        if (_content.Has("hud_digits")) fieldHudOverlay.RegisterTexture("digits", _content.ScreenTextureIfAny("hud_digits")!);
        Screen.AddChild(fieldHudOverlay);
        _fieldHud = new FieldHudPresenter(fieldHudOverlay, VisibleLines, GridPixelAspect);
        _fieldHud.Configure(_content.HudLettering);
        var systemOverlay = new GodotScreenOverlay { Name = "SystemBox" };
        Texture2D? labels = null;
        try { labels = _content.ScreenTexture("hud_labels", true); } catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException) { }
        if (_content.Has("system_font")) systemOverlay.RegisterFont("system", _content.BitmapFont("system_font"));
        if (labels != null) systemOverlay.RegisterTexture("labels", labels);
        Screen.AddChild(systemOverlay);
        SystemBox = new SystemBoxPresenter(systemOverlay, VisibleLines, GridPixelAspect, () => systemOverlay.GetParent()?.MoveChild(systemOverlay, -1));
        // The field darkens behind MENUF's screens.
        _dim = new ColorRect { Name = "Dim", Color = new Color(0, 0, 0, 0), MouseFilter = Control.MouseFilterEnum.Ignore };
        _dim.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        Screen.AddChild(_dim);
        _menuOverlay = new GodotScreenOverlay { Name = "MenuOverlay" };
        if (_content.Has("hud_labels")) _menuOverlay.RegisterTexture("labels", _content.ScreenTexture("hud_labels", true));
        if (_content.Has("hud_cursor")) _menuOverlay.RegisterTexture("cursor", _content.ScreenTexture("hud_cursor"));
        if (_content.Has("system_font")) _menuOverlay.RegisterFont("system", _content.BitmapFont("system_font"));
        Screen.AddChild(_menuOverlay);
        var itemLayer = new CanvasLayer { Layer = 8, Name = "ItemLayer" };
        _hud.AddChild(itemLayer);
        var itemOverlay = new GodotScreenOverlay { Name = "ItemMenu" };
        itemLayer.AddChild(itemOverlay);
        _previewStage = new GodotModelPreviewStage(640, 576, Mathf.RadToDeg(2 * Mathf.Atan(128f / 512)), 0.05f, 4096 / Installation.MapConversion.UnitsPerMetre) { Name = "PreviewStage" };
        itemLayer.AddChild(_previewStage);
        itemOverlay.RegisterTexture("stage", _previewStage.EnsureTexture());
        void BindItem(string id, string asset) { if (_content.ScreenTextureIfAny(asset) is { } tex) itemOverlay.RegisterTexture(id, tex); }
        BindItem("backdrop", "item_menu_backdrop");
        BindItem("menu_page", "hud_page_848");
        BindItem("chosen_icons", "hud_page_976");
        BindItem("icons", "hud_page_992");
        BindItem("arrows_live", "hud_page_896");
        BindItem("arrows_idle", "hud_page_912");
        BindItem("button", "hud_page_944");
        BindItem("elements", "hud_page_1008");
        BindItem("grey_cursor", "hud_page_928");
        BindItem("labels", "hud_labels");
        bool hasItemDigits = _content.ScreenTextureIfAny("hud_digits") is { } itemDigits;
        if (hasItemDigits) itemOverlay.RegisterTexture("digits", _content.ScreenTextureIfAny("hud_digits")!);
        BindItem("cursor", "hud_cursor");
        Font? itemSystemFont = _content.Has("system_font") ? _content.BitmapFont("system_font") : null;
        if (itemSystemFont != null) itemOverlay.RegisterFont("system", itemSystemFont);
        _menuItems = new ItemMenuController(itemOverlay, _previewStage, _content.HudLettering, hasItemDigits,
            text => itemSystemFont?.GetStringSize(text, HorizontalAlignment.Left, -1, 12).X ?? text.Length * 6f,
            null, GridPixelAspect);
        _menuCards = CreateMemoryCard(itemLayer, _content, this);
        _menuSettings = new GameSettingsDialog
        {
            Name = "Settings",
            VolumeFooterNote = "Sound (Stereo/Mono) and Vibration are on the title menu, as on the original.",
            PackStore = _content,
        };
        _hud.AddChild(_menuSettings);
        var mapOverlay = new GodotScreenOverlay { Name = "Map", Visible = false };
        void BindMap(string id, string asset) { if (_content.ScreenTextureIfAny(asset) is { } tex) mapOverlay.RegisterTexture(id, tex); }
        bool hasMapBg = _content.Has("map_menu") && _content.ScreenTextureIfAny("map_backdrop") is { } mapBg;
        if (hasMapBg) mapOverlay.RegisterTexture("backdrop", _content.ScreenTextureIfAny("map_backdrop")!);
        BindMap("buttons", "hud_page_944");
        BindMap("cursor", "hud_cursor");
        BindMap("icons", "hud_page_848");
        BindMap("ashley_icon", "hud_page_976");
        BindMap("labels", "hud_labels");
        BindMap("compass_rim", "hud_second_960_222");
        BindMap("compass_north", "hud_second_960_221");
        BindMap("compass_mark", "hud_second_1008_220");
        BindMap("compass_mark_lit", "hud_second_976_222");
        BindMap("compass_needle", "hud_second_992_222");
        if (_content.Has("system_font")) mapOverlay.RegisterFont("system", _content.BitmapFont("system_font"));
        itemLayer.AddChild(mapOverlay);
        var map = new MapCanvasController(mapOverlay, VisibleLines, GridPixelAspect, v => mapOverlay.Visible = v);
        map.Configure(_content.Field, hasMapBg, _content.HudLettering);
        _menu = new FieldMenuController(this, _menuOverlay, map, _content.HudLettering, VisibleLines, GridPixelAspect);
        // Fades are the engine's, over the whole screen (room, HUD and windows), subtracting a grey (adding a white for
        // a white fade) in display values, as a PlayStation's do: a lit room keeps its strongest colour longest, so an
        // orange-lit cellar goes red on its way to black (retail footage).
        if (PendingSave == null && VagrantApp.PendingSave is { } portableSave)
        {
            VagrantApp.PendingSave = null;
            PendingSave = Json.ParseString(portableSave.ToJsonString()).Obj as GDictionary;
        }
        if (PendingSave is { } save)
        {
            PendingSave = null;
            Resume(save);
            return;
        }
        // A new game starts with the HUD off and the opening turns it on; a room started on its own has it on, as a
        // resumed game does.
        HudShown = (StartZone, StartMap) != (1, 0);
        if (StartAt is { } at) { _arrival = (at.X, at.Z, at.Facing, 0); _arrivalHalf = at.Half; }
        LoadRoom(StartZone, StartMap);
    }

    /// <summary>
    /// Saves the game to a memory card's file: the room, where Ashley stands, the flags, what she carries and her
    /// state, with what the file list shows of it (the save's location number, as a save point or container names
    /// it, MAP%, the save counts, the time played, HP and MP) and a generation one past the newest file's, which
    /// Continue resumes.
    /// </summary>
    public Error SaveGame(int card, int slot, int location)
    {
        var save = SaveRecord();
        if (save == null) return Error.Unavailable;
        var error = WriteCardFile(card, slot, location, save);
        if (error == Error.Ok) { SaveCount = save["save_count"].AsInt32(); RunSaveCount = save["run_save_count"].AsInt32(); }
        return error;
    }

    /// <summary>The current field record, without writing a card or incrementing the live save count.</summary>
    private GDictionary? SaveRecord()
    {
        if (Player is not { } ashley || Battle?.Ashley is not { } fighter) return null;
        var save = SaveCardStore.BuildSave(
            Zone, Map, (int)Mathf.Floor(ashley.Position.X / 128), (int)Mathf.Floor(ashley.Position.Z / 128), ashley.Facing,
            FlagValue, Inventory, Record, fighter, Battle.Drawn, HudShown, Options,
            Gameplay.Yaw, Gameplay.TargetDistance, MapPercent());
        return GodotJson(save);
    }

    /// <summary>Writes the same record for field SAVE and the title's cleared-game SAVE screens.</summary>
    public static Error WriteCardFile(int card, int slot, int location, GDictionary save)
    {
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(Json.Stringify(save)) is not System.Text.Json.Nodes.JsonObject node)
                return Error.InvalidData;
            int generation = SaveCardStore.WriteCard(ProjectSettings.GlobalizePath(SavesRoot), card, slot, location, node);
            save["generation"] = generation;
            save["location"] = location;
            return Error.Ok;
        }
        catch (System.IO.IOException) { return Error.CantOpen; }
        catch (UnauthorizedAccessException) { return Error.Unauthorized; }
    }

    /// <summary>ENDING 0x8006b760: keep the carried state, reset story/room state and start the next game.</summary>
    public GDictionary? ClearedSave()
    {
        var save = SaveRecord();
        if (save == null) return null;
        if (System.Text.Json.Nodes.JsonNode.Parse(Json.Stringify(save)) is not System.Text.Json.Nodes.JsonObject node)
            return null;
        return Json.ParseString(SaveCardStore.ToClearedSave(node).ToJsonString()).Obj as GDictionary;
    }

    /// <summary>A memory card's file, or null when it holds no save that can be read.</summary>
    public static GDictionary? ReadCardFile(int card, int slot) =>
        SaveCardStore.ReadCard(ProjectSettings.GlobalizePath(SavesRoot), card, slot) is { } node
            ? Json.ParseString(node.ToJsonString()).Obj as GDictionary
            : null;

    /// <summary>Builds a portable <see cref="MemoryCardController{GDictionary}"/> hosted on two <see cref="GodotScreenOverlay"/>s.</summary>
    public static MemoryCardController<GDictionary> CreateMemoryCard(Node parent, RetailContent content, FieldView? view)
    {
        var overlay = new Wol.Engine.Display.GodotScreenOverlay { Name = "MemoryCard" };
        var glow = new Wol.Engine.Display.GodotScreenOverlay
        {
            Name = "MemoryCardGlow",
            Material = new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.Add },
        };
        parent.AddChild(overlay);
        parent.AddChild(glow);
        void Bind(string id, string asset) { if (content.ScreenTextureIfAny(asset) is { } tex) overlay.RegisterTexture(id, tex); }
        Bind("pictures", "memory_card_pictures");
        Bind("digits", "hud_digits");
        Bind("words", "hud_page_848");
        Bind("labels", "hud_labels");
        Bind("cursor", "hud_cursor");
        bool hasBackdrop = false;
        if (view == null && content.ScreenTextureIfAny("item_menu_backdrop") is { } bg)
        {
            overlay.RegisterTexture("backdrop", bg);
            hasBackdrop = true;
        }
        if (content.Has("system_font")) overlay.RegisterFont("system", content.BitmapFont("system_font"));
        var strings = content.Field.Data("memory_card")?["strings"] as System.Text.Json.Nodes.JsonArray;
        var controller = new MemoryCardController<GDictionary>(
            overlay, glow, strings, hasBackdrop,
            readSlot: (card, slot, text) =>
            {
                var file = ReadCardFile(card, slot);
                if (file == null) return null;
                var summary = new MemoryCardSlotSummary(
                    file.GetValueOrDefault("location", 0).AsInt32(),
                    text(file.GetValueOrDefault("location", 0).AsInt32() + 41),
                    file.GetValueOrDefault("map_percent", 0).AsInt32(),
                    file.GetValueOrDefault("save_count", 0).AsInt32(),
                    file.GetValueOrDefault("clear_count", 0).AsInt32(),
                    file.GetValueOrDefault("frames", 0).AsInt64(),
                    file.GetValueOrDefault("hp", 0).AsInt32(),
                    file.GetValueOrDefault("max_hp", 0).AsInt32(),
                    file.GetValueOrDefault("mp", 0).AsInt32(),
                    file.GetValueOrDefault("max_mp", 0).AsInt32());
                return (file.GetValueOrDefault("generation", 0).AsInt32(), summary, file);
            },
            writeSlot: (card, slot, location, saveData) =>
                view != null ? view.SaveGame(card, slot, location) == Error.Ok
                    : saveData != null && WriteCardFile(card, slot, location, saveData) == Error.Ok);
        if (view != null) controller.Sound = view.MenuSound;
        return controller;
    }

    /// <summary>The save Continue resumes: the newest of the cards' files, or the one saved before the cards.</summary>
    public static GDictionary? ReadSave() =>
        SaveCardStore.ReadNewest(ProjectSettings.GlobalizePath(SavesRoot)) is { } node
            ? Json.ParseString(node.ToJsonString()).Obj as GDictionary
            : null;

    /// <summary>
    /// MAP%: of the 361 rooms the disc counts (BATTLE.PRG's mask, by location number), how many she has been in.
    /// Retail marks one room's neighbour seen with it (location 54 with 55).
    /// </summary>
    public int MapPercent() => PlayRecord.MapPercentFromJson(_content.Field.Data("memory_card"), Visited, BestMapPercent);

    /// <summary>
    /// After the game over's LOAD screens: the loaded save resumes in a new field, or with none the title comes back
    /// (all installed, so at once, without the loading picture).
    /// </summary>
    public void AfterGameOver(GDictionary? save)
    {
        GameEnded = true;
        PendingSave = save;
        if (KeepScene) return;
        var scenes = GetNode<SceneManager>("/root/SceneManager");
        if (save == null) { _ = scenes.ChangeScene(VagrantApp.TitleScene, showLoading: false); return; }
        _ = scenes.ChangeScene(VagrantApp.FieldScene, showLoading: !_content.Converted(save["zone"].AsInt32(), save["map"].AsInt32()));
    }

    /// <summary>Resumes a saved game in its room, with Ashley where she was saved.</summary>
    private void Resume(GDictionary save)
    {
        if (ToJsonObject(save) is not { } json) return;
        _inventoryLoaded = true;
        var state = SaveCardStore.RestoreSave(json, Flags, Inventory, Record);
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

    /// <summary>
    /// Presents a room (zone, map index), starting its entry event unless opcode 68 continues the current one.
    /// The previous room's presentation is released; music, screen fade and event clock carry over.
    /// </summary>
    public void LoadRoom(int zone, int map, bool resume = false, bool continueEvent = false, bool reloadZone = false)
    {
        // A room's start puts the frame step back to 2 (BATTLE.PRG 0x800742c4).
        FrameStep = 2;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            string name = $"z{zone:d3}_m{map:d2}";
            if (!_content.Has("field_" + name))
            {
                EndOfContent = $"zone {zone}, room {map}";
                ShowNotice($"The story continues in zone {zone}, room {map}, which is not on the disc.");
                _events.Unload();
                return;
            }
            if (reloadZone || zone != Zone) _events.BeginZone(resume);
            _events.BeginRoom(resume, continueEvent);
            if (Field != null)
            {
                RememberEnemies();
                // The screen's fade carries on into the next room's field.
                _carriedFade = (Field.ScreenFadeMode, Field.ScreenFadeLevel, Field.ScreenFadeRate, Field.ScreenBlanked);
                _previousField = Field;
                RemoveChild(Field);
                Field.QueueFree();
            }
            EnteredMarker = -1;
            foreach (var e in _effects) e.Dispose();
            _effects.Clear();
            _trails.Clear();
            _driver.StopSounds(-1);
            Actors.Clear();
            _fading.Clear();
            _materialising.Clear();
            // Boss reward scenes can load other rooms before the gadget bag is offered. Pending drops
            // belong to that completed battle and survive those presentations; loading a save discards them.
            if (resume) _dropped.Clear();
            _sounds.Clear();
            _events.ResetRoomWaits();
            _afterLid = null;
            _lightMap.Clear();
            _skyVisible = true;
            _skyOffset = Vector2.Zero;
            _skyParallax = new Vector2(4096, 4096);

            _cutaway = true;
            _hideFirstPerson = false;
            _lookAround = false;
            _roomNear = -1;
            _hiddenGroups.Clear();
            _palettes.Clear();
            _unmapped = false;
            // A picture laid over the screen stays across a room change until a script frees it (19): the hall's credit
            // (MAP001) is wiped on before the change and off by the courtyard's script (MAP002), as retail shows it.
            _portableField = null;
            _rain.Clear();
            ResetEventCamera();
            Controlled = false;
            _control = null;
            _session.ClearChoice();
            _door = null;
            if (Battle?.Ashley is { } fought) { _playerHp = fought.Hp; _playerMp = fought.Mp; _playerDrawn = Battle.Drawn; }
            Battle?.Clear();
            Battle = null;
            Zone = zone;
            Map = map;
            Rooms.Add(name);
            GDictionary document, textures;
            try
            {
                (document, textures) = _content.Room("field_" + name);
            }
            catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException)
            {
                Fail(error.Message);
                return;
            }
            Document = document;
            RoomDocument = _content.Field.Data("field_" + name);
            _roomGroups = null;
            _lightMap.Clear();
            LoadTrapPanels(textures);
            // The room's own weather starts with it, over its weather rectangle, drawn in the room's field (made below).
            _portableField = null;
            _rain.LoadRoomFromJson(RoomDocument?["weather"] as JsonObject);
            ReadSwings();
            ReadGroupScripts();
            // Platforms switched off from the start are not drawn.
            ReadPlatforms();
            foreach (var platform in _mechanics.Platforms) if (platform.Off) _hiddenGroups.Add(platform.Group);
            ReadFloor();
            ReadConditions();
            // The camera's yaw and distance carry over between rooms; its pitch, bounds and music slots are the room's.
            FieldSession.LoadRoomMetadata(RoomDocument, Gameplay, _events);
            Field = new FieldScene { Name = "Field", ShadowTexture = ShadowDisc, ShadowSize = new Vector2(200, 200), ShadowsSubtractDisplay = true };
            _portableField = new GodotPortableFieldPresentation(Field);
            AddChild(Field);
            MoveChild(Field, 0);
            Field.SetScreenFade(_carriedFade.Mode, _carriedFade.Level, _carriedFade.Rate);
            // Effects and rain are drawn over a picture laid over the room, as the opening's fire is over the manor;
            // and such a picture stays across a room change until a script frees it (19): the hall's credit (MAP001) is
            // wiped on before the change and off by the courtyard's script (MAP002), as retail shows it.
            Field.ScreenPicturesOverMask = EffectLayer;
            if (_previousField != null && IsInstanceValid(_previousField)) Field.CarryScreenPictures(_previousField);
            _previousField = null;
            Field.SetScreenBlank(_carriedFade.Blank);
            var result = Field.LoadField(document, textures);
            if (result != Error.Ok)
            {
                Fail($"The installed room {name} could not be constructed ({result}).");
                return;
            }
            ReadRoomFaces(document);
            Field.DialogueFont = _content.BitmapFont("dialogue_font");
            Field.DialoguePixelAspect = PixelAspect;
            Field.Camera.Fov = 50;
            Field.SetCameraScriptMode(true);
            _focus = Field.Bounds.GetCenter();
            Distance = Field.Bounds.Size.Length() * 0.8f;
            PlaceCamera();
            GetNode<DisplaySettings>("/root/DisplaySettings").ApplyGraphics();
            for (int i = 0; i < 8; i++) Field.PrepareDialogueWaits("box" + i);
            // Ashley is the player's actor in slot 0 (model and script id 0); she is in every room before its event starts,
            // out of sight until the event shows her or hands control back.
            if (Spawn("slot:0", 0, _arrival.X, _arrival.Z) != Error.Ok) return;
            if (Player is { } ashley)
            {
                if (_arrival.Level >= 2 && _arrival.Level - 2 < _mechanics.Platforms.Count)
                {
                    var platform = _mechanics.Platforms[_arrival.Level - 2];
                    ashley.Position = ToGodot(platform.Position) + new Vector3(0, platform.Top, 0);
                    Field.SetActorPosition(platform.Group.ToString(), EventActor.RetailSpace * ToGodot(platform.Position));
                }
                if (_arrivalHalf)
                {
                    bool alongX = (int)(_arrival.Facing / 1024) % 2 == 0;
                    ashley.Position += alongX ? new Vector3(64, 0, 0) : new Vector3(0, 0, 64);
                    ashley.Position = ashley.Position with { Y = FloorHeight(ashley.Position) };
                    _arrivalHalf = false;
                }
                ashley.Facing = _arrival.Facing;
                ashley.Visible = false;
                ashley.Animate("base_" + FieldPlayer.Idle, 0);
                ashley.Apply();
                // The room fades in on the view play has of her where she arrives, as retail's does, until an event
                // places the camera.
                Gameplay.Place(ToNumeric(ashley.Position));
                Field.CameraEye = EventActor.RetailSpace * ToGodot(Gameplay.Eye);
                Field.CameraTarget = EventActor.RetailSpace * ToGodot(Gameplay.LookAt);
                Field.Camera.KeepAspect = Camera3D.KeepAspectEnum.Height;
                Field.Camera.Fov = Mathf.RadToDeg(2 * Mathf.Atan(VisibleLines / 2f / DefaultProjection));
            }
            LoadInventory();
            Battle = new FieldBattle(this, Screen);
            Battle.ShowHud(HudShown);
            Battle.Defeated += defeated => { DropLoot(defeated); CheckConditions(0x08); };
            Battle.AshleyActed += () => _reclaimCheck = true;
            Battle.Felled += (felled, action) =>
            {
                RecordKill(felled, action);
            };
            if (Player is { } enlisted)
            {
                var ashleyStats = _content.Field.Data("player") ?? new JsonObject();
                var combatant = Battle.Enlist(enlisted, ashleyStats, false, false, false, LimbBones(0), LimbParts(0));
                combatant.OwnWeapon = Unarmed ? "" : EquippedWeapon == null
                    ? (ashleyStats["weapon"] as JsonObject)?["asset"]?.GetValue<string>() ?? ""
                    : EquippedWeapon.Blade["asset"]?.GetValue<string>() ?? "";
                Arm(combatant, combatant.OwnWeapon);
                if (EquippedArmour.TryGetValue(-3, out var carried)) Arm(combatant, carried["asset"]?.GetValue<string>() ?? "", shield: true);
                if (_playerHp >= 0) { combatant.Hp = _playerHp; combatant.Mp = _playerMp; }
                if (_playerDrawn) Battle.SetWeapon(enlisted.Id, 1);
                if (EquippedWeapon != null) Battle.EquipWeapon(combatant, EquippedWeapon.Blade, EquippedWeapon.Grip, EquippedWeapon.Entry.Count > 0 ? GemsOf(EquippedWeapon) : null);
                else if (Unarmed) Battle.EquipWeapon(combatant, new JsonObject { ["category"] = 10, ["damage_type"] = 1 }, new JsonObject());
                foreach (var (limb, record) in EquippedArmour) FieldBattle.EquipArmour(combatant, limb, record);
                combatant.Strength += Gains[0];
                combatant.Intelligence += Gains[1];
                combatant.Agility += Gains[2];
                combatant.MaxHp += Gains[3];
                combatant.MaxMp += Gains[4];
                if (_playerHp < 0) { combatant.Hp = combatant.MaxHp; combatant.Mp = combatant.MaxMp; }
            }
            Battle.Assign(Abilities, ChainButtons, DefenseButtons);
            if (SpawnRoomActors() != Error.Ok) return;
            PlaceCrates();
            if (!continueEvent) StartEvent("event_" + name);
        }
        finally
        {
            SlowestLoad = Math.Max(SlowestLoad, clock.Elapsed.TotalMilliseconds);
        }
    }

    /// <summary>The longest a room has taken to load and decode, in milliseconds.</summary>
    public double SlowestLoad { get; private set; }

    private void ShowNotice(string text)
    {
        var notice = new Label { Text = text, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, AnchorRight = 1, AnchorBottom = 1, AutowrapMode = TextServer.AutowrapMode.WordSmart };
        var layer = new CanvasLayer { Layer = 20 };
        layer.AddChild(notice);
        AddChild(layer);
    }

    private void Fail(string detail)
    {
        if (Failure.Length != 0) return;
        Failure = detail;
        GD.PushError(detail);
        ShowNotice("This development build cannot continue.\n\n" + detail);
    }

    /// <summary>Whether no event is running or pending, so the player would have control.</summary>
    public bool Settled => _events.Loaded && !_events.MainActive && !_events.ChainPending && !_events.TransitionPending && _door == null && (CameraIdle & 0xff) == 0xff;

    /// <summary>What the event is waiting on: the view's own waits and the open dialogue boxes, for diagnosis.</summary>
    public string WaitingOn => $"{_events.Pending} dialogues [{string.Join(", ", Field.Dialogues.Keys)}] choice {_session.ChoiceActive} engine {Field?.CommandWaits}";

    /// <summary>Where the main event is: its instruction; empty before it starts, "complete" once it has ended.</summary>
    public string EventNode => _events.MainInstruction;

    /// <summary>Runs the event runtime; a script that breaks stops the field with its error.</summary>
    private void Drive(Action step)
    {
        try { step(); ShowTimer(); }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or KeyNotFoundException or InvalidCastException or IndexOutOfRangeException or NullReferenceException)
        {
            Fail("The room event stopped: " + error.Message);
        }
    }

    /// <summary>Takes control from the player and plays an event, as a room's condition does.</summary>
    public void Play(string eventName)
    {
        Controlled = false;
        _control?.Halt();
        StartEvent(eventName);
    }

    /// <summary>Starts an installed event (a room's own script or a chained event file) in the shared flow runtime.</summary>
    private void StartEvent(string eventName)
    {
        JsonObject data;
        try
        {
            data = _content.Field.Data(eventName) ?? throw new System.IO.InvalidDataException($"The disc has no {eventName}.");
        }
        catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException)
        {
            Fail(error.Message);
            return;
        }
        _scriptBalloons = data["balloons"] is { } balloons ? Json.ParseString(balloons.ToJsonString()).AsGodotDictionary() : new GDictionary();
        // Flag 0xac tells the event whether Ashley's weapon was drawn as it began; from play, 0xaf the octant the
        // gameplay camera was turned to and 0xb0 whether it stood far (BATTLE.PRG 0x80073718). MAP022 frames
        // Ashley from the side play saw her from (footage, Ep. 2 13:20: octant 3, the eye behind her right shoulder).
        Flags[172] = Battle?.Drawn == true ? 1 : 0;
        if (Controlled)
        {
            Flags[175] = (int)(Gameplay.Yaw / 512) & 7;
            Flags[176] = Gameplay.TargetDistance == GameplayCamera.Near ? 0 : 1;
        }
        Controlled = false;
        Array.Clear(Field.CameraCurves);
        try { Events.Add(_events.Load(eventName, data["events"]!.AsArray())); }
        catch (ArgumentException error) { Fail("The room event is invalid: " + error.Message); return; }
        Drive(_events.Start);
    }

    private DirectionalLight3D? _characterLight;

    private readonly List<FieldEffect> _effects = new();

    private readonly WeaponTrails _trails = new();
    private Texture2D? _trailAtlas;
    private Rect2[] _trailStrips = Array.Empty<Rect2>();

    /// <summary>
    /// Adds a trail to an actor's bone (its length the rig's, or for the held weapon's bones 0x40 and up, the weapon's
    /// reach along the bone) in a style: its last digit the colour (<see cref="FieldContent.TrailColour"/>), its tens the
    /// strip of E000's page it is drawn with. Or ends every trail, as retail's 0x800cf830 does.
    /// </summary>
    private void SetTrail(EventActor? actor, int part, int style, bool on)
    {
        if (!on) { _trails.EndAll(); return; }
        if (actor == null) return;
        if (_trailAtlas == null && _content.Field.Data("effect_000") is { } resident)
        {
            var records = resident["records"] as JsonArray;
            var strips = resident["trails"] as JsonArray;
            _trailStrips = new Rect2[strips?.Count ?? 0];
            for (int i = 0; i < _trailStrips.Length; i++)
            {
                int recIndex = strips![i]?.GetValue<int>() ?? 0;
                if (records != null && recIndex < records.Count && (records[recIndex] as JsonObject)?["rect"] is JsonArray rect && rect.Count >= 4)
                    _trailStrips[i] = new Rect2(rect[0]?.GetValue<float>() ?? 0, rect[1]?.GetValue<float>() ?? 0, rect[2]?.GetValue<float>() ?? 0, rect[3]?.GetValue<float>() ?? 0);
            }
            if (resident["atlas"]?.GetValue<string>() is { } atlasName) _trailAtlas = _content.Texture(atlasName);
        }
        var lengths = CharacterDef(actor.Character)?["bone_lengths"] as JsonArray;
        float length = (part & 0xF0) == 0x40 ? actor.WeaponReach : lengths != null && part < lengths.Count ? lengths[part]?.GetValue<float>() ?? 0f : 0f;
        _trails.Add(actor.Id, part, length, style, _content.Field.TrailColour(style % 10));
    }
    private const string TrailKey = "trails";

    private readonly RoomTraps _traps = new();

    /// <summary>
    /// Whether the room's traps are cleared (flag 32, which Trap Clear's effect 38 sets, or 64, effect 37; BATTLE.PRG
    /// 0x80084340, 0x80084310): none springs, none is revealed and their panels fade away; save circles still serve.
    /// </summary>
    public bool TrapsCleared => Flags[32] != 0 || Flags[64] != 0;

    /// <summary>How many of the room's traps are revealed, for tests.</summary>
    public int RevealedTraps => _traps.RevealedCount;
    private Texture2D? _trapPanelTexture;
    private System.Numerics.Vector4[] _trapPanelTiles = Array.Empty<System.Numerics.Vector4>();
    private const string TrapPanelKey = "trap_panels";
    private const float TrapPanelPull = 32 / Installation.MapConversion.UnitsPerMetre;

    private void LoadTrapPanels(GDictionary textures)
    {
        _traps.LoadFromJson(RoomDocument, out string? texKey, out _trapPanelTiles);
        _trapPanelTexture = texKey != null && textures.TryGetValue(texKey, out var tex) ? tex.As<Texture2D>() : null;
    }

    /// <summary>
    /// What Eureka and the Eye of Argon do (effect 33; BATTLE.PRG 0x80070cac targets every trap of the room but its save
    /// circles): their visual effect plays from Ashley at each trap's tile centre, at the floor there, and its action 2
    /// reveals that trap. None while flag 32 or 64 is set (0x8008e400). Returns the effects started.
    /// </summary>
    public List<FieldEffect> SeeTraps(int visual, EventActor caster)
    {
        var started = new List<FieldEffect>();
        foreach (var (x, z) in _traps.RevealTargets(TrapsCleared))
        {
            var centre = new Vector3(x, 0, z);
            centre.Y = FloorAt(centre) ?? 0;
            if (PlayEffect(visual, caster, null, false, -1, point: centre) is { } effect) started.Add(effect);
        }
        return started;
    }

    /// <summary>
    /// What an effect's action 2 does where it lands (BATTLE.PRG 0x8006cdd8; Eureka's and Fixate's effects use it): the
    /// point's tile names the room's first trap there at level 0, revealing it and marking its tile 0x400 in the enemies' grid.
    /// </summary>
    public void TrapSeen(Vector3 point)
    {
        if (_traps.MarkSeen(new(point.X, point.Y, point.Z), TrapsCleared) is { } revealed)
            Battle?.MarkTrap(revealed.X, revealed.Z);
    }

    /// <summary>Reveals the trap on a tile (BATTLE.PRG 0x8008deac).</summary>
    public void RevealTrap(int x, int z) => _traps.RevealAt(x, z, TrapsCleared);

    private void StepTrapPanels()
    {
        if (_trapPanelTexture != null) _portableField?.RegisterTexture("trap_panel", _trapPanelTexture);
        var size = _trapPanelTexture?.GetSize() ?? Vector2.One;
        _traps.PresentPanelsTo(_portableField, TrapPanelKey, _trapPanelTexture != null ? "trap_panel" : null,
            new System.Numerics.Vector2(size.X, size.Y), _trapPanelTiles, TrapsCleared, FloorAt,
            Installation.MapConversion.UnitsPerMetre, TrapPanelPull, EffectLayer);
    }

    private void StepTrails()
    {
        if (_trailAtlas != null) _portableField?.RegisterTexture("trail_atlas", _trailAtlas);
        var size = _trailAtlas?.GetSize() ?? Vector2.One;
        var strips = new System.Numerics.Vector4[_trailStrips.Length];
        for (int i = 0; i < strips.Length; i++) strips[i] = new(_trailStrips[i].Position.X, _trailStrips[i].Position.Y, _trailStrips[i].Size.X, _trailStrips[i].Size.Y);
        _trails.PresentTo(_portableField, TrailKey, _trailAtlas != null ? "trail_atlas" : null,
            new System.Numerics.Vector2(size.X, size.Y), strips,
            (actorId, part, length) =>
            {
                if (!Actors.TryGetValue(actorId, out var actor)) return null;
                var b = actor.BonePosition(part);
                var t = actor.BonePoint(part, new Vector3(-length, 0, 0));
                return (new System.Numerics.Vector3(b.X, b.Y, b.Z), new System.Numerics.Vector3(t.X, t.Y, t.Z));
            },
            Installation.MapConversion.UnitsPerMetre, EffectLayer);
    }
    /// <summary>The effect an event started last, whose further parts it starts (a1).</summary>
    private FieldEffect? _eventEffect;

    /// <summary>Visual effects playing, for tests.</summary>
    public int EffectsPlaying => _effects.FindAll(effect => !effect.Idle).Count;

    /// <summary>
    /// Plays visual effect <paramref name="id"/> (an action record's byte 1) from a caster at a target, if the
    /// installation has it.
    /// </summary>
    public FieldEffect? PlayEffect(int id, EventActor caster, EventActor? target, bool fromOrigin = false) => PlayEffect(id, caster, target, fromOrigin, -1);

    /// <summary>
    /// Plays one of the resident small effects (E000, which BATTLE.PRG keeps at 0x800EC4BC): number n starts at script
    /// address 3 n. Numbers 23, 25, 40, 41 and 44 to 53 are drawn on the defender, so their caster and target swap.
    /// </summary>
    public FieldEffect? PlayResident(int number, EventActor caster, EventActor target, int bone = -1, int mode = 0) =>
        number is 23 or 25 or 40 or 41 or >= 44 and <= 53 ? PlayEffect(0, target, caster, false, number, bone, mode) : PlayEffect(0, caster, target, false, number, bone, mode);

    private FieldEffect? PlayEffect(int id, EventActor caster, EventActor? target, bool fromOrigin, int resident, int bone = -1, int mode = 0, Vector3? point = null)
    {
        if (id <= 0 && resident < 0 || Field == null || _content.Field.Data($"effect_{id:d3}") is not { } data) return null;
        var atlas = data["atlas"]?.GetValue<string>() is { } atlasName ? _content.Field.Image(atlasName) : null;
        var source = fromOrigin ? new EffectEntity { Point = System.Numerics.Vector3.Zero } : new EffectEntity { Actor = caster };
        var targets = new List<EffectEntity> { point is { } at ? new() { Point = ToNumeric(at) } : new() { Actor = target ?? caster, Bone = bone } };
        var effect = new FieldEffect(data, atlas, source, targets, resident >= 0 ? resident * 3 : 0, name => _content.Field.Image(name), armed: fromOrigin)
        {
            Content = _content.Field,
            Mode = mode,
            Slot = slot => Actors.GetValueOrDefault("slot:" + slot),
            Bystanders = () => Actors.Values,
            ColourShift = (actor, operation, change, fade) => TransformPalette((actor as EventActor)?.Id ?? "room", operation, ToGodot(change), fade),
            Sound = (key, at) =>
            {
                if (at is not { } place) { PlaySound(key, 127); return; }
                var (pan, volume) = Placement(Field.Geometry.ToGlobal(EventActor.RetailSpace * ToGodot(place)));
                if (volume > 0) PlaySound(key, volume, pan);
            },
            Camera = () => Controlled
                ? (Gameplay.Eye, Gameplay.LookAt, Gameplay.Projection)
                : (ToNumeric(EventActor.RetailSpace.AffineInverse() * Field.CameraEye), ToNumeric(EventActor.RetailSpace.AffineInverse() * Field.CameraTarget), EventProjection),
            Sequence = id => _driver.PlaySequence(_content.EffectSequence(id)),
            SequenceEnded = () => _driver.StopSequence(),
            SkyShift = (operation, change, fade) => TransformPalette("sky", operation, ToGodot(change), fade),
            Trail = (actor, part, style, on) => SetTrail(actor as EventActor, part, style, on),
            RevealTrap = pos => TrapSeen(ToGodot(pos)),
            WeaponGlow = (actor, grey) => (actor as EventActor)?.GlowWeapon(grey),
            HoldPlatforms = frames => { if (_mechanics.Platforms.Count > 0) _mechanics.PlatformHold = frames; },
            ActorSound = (actor, number) => { if (actor is EventActor ea) PlayActorSound(ea, $"c{ea.Character:X2}_{number}_p128"); },
            Rumble = envelope => Vibration.Start(envelope, 1),
            Presentation = _portableField,
        };
        _effects.Add(effect);
        return effect;
    }

    public bool Skippable => _events.Skippable;

    /// <summary>Count of skips taken, for tests.</summary>
    public int Skips => _events.Skips;

    public void Skip() => Drive(_events.Skip);

    void IFlowPresentation<EventCommand>.Present(in PresentationReceipt receipt, in EventCommand command)
    {
        if (Failure.Length != 0) return;
        Error error;
        if (command.Field is ActorCommand actor)
            error = PresentActor(receipt, actor, command.PlaceActorOnFloor);
        else if (command.Field is EventActorCommand eventActor)
            error = PresentEventActor(receipt, eventActor);
        else if (command.Field is EventAudioCommand audio)
            error = PresentAudio(receipt, audio);
        else if (command.Field is EventDialogueCommand dialogue)
            error = PresentDialogue(receipt, dialogue);
        else if (command.Field is EventRuleCommand rule)
            error = PresentRule(receipt, rule);
        else if (command.Field is EventWorldCommand world)
            error = PresentWorld(receipt, world);
        else if (command.Field is { } field)
            error = PresentField(receipt, field, command.Pace);
        else
            error = Error.Unavailable;
        if (error != Error.Ok && Failure.Length == 0)
            throw new InvalidOperationException($"The room event's {command.Type} could not be presented ({error}).");
    }

    private Error PresentField(in PresentationReceipt receipt, FieldCommand command, CameraGuidePace? pace)
    {
        switch (command)
        {
            case ScreenTransition transition:
                _transitionFade = (transition.Effect, transition.Speed);
                return Error.Ok;
            case ScreenFrame frame:
                Field.Filter().Overlay(frame.Enabled ? _frameOverlay ??= FrameOverlay() : null);
                return Error.Ok;
            case CameraStageBone stage:
            {
                if (Actor(stage.Actor) is not { } actor) return Error.Ok;
                var offset = new Vector3(stage.Offset.X, stage.Offset.Y, stage.Offset.Z);
                if (stage.Local) offset = new Basis(Vector3.Up, actor.Facing * Mathf.Tau / 4096f) * offset;
                Field.SetCameraPoint(stage.Part, true, EventActor.RetailSpace * (actor.BonePosition(stage.Bone) + offset));
                return Error.Ok;
            }
            case CameraLens lens:
                if (lens.Near) _eventNear = lens.Distance;
                else _eventFar = lens.Distance;
                return Error.Ok;
            case CameraPitch pitch:
                Gameplay.Pitch = pitch.Pitch;
                return Error.Ok;
            case CameraReturn handoff:
                if (!handoff.Automatic && !handoff.Immediate)
                {
                    if (handoff.Yaw >= 0) Gameplay.Yaw = handoff.Yaw;
                    if (handoff.Distance > 0) Gameplay.Distance = Gameplay.TargetDistance = handoff.Distance;
                }
                ReturnCamera(immediate: !handoff.Automatic && handoff.Immediate);
                return Error.Ok;
            case CameraGuide guide:
            {
                if (pace is { } speed)
                {
                    float eyeDistance = (Field.CameraPoints[(int)CameraPart.Eye].End - Field.CameraEye).Length();
                    float targetDistance = (Field.CameraPoints[(int)CameraPart.Target].End - Field.CameraTarget).Length();
                    guide = guide with { Frames = speed.Frames(eyeDistance, targetDistance) };
                }
                Node3D? anchor = null;
                if (guide.Actor.Length != 0)
                {
                    if (Actor(guide.Actor) is not { } actor) return Error.Ok;
                    if (guide.Bone is int bone) anchor = actor.BoneAnchor(bone);
                    guide = guide with { Actor = actor.Id };
                }
                return Field.Present(receipt, guide, _events.Complete, anchor);
            }
            case CameraAnchorTo anchor:
                return Field.Present(receipt, anchor with { Actor = Actor(anchor.Actor)?.Id ?? "" }, _events.Complete);
            default:
                return Field.Present(receipt, command, _events.Complete);
        }
    }

    private Error PresentDialogue(in PresentationReceipt receipt, EventDialogueCommand command)
    {
        switch (command)
        {
            case DialogueOpen show:
            {
                string name = "box" + show.Box;
                if (show.Text == null)
                {
                    Field.CloseDialogue(name);
                    return Error.Ok;
                }

                var geometry = show.Layout;
                if (geometry.Anchor is { } anchor && Actor(anchor) is { } speaker)
                {
                    geometry = Anchor(geometry, speaker);
                    _events.PositionDialogueBox(show.Box, geometry.X, geometry.Y);
                }
                geometry = show.Fit(geometry);
                int flags = geometry.Flags;
                if ((flags & 15) == 4)
                {
                    _messageFrames = 0;
                    _scriptBox = show.Box;
                    SystemBox.Open((geometry.Height - 4) / Installation.DialogueConversion.LineHeight, (flags >> 8) & 15, show.Centered);
                    SystemBox.Text = show.Text.Text;
                    if (show.Awaited)
                    {
                        _events.ClearButtons();
                        _events.WaitFor(receipt, () => _scriptBox != show.Box || _events.IsButtonPressed(EventButtons.Circle | EventButtons.Cross));
                    }
                    return Error.Ok;
                }

                bool balloon = (flags & 15) is 1 or 5 or 7;
                var (shape, shapeFrames) = balloon ? Balloon(geometry) : (null, 0);
                var style = new DialogueStyle(new Vector2(geometry.X, geometry.Y), new Vector2(geometry.Width, geometry.Height),
                    new Vector2(5, show.TopPadding(geometry.Height)), Frameless: balloon, ShowPortrait: false, Wrap: false,
                    Alignment: show.Centered ? HorizontalAlignment.Center : HorizontalAlignment.Left,
                    Shape: shape, ShapeTicks: EventTicks(shapeFrames));
                var result = Field.OpenDialogue(name, new DialogueMessage(show.Text), style);
                if (result != Error.Ok || !show.Awaited) return result;
                return Field.WaitForDialogue(name, receipt, (in PresentationReceipt completed, in DialogueAnswer _) => _events.Complete(completed));
            }
            case DialogueClose close:
                if (_scriptBox >= 0 && (close.Box < 0 || close.Box == _scriptBox)) { SystemBox.Text = ""; _scriptBox = -1; }
                for (int i = 0; i < 8; i++)
                    if (close.Box < 0 || close.Box == i) Field.CloseDialogue("box" + i);
                break;
            case DialogueDuration duration:
                Field.RetimeDialogueShape("box" + duration.Box, EventTicks(duration.Frames));
                break;
            case DialogueChoose choice:
                BeginChoice(receipt, choice);
                break;
            case DialogueSkipped skipped:
                for (int i = 0; i < 8; i++) Field.CloseDialogue("box" + i);
                if (skipped.StopMusic && MusicPlaying) { _musicFade?.Kill(); _driver.Stop(); }
                break;
            default:
                return Error.Unavailable;
        }
        return Error.Ok;
    }

    private Error PresentAudio(PresentationReceipt receipt, EventAudioCommand command) =>
        _eventPresenter.PresentAudio(receipt, command) ? Error.Ok : Error.Unavailable;

    private Error PresentRule(in PresentationReceipt receipt, EventRuleCommand command) =>
        _eventPresenter.PresentRule(receipt, command) ? Error.Ok : Error.Unavailable;

    /// <summary>A flow let go of what it waited on (a skip, or the flow ending): the wait is dropped.</summary>
    void IFlowPresentation<EventCommand>.Cancel(in PresentationReceipt receipt)
    {
        if (_session.CancelChoice(receipt) is { } cancelledBoxes)
            foreach (int box in cancelledBoxes) Field.SetDialogueShade("box" + box, Colors.White);
        Field.CancelDialogueWait(receipt);
        Field.CancelCommand(receipt);
    }

    private static Vector3 Retail(GArray point) => new(point[0].AsSingle(), point[1].AsSingle(), point[2].AsSingle());

    /// <summary>
    /// Resolves an actor reference: a slot names the actor created in it; a character id names the actor created with
    /// that character, falling back to slot 1 as the retail lookup does.
    /// </summary>
    private EventActor? Actor(string reference)
    {
        if (Actors.TryGetValue(reference, out var actor)) return actor;
        if (reference.StartsWith("id:", StringComparison.Ordinal))
        {
            foreach (var candidate in Actors.Values)
                if ("id:" + candidate.Character == reference) return candidate;
            return Actors.GetValueOrDefault("slot:1");
        }
        return null;
    }

    private Error PresentWorld(in PresentationReceipt receipt, EventWorldCommand command)
    {
        switch (command)
        {
            case RoomCutaway cutaway:
                _cutaway = cutaway.Enabled;
                return Error.Ok;
            case RoomFirstPerson firstPerson:
                _hideFirstPerson = firstPerson.Enabled;
                return Error.Ok;
            case PaletteTransform palette:
                var delta = new Vector3(palette.Delta.X, palette.Delta.Y, palette.Delta.Z);
                if (palette.Scope is "room" or "sky") TransformPalette(palette.Scope, palette.Op, delta, palette.Fade);
                else foreach (var actor in Targets(palette.Actor)) TransformPalette(actor.Id, palette.Op, delta, palette.Fade);
                return Error.Ok;
            default:
                return _eventPresenter.PresentWorld(receipt, command) ? Error.Ok : Error.Unavailable;
        }
    }

    private Error PresentEventActor(in PresentationReceipt receipt, EventActorCommand command)
    {
        if (!_eventPresenter.PresentEventActor(receipt, command, out bool failed)) return Error.Unavailable;
        return failed ? Error.Failed : Error.Ok;
    }

    // --- IFieldEventHost implementation ---
    FieldInventory IFieldEventHost.Inventory => Inventory;
    PlayRecord IFieldEventHost.Record => Record;
    EventInterpreter IFieldEventHost.Events => _events;
    RoomMechanics IFieldEventHost.Mechanics => _mechanics;
    RoomCollision IFieldEventHost.Collision => _collision;
    bool IFieldEventHost.HudShown { get => HudShown; set => HudShown = value; }
    int IFieldEventHost.FlagValue(int flag) => FlagValue(flag);
    void IFieldEventHost.SetFlag(int flag, int value) => SetFlag(flag, value);
    int IFieldEventHost.EnteredMarker { set => EnteredMarker = value; }
    bool IFieldEventHost.Unmapped { set => _unmapped = value; }
    bool IFieldEventHost.GameEnded { set => GameEnded = value; }
    void IFieldEventHost.Complete(in PresentationReceipt receipt) => _events.Complete(receipt);
    void IFieldEventHost.WaitFor(in PresentationReceipt receipt, Func<bool> done) => _events.WaitFor(receipt, done);
    void IFieldEventHost.Vibrate(byte[]? envelope) { if (envelope == null) Vibration.Stop(2); else Vibration.Start(envelope, 2); }
    void IFieldEventHost.ShowHud(bool visible) => Battle?.ShowHud(visible);
    int IFieldEventHost.HostileCount() => Battle?.Combatants.Values.Count(c => c.Side == 4) ?? 0;
    void IFieldEventHost.SuspendEnemies(bool suspended) { if (Battle != null) foreach (var f in Battle.Combatants.Values) if (f != Battle.Ashley) f.Suspended = suspended; }
    void IFieldEventHost.AssignAbilities() => Battle?.Assign(Abilities, ChainButtons, DefenseButtons);
    void IFieldEventHost.ForgetEnemies(int zone, int map) => ForgetEnemies(zone, map);
    void IFieldEventHost.LoadOverlay(int overlay) { try { Field.LoadScreenPictures(_content.Overlay(overlay)); } catch (Exception e) when (e is System.IO.IOException or System.IO.InvalidDataException or KeyNotFoundException) { Fail(e.Message); } }
    bool IFieldEventHost.OpenResults(in PresentationReceipt receipt)
    {
        if (!OpenResults()) return false;
        int dim = 0;
        var id = receipt;
        _events.WaitFor(id, () =>
        {
            if (_results!.Showing)
            {
                _dim.Color = new Color(0, 0, 0, ResultsDim * Math.Min(1, ++dim / 8f));
                bool circle = _events.IsButtonPressed(EventButtons.Circle);
                _events.ClearButtons(EventButtons.Circle);
                if (_results.Step(circle)) return false;
                Gain(_results.Result);
            }
            if (_dim.Color.A > 0) { _dim.Color = _dim.Color with { A = Math.Max(0, _dim.Color.A - ResultsDim / 8) }; return false; }
            return true;
        });
        return true;
    }
    public Ending.VagrantEndingController? ActiveEnding { get; private set; }

    public static Ending.VagrantEndingController AttachEnding(
        Node parent, RetailContent content, bool keepScene,
        Func<ResultsPresenter, long>? score, int mapPercent, int titles,
        Func<JsonObject?>? clearSave, Action<int>? sound, Action? onExitToTitle)
    {
        var bg = new ColorRect { Name = "EndingBg", Color = Colors.Black, AnchorRight = 1, AnchorBottom = 1 };
        var screen = new Wol.Engine.Display.GodotPs1Screen { Name = "EndingScreen", PixelAspect = PixelAspect };
        var overlay = new Wol.Engine.Display.GodotScreenOverlay { Name = "EndingOverlay" };
        var music = new AudioStreamPlayer { Name = "EndingMusic", Stream = content.EndingMusic() };
        parent.AddChild(bg);
        parent.AddChild(screen);
        parent.AddChild(overlay);
        parent.AddChild(music);
        Ending.VagrantEndingController? controller = null;
        controller = new Ending.VagrantEndingController(
            screen, overlay, content.Field,
            startMusic: () => music.Play(),
            stopMusic: () => { if (GodotObject.IsInstanceValid(music)) { music.Stop(); music.Stream = null; } },
            musicPlaying: () => GodotObject.IsInstanceValid(music) && music.Playing,
            startPressed: () => Input.IsActionJustPressed("ps_start"),
            anyButtonJustPressed: () =>
            {
                foreach (var action in InputMap.GetActions())
                    if (action.ToString().StartsWith("ps_", StringComparison.Ordinal) && Input.IsActionJustPressed(action)) return true;
                return false;
            },
            score, mapPercent, titles, clearSave, sound,
            cleared =>
            {
                VagrantApp.PendingClearSave = cleared;
                if (controller != null && !controller.KeepScene) onExitToTitle?.Invoke();
            })
        { KeepScene = keepScene };
        return controller;
    }

    public override void _Process(double delta)
    {
        if (_driver != null && _driver.Failure.Length == 0) _driver.Advance(delta);
        ActiveEnding?.Process(delta);
    }

    void IFieldEventHost.RunEnding()
    {
        RecordClear();
        _driver.Stop();
        _driver.StopSounds(-1);
        ActiveEnding = AttachEnding(
            Screen, _content, KeepScene,
            screen => screen.Reckon(EnemyKills, WeaponAttacks, MaxChain, Clears, TimeTrials.Count, Clears > 0 ? BestClearMinutes : PlayFrames / 3600, StreakScore, OtherScore),
            MapPercent(), TitleCount,
            () => ClearedSave() is { } cs ? JsonNode.Parse(Json.Stringify(cs)) as JsonObject : null,
            MenuSound,
            () => _ = GetNode<SceneManager>("/root/SceneManager").ChangeScene(VagrantApp.TitleScene));
    }
    void IFieldEventHost.SetPlatformEnabled(int platform, bool on)
    {
        var platforms = Document.GetValueOrDefault("platforms", new GArray()).AsGodotArray();
        if (platform >= platforms.Count) return;
        int group = platforms[platform].AsGodotDictionary()["group"].AsInt32();
        if (on) _hiddenGroups.Remove(group); else _hiddenGroups.Add(group);
        if (platform < _mechanics.Platforms.Count) _mechanics.Platforms[platform].Off = !on;
    }
    void IFieldEventHost.SetRoomGroupHidden(int group, bool hidden) { if (hidden) _hiddenGroups.Add(group); else _hiddenGroups.Remove(group); }
    void IFieldEventHost.SwapRoomGroups(int first, int second)
    {
        bool fh = _hiddenGroups.Contains(first), sh = _hiddenGroups.Contains(second);
        if (sh) _hiddenGroups.Add(first); else _hiddenGroups.Remove(first);
        if (fh) _hiddenGroups.Add(second); else _hiddenGroups.Remove(second);
        var groups = Document.GetValueOrDefault("room_groups", new GArray()).AsGodotArray();
        if (first < groups.Count && second < groups.Count) (groups[first], groups[second]) = (groups[second], groups[first]);
        _roomGroups = null;
    }
    void IFieldEventHost.SetWeatherDrift(bool on) => _rain.Drifting = on;
    void IFieldEventHost.SetWeather(int type, int intensity, int direction, int strength, int frames) => _rain.Set(type, intensity, direction, strength, frames);
    void IFieldEventHost.PlayEventEffect(int effect, string actor) { if (_eventEffect is { Armed: true } r && _effects.Remove(r)) r.Dispose(); if (Actor(actor) is { } s) _eventEffect = PlayEffect(effect, s, s, fromOrigin: true); }
    void IFieldEventHost.StartEventEffectPart(int part) => _eventEffect?.StartPart(part);
    bool IFieldEventHost.AllEffectsIdle() => _effects.TrueForAll(e => e.Idle);
    void IFieldEventHost.StopAllEffects() { foreach (var e in _effects) if (e == _eventEffect && e.Armed) e.Clear(); else e.Dispose(); _effects.RemoveAll(e => e != _eventEffect || !e.Armed); if (_eventEffect is { Armed: false }) _eventEffect = null; }
    void IFieldEventHost.SetSkyVisible(bool visible) => _skyVisible = visible;
    void IFieldEventHost.SetSkyOffset(System.Numerics.Vector2 offset) => _skyOffset = new Vector2(offset.X, offset.Y);
    void IFieldEventHost.SetSkyParallax(System.Numerics.Vector2 parallax) => _skyParallax = new Vector2(parallax.X, parallax.Y);
    bool IFieldEventHost.SpawnActor(string actor, int character, int tileX, int tileZ, bool virtualActor) => Spawn(actor, character, tileX, tileZ, virtualActor) == Error.Ok;
    void IFieldEventHost.SetActorFlags(string selector, int flags, int weapon) { foreach (var a in Targets(selector)) { a.Flags = flags; a.Visible = (flags & 3) == 3; if (a.Player != null) a.Player.SpeedScale = (flags & 4) != 0 ? 1 : 0; a.ShadowShown = (flags & 0x40) != 0; if ((weapon & 2) == 0) a.WeaponOut = (weapon & 1) != 0; } Battle?.ShowWeapons(); }
    void IFieldEventHost.SetNonPlayerActorsShown(bool shown) { foreach (var a in Actors.Values) { if (a.Id == "slot:0" || a.Character == 0) continue; a.Flags = shown ? a.Flags | 1 : a.Flags & ~1; a.Visible = (a.Flags & 3) == 3; } }
    void IFieldEventHost.SetActorLook(string selector, int speed, System.Numerics.Vector3? point, string? target) { foreach (var l in Targets(selector)) { l.LookSpeed = speed; l.LookPoint = point is { } p ? ToGodot(p) : null; l.LookTarget = target is { } t ? Actor(t) : null; } }
    bool IFieldEventHost.DeleteActors(string selector) { foreach (var a in new List<EventActor>(Targets(selector))) { if (a.Id == "slot:1") continue; if (DeleteActor(a) != Error.Ok) return false; } return true; }
    void IFieldEventHost.AttachActor(string actor, string target, int bone) { if (Actor(actor) is not { } a) return; float f = a.Facing; a.Parent = Actor(target); a.Facing = f; a.ParentBone = bone; a.Position = Vector3.Zero; a.Angles = Vector3.Zero; }
    void IFieldEventHost.TintActor(string actor, System.Numerics.Vector3 color) { if (Actor(actor) is { } t) Tint(t, ToGodot(color)); }
    void IFieldEventHost.SetActorTrail(string actor, int part, bool on) => SetTrail(Actor(actor), part, 0, on);
    void IFieldEventHost.CollapseActors(string selector, bool animate) { foreach (var f in Targets(selector)) { if (f.Id == "slot:1") continue; FieldBattle.Combatant? c = null; Battle?.Combatants.TryGetValue(f.Id, out c); if (animate) f.Animate($"{c?.Set ?? "base"}_{FieldBattle.Death}", 6, once: true); if (c != null) c.Dead = true; } }
    (int X, int Z)? IFieldEventHost.ActorTile(string actor) => Actor(actor) is { } p ? ((int)Mathf.Floor(p.Position.X / 128), (int)Mathf.Floor(p.Position.Z / 128)) : null;
    (float Distance, float Facing)? IFieldEventHost.MeasureActors(string actor, string target) => Actor(actor) is { } from && Actor(target) is { } to ? (Mathf.Sqrt((from.Position.X - to.Position.X) * (from.Position.X - to.Position.X) + (from.Position.Z - to.Position.Z) * (from.Position.Z - to.Position.Z)), from.FacingToward(to.Position)) : null;
    void IFieldEventHost.SetActorWeaponModel(string selector, bool own, string asset) { foreach (var a in Targets(selector)) if (Battle != null && Battle.Combatants.TryGetValue(a.Id, out var h)) Arm(h, own ? h.OwnWeapon : asset); Battle?.ShowWeapons(); }
    void IFieldEventHost.FaceActorToActor(string actor, string target, float speed) { if (Actor(actor) is not { } t || Actor(target) is not { } f) return; var c = new Vector3(Mathf.Floor(f.Position.X / 128) * 128 + 64, 0, Mathf.Floor(f.Position.Z / 128) * 128 + 64); t.TurnTo(t.FacingToward(c), 0, speed); }
    void IFieldEventHost.MaterialiseActor(string actor, bool reappear) { if (Actor(actor) is { } m) Materialise(m, reappear); }
    void IFieldEventHost.RedrawPlayerWeapon(in PresentationReceipt receipt, bool drawn, int set) { if (Player is not { } a || Battle == null) { _events.Complete(receipt); return; } Battle.SetWeapon(a.Id, drawn ? 1 : 0); string bs = Battle.Ashley?.BattleSet ?? "battle"; if (set == 0 || !a.Animate($"{bs}_{FieldBattle.Draw + (set - 1) * 2 + (drawn ? 0 : 1)}", 10, once: true)) { _events.Complete(receipt); return; } _events.WaitFor(receipt, () => { if ((a.Waiting & EventActor.Animating) != 0) return false; a.Animate((drawn ? bs + "_" : "base_") + FieldPlayer.Idle, 6); return true; }); }
    void IFieldEventHost.WalkActorPath(string actor, int x, int z, bool snap) { if (Actor(actor) is not { } w) return; if (snap) w.Position = new Vector3(x, 0, z); else Battle?.ScriptedWalk(w.Id, x, z); }
    void IFieldEventHost.FaceActorToTile(string actor, int tileX, int tileZ, float speed) { if (Actor(actor) is not { } t) return; t.TurnTo(t.FacingToward(new Vector3(tileX * 128 + 64, 0, tileZ * 128 + 64)), 0, speed); }
    void IFieldEventHost.SetActorsWeaponMode(string selector, int mode) { foreach (var a in Targets(selector)) Battle?.SetWeapon(a.Id, mode); if (_control != null && Battle?.Ashley is { } w) _control.Set = Battle.Drawn ? w.BattleSet : "base"; }
    void IFieldEventHost.RestoreActor(string actor) { if (Actor(actor) is { } r && Battle != null && Battle.Combatants.TryGetValue(r.Id, out var h)) { h.Hp = h.MaxHp; h.Mp = h.MaxMp; } }
    void IFieldEventHost.SetActorsDefeated(string selector, bool defeated) { foreach (var f in Targets(selector)) if (Battle != null && Battle.Combatants.TryGetValue(f.Id, out var c)) c.Dead = defeated || c.Hp == 0; }
    bool IFieldEventHost.MusicPlaying => MusicPlaying;
    string IFieldEventHost.MusicAsset => _musicAsset;
    void IFieldEventHost.StartMusic(string asset, int volume, int? fadeInFrames) { _musicFade?.Kill(); if (fadeInFrames is int d) { PlayMusic(asset, 1 / 127f); _musicFade = CreateTween(); _musicFade.TweenMethod(Callable.From<float>(MusicLevel), 1 / 127f, volume / 127f, Math.Max(1, d) / 30.0); } else PlayMusic(asset, volume / 127f); }
    void IFieldEventHost.FadeMusicVolume(int volume, int frames) { _musicFade?.Kill(); float target = volume / 127f; _musicFade = CreateTween(); _musicFade.TweenMethod(Callable.From<float>(MusicLevel), _musicLevel, target, Math.Max(1, frames) / 30.0); if (target == 0) _musicFade.TweenCallback(Callable.From(_driver.Stop)); }
    void IFieldEventHost.StopMusic(string? asset, bool waitForFade, in PresentationReceipt receipt) { if (waitForFade) _events.WaitFor(receipt, () => { if (asset != _musicAsset || !MusicPlaying) return true; if (_musicFade != null && _musicFade.IsRunning()) return false; _driver.Stop(); return true; }); else if (asset == _musicAsset && MusicPlaying) { _musicFade?.Kill(); _driver.Stop(); } }
    void IFieldEventHost.HaltMusic() { _musicFade?.Kill(); _driver.Stop(); }
    void IFieldEventHost.SnapshotMusic() => _driver.Snapshot();
    int IFieldEventHost.MusicBar => _driver.MusicBar;
    void IFieldEventHost.PlaySound(string asset, int volume, int group) => PlaySound(asset, volume, group: group);
    void IFieldEventHost.StopAllSounds() { _driver.StopAllSounds(); _sounds.Clear(); }
    void IFieldEventHost.StopSoundGroup(int group, bool release) { if (release) _driver.ReleaseEventBank(); else _driver.StopSounds(group); foreach (var (n, k) in new Dictionary<string, string>(_sounds)) if (_content.Sound(k).Group == group || group == 4 && _content.Sound(k).Group == 3) _sounds.Remove(n); }
    void IFieldEventHost.StopResidentSound(int residentId) => _driver.StopSound("", null, residentId);
    void IFieldEventHost.StopSound(string sound) => StopSound(sound);
    void IFieldEventHost.SlideSoundGroup(int group, bool pan, int value, int frames) => _driver.SlideGroup(group, pan, value, frames);
    void IFieldEventHost.SlideSound(string sound, bool pan, int value, int frames) { if (!_sounds.TryGetValue(sound, out var p)) return; var (bn, b, id, _, _) = _content.Sound(p); _driver.SlideSound(bn, b, id, pan, value, frames); }
    void IFieldEventHost.SetReverb(int value) => _driver.Reverb(value);
    void IFieldEventHost.SetAmbientHeld(bool held) { if (held) { foreach (var (n, k) in _sounds) if (n.StartsWith("resident_", StringComparison.Ordinal)) _heldAmbience.Add(k); _driver.StopSounds(2); } else { foreach (var k in _heldAmbience) PlaySound(k, 127); _heldAmbience.Clear(); } }
    void IFieldEventHost.MixActorSounds(string selector, int mode, int pan, int volume, int frames) { foreach (var a in Targets(selector)) a.MixSounds(mode, pan, volume, frames, PlacedPan(a), 127); }
    void IFieldEventHost.PlayRandomActorSound(string selector, IReadOnlyList<int> sounds) { foreach (var a in Targets(selector)) { var c = new List<string>(); foreach (int n in sounds) { string k = $"c{a.Character:X2}_{n}_p128"; if (_content.HasSound(k)) c.Add(k); } if (c.Count > 0) PlayActorSound(a, c[Random.Shared.Next(c.Count)]); } }

    /// <summary>Resolves actor selectors and the room's live floor and animation bindings for a typed command.</summary>
    private Error PresentActor(PresentationReceipt receipt, ActorCommand command, bool placeOnFloor)
    {
        List<EventActor> targets = command is ActorSway ? new List<EventActor>(Targets(command.Actor))
            : Actor(command.Actor) is { } one ? [one] : [];
        if (targets.Count == 0 && command is ActorWait)
        {
            _events.Complete(receipt);
            return Error.Ok;
        }
        foreach (var actor in targets)
        {
            // The game's scripted routes wait on its AI record instead of the engine's route track.
            if (command is ActorWait wait && (wait.Activity & ActorActivity.Routing) != 0 && Battle?.Scripted(actor.Id) == true)
            {
                _events.WaitFor(receipt, () => Battle?.Scripted(actor.Id) != true);
                continue;
            }

            var resolved = command with { Actor = actor.Id };
            if (placeOnFloor)
            {
                resolved = resolved switch
                {
                    ActorWalkTo walk => walk with { Destination = Grounded(walk.Destination) },
                    ActorGlide glide => glide with { Destination = Grounded(glide.Destination) },
                    _ => resolved,
                };
            }
            if (resolved is ActorClip clip && !actor.HasClip(clip.Clip))
            {
                if (!clip.Clip.StartsWith("base_", StringComparison.Ordinal) || !actor.HasClip("base_0")) continue;
                resolved = clip with { Clip = "base_0" };
            }
            var error = Field.Present(receipt, resolved, _events.Complete);
            if (error != Error.Ok) return error;
        }
        return Error.Ok;

        System.Numerics.Vector3 Grounded(System.Numerics.Vector3 destination)
        {
            var retail = EventActor.RetailSpace.AffineInverse() * new Vector3(destination.X, destination.Y, destination.Z);
            var grounded = EventActor.RetailSpace * (retail with { Y = FloorHeight(retail) });
            return new System.Numerics.Vector3(grounded.X, grounded.Y, grounded.Z);
        }
    }

    /// <summary>
    /// Opens a retail speech balloon behind a box's text. Types 1 and 5 are the plain and round balloons (shapes 0
    /// and 2); type 7 names its shape. The text shows once the balloon has opened, after the retail open time.
    /// </summary>
    /// <summary>The running script's own balloon shapes (9 to 15), by number.</summary>
    private GDictionary _scriptBalloons = new();

    private (DialogueShape?, int) Balloon(DialogueBoxLayout geometry)
    {
        int flags = geometry.Flags;
        var balloonJson = _content.Field.Data("dialogue_balloons");
        try
        {
            if (_paper == null && balloonJson?["paper"]?.GetValue<string>() is { } paperName)
                _paper = _content.ScreenTexture(paperName);
        }
        catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException)
        {
            Fail(error.Message);
            return (null, 0);
        }
        if (_paper == null) return (null, 0);
        int type = flags & 15, number = type == 1 ? 0 : type == 5 ? 2 : (flags >> 8) & 15;
        var shapesJson = balloonJson?["shapes"] as System.Text.Json.Nodes.JsonArray;
        System.Text.Json.Nodes.JsonObject? shapeJson = shapesJson != null && number < shapesJson.Count
            ? shapesJson[number] as System.Text.Json.Nodes.JsonObject
            : _scriptBalloons.TryGetValue(number.ToString(), out var raw) && raw.VariantType == Variant.Type.Dictionary
                ? System.Text.Json.Nodes.JsonNode.Parse(Json.Stringify(raw)) as System.Text.Json.Nodes.JsonObject
                : null;
        var built = FieldGeometryHelpers.BuildBalloon(shapeJson, flags, geometry.Width, geometry.Height, geometry.OpenFrames);
        if (built == null) return (null, 0);
        var pts = new Vector2[built.Points.Length];
        for (int i = 0; i < pts.Length; i++) pts[i] = new Vector2(built.Points[i].X, built.Points[i].Y);
        return (new Wol.Engine.World.DialogueShape(pts, built.Faces, built.Edges, _paper, 64, Color.Color8(48, 48, 48), new Vector2(2, 2)), built.OpenFrames);
    }

    /// <summary>
    /// Stages the gameplay view around Ashley on the event camera and moves there: the look-at in a line and the eye
    /// round it, both eased in and out, at 40 units a frame of their combined travel.
    /// </summary>
    private void ReturnCamera(bool immediate = false)
    {
        if (Player is not { } ashley) return;
        Gameplay.Place(ToNumeric(ashley.Position));
        var look = ToGodot(Gameplay.LookAt);
        var eye = ToGodot(Gameplay.Eye);
        int frames = (int)(((eye - EventEye).Length() + (look - EventLookAt).Length()) / 40);
        Field.SetCameraAnchor("");
        // Before any event has placed the camera in this room it already stands where play puts it (the room's entry
        // script hands control back at once in retail), so there is nothing to ease back from.
        if (immediate || !_eventCamera)
        {
            Field.SetCameraPoint(Wol.Engine.World.CameraPart.Target, true, EventActor.RetailSpace * look);
            Field.SetCameraPoint(Wol.Engine.World.CameraPart.Eye, true, EventActor.RetailSpace * eye);
            Field.SnapCamera(Wol.Engine.World.CameraPart.Target, EventActor.RetailSpace * look);
            Field.SnapCamera(Wol.Engine.World.CameraPart.Eye, EventActor.RetailSpace * eye);
            return;
        }
        if (frames == 0) return;
        var inOut = Ease(2);
        Field.SetCameraPoint(Wol.Engine.World.CameraPart.Target, true, EventActor.RetailSpace * look);
        Field.SetCameraPoint(Wol.Engine.World.CameraPart.Eye, true, EventActor.RetailSpace * eye);
        Field.GuideCamera(Wol.Engine.World.CameraPart.Target, EventActor.RetailSpace * look, EventTicks(frames), inOut, new(), followsStaged: true);
        Field.GuideCamera(Wol.Engine.World.CameraPart.Eye, EventActor.RetailSpace * eye, EventTicks(frames), inOut,
            new Wol.Engine.World.CameraPath(Wol.Engine.World.CameraPathKind.Orbit, Heading: inOut, Distance: inOut, Height: inOut), followsStaged: true);
    }


    /// <summary>
    /// A palette transform in effect: every colour of the palettes is <c>scale * original + grey * grey(original) +
    /// <summary>The crate the attack sphere has chosen and how it is drawn.</summary>
    private string? _litCrate;
    private readonly PaletteState _crateLight = new() { Scale = 0, Grey = 1 };

    public void LightCrate(string? id, float pulse)
    {
        if (_litCrate != null && _litCrate != id) ShowPalette(_litCrate, _palettes.GetOrIdentity(_litCrate));
        _litCrate = id;
        if (id == null) return;
        _crateLight.Offset = new System.Numerics.Vector3(0, 0.17f, 0.13f) * pulse;
        ShowPalette(id, _crateLight);
    }

    private void TransformPalette(string target, int op, Vector3 delta, int fade) =>
        ShowPalette(target, _palettes.Transform(target, op, ToNumeric(delta), fade));

    private void StepPalettes() => _palettes.Step(ShowPalette);

    private void ShowPalette(string target, PaletteState palette)
    {
        if (Field == null) return;
        if (target == "sky") { Field.SetDomeTransform(new Wol.Engine.World.ColourTransform(palette.Scale, palette.Grey, ToGodot(palette.Offset), Vector3.Zero, false)); return; }
        var ids = new List<string>();
        foreach (var key in Field.Actors.Keys)
            if (target == "room" ? int.TryParse(key, out _) : key == target) ids.Add(key);
        Field.SetColourTransform(ids, new Wol.Engine.World.ColourTransform(palette.Scale, palette.Grey, ToGodot(palette.Offset), ToGodot(palette.Floor), palette.Add));
    }

    /// <summary>
    /// A shader standing in for one of the field's standard materials (see the engine's FieldScene: vertex colour as
    /// albedo, an optional texture cut out at half alpha or blended, unshaded or rough; and this view's sRGB vertex
    /// colours and near cut) with the palette transform applied to its texel; <paramref name="add"/> adds it to the
    /// screen whatever the material's blend.
    /// </summary>

    /// <summary>
    /// Plays one of an actor's own sounds: panned by where the actor stands on screen, at full volume whatever the
    /// distance, unless its mix holds a pan or volume (see <see cref="EventActor.MixSounds"/>); a silenced actor plays none.
    /// </summary>
    public void PlayActorSound(EventActor speaker, string sound)
    {
        if (!_content.HasSound(sound) || speaker.SoundMode == 2) return;
        PlaySound(sound, speaker.SoundVolume != 0 ? speaker.SoundVolume : 127, speaker.SoundPan != 0 ? speaker.SoundPan : PlacedPan(speaker));
    }

    /// <summary>The pan an actor's place on screen gives its sounds: 0 at the left edge to 255 at the right, centred when out of sight behind.</summary>
    private int PlacedPan(EventActor speaker) => PlacedPan(speaker.Node.GlobalPosition);

    private int PlacedPan(Vector3 place) => Placement(place).Pan;

    /// <summary>
    /// The pan and volume a place gives a sound (SLUS_010.40 0x800459AC on the GTE's projection of it, 0x80041814):
    /// pan 128 plus three tenths of its screen x from the middle, held within 96 either way; volume 127 less its
    /// depth over four, past 768 and held below 4096, over 32.
    /// </summary>
    private (int Pan, int Volume) Placement(Vector3 place)
    {
        if (Field?.Camera is not { } camera || !camera.IsInsideTree()) return (0x80, 127);
        bool staged = _eventCamera && !Controlled;
        float projection = staged ? EventProjection : Gameplay.Projection, far = staged ? _eventFar : 4096;
        var local = camera.GlobalTransform.AffineInverse() * place * Installation.MapConversion.UnitsPerMetre;
        var (screen, _) = EventActor.GteProjection(local, projection, projection / 2 * 4096 / far, 1);
        int depth = Math.Clamp((int)(-local.Z * 4096 / far), 0, 65535) >> 2;
        return (Math.Clamp(3 * (int)screen.X / 10, -96, 96) + 128, 127 - Math.Clamp(depth - 768, 0, 4095) / 32);
    }

    /// <summary>The resident sounds the menus play: the cursor's change, a choice made, leaving, a refusal and a file written.</summary>
    public const int MenuChange = 4, MenuSelect = 5, MenuLeave = 6, MenuInvalid = 7, MenuFileDone = 8;

    /// <summary>How many menu sounds have played, for the checks.</summary>
    public int MenuSounds { get; private set; }

    /// <summary>A menu's sound: resident sound <paramref name="id"/> on the voices 1 to 6 in turn, centred and at full volume, as the executable's 0x7E player plays it.</summary>
    public void MenuSound(int id)
    {
        MenuSounds++;
        PlaySound($"effect_{id}_p128", 127);
    }

    /// <summary>Plays an installed sound through the driver; a sound the installation could not place in a bank plays nothing.</summary>
    private void PlaySound(string sound, int volume, int pan = -1, int group = -1)
    {
        if (!_content.HasSound(sound)) return;
        try
        {
            var (bankName, bank, id, soundPan, soundGroup) = _content.Sound(sound);
            if (pan < 0) pan = soundPan;
            if (group < 0) group = soundGroup;
            if (bank == null) _driver.PlayResident(id, group, pan, volume);
            else _driver.PlaySound(bankName, bank, id, group, pan, volume);
            // A playing sound is addressed without its pan, as the retail volume command addresses it.
            string playing = sound[..sound.LastIndexOf("_p", StringComparison.Ordinal)];
            _sounds[playing] = sound;
        }
        catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException) { Fail(error.Message); }
    }

    /// <summary>Stops one playing sound by name (without its pan): a bank sound by its program, a resident one by its id.</summary>
    private void StopSound(string name)
    {
        if (!_sounds.Remove(name, out var key)) return;
        var (bankName, bank, id, _, _) = _content.Sound(key);
        _driver.StopSound(bankName, bank, id);
    }

    /// <summary>Starts an installed piece at a volume (0 to 1).</summary>
    private void PlayMusic(string asset, float level)
    {
        try
        {
            var (sequence, bank) = _content.Music(asset);
            _musicLevel = level;
            _driver.PlayMusic(sequence, bank, (int)Math.Round(level * 127));
            _musicAsset = asset;
        }
        catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException) { Fail(error.Message); }
    }

    private void MusicLevel(float level)
    {
        _musicLevel = level;
        _driver.Volume((int)Math.Round(level * 127));
    }

    /// <summary>The ambience a hold stopped, to start again when it is let go.</summary>
    private readonly List<string> _heldAmbience = new();

    private IEnumerable<EventActor> Targets(string reference)
    {
        if (reference == "all") return Actors.Values;
        // Retail's 0x2003 selector keeps only battle side 4, including neither Ashley nor allies
        // (0x800bb6c4..0x800bb740). Treating it as every actor freezes Ashley in the mine's earthquake.
        if (reference == "side:4")
            return System.Linq.Enumerable.Where(Actors.Values, actor => Battle != null && Battle.Combatants.TryGetValue(actor.Id, out var fighter) && fighter.Side == 4);
        return Actor(reference) is { } actor ? new[] { actor } : Array.Empty<EventActor>();
    }

    /// <summary>Removes a game actor and its battle references before the engine frees its scene nodes.</summary>
    private Error DeleteActor(EventActor actor)
    {
        RememberEnemies();
        Battle?.RemoveActor(actor.Id);
        _roomActorIndex.Remove(actor.Id);
        Actors.Remove(actor.Id);
        foreach (var other in Actors.Values)
            if (other.Parent == actor)
            {
                var (place, facing) = (other.Position, other.Facing);
                other.Parent = null;
                (other.Position, other.Facing) = (place, facing);
            }
        return Field.RemoveActor(actor.Id);
    }

    /// <summary>Retail 20: creates an actor from a character's rig. It stays hidden until a flags command shows it.</summary>
    private Error Spawn(string reference, int character, int tileX, int tileZ, bool virtualActor = false)
    {
        if (Actors.TryGetValue(reference, out var replaced))
        {
            var deleted = DeleteActor(replaced);
            if (deleted != Error.Ok) return deleted;
        }
        if (character == 0x7F || virtualActor)
        {
            // BATTLE.PRG 0x80077330 skips model and animation loading for template 0x7f.
            if (Field.Actors.ContainsKey(reference)) Field.RemoveActor(reference);
            var anchor = new Node3D { Name = "Interaction_" + reference.Replace(':', '_') };
            Field.Geometry.AddChild(anchor); Field.Actors[reference] = anchor;
            var target = new EventActor(reference, character, anchor) { Presentation = _portableField, Scene = Field, Flags = 1 };
            target.Position = new Vector3(tileX * 128 + 64, 0, tileZ * 128 + 64);
            target.Position = target.Position with { Y = FloorHeight(target.Position) };
            Actors[reference] = target;
            return Error.Ok;
        }
        string name = "character_" + character.ToString("X2");
        if (!_content.Has(name)) { MissingCharacters.Add(character); return Error.Ok; }
        Node3D rig;
        try
        {
            rig = _content.Rig(name);
        }
        catch (System.IO.InvalidDataException error)
        {
            Fail(error.Message);
            return Error.FileCorrupt;
        }
        // Creating a slot again replaces the actor that held it.
        if (Field.Actors.ContainsKey(reference)) Field.RemoveActor(reference);
        var node = new Node3D { Name = "Actor_" + reference.Replace(':', '_') };
        Field.Geometry.AddChild(node);
        Field.Actors[reference] = node;
        var result = Field.PrepareRigBank(reference, "base", rig);
        if (result != Error.Ok) return result;
        result = Field.ActivateRig(Field.RigBanks[(reference, "base")]);
        if (result != Error.Ok) return result;
        var actor = new EventActor(reference, character, node) { LoadSet = AddAnimationSet, Presentation = _portableField, Scene = Field };
        var charDef = CharacterDef(character);
        int head = charDef?["head_bone"]?.GetValue<int>() ?? -1;
        CharacterQuality.Apply(node, head);
        actor.ShadowRadius = charDef?["shadow"]?.GetValue<int>() ?? 0;
        actor.RoomLit = charDef?["room_lit"]?.GetValue<bool>() ?? true;
        if (actor.ShadowRadius > 0) Field.PrepareActorShadow(reference);
        // Its head can turn: a modifier on its rig after the animation.
        if (actor.SkeletonBone(head) is >= 0 and var headIndex) { actor.Head = new BoneYawModifier { Bone = headIndex }; actor.Skeleton!.AddChild(actor.Head); }
        actor.Position = new Vector3(tileX * 128 + 64, 0, tileZ * 128 + 64);
        actor.Position = actor.Position with { Y = FloorHeight(actor.Position) };
        Tint(actor, Vector3.Zero);
        Actors[reference] = actor;
        // A new actor stands in its base idle (animation 1) until the script animates it.
        // A prop, with no animations of its own, holds the pose its model was converted with.
        if (!actor.Animate("base_" + FieldPlayer.Idle, 0)) actor.Animate("rest", 0);
        actor.Apply();
        return Error.Ok;
    }

    /// <summary>
    /// Adds an animation set's clips (decoded for the actor's character) to its rig, as the game loads the set. The
    /// imported rig names its skeleton as it pleases, so the clips' tracks are pointed at the rig's own skeleton.
    /// </summary>
    private void AddAnimationSet(EventActor actor, string set)
    {
        if (actor.Player == null || actor.Skeleton == null) return;
        // The set's clip scripts join the character's.
        // The new set's clip scripts are now in the character's definition.
        try
        {
            Wol.Engine.RiggedModel3D.InstallClips(actor.Player, actor.Skeleton,
                _content.Field.AnimationSet(actor.Character, set));
        }
        catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException) { Fail(error.Message); }
    }

    /// <summary>Each room character's index in the room's records, by actor reference.</summary>
    private readonly Dictionary<string, int> _roomActorIndex = new();
    public IReadOnlyDictionary<string, int> RoomActorIndices => _roomActorIndex;

    private void RememberEnemies()
    {
        if (_session.FindRoomEnemyMemory(Zone, Map) is not { } states || Battle == null) return;
        foreach (var (reference, index) in _roomActorIndex)
            if (Battle.Combatants.TryGetValue(reference, out var c) && c.Hostile && (states.Count < 8 || states.ContainsKey(index)))
            {
                var limbs = new int[c.Limbs.Count];
                for (int i = 0; i < limbs.Length; i++) limbs[i] = c.Limbs[i].Hp;
                states[index] = new FieldSession.RememberedEnemy(c.Hp, c.Mp, limbs, ToNumeric(c.Actor.Position), c.Actor.Facing, c.Dead, Battle.Bearing(c));
            }
    }

    /// <summary>Opcode 53: a room's characters are forgotten, so they come back whole.</summary>
    private void ForgetEnemies(int zone, int map) => _session.ForgetRoomEnemyMemory(zone, map);

    /// <summary>
    /// Places the characters the room itself holds, as it loads and before its event runs. A character stays out
    /// while its record hides it or a test fails: story-stage flags 1 and 2, flag 0x82, or a flag against a value.
    /// Tests on the player's hit points pass until the game keeps them.
    /// </summary>
    private Error SpawnRoomActors()
    {
        _roomActorIndex.Clear();
        var remembered = _session.EnterRoomEnemyMemory(Zone, Map);
        if (RoomDocument?["room_actors"] is not JsonArray records) return Error.Ok;
        // BATTLE.PRG 0x8008911c first reserves every slot a record names, whether or not its character comes.
        var reserved = new HashSet<int>();
        foreach (var node in records) if (node is JsonObject r && (r["slot"]?.GetValue<int>() ?? 0) is var named and not 0) reserved.Add(named);
        for (int index = 0; index < records.Count; index++)
        {
            if (records[index] is not JsonObject entry || (entry["hidden"]?.GetValue<bool>() ?? false)) continue;
            remembered.TryGetValue(index, out var state);
            if (state?.Dead == true) continue;
            if (!FieldSession.ShouldSpawnRoomActor(
                entry["scene_test"]?.GetValue<int>() ?? 0, entry["flag_test"]?.GetValue<int>() ?? 0, entry["flag_value"]?.GetValue<int>() ?? 0,
                entry["stat_test"]?.GetValue<int>() ?? 0, entry["stat_value"]?.GetValue<int>() ?? 0, Flags)) continue;
            int slot = FieldSession.AllocateRoomActorSlot(entry["slot"]?.GetValue<int>() ?? 0, reserved, Actors.ContainsKey);
            if (slot >= 10) break;
            string reference = "slot:" + slot;
            bool virtualActor = entry["virtual"]?.GetValue<bool>() ?? false;
            var spawnTile = entry["tile"] as JsonArray;
            var result = Spawn(reference, entry["character"]?.GetValue<int>() ?? 0, spawnTile?[0]?.GetValue<int>() ?? 0, spawnTile?[1]?.GetValue<int>() ?? 0, virtualActor);
            if (result != Error.Ok) return result;
            if (!Actors.TryGetValue(reference, out var actor)) continue;
            actor.Facing = entry["facing"]?.GetValue<float>() ?? 0f;
            if (virtualActor) continue;
            actor.Flags = 0x47;
            actor.Visible = true;
            int stance = entry["stance"]?.GetValue<int>() ?? 0;
            bool hostile = stance == 2;
            var stats = entry["stats"] as JsonObject ?? new JsonObject();
            var combatant = Battle!.Enlist(actor, stats, hostile, entry["marked"]?.GetValue<bool>() ?? false, hostile, LimbBones(actor.Character), LimbParts(actor.Character), stance);
            combatant.Drops = stats["drops"] as JsonObject;
            combatant.DropItems = entry["items"] as JsonArray;
            _roomActorIndex[reference] = index;
            if (state != null)
            {
                combatant.Hp = Math.Min(state.Hp, combatant.MaxHp);
                combatant.Mp = Math.Min(state.Mp, combatant.MaxMp);
                for (int i = 0; i < state.Limbs.Length && i < combatant.Limbs.Count; i++) combatant.Limbs[i].Hp = state.Limbs[i];
                actor.Position = ToGodot(state.Position);
                actor.Facing = state.Facing;
            }
            Battle.Restore(combatant, state?.Standing ?? -1);
            combatant.OwnWeapon = (stats["weapon"] as JsonObject)?["asset"]?.GetValue<string>() ?? "";
            Arm(combatant, combatant.OwnWeapon);
            Arm(combatant, (stats["shield"] as JsonObject)?["asset"]?.GetValue<string>() ?? "", shield: true);
            actor.Animate($"{combatant.Set}_{FieldPlayer.Idle}", 0);
            actor.Apply();
        }
        return Error.Ok;
    }

    private int[] LimbParts(int character) =>
        Wol.Games.Vagrant.Battle.BattleNavGrid.ReadIntArray(_content.Field.Character($"character_{character:X2}")?.Definition["limb_parts"] as JsonArray);

    private int[] LimbBones(int character) =>
        Wol.Games.Vagrant.Battle.BattleNavGrid.ReadIntArray(_content.Field.Character($"character_{character:X2}")?.Definition["limb_bones"] as JsonArray);

    /// <summary>
    /// Puts a fighter's weapon model in its hand: on the bone its rig marks as the weapon mount, in the rig's retail
    /// space (the weapon's own conversion space is undone there). It shows only while drawn.
    /// </summary>
    private readonly Dictionary<string, (Node3D? Weapon, Node3D? Shield)> _armedModels = new(StringComparer.Ordinal);
    private GodotScreenOverlay? _battleHudOverlay;
    private Label? _battleStatusLabel;
    internal void AttachBattleHud(GodotScreenOverlay? overlay, Label status)
    {
        _battleHudOverlay = overlay;
        _battleStatusLabel = status;
    }

    private void Arm(FieldBattle.Combatant combatant, string asset, bool shield = false)
    {
        _armedModels.TryGetValue(combatant.Actor.Id, out var armed);
        var held = shield ? armed.Shield : armed.Weapon;
        held?.GetParent()?.QueueFree();
        armed = shield ? (armed.Weapon, null) : (null, armed.Shield);
        _armedModels[combatant.Actor.Id] = armed;
        if (asset.Length == 0 || combatant.Actor.Skeleton is not { } skeleton) return;
        int bone = CharacterDef(combatant.Actor.Character)?[shield ? "shield_bone" : "weapon_bone"]?.GetValue<int>() ?? -1;
        int index = combatant.Actor.SkeletonBone(bone);
        if (index < 0) return;
        Node3D model;
        try
        {
            model = _content.Rig(asset);
        }
        catch (System.IO.InvalidDataException error)
        {
            Fail(error.Message);
            return;
        }
        var mount = new BoneAttachment3D { Name = shield ? "Shield" : "Weapon", BoneName = skeleton.GetBoneName(index) };
        skeleton.AddChild(mount);
        model.Transform = new Transform3D(new Basis(Vector3.Right, Mathf.Pi).Scaled(Vector3.One / Installation.MapConversion.UnitsPerMetre), Vector3.Zero).AffineInverse();
        mount.AddChild(model);
        model.Visible = combatant.Drawn;
        _armedModels[combatant.Actor.Id] = shield ? (armed.Weapon, model) : (model, armed.Shield);
    }

    // --- IFieldBattleHost<EventActor> implementation ---
    FieldContent IFieldBattleHost<EventActor>.Content => _content.Field;
    IPortableFieldPresentation? IFieldBattleHost<EventActor>.Presentation => _portableField;
    uint IFieldBattleHost<EventActor>.Options => Options;
    int IFieldBattleHost<EventActor>.ActClock { get => ActClock; set => ActClock = value; }
    int IFieldBattleHost<EventActor>.BattleClock { get => BattleClock; set => BattleClock = value; }
    int IFieldBattleHost<EventActor>.Mending { get => Mending; set => Mending = value; }
    long IFieldBattleHost<EventActor>.TileAttributes(int x, int z) => TileAttributes(x, z);
    short IFieldBattleHost<EventActor>.TileFloor(int x, int z) => TileFloor(x, z);
    string IFieldBattleHost<EventActor>.RetailMessage(int index) => RetailMessage(index);
    float IFieldBattleHost<EventActor>.ViewportHeight => GetViewport().GetVisibleRect().Size.Y;
    float IFieldBattleHost<EventActor>.VisibleLines => VisibleLines;
    int IFieldBattleHost<EventActor>.AnnounceFrames => AnnounceFrames;
    System.Numerics.Matrix4x4 IFieldBattleHost<EventActor>.RetailSpaceMatrix
    {
        get
        {
            var s = EventActor.RetailSpace;
            return new(s.Basis.X.X, s.Basis.X.Y, s.Basis.X.Z, 0f, s.Basis.Y.X, s.Basis.Y.Y, s.Basis.Y.Z, 0f, s.Basis.Z.X, s.Basis.Z.Y, s.Basis.Z.Z, 0f, s.Origin.X, s.Origin.Y, s.Origin.Z, 1f);
        }
    }
    GameplayCamera IFieldBattleHost<EventActor>.Gameplay => Gameplay;
    int[] IFieldBattleHost<EventActor>.SwingSounds => _content.SwingSounds;
    IEnumerable<(string Id, int X, int Z, float Bottom)> IFieldBattleHost<EventActor>.Crates
    {
        get { foreach (var c in Crates) yield return (c.Id, c.X, c.Z, c.Bottom); }
    }
    IEnumerable<System.Numerics.Vector3> IFieldBattleHost<EventActor>.PlatformPoints
    {
        get { foreach (var p in PlatformPoints()) yield return ToNumeric(p); }
    }
    (System.Numerics.Vector3 Now, System.Numerics.Vector3 Bound, int Waited, bool Off)? IFieldBattleHost<EventActor>.PlatformState(int index) =>
        PlatformState(index) is { } p ? (ToNumeric(p.Now), ToNumeric(p.Bound), p.Waited, p.Off) : null;
    int IFieldBattleHost<EventActor>.PlatformUnder(System.Numerics.Vector3 pos) => PlatformUnder(ToGodot(pos));
    bool IFieldBattleHost<EventActor>.Solid(System.Numerics.Vector3 pos) => Solid(ToGodot(pos));
    bool IFieldBattleHost<EventActor>.HasAsset(string name) => _content.Has(name);
    void IFieldBattleHost<EventActor>.SetWeaponVisible(string actorId, bool weaponVisible, bool shieldVisible)
    {
        if (!_armedModels.TryGetValue(actorId, out var armed)) return;
        if (armed.Weapon != null && GodotObject.IsInstanceValid(armed.Weapon)) armed.Weapon.Visible = weaponVisible;
        if (armed.Shield != null && GodotObject.IsInstanceValid(armed.Shield)) armed.Shield.Visible = shieldVisible;
    }
    void IFieldBattleHost<EventActor>.ClearArmedModels(string actorId) => _armedModels.Remove(actorId);
    void IFieldBattleHost<EventActor>.SetStatusText(string text, bool visible)
    {
        if (_battleStatusLabel != null && GodotObject.IsInstanceValid(_battleStatusLabel))
        {
            _battleStatusLabel.Text = text;
            _battleStatusLabel.Visible = visible;
        }
    }
    void IFieldBattleHost<EventActor>.SetHudOverlayVisible(bool visible)
    {
        if (_battleHudOverlay != null && GodotObject.IsInstanceValid(_battleHudOverlay))
            _battleHudOverlay.Visible = visible;
    }
    void IFieldBattleHost<EventActor>.SetActorsFrozen(bool frozen) => FreezeActors(frozen);
    void IFieldBattleHost<EventActor>.GlowAshley(float amount)
    {
        if (Battle?.Ashley is { } ashley) Glow(ashley.Actor, amount, AshleyGlow);
    }
    void IFieldBattleHost<EventActor>.Grow(int stat, int by, bool fill) => Grow(stat, by, fill);
    FieldEffect? IFieldBattleHost<EventActor>.PlayEffect(int id, EventActor caster, EventActor? target) => PlayEffect(id, caster, target);
    public bool HasShieldModel(string actorId) => _armedModels.TryGetValue(actorId, out var armed) && armed.Shield != null;
    FieldEffect? IFieldBattleHost<EventActor>.PlayResident(int id, EventActor caster, EventActor? target, int bone, int mode) => PlayResident(id, caster, target ?? caster, bone, mode);
    EventActor? IFieldBattleHost<EventActor>.CreateCrateActor(string id) =>
        Field != null && Field.Actors.TryGetValue(id, out var node) ? new EventActor(id, -1, node) : null;
    void IFieldBattleHost<EventActor>.OnBattleClear()
    {
        if (_battleStatusLabel != null && GodotObject.IsInstanceValid(_battleStatusLabel)) _battleStatusLabel.QueueFree();
        _battleStatusLabel = null;
        if (_battleHudOverlay != null && GodotObject.IsInstanceValid(_battleHudOverlay)) _battleHudOverlay.QueueFree();
        _battleHudOverlay = null;
        _armedModels.Clear();
    }

    /// <summary>What felled enemies dropped, to be offered in the gadget bag once Ashley is free to act.</summary>
    private readonly List<JsonObject> _dropped = new();

    /// <summary>How many times the gadget bag has been opened on dropped loot, for tests.</summary>
    public int DropsOffered { get; private set; }

    private void DropLoot(FieldBattle.Combatant felled)
    {
        if (felled.Drops == null) return;
        var drops = felled.Drops;
        var dropItems = felled.DropItems;
        if (FieldInventory.RollDrop(drops, dropItems, n => Random.Shared.Next(n)) is { } loot) _dropped.Add(loot);
    }

    private void OfferDrops()
    {
        if (_dropped.Count == 0 || _menu.Open || Battle == null || Battle.Busy) return;
        var offer = FieldInventory.CollectDrops(_dropped);
        DropsOffered++;
        FreezeActors(true);
        OpenChestMenu(GodotJson(offer));
    }

    /// <summary>Frames each dead enemy has spent fading, by actor.</summary>
    private readonly Dictionary<EventActor, (int Frames, Vector3 Light)> _fading = new();

    /// <summary>
    /// A felled enemy fades once its death animation has played to its end (its script's operation 58, BATTLE.PRG
    /// 0x800AB9A4 states 2 and 3): its palette's red and green drain by 2 of 31 a frame (0x800AC168 mode 0), leaving it
    /// blue, then all three by 4 a frame (mode 1) to black, which it is drawn in semi-transparently and so not seen; then
    /// it is gone. One whose room record marks it (byte 0x24) keeps its body, as the opening's soldiers do.
    /// </summary>
    private void FadeTheDead()
    {
        if (Battle == null) return;
        foreach (var fighter in Battle.Combatants.Values)
        {
            var actor = fighter.Actor;
            if (!fighter.Dead || fighter.Marked || fighter == Battle.Ashley || !actor.Visible) continue;
            if (!_fading.TryGetValue(actor, out var fade))
            {
                if (actor.Player is { } player && player.IsPlaying()) continue;
                fade = (0, actor.Tinted ? actor.Light : FloorLight(actor));
            }
            int frames = fade.Frames + 1;
            _fading[actor] = (frames, fade.Light);
            var (lit, done) = PaletteTransforms.StepDeathFade(new System.Numerics.Vector3(fade.Light.X, fade.Light.Y, fade.Light.Z), frames);
            actor.Tinted = true;
            Light(actor, new Vector3(lit.X, lit.Y, lit.Z));
            if (done)
            {
                actor.Visible = false;
                actor.Flags &= ~1;
                actor.Apply();
            }
        }
    }

    /// <summary>
    /// Starts an actor reappearing (drawing mode 9) or vanishing (6), as retail 71 and a hopper's hop (0x800a29e8,
    /// 0x800a2ab0) set its drawing mode (<see cref="StepMaterialising"/>).
    /// </summary>
    public void Materialise(EventActor actor, bool appear)
    {
        if (appear) actor.Visible = true;
        var was = _materialising.TryGetValue(actor, out var running) ? running : (Mode: 0, Frames: 0, Tinted: actor.Tinted, Light: actor.Light);
        _materialising[actor] = (appear ? 9 : 6, 0, was.Tinted, was.Light);
    }

    /// <summary>Whether an actor is still vanishing or reappearing.</summary>
    public bool Materialising(EventActor actor) => _materialising.ContainsKey(actor);

    /// <summary>Actors materialising (71), by actor: the drawing mode, frames in it, and the light they had before.</summary>
    private readonly Dictionary<EventActor, (int Mode, int Frames, bool Tinted, Vector3 Light)> _materialising = new();

    /// <summary>
    /// Retail 71 sets an actor's drawing mode (+8 bits 8 to 11, BATTLE.PRG 0x800AC37C), which its update steps each frame
    /// through its palette (0x800AB9A4 with 0x800AC168), going on to the next mode when a pass leaves the palette as it
    /// was. Reappearing (2) is mode 9, the palette all white and the actor's colour (+0x54) at 255, then 10, each colour
    /// down by 2 of 31 a frame to its own and the colour back to its light by 8 a frame, then 11, which ends it. Vanishing
    /// (1) is mode 6, red up by 1 and green and blue by 2 a frame for 15 frames, then 7, all three down by 4 a frame to
    /// black, added to the screen (the actor renderer, 0x800B3680, draws modes 7 and 8 semi-transparently, 0x800B516C
    /// adding), so it fades out; then 8, where it stays unseen. Byte +0x6F2, which these modes raise to 64 and lower, is
    /// not followed.
    /// </summary>
    private void StepMaterialising()
    {
        foreach (var actor in new List<EventActor>(_materialising.Keys))
        {
            var state = _materialising[actor];
            if (!actor.Node.IsInsideTree()) { _materialising.Remove(actor); continue; }
            var palette = _palettes.GetOrCreate(actor.Id);
            var light = state.Tinted ? state.Light : actor.Parent != null ? actor.Parent.Light : FloorLight(actor);
            var step = PaletteTransforms.StepMaterialise(palette, state.Mode, state.Frames, new System.Numerics.Vector3(light.X, light.Y, light.Z));
            if (step.SetTinted) actor.Tinted = true;
            if (step.Done)
            {
                if (step.HideActor) actor.Visible = false;
                ShowPalette(actor.Id, palette);
                _palettes.Remove(actor.Id);
                actor.Tinted = state.Tinted;
                Light(actor, light);
                _materialising.Remove(actor);
                continue;
            }
            if (step.Light is { } lit) Light(actor, new Vector3(lit.X, lit.Y, lit.Z));
            _materialising[actor] = (step.Mode, step.Frames, state.Tinted, state.Light);
        }
    }

    /// <summary>
    /// Retail 31: an actor's light colour, with 128 as neutral. Zero returns the actor to the room's light, which
    /// follows it from tile to tile.
    /// </summary>
    private static void Tint(EventActor actor, Vector3 color)
    {
        actor.Tinted = color != Vector3.Zero;
        if (actor.Tinted) Light(actor, color);
    }

    /// <summary>Ashley's glow at full strength as the attack sphere opens, as channel scales: cyan (from retail footage).</summary>
    public static readonly Vector3 AshleyGlow = new(0.3f, 1.3f, 2.0f);

    /// <summary>A glow over a character as the attack sphere opens, <paramref name="amount"/> from 0 (none) to 1, toward <paramref name="tint"/>.</summary>
    public void Glow(EventActor actor, float amount, Vector3 tint)
    {
        amount = Math.Clamp(amount, 0, 1);
        if (actor.Glow == amount && actor.GlowTint == tint) return;
        actor.Glow = amount;
        actor.GlowTint = tint;
        var light = actor.Light;
        actor.Light = -Vector3.One;
        Light(actor, light.X < 0 ? new Vector3(128, 128, 128) : light);
    }

    private static void Light(EventActor actor, Vector3 color)
    {
        if (actor.Light == color) return;
        actor.Light = color;
        // A glow scales the light's channels toward its tint (the characters are drawn unshaded).
        var tint = Vector3.One.Lerp(actor.GlowTint, actor.Glow);
        actor.Scene?.SetActorLight(actor.Id, new Color(color.X / 128f * tint.X, color.Y / 128f * tint.Y, color.Z / 128f * tint.Z));
    }

    /// <summary>
    /// The disc of a character's shadow (BATTLE.PRG 0x800B4B14's tables at 0x800E9A68 and 0x800E9AD4): its centre, a
    /// ring at 50 and one at 100 in eight directions, the centre at full strength, the inner ring at half and the outer
    /// at none, so it fades out to its edge: as the engine's shadow picture, 200 units across.
    /// </summary>
    private static readonly ImageTexture ShadowDisc = BuildShadowDisc();

    private static ImageTexture BuildShadowDisc() =>
        ImageTexture.CreateFromImage(PixelArtScaler.FromRaster(FieldGeometryHelpers.BuildShadowDiscRaster()));

    private void PlaceShadow(EventActor actor)
    {
        if (actor.ShadowRadius <= 0) return;
        if (!actor.Visible || !actor.ShadowShown || actor.Parent != null)
        {
            Field.PlaceActorShadow(actor.Id, Transform3D.Identity, 0, false);
            return;
        }
        var at = actor.Position;
        var (scale, slopeX, slopeZ, floorY, alpha) = FieldGeometryHelpers.ComputeShadow(
            ToNumeric(at), actor.ShadowRadius, ToNumeric(actor.Light), p => FloorHeight(ToGodot(p)));
        var basis = new Basis(new Vector3(scale, slopeX * scale, 0), new Vector3(0, scale, 0), new Vector3(0, slopeZ * scale, scale));
        Field.PlaceActorShadow(actor.Id, EventActor.RetailSpace * new Transform3D(basis, new Vector3(at.X, floorY, at.Z)), alpha);
    }

    /// <summary>The room's floor height (retail y) under a map position, from the collision map's 32-unit sub-cells.</summary>
    public float FloorHeight(Vector3 position) =>
        _collision.FloorHeight(ToNumeric(position), _mechanics.PlatformTop, _crates.CrateTop);

    private void ReadGroupScripts() => _mechanics.LoadGroupScriptsFromJson(
        RoomDocument?["group_scripts"] as JsonArray,
        group => Field != null && Field.Actors.TryGetValue(group.ToString(), out var node)
            ? ((Vector3I)(EventActor.RetailSpace.AffineInverse() * node.Position * 16).Round() is var p ? new IntVector3(p.X, p.Y, p.Z) : null)
            : null);

    private void StepGroupScripts()
    {
        _mechanics.StepGroupScripts(
            (x, y, z) => (int)FloorHeight(new Vector3(x, y, z)),
            (group, hidden) => { if (hidden) _hiddenGroups.Add(group); else _hiddenGroups.Remove(group); },
            sound => PlaySound($"room{Zone:d3}{Map:d2}_{sound}_p128", 127),
            sound => StopSound($"room{Zone:d3}{Map:d2}_{sound}"),
            (group, position, rotation) =>
            {
                string key = group.ToString();
                if (Field == null || !Field.Actors.ContainsKey(key)) return;
                float unit = Mathf.Tau / 4096f;
                Field.SetActorPosition(key, EventActor.RetailSpace * ToGodot(position));
                Field.RotateActor(key, Vector3.Axis.X, rotation.X * unit, false);
                Field.RotateActor(key, Vector3.Axis.Y, -rotation.Y * unit, false);
                Field.RotateActor(key, Vector3.Axis.Z, -rotation.Z * unit, false);
            });
    }

    private void ReadSwings() =>
        _mechanics.LoadSwingsFromJson(RoomDocument?["swings"] as JsonArray, RoomDocument?["chests"] as JsonArray, FlagValue);

    private void StepSwings() =>
        _mechanics.StepSwings(group => Field != null && Field.Actors.ContainsKey(group.ToString()), Pose);

    private void Pose(RoomSwing swing)
    {
        if (Field == null || !Field.Actors.ContainsKey(swing.Group.ToString())) return;
        float angle = swing.Angle * Mathf.Tau / 4096f;
        var axis = swing.Axis == "y" ? Vector3.Axis.Y : swing.Axis == "x" ? Vector3.Axis.X : Vector3.Axis.Z;
        Field.RotateActor(swing.Group.ToString(), axis, axis == Vector3.Axis.X ? angle : -angle, false);
    }

    /// <summary>Swings the lid open, then (once it is still, as retail shows the bag or the container's question only then) does <paramref name="then"/>; Ashley stands meanwhile.</summary>
    private void AfterLid(GDictionary chest, Action then, GDictionary? paired = null)
    {
        _control?.Halt();
        OpenLid(chest, false);
        if (paired != null) OpenLid(paired, false);
        _afterLid = (chest.GetValueOrDefault("object", -1).AsInt32(), paired?.GetValueOrDefault("object", -1).AsInt32() ?? -1, then);
    }

    private (int Lid, int Other, Action Then)? _afterLid;

    /// <summary>Whether a lid is still swinging open before its chest's bag or container shows.</summary>
    public bool LidOpening => _afterLid != null;

    private void StepAfterLid()
    {
        if (_afterLid is not { } pending) return;
        if (_mechanics.IsAnimationRunning(pending.Lid, pending.Other)) return;
        _afterLid = null;
        pending.Then();
    }

    private void OpenLid(GDictionary chest, bool snap) =>
        _mechanics.OpenLid(chest.GetValueOrDefault("object", -1).AsInt32(), snap);

    /// <summary>Set when the room's event keeps it off the map (retail b7 0x11).</summary>
    private bool _unmapped;

    private void ReadPlatforms() =>
        _mechanics.LoadPlatformsFromJson(RoomDocument?["platforms"] as JsonArray, _arrival.Level);

    public (int Width, int Depth) Tiles => (_collision.TileColumns, _collision.TileRows);
    public int PlatformCount => _mechanics.Platforms.Count;

    public (Vector3 Now, Vector3 Bound, int Waited, bool Off)? PlatformState(int index) =>
        _mechanics.PlatformState(index) is { } state ? (ToGodot(state.Now), ToGodot(state.Bound), state.Waited, state.Off) : null;

    public int PlatformUnder(Vector3 position) => _mechanics.PlatformUnder(ToNumeric(position));

    public List<Vector3> PlatformPoints() => _mechanics.PlatformPoints().ConvertAll(ToGodot);

    private void StepPlatforms()
    {
        var ashley = Player;
        _mechanics.StepPlatforms(ashley, index =>
        {
            var riders = new List<IFieldActorBody>();
            if (Battle != null)
                foreach (var fighter in Battle.Combatants.Values)
                    if (fighter.Actor != ashley && !fighter.Dead && PlatformUnder(fighter.Actor.Position) == index) riders.Add(fighter.Actor);
            return riders;
        }, (group, position) => Field?.SetActorPosition(group.ToString(), EventActor.RetailSpace * ToGodot(position)));
    }

    public void BreakCrate(string id)
    {
        if (_crates.Break(id) is not { } crate || !_crateNodes.TryGetValue(id, out var entry)) return;
        _crateNodes[id] = (entry.Node, entry.Node.Position);
        PlaySound("effect_50_p128", 127, PlacedPan(entry.Node.GlobalPosition));
    }

    /// <summary>Steps the crates repelling, collapsing and falling.</summary>
    private void StepCollapses()
    {
        _crates.Step(
            _content.Field.CrateRepulsionSteps(),
            _content.Field.CrateCollapseSteps(),
            (crate, finished) =>
            {
                if (!_crateNodes.TryGetValue(crate.Id, out var entry)) return;
                ShowCrate(crate);
                if (finished) entry.Node.Basis = Basis.Identity;
                else
                {
                    var flip = new Basis(Vector3.Right, new Vector3(0, -1, 0), new Vector3(0, 0, -1));
                    entry.Node.Basis = flip * (new Basis(Vector3.Up, crate.Twist.Y) * new Basis(Vector3.Right, crate.Twist.X)
                        * new Basis(Vector3.Back, crate.Twist.Z)) * flip;
                }
            },
            (crate, down, scale) =>
            {
                if (!_crateNodes.TryGetValue(crate.Id, out var entry)) return;
                entry.Node.Position = entry.RestPosition + EventActor.RetailSpace.Basis * new Vector3(0, down, 0);
                entry.Node.Scale = ToGodot(scale);
            },
            crate => { if (_crateNodes.TryGetValue(crate.Id, out var entry)) entry.Node.Visible = false; },
            ShowCrate,
            (crate, sound) =>
            {
                if (_crateNodes.TryGetValue(crate.Id, out var entry))
                    PlaySound($"effect_{sound}_p128", 127, PlacedPan(entry.Node.GlobalPosition));
            });
    }

    public IEnumerable<(string Id, int Kind, int X, int Z, float Bottom, int Orientation)> Crates => _crates.Standing;
    public bool Carrying => _crates.Carrying;
    public IEnumerable<(string Id, int Kind, int X, int Z, float Bottom, bool Resting)> CrateObjects => _crates.Objects;

    /// <summary>The room's crates, where their flag allows: on their tile's floor, as many crates up as they stand.</summary>
    private void PlaceCrates()
    {
        _crateNodes.Clear();
        _crates.LoadFromJson(
            RoomDocument?["crates"] as JsonArray,
            id => Field.Actors.ContainsKey(id),
            FlagValue,
            (id, visible) => Field.SetActorVisible(id, visible),
            (x, z) => _collision.TileCentreHeight(x, z),
            crate =>
            {
                _crateNodes[crate.Id] = (Field.Actors[crate.Id], Field.Actors[crate.Id].Position);
                ShowCrate(crate);
            });
    }

    private void ShowCrate(RoomCrate crate) => ShowCrate(crate, null);

    /// <summary>Puts a crate's node where it stands: its model is centred, so half a crate above its base.</summary>
    private void ShowCrate(RoomCrate crate, Vector3? at)
    {
        if (!_crateNodes.TryGetValue(crate.Id, out var entry)) return;
        var centre = at ?? ToGodot(crate.Centre);
        entry.Node.Position = EventActor.RetailSpace * centre;
        var turns = Document.GetValueOrDefault("crate_turns", new GArray()).AsGodotArray();
        if (crate.Orientation < 0 || crate.Orientation >= turns.Count) return;
        var turn = turns[crate.Orientation].AsGodotArray();
        var retail = new Basis(Vector3.Up, turn[1].AsInt32() * Mathf.Pi / 2) * new Basis(Vector3.Right, turn[0].AsInt32() * Mathf.Pi / 2) * new Basis(Vector3.Back, turn[2].AsInt32() * Mathf.Pi / 2);
        var flip = new Basis(Vector3.Right, new Vector3(0, -1, 0), new Vector3(0, 0, -1));
        entry.Node.Basis = flip * retail * flip;
    }

    private bool MoveCrate(EventActor ashley, (int X, int Z, int Quadrant) front)
    {
        Transform3D from = default;
        var rolls = Document.GetValueOrDefault("crate_rolls", new GArray()).AsGodotArray();
        // Capture pre-push transform if a pushable crate stands on front.
        RoomCrate? candidate = null;
        foreach (var c in _crates.All)
            if (!c.Carried && !c.Broken && !c.Gone && c.Repel < 0 && float.IsNaN(c.FallTo)
                && c.X == front.X && c.Z == front.Z && (candidate == null || c.Bottom < candidate.Bottom)) candidate = c;
        if (candidate != null && _crateNodes.TryGetValue(candidate.Id, out var pre)) from = pre.Node.Transform;

        var result = _crates.Interact(
            ashley, front.X, front.Z,
            FloorAt, p => _collision.FloorHeight(p, _mechanics.PlatformTop, _crates.CrateTop),
            (orientation, dir) => orientation < rolls.Count ? rolls[orientation].AsGodotArray()[dir].AsInt32() : orientation);
        if (result.Action == CrateAction.None) return false;
        if (result.Action == CrateAction.Blocked) return true;
        if (result.Crate is not { } crate || !_crateNodes.TryGetValue(crate.Id, out var entry)) return true;

        if (result.Action == CrateAction.Placed)
        {
            ShowCrate(crate);
            if (result.SoundEffect != 0) PlaySound($"effect_{result.SoundEffect}_p128", 127, PlacedPan(entry.Node.GlobalPosition));
        }
        else if (result.Action == CrateAction.Pushed)
        {
            ShowCrate(crate);
            var to = entry.Node.Transform;
            bool rolling = crate.Orientation >= 0;
            entry.Node.Transform = from;
            var motion = CreateTween();
            motion.TweenMethod(Callable.From<float>(t =>
            {
                var at = from.InterpolateWith(to, t);
                if (rolling) at.Origin += Vector3.Up * (0.21f * Mathf.Sin(t * Mathf.Pi));
                entry.Node.Transform = at;
            }), 0f, 1f, 14 / 30.0);
            if (result.Broke) entry.Node.Visible = false;
        }
        return true;
    }

    private void ReadFloor() => _collision.LoadFromJson(RoomDocument);

    public int CeilingAt(int x, int z) => _collision.CeilingAt(x, z);
    public short Sample(int x, int z) => _collision.Sample(x, z);
    public short TileFloor(int x, int z) => _collision.TileFloor(x, z);
    public bool Perceived(int x, int z) => _collision.Perceived(x, z);
    public float? FloorAt(Vector3 position) => FloorAt(ToNumeric(position));


    public bool Stairs(Vector3 position) => _collision.Stairs(ToNumeric(position));

    public List<Vector3> Path(Vector3 from, Vector3 to, float maximumRise = FieldPlayer.StepHeight) =>
        _collision.Path(ToNumeric(from), ToNumeric(to), maximumRise).ConvertAll(ToGodot);

    public bool Solid(Vector3 position) => _collision.Solid(ToNumeric(position));
    public bool Blocked(int x, int z) => _collision.Blocked(x, z);
    public int TileZone(int x, int z) => _collision.TileZone(x, z);
    public uint ZoneLink(int to, int from) => _collision.ZoneLink(to, from);


    private readonly RoomLightMap _lightMap = new();

    private Vector3 FloorLight(EventActor actor) =>
        ToGodot(_lightMap.Sample(RoomDocument, actor.RoomLit, ToNumeric(actor.Position)));

    /// <summary>Places the free camera on its orbit around the room's focus (used while no event drives the camera).</summary>
    public void PlaceCamera()
    {
        var eye = _focus + new Vector3(Mathf.Sin(Heading) * Mathf.Cos(Pitch), Mathf.Sin(Pitch), Mathf.Cos(Heading) * Mathf.Cos(Pitch)) * Distance;
        Field.SnapCamera(CameraPart.Eye, eye);
        Field.SnapCamera(CameraPart.Target, _focus);
    }

    public override void _PhysicsProcess(double delta)
    {
        if (ActiveEnding != null || Field == null || Failure.Length != 0) return;
        _menuItems?.Step();
        PlayFrames++;
        if (!_eventCamera && !Controlled)
        {
            float turn = Input.GetAxis("ps_left", "ps_right"), tilt = Input.GetAxis("ps_down", "ps_up");
            if (turn != 0 || tilt != 0)
            {
                Heading += turn * 0.03f;
                Pitch = Math.Clamp(Pitch + tilt * 0.02f, -0.2f, 1.5f);
                PlaceCamera();
            }
        }
        // Start (or b7 2) skips an open Start-skippable section to its fix-up.
        if (_events.Loaded && _events.Skippable && !Controlled && (_events.SkipRequested || Input.IsActionJustPressed("ps_start"))) Skip();
        else if (_session.ChoiceActive) StepChoice();
        else if (_events.Loaded && (Input.IsActionJustPressed("ps_circle") || Input.IsActionJustPressed("ps_start"))) Field.AdvanceDialogue();
        if (Input.IsActionJustPressed("ps_circle")) _events.PressButtons(EventButtons.Circle);
        if (Input.IsActionJustPressed("ps_cross")) _events.PressButtons(EventButtons.Cross);
        // The retail event clock runs at 30 Hz: one event frame for every two display frames.
        _oddFrame = !_oddFrame;
        if (Input.IsActionJustPressed("ps_select")) _zoomPressed = true;
        foreach (string button in BattleButtons) if (Input.IsActionJustPressed(button)) _presses.Add(button);
        if (_events.Loaded && _oddFrame) StepEvent();
        if (_oddFrame) { _rain.Step(); _rain.PresentTo(_portableField, Installation.MapConversion.UnitsPerMetre, EffectLayer); }
        if (_oddFrame) Vibration.Step();
        if (_oddFrame)
            foreach (var effect in _effects.ToArray())
            {
                effect.Tick();
                if (effect.Finished) { _effects.Remove(effect); effect.Dispose(); }
            }
        if (_oddFrame && Field != null)
        {
            // The effects' camera shake (BATTLE.PRG 0x800d1b80): eye and target moved together across, up (y is down)
            // and toward the target in map units, and the view rolled in 4096ths of a turn.
            var shake = Vector4.Zero;
            foreach (var effect in _effects) { var s = effect.Shake; shake += new Vector4(s.X, s.Y, s.Z, s.W); }
            Field.NudgeCamera(new Vector3(shake.X, -shake.Y, shake.Z) / Installation.MapConversion.UnitsPerMetre, shake.W * Mathf.Tau / 4096);
        }
        if (_oddFrame) { StepPalettes(); StepPlatforms(); StepSwings(); StepGroupScripts(); foreach (var actor in Actors.Values) { actor.StepLook(); actor.StepSounds(); } if (_trails.ActiveCount > 0) StepTrails(); StepTrapPanels(); StepCollapses(); }
        // The event camera's roll (opcode e2) is the engine's; play has none.
        if (Controlled && Field!.CameraRoll != 0) Field.SetCameraScalar(Wol.Engine.World.CameraPart.Roll, 0, 0);
        ApplyCamera();
        ShowRoomGroups();
        Field!.AdvancePresentation();
        // Enhanced lighting blooms what is bright, except while the screen echo is drawn.
        if (Wol.Engine.Display.FieldLighting.Enhanced || Field.FieldEnvironment?.Environment.GlowEnabled == true)
        {
            if (Field.FieldEnvironment == null)
            {
                Field.FieldEnvironment = new WorldEnvironment { Environment = new Godot.Environment { BackgroundMode = Godot.Environment.BGMode.ClearColor } };
                Field.AddChild(Field.FieldEnvironment);
            }
            Wol.Engine.Display.FieldLighting.Apply(Field.FieldEnvironment.Environment, Wol.Engine.Display.FieldLighting.Enhanced && Field.Echo().Visible);
        }
        // Enhanced characters are shaded by a light that turns with the camera.
        if (CharacterQuality.Enhanced || _characterLight != null)
        {
            if (Field.FieldEnvironment == null)
            {
                Field.FieldEnvironment = new WorldEnvironment { Environment = new Godot.Environment { BackgroundMode = Godot.Environment.BGMode.ClearColor } };
                Field.AddChild(Field.FieldEnvironment);
            }
            // A room change frees the scene the light stood in; it is made again in the new one.
            if (_characterLight == null || !GodotObject.IsInstanceValid(_characterLight) || !_characterLight.IsInsideTree())
                _characterLight = CharacterQuality.Light(Field.Geometry);
            CharacterQuality.Follow(_characterLight, Field.Camera, Field.FieldEnvironment);
        }
        // Room faces and characters the camera stands close to are drawn as the GTE and GPU would show them.
        DropNearFaces();
        bool staged = _eventCamera && !Controlled;
        foreach (var actor in Actors.Values)
        {
            if (actor.Parent != null) actor.Apply();
            actor.ProjectAsRetail(Field.Camera, staged ? EventProjection : Gameplay.Projection, staged ? _eventFar : 4096);
        }
        foreach (var effect in _effects) (effect.Projection, effect.NearLimit) = (staged ? EventProjection : Gameplay.Projection, (staged ? EventProjection : Gameplay.Projection) / 2 * 4096 / (staged ? _eventFar : 4096));
        PlaceSky();
        // The simple map shows while Ashley is in hand, the HUD is up and nothing pauses the field.
        // It is put away with the HUD while an action plays (footage: Heal's and the Elixir's casting).
        if (_oddFrame) _minimap.Step30Hz();
        _minimap.Set(Controlled && HudShown && !_menu.Open && !_session.ShortcutOpen && Battle?.Paused != true && Battle?.Hud?.Acting != true && !_lookAround, Gameplay.Yaw, Battle?.Drawn == true);
        var fieldAshley = Battle?.Ashley;
        _fieldHud.Set(
            Controlled && HudShown && !_menu.Open && !_session.ShortcutOpen
                && Battle?.Drawn != true && Battle?.Paused != true && Battle?.Hud?.Acting != true && !_lookAround,
            fieldAshley?.Hp ?? 0, fieldAshley?.MaxHp ?? 0, fieldAshley?.Mp ?? 0, fieldAshley?.MaxMp ?? 0, fieldAshley?.Risk ?? 0,
            fieldAshley?.Limbs);
    }

    private void StepEvent()
    {
        EventFrame++;
        // Clip scripts hand off walking phases and, during events, show or hide the held weapon.
        foreach (var actor in Actors.Values) RunClipScript(actor);
        // Clips with a movement stream carry their actor (an event's getting-up, MAP022's after the vision).
        foreach (var actor in Actors.Values) RunClipMovement(actor);
        // Their sounds play in play too: a footfall, the thud of a body.
        foreach (var actor in Actors.Values) RunClipSounds(actor);
        // Events draw and sheathe weapons too (3f); damage numbers left by the fight run out during them.
        Battle?.ShowWeapons();
        if (!Controlled) Battle?.StepNumbers();
        // Enemies an event sets walking walk by their AI (battle mode 3, BATTLE.PRG 0x800e5308).
        if (!Controlled) Battle?.StepScripted();
        foreach (var actor in Actors.Values)
        {
            if (!actor.Tinted) Light(actor, actor.Parent != null ? actor.Parent.Light : FloorLight(actor));
            actor.Apply();
        }
        FadeTheDead();
        StepMaterialising();
        Drive(_events.Step);
        if (Failure.Length != 0) return;
        // What the frame's commands moved shows this frame, with the camera they cut to: placed only before them, a
        // character moved on a cut stood for a frame where it was, out of the new shot.
        foreach (var actor in Actors.Values) actor.Apply();
        StepControl();
        foreach (var actor in Actors.Values) PlaceShadow(actor);
        if (_events.TakeRoomTransition() is { } pending)
        {
            var room = pending.Room;
            _arrival = (room.TileX, room.TileZ, room.Facing, room.Level);
            _arrivalHalf = room.HalfStep;
            LoadRoom(room.Zone == 0 ? Zone : room.Zone, room.Map, continueEvent: room.ContinueEvent, reloadZone: room.Zone != 0);
            if (pending.Receipt is { } completed) _events.Complete(completed);
            return;
        }
        if (_events.TakeChainedEvent() is { } chain) StartEvent(chain);
    }

    /// <summary>
    /// Once no event runs and the camera has come back to Ashley, the player has her and the gameplay camera follows.
    /// </summary>
    private void StepControl() => _session.StepControl(this);

    bool IFieldHost.Controlled { get => Controlled; set => Controlled = value; }
    bool IFieldHost.Settled => Settled;
    bool IFieldHost.HasPlayer => Player != null;
    bool IFieldHost.HasControl => _control != null;
    bool IFieldHost.PlayerBusy => _control?.Busy == true;
    bool IFieldHost.CarryingCrate => _crates.Carrying;
    bool IFieldHost.DoorActive => _door != null;
    bool IFieldHost.LidWaiting => _afterLid != null;
    bool IFieldHost.MenuOpen => _menu.Open;
    bool IFieldHost.EventChainPending => _events.ChainPending;
    bool IFieldHost.GameplayCameraInEvent => _events.GameplayCameraInEvent;
    bool IFieldHost.BattleBusy => Battle is { Busy: true };
    bool IFieldHost.BattleDrawn => Battle is { Drawn: true };
    bool IFieldHost.BattleGameOver => Battle?.GameOver == true;
    bool IFieldHost.HasGameOverEvent => _content.Has("event_evt0000");
    bool IFieldHost.HasBattle => Battle != null;
    Battle.BattleFighter? IFieldHost.Ashley => Battle?.Ashley;
    System.Numerics.Vector3 IFieldHost.PlayerPosition => Player != null ? ToNumeric(Player.Position) : System.Numerics.Vector3.Zero;
    bool IFieldHost.OddFrame => _oddFrame;
    (int X, int Z) IFieldHost.LastTile { get => _tile; set => _tile = value; }
    int IFieldHost.SavePoint { set => SavePoint = value; }
    void IFieldHost.StepDoor() => StepDoor();
    void IFieldHost.OpenGameOverLoad() { FreezeActors(true); Field!.ClearScreenPictures(); _menu.OpenLoad(); }
    void IFieldHost.EnterPlayerControl()
    {
        var ashley = Player!;
        if (!_unmapped) Visited.Add((Zone, Map));
        _minimap.SetRooms(RoomDocument?["minimap"] as JsonArray, Visited, flag => FlagValue(flag) != 0, EnteredMarker);
        ashley.Visible = true;
        foreach (var actor in Actors.Values) actor.WeaponOut = null;
        Battle?.EndSphere();
        _control = new FieldPlayer(ashley, FloorAt, Stairs) { Set = Battle?.Drawn == true && Battle.Ashley != null ? Battle.Ashley.BattleSet : "base", Crowded = (mover, next) => Battle?.Crowded((EventActor)mover, ToGodot(next)) == true, Ceiling = CeilingAt };
        Gameplay.Place(ToNumeric(ashley.Position));
        if (_eventCamera) Gameplay.LookAt = ToNumeric(EventLookAt);
    }
    bool IFieldHost.StepMenu(Func<string, bool> pressed) => _menu.Step(pressed);
    void IFieldHost.FreezeActors(bool frozen) => FreezeActors(frozen);
    void IFieldHost.OpenMenu() => _menu.Show(true);
    void IFieldHost.StepGameplayCameraInEvent()
    {
        Gameplay.Step(ToNumeric(Player!.Position), 0, false);
        Field!.SnapCamera(Wol.Engine.World.CameraPart.Target, EventActor.RetailSpace * ToGodot(Gameplay.LookAt));
        Field.SnapCamera(Wol.Engine.World.CameraPart.Eye, EventActor.RetailSpace * ToGodot(Gameplay.Eye));
    }
    void IFieldHost.StepMessage() => StepMessage();
    void IFieldHost.StepAfterLid() => StepAfterLid();
    void IFieldHost.OfferDrops() => OfferDrops();
    void IFieldHost.CheckReclaim() => CheckReclaim();
    bool IFieldHost.StepShortcuts() => StepShortcuts();
    void IFieldHost.SetLookAround(bool on) => LookAround(Player!, on);
    System.Numerics.Vector2 IFieldHost.ReadStick() { var v = Input.GetVector("ps_left", "ps_right", "ps_up", "ps_down"); return new(v.X, v.Y); }
    bool IFieldHost.ReadWalkHeld() => Input.IsActionPressed("ps_r2");
    int IFieldHost.ReadCameraTurn() => (Input.IsActionPressed("ps_l1") ? 1 : 0) - (Input.IsActionPressed("ps_r1") ? 1 : 0);
    void IFieldHost.HaltPlayer() => _control?.Halt();
    void IFieldHost.Interact() => Interact(Player!);
    void IFieldHost.StepBattle(Func<string, bool> pressed) => Battle?.Step(_control!, pressed);
    void IFieldHost.StartGameOverEvent() => StartEvent("event_evt0000");
    void IFieldHost.ShowGameOverNotice() => ShowNotice("Ashley has fallen.\n\nGame over.");
    void IFieldHost.StepPlayerLocomotion(float pace, System.Numerics.Vector2 stick, bool walk, bool jump)
    {
        _control!.Pace = pace;
        _control.Step(stick.Length() > 0.25f ? Gameplay.Heading(stick) : null, walk, jump);
        if (_crates.Carried is { } carriedCrate) ShowCrate(carriedCrate, Player!.Position + new Vector3(0, -460, 0));
    }
    void IFieldHost.StepGameplayCamera(int turn, bool zoomPressed) => Gameplay.Step(ToNumeric(Player!.Position), turn, zoomPressed);
    void IFieldHost.StepTimer() => StepTimer();
    void IFieldHost.CheckConditions(int kind) => CheckConditions(kind);
    int IFieldHost.PlatformLevelUnderPlayer() => PlatformUnder(Player!.Position) + 2;
    long IFieldHost.TileAttributes(int x, int z, int level) => TileAttributes(x, z, level);
    void IFieldHost.StepOnTrap((int X, int Z) tile) => StepOnTrap(tile);
    void IFieldHost.EnterDoor((int X, int Z) tile, int level) => EnterDoor(tile, level);
    bool IFieldHost.HasFloorSupportUnderPlayer() => _mechanics.PlatformTop(ToNumeric(Player!.Position)) != null || _crates.CrateTop(ToNumeric(Player.Position)) != null;
    void IFieldHost.FallInPit() => FallInPit();

    /// <summary>Stops or restarts every actor's animation.</summary>
    private void FreezeActors(bool frozen)
    {
        foreach (var actor in Actors.Values) if (actor.Player != null) actor.Player.SpeedScale = frozen ? 0 : 1;
    }

    /// <summary>Portable player inventory, spells, arts, abilities, button bindings, visited rooms and stat gains.</summary>
    public readonly FieldInventory Inventory = new();

    /// <summary>What Ashley carries: other items by id with their counts, and her equipment records as installed.</summary>
    public Dictionary<int, int> Items => Inventory.Items;
    /// <summary>The abilities Ashley has learned (actions), in the order learned.</summary>
    public List<int> Abilities => Inventory.Abilities;
    /// <summary>The chain and defense abilities on Circle, Triangle and Square (0 none), as the player set them; kept across rooms and in a save.</summary>
    public int[] ChainButtons => Inventory.ChainButtons;
    public int[] DefenseButtons => Inventory.DefenseButtons;
    /// <summary>The rooms Ashley has had the run of (zone, map), as the map screen shows them.</summary>
    public HashSet<(int Zone, int Map)> Visited => Inventory.Visited;

    /// <summary>The spells Ashley has learned (actions).</summary>
    public List<int> Spells => Inventory.Spells;
    /// <summary>The spells Ashley has cast to the end at least once (retail's action unlocked byte), which the save keeps.</summary>
    public HashSet<int> Mastered => Inventory.Mastered;
    private static GDictionary GodotJson(JsonObject obj) => Json.ParseString(obj.ToJsonString()).AsGodotDictionary();
    private static JsonObject? ToJsonObject(Variant value) => JsonNode.Parse(Json.Stringify(value)) as JsonObject;

    /// <summary>The carried weapon Ashley has taken up, or null when unarmed or before inventory loads; her armour by limb (-1 accessory, -3 shield).</summary>
    public WeaponAssembly? EquippedWeapon { get => Inventory.EquippedWeapon; set => Inventory.EquippedWeapon = value; }
    public Dictionary<int, JsonObject> EquippedArmour => Inventory.EquippedArmour;
    public List<JsonObject> Equipment => Inventory.Equipment;
    public List<JsonObject> Stored => Inventory.Stored;
    public Dictionary<int, int> StoredItems => Inventory.StoredItems;

    /// <summary>Whether Ashley has put her weapon away and fights bare-handed (battle set 10, 00_BTA.SEQ).</summary>
    public bool Unarmed { get => Inventory.Unarmed; set => Inventory.Unarmed = value; }

    /// <summary>Takes up a weapon: its stats in battle, and its model in her hand.</summary>
    public void Equip(WeaponAssembly weapon)
    {
        EquippedWeapon = weapon;
        Unarmed = false;
        if (Battle?.Ashley is not { } ashley) return;
        Battle.EquipWeapon(ashley, weapon.Blade, weapon.Grip, weapon.Entry.Count > 0 ? GemsOf(weapon) : null);
        if (TwoHanded) TakeOff(-3);
        if (_control != null && Battle.Drawn) _control.Set = ashley.BattleSet;
        ashley.OwnWeapon = weapon.Blade["asset"]?.GetValue<string>() ?? "";
        Arm(ashley, ashley.OwnWeapon);
    }

    public bool Holds(WeaponAssembly weapon) => Inventory.Holds(weapon);

    /// <summary>Puts her weapon away: she fights with her fists (category 10, blunt, no weapon strength) and holds nothing.</summary>
    public void Unequip()
    {
        EquippedWeapon = null;
        Unarmed = true;
        if (Battle?.Ashley is not { } ashley) return;
        Battle.EquipWeapon(ashley, new JsonObject { ["category"] = 10, ["damage_type"] = 1 }, new JsonObject());
        if (_control != null && Battle.Drawn) _control.Set = ashley.BattleSet;
        ashley.OwnWeapon = "";
        Arm(ashley, "");
    }

    /// <summary>Puts on a piece of armour: helm, body, legs, arm, shield, or accessory.</summary>
    public string Wear(JsonObject record, int? arm = null)
    {
        int id = record["id"]?.GetValue<int>() ?? 0;
        int limb = Inventory.ResolveArmourLimb(record, arm);
        if (limb == -2) return $"The {ItemName(id)} cannot be worn.";
        if (limb == -3 && TwoHanded) return "A shield cannot be used with a two-handed weapon.";
        EquippedArmour[limb] = record;
        if (Battle?.Ashley is { } ashley)
        {
            FieldBattle.EquipArmour(ashley, limb, record);
            if (limb == -3) { Arm(ashley, record["asset"]?.GetValue<string>() ?? "", shield: true); Battle.ShowWeapons(); }
        }
        return $"Ashley put on the {ItemName(id)}.";
    }

    /// <summary>Sets aside the armour worn on a limb, updating battle and the held shield together.</summary>
    public void TakeOff(int limb)
    {
        if (!EquippedArmour.Remove(limb) || Battle?.Ashley is not { } ashley) return;
        FieldBattle.EquipArmour(ashley, limb, new JsonObject());
        if (limb == -3) { Arm(ashley, "", shield: true); Battle.ShowWeapons(); }
    }

    /// <summary>The room's own record in its area map, or null.</summary>
    public JsonObject? AreaRoom(int zone, int map) =>
        FieldSession.FindAreaRoom(_content.Field, RoomDocument, Zone, Map, zone, map);

    public int EnteredMarker { get; private set; } = -1;
    public int WorkshopKind => RoomDocument?["workshop"]?.GetValue<int>() ?? 0;

    public bool Works(JsonObject record) =>
        FieldInventory.Works(_content.Field.Data("combining"), WorkshopKind, record);

    public bool Workshop => FieldSession.IsWorkshopRoom(_content.Field, RoomDocument, Zone, Map);

    public List<CombinePart> Parts(JsonObject? blade, bool includeSet = false, bool grips = false) => Inventory.Parts(blade, includeSet, grips);

    public string Combine(CombinePart first, CombinePart second, out JsonObject? result, bool commit = true) =>
        Inventory.Combine(_content.Field.Data("combining"), WorkshopKind, _content.Has, ItemName, first, second, out result, commit, Unequip, TakeOff, Refit);

    public string Rename(WeaponAssembly weapon, string name) => Inventory.Rename(weapon, name);
    public List<JsonObject> Gems() => Inventory.Gems();
    public List<WeaponAssembly> Weapons() => Inventory.Weapons();
    public static JsonArray GemsOf(WeaponAssembly weapon) => FieldInventory.GemsOf(weapon);
    public static int GemSlots(WeaponAssembly holder) => FieldInventory.GemSlots(holder);

    internal void Refit(WeaponAssembly holder, bool inUse)
    {
        if (!inUse) return;
        if (!holder.IsShield) { Equip(holder); return; }
        if (Battle?.Ashley is { } ashley) FieldBattle.EquipArmour(ashley, -3, EquippedArmour[-3]);
    }

    public string Attach(WeaponAssembly weapon, JsonObject gem) => Inventory.Attach(weapon, gem, ItemName, Refit);
    public bool InSet(JsonObject entry) => Inventory.InSet(entry);
    public int Badge(JsonObject entry) => Inventory.Badge(entry);
    public bool IsWorn(JsonObject entry) => Inventory.IsWorn(entry);
    public string Detach(WeaponAssembly weapon) => Inventory.Detach(weapon, ItemName, Refit);
    public static bool Fits(JsonObject blade, JsonObject grip) => FieldInventory.Fits(blade, grip);
    public string Assemble(JsonObject blade, JsonObject grip) => Inventory.Assemble(blade, grip, ItemName);

    internal void OnRepaired(JsonObject record)
    {
        if (Battle?.Ashley is not { } ashley) return;
        if (EquippedWeapon is { } held && JsonNode.DeepEquals(held.Blade, record))
            Battle.EquipWeapon(ashley, held.Blade, held.Grip, held.Entry.Count > 0 ? GemsOf(held) : null);
        foreach (var (limb, worn) in EquippedArmour)
            if (JsonNode.DeepEquals(worn, record)) FieldBattle.EquipArmour(ashley, limb, worn);
    }

    public string Repair(JsonObject record, string name) => FieldInventory.Repair(record, name, OnRepaired);
    public void RepairAll() => Inventory.RepairAll(ItemName, OnRepaired);
    public string Disassemble(WeaponAssembly weapon, JsonObject? detachedBlade = null) => Inventory.Disassemble(weapon, ItemName, detachedBlade, Unequip, Refit);

    public List<JsonObject> Storable() => Inventory.Storable();
    public string EquipmentName(JsonObject entry) => FieldInventory.EquipmentName(entry, ItemName);
    public void Store(JsonObject entry) => Inventory.Store(entry);
    public void Retrieve(JsonObject entry) => Inventory.Retrieve(entry);
    public void MoveItems(int id, bool store) => Inventory.MoveItems(id, store);

    /// <summary>Whether Ashley's weapon takes both hands: great swords (3), great axes (5), staves (6), heavy maces (7), polearms (8) and crossbows (9).</summary>
    private bool TwoHanded => Battle?.Ashley is { } ashley && WorkshopRules.IsTwoHanded(ashley.Category);

    private ResultsPresenter? _results;
    /// <summary>The CONGRATULATIONS screen, once a boss's defeat has opened it.</summary>
    public ResultsPresenter? Results => _results;
    private ColorRect _dim = null!;

    public const float ShortcutDim = FieldSession.ShortcutDim;

    private bool StepShortcuts() =>
        _session.StepShortcuts(
            Input.IsActionPressed("ps_l2") && HudShown && !_lookAround && Battle is { Busy: false, Paused: false } && _control is { Busy: false },
            _menu.ShortcutName, _menu.ShortcutUsable,
            () => _control!.Halt(), FreezeActors, DimField,
            (names, usable, frame) => Battle?.Hud?.Shortcuts(names, usable, frame),
            MenuSound, i => _menu.OpenShortcut(i));
    /// <summary>How dark the field stands behind the CONGRATULATIONS screen (retail lowers its palettes; measured from footage).</summary>
    private const float ResultsDim = 0.65f;

    /// <summary>Darkens the field under the HUD and the windows over it, by <paramref name="amount"/> (0 none): the gadget bag's 0.55 leaves it at about 45% (measured from footage).</summary>
    public void DimField(float amount) => _dim.Color = new Color(0, 0, 0, amount);

    /// <summary>
    /// Opens the CONGRATULATIONS screen: the heal bonus joins the other score first (a hundred thousand less a hundred
    /// for each heal since the last), then the score, the map's percentage, the rank by earned titles and the
    /// bonus reel by Ashley's stats with her elixirs' and bonuses' gains. False when it cannot open.
    /// </summary>
    private bool OpenResults()
    {
        if (Battle?.Ashley is not { } ashley || !_content.Has("results")) return false;
        if (_results == null)
        {
            var host = new Control { Name = "Results", MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false };
            host.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            var ps1 = new GodotPs1Screen { PixelAspect = PixelAspect, ShowBehindParent = true };
            var overlay = new GodotScreenOverlay();
            if (_content.Has("hud_labels")) overlay.RegisterTexture("labels", _content.ScreenTexture("hud_labels", true));
            host.AddChild(ps1);
            host.AddChild(overlay);
            Screen.AddChild(host);
            _results = new ResultsPresenter(ps1, overlay, VisibleLines, PixelAspect, v => host.Visible = v)
            {
                Sound = MenuSound,
                StopSound = id => StopSound($"effect_{id}"),
            };
            _results.Configure(_content.Disc("SMALL/RANK.DIS"), _content.Field.Data("results"), _content.HudLettering);
        }
        Record.ApplyHealBonus();
        long score = _results.Reckon(EnemyKills, WeaponAttacks, MaxChain, Clears, TimeTrials.Count, Clears > 0 ? BestClearMinutes : PlayFrames / 3600, StreakScore, OtherScore);
        string asset = FieldInventory.ResultsMusicAsset(_musicAsset);
        _events.SetMusicSlot(2, asset);
        PlayMusic(asset, 1);
        _results.Open((int)score, MapPercent(), TitleCount, ashley.Strength, ashley.Intelligence, ashley.Agility);
        GD.Print($"FIELD: CONGRATULATIONS: score {score}, map {MapPercent()}%");
        return true;
    }

    /// <summary>The CONGRATULATIONS bonus (a stat sprite, 13 STR, 14 AGL, 15 INT, 16 HP, 17 MP, and an amount), grown for good.</summary>
    private void Gain((int Stat, int Amount) bonus)
    {
        int stat = FieldInventory.BonusStatIndex(bonus.Stat);
        if (stat < 0) return;
        GD.Print($"FIELD: CONGRATULATIONS bonus: stat {bonus.Stat} +{Grow(stat, bonus.Amount)}");
    }

    public int Grow(int stat, int amount, bool fill = true) => Inventory.Grow(Battle?.Ashley, stat, amount, fill);

    public int[] Gains => Inventory.Gains;

    /// <summary>
    /// What the score is reckoned from (retail's score data, kept by the save): kills by enemy class, attacks by
    /// weapon kind (0 for kind 10, as retail files it), the highest chain, the kill streaks' score, the other score
    /// (the heal bonuses) and the heals since the last bonus.
    /// </summary>
    public int[] EnemyKills => Record.EnemyKills;
    public int[] WeaponAttacks => Record.WeaponAttacks;
    /// <summary>
    /// The points toward reclaiming a battle ability, which the Battle Abilities page counts down to the next (retail's
    /// "kills.total", though no kill adds to it: a chain link in time adds one once the story has reached flag 0x82 =
    /// 10, a defense in time one at any time, each only up to the next requirement; BATTLE.PRG 0x8006FD1C), and how
    /// many abilities have been reclaimed so far (of 22).
    /// </summary>
    public int AbilityPoints { get => Record.AbilityPoints; set => Record.AbilityPoints = value; }
    public int AbilitiesReclaimed { get => Record.AbilitiesReclaimed; set => Record.AbilitiesReclaimed = value; }

    private int[] AbilityRequirements()
    {
        if (_content.Field.Data("battle_abilities")?["requirements"] is not JsonArray reqs) return Array.Empty<int>();
        var values = new int[reqs.Count];
        for (int i = 0; i < reqs.Count; i++) values[i] = reqs[i]?.GetValue<int>() ?? 0;
        return values;
    }

    /// <summary>A link or a defense in time: one point towards the next reclaim, up to its requirement.</summary>
    public void CountAbilityPoint(bool chain) => Record.CountAbilityPoint(chain, FlagValue(0x82), AbilityRequirements(), Flags);

    /// <summary>Whether enough points stand for the next reclaim (BATTLE.PRG 0x8006F760).</summary>
    public bool AbilityDue() => Record.AbilityDue(AbilityRequirements());

    /// <summary>The next Break Art of Ashley's weapon category whose kills stand, or -1 (BATTLE.PRG 0x8006F760).</summary>
    public int ArtDue()
    {
        if (Battle?.Ashley is not { } ashley || _content.Field.Data("spells")?["art_kills"] is not JsonArray table) return -1;
        return Record.ArtDue(ashley.Category, Arts, (row, learned) => (table[row] as JsonArray)?[learned]?.GetValue<int>() ?? int.MaxValue);
    }
    public int MaxChain { get => Record.MaxChain; set => Record.MaxChain = value; }
    public int HealCount { get => Record.HealCount; set => Record.HealCount = value; }
    public long StreakScore { get => Record.StreakScore; set => Record.StreakScore = value; }
    public long OtherScore { get => Record.OtherScore; set => Record.OtherScore = value; }
    public int Clears { get => Record.Clears; set => Record.Clears = value; }
    public HashSet<int> TimeTrials => Record.TimeTrials;
    public uint Titles { get => Record.Titles; set => Record.Titles = value; }
    public long BestClearMinutes { get => Record.BestClearMinutes; set => Record.BestClearMinutes = value; }
    public int BestMapPercent { get => Record.BestMapPercent; set => Record.BestMapPercent = value; }
    public int TitleCount => Record.TitleCount;

    private void RecordClear() => Record.RecordClear(PlayFrames, MapPercent(), Flags, Arts, Abilities);

    public void Attacked()
    {
        if (Battle?.Ashley is { } ashley) Record.Attacked(ashley.Category);
    }

    public void Acted(int action) => Record.Acted(action, Flags);

    private void RecordKill(FieldBattle.Combatant enemy, int action) =>
        Record.RecordKill(enemy.Class, enemy.MaxHp, action, Battle?.Ashley?.Category);

    /// <summary>The Break Arts Ashley knows (actions), and her kills by weapon category (category mod 10).</summary>
    public List<int> Arts => Inventory.Arts;
    public int[] ArtKills => Record.ArtKills;

    /// <summary>Uses a Break Art from the menu; returns a message, or empty once it is under way.</summary>
    public string UseArt(int art) => Battle == null || _control == null ? "Not now." : Battle.Art(art, _control);

    /// <summary>
    /// A kill by Ashley's own hand counts towards the arts of her weapon's category, once the story has reached flag
    /// 0x82 = 10, up to the kills its next art takes (BATTLE.PRG 0x80085500); the art is reclaimed after her action.
    /// The row is her data's category byte (+0x25) mod 10 (0x80085640), so with no weapon (category 0) the kill counts
    /// for row 0, the tenth category's.
    /// </summary>
    public void CountKill()
    {
        if (Battle?.Ashley is not { } ashley || _content.Field.Data("spells")?["art_kills"] is not JsonArray table) return;
        Record.CountArtKill(ashley.Category, FlagValue(0x82), Arts, (row, learned) => (table[row] as JsonArray)?[learned]?.GetValue<int>() ?? int.MaxValue);
    }

    /// <summary>Set as Ashley's action ends, so that a reclaim due then opens (BATTLE.PRG 0x8006F89C).</summary>
    public bool ReclaimCheck { get => _reclaimCheck; set => _reclaimCheck = value; }
    private bool _reclaimCheck;

    /// <summary>
    /// After Ashley's action, once the field is quiet: a Break Art or battle ability due is reclaimed, effect 20 playing on
    /// her as the menu's reclaim opens (0x8006F848, MENU2.PRG's actionUnlock).
    /// </summary>
    private void CheckReclaim()
    {
        if (!_reclaimCheck || _menu.Open || Battle == null || Battle.Busy || !Controlled || Player is not { } ashley) return;
        _reclaimCheck = false;
        int art = ArtDue();
        bool ability = AbilityDue();
        if (art < 0 && !ability) return;
        PlayEffect(20, ashley, ashley);
        _menu.OpenReclaim(art, ability);
    }

    /// <summary>Reclaims a Break Art (once its message is up).</summary>
    public void ReclaimArt(int art) { if (!Arts.Contains(art)) Arts.Add(art); }

    /// <summary>Reclaims a battle ability: it joins her abilities and the buttons, and the count goes on to the next.</summary>
    public void ReclaimAbility(int id)
    {
        if (!Abilities.Contains(id)) Abilities.Add(id);
        AbilitiesReclaimed++;
        Battle?.Assign(Abilities, ChainButtons, DefenseButtons);
    }

    /// <summary>Casts a spell from the menu; returns a message, or empty once the spell is under way.</summary>
    public string Cast(int spell, Action? confirmed = null)
    {
        if (Battle == null || _control == null || Player is not { } ashley) return "Not now.";
        if (FieldSession.TryFieldSpell(
            _content.Field, spell, Battle.Ashley, i => RetailMessage(i),
            visual => { foreach (var effect in SeeTraps(visual, ashley)) Battle.HideHudFor(effect); },
            () => PlatformPoints().ConvertAll(ToNumeric),
            (visual, point) => Battle.HideHudFor(PlayEffect(visual, ashley, null, false, -1, point: ToGodot(point))),
            cost => Unseal(ashley, cost),
            confirmed) is { } handled)
            return handled;
        return Battle.Cast(spell, _control, confirmed);
    }

    /// <summary>
    /// Unlock on the door or the chest facing Ashley, for the spell's magic points (BATTLE.PRG 0x8006ce70, the effect's
    /// callback on the place): a door (the room's 20-byte lock records, 0x8008e3b8) whose lock is 2 or 3, or a chest
    /// (its 564-byte records, 0x8008e370) whose lock is 2 or 3 and that has not been opened (flag 0x3c0 + its index), is
    /// unsealed when the roll on Ashley's RISK allows (0x8007f434, <see cref="FieldBattle.Unseals"/>): its lock becomes
    /// 0 and resident sounds 63 and 64 play (0x80045988). Otherwise the place shows a miss (0x80093b04).
    /// </summary>
    private string Unseal(EventActor ashley, int cost)
    {
        if (Battle?.Ashley is not { } caster) return "Not now.";
        if (caster.Mp < cost) return "Not enough MP.";
        if (caster.Has(FieldBattle.Silence)) return "Ashley cannot cast while silenced.";
        var (x, z, quadrant) = Front(ashley);
        GDictionary? seal = null;
        bool breakable = false;
        foreach (var value in Document.GetValueOrDefault("locks", new GArray()).AsGodotArray())
        {
            var record = value.AsGodotDictionary();
            var tile = record["tile"].AsGodotArray();
            if (tile[0].AsInt32() != x || tile[1].AsInt32() != z) continue;
            seal = record;
            breakable = record["lock"].AsInt32() is 2 or 3;
        }
        foreach (var value in Document.GetValueOrDefault("chests", new GArray()).AsGodotArray())
        {
            var chest = value.AsGodotDictionary();
            var tile = chest["tile"].AsGodotArray();
            if (tile[0].AsInt32() != x || tile[1].AsInt32() != z || chest["facing"].AsInt32() / 1024 != quadrant) continue;
            seal = chest;
            breakable = chest["lock"].AsInt32() is 2 or 3 && FlagValue(0x3c0 + chest["index"].AsInt32()) == 0;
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
        PlaySound("effect_63_p128", 127);
        PlaySound("effect_64_p128", 127);
        return "";
    }
    private bool _inventoryLoaded;
    private int _messageFrames;
    /// <summary>The script's type-4 box shown in the system box, or -1.</summary>
    private int _scriptBox = -1;
    /// <summary>The save point Ashley stands on (its location id), or 0.</summary>
    public int SavePoint { get; private set; }

    /// <summary>The discovered teleport circles, in MENU0's order; a spirit-paling destination stays listed.</summary>
    public List<int> TeleportChoices => FieldInventory.TeleportChoices(Flags);

    /// <summary>MENU0 0x80102a68: 15 MP plus the table's costs between the current room's circle and the destination.</summary>
    public int TeleportCost(int destination) => FieldInventory.TeleportCost(_content.Field, Zone, Map, destination);

    public bool TeleportAvailable => FieldInventory.TeleportAvailable(Flags, SavePoint);

    public bool CanTeleport(int destination) =>
        FieldInventory.CanTeleport(Flags, SavePoint, destination, Battle?.Ashley, TeleportCost(destination));

    /// <summary>Spends the native MP cost and leaves for the chosen circle through the normal faded room transition.</summary>
    public bool Teleport(int destination)
    {
        if (!Controlled || !CanTeleport(destination) || Battle?.Ashley is not { } ashley) return false;
        ashley.Mp -= TeleportCost(destination);
        _door = FieldSession.TeleportDoor(_content.Field, destination, ashley.Actor.Facing);
        Controlled = false;
        FadeScreen(true, 8, false);
        return true;
    }

    /// <summary>Gives Ashley the New Game inventory, once.</summary>
    private void LoadInventory()
    {
        if (!_inventoryLoaded)
        {
            _inventoryLoaded = true;
            if (_content.Field.Data("inventory") is { } inventory) Inventory.LoadInitial(inventory);
        }
        Inventory.EnsureDefaultWeapon();
    }

    /// <summary>An item's name, from the installed name table.</summary>
    public string ItemName(int id) => FieldInventory.ItemName(_content.Field, id);

    /// <summary>
    /// Shows a field message in the system box for <paramref name="frames"/> (a second unless told otherwise): as a
    /// scene message (three lines, under CHECK, as 0x800CB2B8 opens it) unless told otherwise.
    /// </summary>
    public void Message(string text, int header = 3, int lines = 3, int frames = 60, bool centred = true)
    {
        _scriptBox = -1;
        SystemBox.Open(lines, header, centred);
        SystemBox.Text = text;
        _messageFrames = frames;
    }

    /// <summary>
    /// Retail's field message <paramref name="index"/> (BATTLE.PRG's table at 0x800EBDDC), filled in with
    /// <paramref name="strings"/>: 0 no target in range; for a chest 1 bound by magic, 2 locked with a key, 3 locked and
    /// 4 unlocked with a key; for a door 5 bound by magic, 6 locked with a key, 7 unlocked with it, 8 locked with a
    /// sigil, 9 unlocked with the sigil, which turns to dust, and 10 locked.
    /// </summary>
    public string RetailMessage(int index, params string[] strings) => FieldSession.RetailMessage(_content.Field, index, strings);

    public const int AnnounceFrames = 87;

    public void Announce(int kind, string name)
    {
        if (FieldSession.Announcement(_content.Field, kind, name) is { } a)
            Message(a.Text, header: a.Header, frames: a.Frames);
    }

    /// <summary>
    /// While the attack sphere is open the room is drawn darker and bluer, and its characters as they are: retail's
    /// target mode leaves a lit floor at about a quarter of its red and green and half its blue.
    /// </summary>
    public void DimRoom(bool dim)
    {
        if (Field == null) return;
        // Crates are actors to retail, so they stay lit with the characters (Episode 4, 6:01).
        var crateIds = new List<string>(_crates.All.Count);
        foreach (var crate in _crates.All) crateIds.Add(crate.Id);
        Field.SetFieldLight(dim ? new Color(0.25f, 0.27f, 0.53f) : Colors.White, crateIds);
        // A palette transform's stand-in shaders take the colour from their materials.
        foreach (var (target, palette) in _palettes.All) ShowPalette(target, palette);
    }

    /// <summary>The open container's location number (0x40 and above), which a save from it records.</summary>
    public int ContainerLocation { get; private set; } = 0x40;

    /// <summary>Opens a container's menu, as Cross at one does.</summary>
    public void OpenContainer(int location = 0x40)
    {
        ContainerLocation = location;
        _control?.Halt();
        FreezeActors(true);
        _menu.OpenContainer();
    }

    /// <summary>The memory card screens' stage, empty when they are not up.</summary>
    public string CardStage => _menuCards.Showing;

    /// <summary>Whether the container is reading the memory cards, for tests.</summary>
    public bool ContainerAccessing => _menu.ContainerAccessing;

    /// <summary>What the container's screen says under CAUTION, for tests.</summary>
    public string ContainerCaution => _menu.ContainerCaution;

    /// <summary>The item menu's help as shown, and whether it is under CAUTION, for tests.</summary>
    public (string Text, bool Caution) ItemHelpShown => _menuItems.Help;

    /// <summary>The item menu's list rows as shown, for tests.</summary>
    public IReadOnlyList<ItemMenuRow> ItemRows => _menuItems.Rows;

    // --- IFieldMenuHost implementation ---
    FieldContent IFieldMenuHost.Content => _content.Field;
    FieldInventory IFieldMenuHost.Inventory => Inventory;
    int IFieldMenuHost.RoomScene => RoomDocument?["scene"]?.GetValue<int>() ?? -1;
    float IFieldMenuHost.CameraYaw => Gameplay.Yaw;
    bool IFieldMenuHost.BattleDrawn => Battle?.Drawn == true;
    BattleFighter? IFieldMenuHost.Ashley => Battle?.Ashley;
    int[] IFieldMenuHost.ChainSlots => Battle?.ChainSlots ?? ChainButtons;
    int[] IFieldMenuHost.DefenseSlots => Battle?.DefenseSlots ?? DefenseButtons;
    bool IFieldMenuHost.IsActionPressed(string action) => Input.IsActionPressed(action);
    bool IFieldMenuHost.SettingsVisible => _menuSettings.Visible;
    void IFieldMenuHost.OpenSettings()
    {
        var raw = FieldSession.BuildOptionsMenuToggles(_content.Field, () => Options, v => Options = v);
        List<GameToggleOption>? toggles = raw?.ConvertAll(t => new GameToggleOption(t.Name, t.Description, t.OnLabel, t.OnDesc, t.OffLabel, t.OffDesc, t.Value, t.OnChanged));
        _menuSettings.OpenSettings(true, toggles);
    }
    bool IFieldMenuHost.CardsOpen => _menuCards.Open;
    void IFieldMenuHost.OpenCardsLoad(bool fadeOut) => _menuCards.OpenLoad(fadeOut);
    void IFieldMenuHost.OpenCardsSave(int location, bool access) => _menuCards.OpenSave(location, access);
    int IFieldMenuHost.StepCards(Func<string, bool> pressed) => _menuCards.Step(pressed);
    void IFieldMenuHost.AfterCardLoaded(bool loaded) => AfterGameOver(loaded ? _menuCards.Loaded : null);
    void IFieldMenuHost.CoverHud(bool hidden, bool window, bool banner) => Battle?.CoverHud(hidden, window, banner);
    string IFieldMenuHost.SystemBoxText { get => SystemBox.Text; set => SystemBox.Text = value; }
    void IFieldMenuHost.OpenSystemBox(int lines, int header, bool centred) => SystemBox.Open(lines, header, centred);
    bool IFieldMenuHost.HasAsset(string name) => _content.Has(name);
    void IFieldMenuHost.Refit(WeaponAssembly holder, bool inUse) => Refit(holder, inUse);
    void IFieldMenuHost.OnRepaired(JsonObject record) => OnRepaired(record);
    BattleOutcome? IFieldMenuHost.UseBattleAction(int action) => Battle?.UseAction(action);
    IReadOnlyList<BattleFighter> IFieldMenuHost.StatusFighters()
    {
        var fighters = new List<BattleFighter>();
        if (Battle?.Ashley is { } ashley) fighters.Add(ashley);
        if (Battle != null)
            foreach (var c in Battle.Combatants.Values)
                if (c != Battle.Ashley && c.Hostile && !c.Dead && c.Actor.Visible) fighters.Add(c);
        return fighters;
    }
    void IFieldMenuHost.PlayConsumableEffect(int visual, bool seeTraps)
    {
        if (Battle?.Ashley is not { } ashley) return;
        if (seeTraps) foreach (var effect in SeeTraps(visual, ashley.Actor)) Battle.HideHudFor(effect);
        else Battle.HideHudFor(PlayEffect(visual, ashley.Actor, ashley.Actor));
    }
    bool IFieldMenuHost.AimConsumable(JsonObject definition, Func<string> apply)
    {
        if (Battle is not { Ashley: { } holder } battle) return false;
        return battle.AimAt(new List<(FieldBattle.Combatant, List<int>)> { (holder, new List<int> { -1 }) }, null, (_, _) => battle.UseItem(definition, () => apply()), definition);
    }
    int IFieldMenuHost.ChestCount() => _menuChest == null ? 0 : ChestContents(_menuChest).Count;
    bool IFieldMenuHost.TakeFromChest(int index) => _menuChest != null && TakeFromChest(_menuChest, index);
    List<GadgetBagEntry> IFieldMenuHost.ChestEntries()
    {
        var entries = new List<GadgetBagEntry>();
        if (_menuChest != null)
            foreach (var value in ChestContents(_menuChest)) entries.Add(BagEntry(value.AsGodotDictionary()));
        return entries;
    }
    ItemMenuController IFieldMenuHost.Items => _menuItems;
    void IFieldMenuHost.ShowAshleyModel(bool visible)
    {
        var actor = visible ? Player : null;
        _previewStage.ShowCopy(actor?.Node, actor?.Player, visible ? $"{Battle?.Ashley?.BattleSet ?? "battle"}_1" : "");
        _menuItems.UpdateStageCamera();
    }
    void IFieldMenuHost.ShowStatusModel(BattleFighter? fighter, bool isAshley)
    {
        if (fighter is FieldBattle.Combatant c)
            _previewStage.ShowCopy(c.Actor.Node, c.Actor.Player, isAshley ? $"{c.BattleSet}_1" : $"{c.Set}_{FieldPlayer.Idle}");
        else
            _previewStage.Clear();
        _menuItems.UpdateStageCamera();
    }
    bool IFieldMenuHost.EnsureManualAtlas(string imageName)
    {
        if (_manualAtlases.Contains(imageName)) return true;
        if (_content.ScreenTextureIfAny(imageName) is not { } tex) return false;
        _menuOverlay.RegisterTexture($"manual_{imageName}", tex);
        _manualAtlases.Add(imageName);
        return true;
    }

    /// <summary>Whether the field menu (or a window it shows, such as the gadget bag) is open.</summary>
    public bool MenuOpen => _menu.Open;

    /// <summary>The field menu's chosen command row, for the checks.</summary>
    public int MenuRow => _menu.Row;

    /// <summary>STATUS's equipment list or panels while up, and the chosen slot, for the checks.</summary>
    public (int Stage, int Slot) StatusEquipment => _menu.StatusEquipment;

    /// <summary>The map screen's chosen room's name while it is up, for the checks.</summary>
    public string MapRoomName => _menu.MapRoomName;

    /// <summary>The field menu's open page (a command row), or -1 on the command list, for the checks.</summary>
    public int MenuPage => _menu.Page;

    /// <summary>The field's system box, where its messages and the attack readout print.</summary>
    public SystemBoxPresenter SystemBox { get; private set; } = null!;

    private void StepMessage()
    {
        if (_messageFrames > 0 && --_messageFrames == 0) SystemBox.Text = "";
    }

    /// <summary>
    /// The OPTIONS word ([0x80060020]) as far as the port keeps it: 0x40 WEAPON STATUS and 0x80 ARMOR STATUS (MENU8.PRG
    /// 0x80102c0c and 0x80102dbc, ON setting the bit), which let the battle tell of Ashley's gear changes. Both are off in
    /// a new game ("This is the default setting." is OFF's help), and a save keeps the word (MENU7.PRG 0x80106a58 copies
    /// the 32 bytes at 0x80060020 into the save; loading restores them).
    /// </summary>
    public uint Options;

    /// <summary>
    /// BATTLE.PRG's resident clocks, which no room change resets (0 as the game starts): the battle clock ([0x800E8490],
    /// 0 to 719), the limb whose turn it is to mend ([0x800E8494]) and the act clock ([0x800E8498], 0 to 29). The
    /// battle runs them (<see cref="FieldBattle"/>).
    /// </summary>
    public int BattleClock, Mending, ActClock;

    /// <summary>
    /// The vertical blanks a retail frame takes ([0x8005E24C]): 2 (30 frames a second) unless an event's operation F1
    /// sets 4 (0x8007c36c takes only 2 or 4); an action's end and a room's start put it back to 2 (0x8006fc90,
    /// 0x800742c4). The port draws at its own rate; the battle's clocks keep to this one.
    /// </summary>
    public int FrameStep { get => _events.FrameStep; set => _events.FrameStep = value; }

    /// <summary>Whether the HUD is drawn (opcode 58). A new game starts with it off, as the field engine clears it; the opening scene turns it on.</summary>
    public bool HudShown { get; private set; }

    private void StepTimer()
    {
        bool expired = _events.StepTimer();
        ShowTimer();
        if (expired) CheckConditions(0x10);
    }

    private void ShowTimer()
    {
        if (Battle?.Hud is not { } hud) return;
        hud.Timer = _events.CountdownDisplay;
    }

    /// <summary>
    /// Free-look, the first-person view: Ashley stands still and out of sight while the camera looks out from her eyes, 160 units
    /// above her feet. The stick turns the view (32 units a frame across, 24 up and down, up to 0x300 either way),
    /// and the room's first-person parts are drawn while it lasts.
    /// </summary>
    private bool _lookAround { get => _session.LookAround; set => _session.LookAround = value; }
    private float _lookYaw { get => _session.LookYaw; set => _session.LookYaw = value; }
    private float _lookPitch { get => _session.LookPitch; set => _session.LookPitch = value; }
    private const float EyeHeight = 160;

    /// <summary>Whether the view is Ashley's own.</summary>
    public bool LookingAround => _lookAround;

    private void LookAround(EventActor ashley, bool on)
    {
        _lookAround = on;
        _hideFirstPerson = on;
        ashley.Visible = !on;
        // Facing 0 is towards -z and a quarter turn is +x (as the tile in front reads it); the view starts that way.
        _lookYaw = Mathf.PosMod(-ashley.Facing, 4096);
        _lookPitch = 0;
    }


    /// <summary>The tile in front of Ashley: her facing's quadrant is 0 towards -z, 1 -x, 2 +z and 3 +x.</summary>
    private (int X, int Z, int Quadrant) Front(EventActor ashley)
    {
        int quadrant = (((int)ashley.Facing + 0x200) & 0xFFF) >> 10;
        int x = (int)Mathf.Floor(ashley.Position.X / 128), z = (int)Mathf.Floor(ashley.Position.Z / 128);
        return quadrant switch { 0 => (x, z - 1, 0), 1 => (x - 1, z, 1), 2 => (x, z + 1, 2), _ => (x + 1, z, 3) };
    }

    /// <summary>
    /// Cross acts on the tile in front of Ashley: a locked door there, then a chest facing her. A key or sigil
    /// unlocks (setting flag 0x1b6 + its id; a sigil is used up); a chest opens to give its loot, and its opening
    /// sets flag 0x3c0 + its index.
    /// </summary>
    public void Interact(EventActor ashley)
    {
        var (x, z, quadrant) = Front(ashley);
        var nearest = FieldSession.FindInteractableActor(ashley, ToNumeric(ashley.Position), ashley.Facing, Actors.Values,
            a => a.Flags, a => ToNumeric(a.Position), p => ashley.FacingToward(ToGodot(p)));
        // 0x80079c34/0x800a3760 selects an interaction actor within 160 across, 128 vertically and a forward
        // half-turn. Condition 6 (0x800bf17c) compares the acting and selected slots, with no tile argument.
        if (nearest != null) CheckConditions(0x04, participants: (ashley.Id, nearest.Id));
        if (!Controlled || _events.ChainPending) return;
        // BATTLE.PRG 0x80074860 tests type-4 events against the tile ahead before doors and chests.
        CheckConditions(0x04, (x, z));
        if (!Controlled || _events.ChainPending) return;
        if (MoveCrate(ashley, (x, z, quadrant))) return;
        foreach (var value in Document.GetValueOrDefault("locks", new GArray()).AsGodotArray())
        {
            var record = value.AsGodotDictionary();
            var tile = record["tile"].AsGodotArray();
            int tx = tile[0].AsInt32(), tz = tile[1].AsInt32(), span = record["kind"].AsInt32();
            var second = FieldSession.LockSecondTile(tx, tz, span);
            if ((tx, tz) != (x, z) && second != (x, z) || record.GetValueOrDefault("opened", false).AsBool()) continue;
            if (!Unlock(record, true, out string message))
            {
                Message(message);
                PlaySound("effect_101_p128", 127); PlaySound("effect_102_p128", 127);
                return;
            }
            if (message.Length > 0) Message(message);
            record["lock"] = 0;
            PlaySound("effect_29_p128", 127); PlaySound("effect_30_p128", 127);
            // Lock 0 means unlocked, not physically open (0x80073b9c). Byte 9 names a room animation,
            // not a geometry group (0x8008bf98); collision changes after that animation ends (0x8008c200).
            var locks = Document["locks"].AsGodotArray();
            int link = record.GetValueOrDefault("linked", -1).AsInt32();
            var paired = link >= 0 && link < locks.Count && locks[link].AsGodotDictionary().GetValueOrDefault("enabled", false).AsBool() ? locks[link].AsGodotDictionary() : null;
            AfterLid(record, () =>
            {
                foreach (var opened in paired == null ? new[] { record } : new[] { record, paired })
                {
                    opened["opened"] = true;
                    var at = opened["tile"].AsGodotArray();
                    int kind = opened["kind"].AsInt32();
                    for (int part = 0; part < (kind is >= 4 and <= 7 ? 2 : 1); part++)
                    {
                        int dx = part == 0 ? 0 : kind == 5 ? 1 : kind == 7 ? -1 : 0;
                        int dz = part == 0 ? 0 : kind == 4 ? -1 : kind == 6 ? 1 : 0;
                        _collision.ToggleTileBlock(at[0].AsInt32() + dx, at[1].AsInt32() + dz);
                    }
                }
            }, paired);
            return;
        }
        foreach (var value in Document.GetValueOrDefault("chests", new GArray()).AsGodotArray())
        {
            var chest = value.AsGodotDictionary();
            var tile = chest["tile"].AsGodotArray();
            int index = chest["index"].AsInt32();
            if (tile[0].AsInt32() != x || tile[1].AsInt32() != z || index < 0x40 && FlagValue(0x3C0 + index) != 0) continue;
            if (chest["facing"].AsInt32() / 1024 != quadrant) continue;
            // A container (index 0x40 and above) opens on what is stored in every container; its lid opens first.
            if (index >= 0x40) { AfterLid(chest, () => OpenContainer(index)); return; }
            if (chest["lock"].AsInt32() != 0 && !Unlock(chest, false, out string message)) { Message(message); return; }
            chest["lock"] = 0;
            // The chest opens on the gadget bag, which takes what is chosen and leaves the rest in it.
            if (ChestContents(chest).Count == 0) { SetFlag(0x3C0 + index, 1); OpenLid(chest, false); return; }
            AfterLid(chest, () => { FreezeActors(true); OpenChestMenu(chest); });
            return;
        }
    }

    /// <summary>Unlocks with the key or sigil a lock names, when Ashley has it or has used it there before.</summary>
    private bool Unlock(GDictionary record, bool door, out string message) =>
        FieldSession.TryUnlock(record["lock"].AsInt32(), record["key"].AsInt32(), door, Inventory, FlagValue, SetFlag, ItemName, (idx, args) => RetailMessage(idx, args), out message);

    /// <summary>Takes a chest's loot: its items and equipment; returns the message listing them.</summary>
    /// <summary>
    /// A chest's contents as the gadget bag lists them, made once from its loot and kept on the chest so that what is
    /// left stays in it: equipment first (a weapon, blade, grip, shield, gem, then armour), then items with counts.
    /// </summary>
    public GArray ChestContents(GDictionary chest)
    {
        if (chest.TryGetValue("contents", out var kept)) return kept.AsGodotArray();
        var loot = chest["loot"].AsGodotDictionary();
        var contents = new GArray();
        foreach (string kind in new[] { "weapon", "blade", "grip", "shield", "gem" })
            if (loot.TryGetValue(kind, out var record)) contents.Add(new GDictionary { ["kind"] = kind, ["record"] = record });
        foreach (var value in loot.GetValueOrDefault("armour", new GArray()).AsGodotArray()) contents.Add(new GDictionary { ["kind"] = "armour", ["record"] = value });
        foreach (var value in loot.GetValueOrDefault("items", new GArray()).AsGodotArray())
        {
            var item = value.AsGodotDictionary();
            contents.Add(new GDictionary { ["kind"] = "item", ["id"] = item["id"], ["count"] = item["count"] });
        }
        chest["contents"] = contents;
        return contents;
    }

    public static int BagCategory(string kind) => WorkshopRules.BagCategory(kind);
    public int[] BagCounts() => Inventory.BagCounts();

    public GadgetBagEntry BagEntry(JsonObject entry) =>
        FieldInventory.BagEntry(entry, _content.Field.Data("item_help")?["list"] as JsonArray, ItemName);

    public GadgetBagEntry BagEntry(GDictionary entry) =>
        BagEntry(ToJsonObject(entry) ?? new JsonObject());

    public bool TakeFromChest(GDictionary chest, int index)
    {
        var contents = ChestContents(chest);
        if (index < 0 || index >= contents.Count) return false;
        var entry = contents[index].AsGodotDictionary();
        string kind = entry["kind"].AsString();
        int category = BagCategory(kind);
        bool stacking = kind == "item" && Items.GetValueOrDefault(entry["id"].AsInt32()) > 0;
        if (!stacking && BagCounts()[category] >= WorkshopRules.BagLimits[category]) return false;
        if (kind == "item")
        {
            int id = entry["id"].AsInt32();
            Items[id] = Items.GetValueOrDefault(id) + entry["count"].AsInt32();
            if (id >= 458) SetFlag(0x1B6 + id, 1);
        }
        else Equipment.Add(new JsonObject { ["kind"] = kind, ["record"] = ToJsonObject(entry["record"]) ?? new JsonObject() });
        contents.RemoveAt(index);
        if (contents.Count == 0 && chest["index"].AsInt32() >= 0) SetFlag(0x3C0 + chest["index"].AsInt32(), 1);
        return true;
    }

    /// <summary>
    /// A trap tile: the room's trap record there takes effect. A save circle (type 16) is a save point while Ashley
    /// stands on it; any other type is the trap's action (<see cref="FieldBattle.Trap"/>).
    /// </summary>
    public void StepOnTrap((int X, int Z) tile)
    {
        if (_traps.StepOn(tile.X, tile.Z, TrapsCleared, Battle?.Ashley != null) is not { } hit) return;
        if (hit.IsSavePoint) { SavePoint = hit.SavePointLocation; return; }
        if ((_content.Field.Data("trap_actions")?[hit.TrapType.ToString()] as JsonObject) is not { Count: > 0 } action) return;
        Announce(22 + (action["kind"]?.GetValue<int>() ?? 0), action["name"]?.GetValue<string>() ?? "");
        Battle!.Trap(hit.TrapActionId, action["visual"]?.GetValue<int>() ?? 0, RoomDocument?["trap_level"]?.GetValue<int>() ?? 0);
    }

    /// <summary>A pit costs Ashley 20 hit points and returns her to the door she came in by; with 20 or fewer, she dies.</summary>
    private void FallInPit()
    {
        if (Battle?.Ashley is not { } ashley || Player is not { } player) return;
        // Retail has no message for it: the cost shows as a damage number, as any hit does.
        Battle.Strike(ashley, Math.Min(20, ashley.Hp));
        if (ashley.Dead) return;
        player.Position = new Vector3(_arrival.X * 128 + 64, 0, _arrival.Z * 128 + 64);
        if (_arrival.Level >= 2 && _arrival.Level - 2 < _mechanics.Platforms.Count)
        {
            var platform = _mechanics.Platforms[_arrival.Level - 2];
            player.Position = ToGodot(platform.Position) + new Vector3(0, platform.Top + RoomMechanics.PlatformDip[platform.Dip], 0);
        }
        else player.Position = player.Position with { Y = FloorHeight(player.Position) };
        player.Facing = _arrival.Facing;
    }

    /// <summary>A collision tile's attribute word, or 0 outside the room.</summary>
    public long TileAttributes(int x, int z, int level = 0) =>
        level >= 2 ? (level - 2 < _mechanics.Platforms.Count ? _mechanics.Platforms[level - 2].Attributes : 0) : _collision.TileAttributes(x, z);

    /// <summary>
    /// Takes the first door on Ashley's tile whose flag test passes (a door needing a flag value skips while the flag
    /// is below it) and starts leaving by it: the screen fades out at 8 levels a frame, and she walks on if the door
    /// asks her to.
    /// </summary>
    private void EnterDoor((int X, int Z) tile, int level = 0)
    {
        if (FieldSession.FindDoor(RoomDocument, tile, level, Flags) is not { } door) return;
        _door = door;
        Controlled = false;
        // The fade an event set for the next room change (6c), else black at 8 levels a frame; 3 is none.
        var (effect, speed) = _transitionFade;
        _transitionFade = (0, 8);
        FadeScreen(true, effect == 3 ? 255 * EventTicks(1) : Math.Max(1, speed), effect == 1);
    }

    /// <summary>
    /// While the screen fades out Ashley keeps walking on (at half her run) if the door says so; once it is black the
    /// destination room loads with her on its arrival tile, and the screen fades back in.
    /// </summary>
    private void StepDoor()
    {
        var door = _door!;
        if ((door["walk_in"]?.GetValue<bool>() ?? false) && _control != null && Player is { } walker) _control.Step(walker.Facing, true);
        if (Field.ScreenFadeLevel < 1) return;
        _door = null;
        var d = FieldSession.ResolveDoor(door, Zone, AreaRoom(Zone, Map));
        _arrival = (d.DestX, d.DestZ, d.Facing, d.DestLevel);
        _arrivalHalf = d.Half;
        _walkIn = d.WalkIn;
        LoadRoom(d.Zone, d.Map);
        EnteredMarker = d.EnteredMarker;
        // The arriving room's own event may take the screen over; otherwise it fades back in.
        FadeScreen(false, 8, false);
    }

    private void ReadConditions() => _conditions.LoadFromJson(RoomDocument?["conditions"] as JsonArray);

    (int X, int Z) IRoomConditionContext.AshleyTile =>
        Player is { } a ? ((int)Mathf.Floor(a.Position.X / 128), (int)Mathf.Floor(a.Position.Z / 128)) : (-1, -1);
    bool IRoomConditionContext.StandingStill => _control != null && !_control.Moving && Battle is not { Busy: true };
    int IRoomConditionContext.HostileCount => Battle?.HostileCount() ?? 0;
    string IRoomConditionContext.ResolveActor(int value) => (value & 0x1000) != 0 ? "slot:" + (value & 0x1F) : FindById(value) ?? "slot:1";
    bool IRoomConditionContext.IsActorVisible(string id) => Actors.TryGetValue(id, out var actor) && actor.Visible;
    int? IRoomConditionContext.HitPointPercent(string id) =>
        Actors.ContainsKey(id) && Battle != null && Battle.Combatants.ContainsKey(id) ? Battle.HitPointPercent(id) : null;
    bool IRoomConditionContext.IsActorMarked(string id) =>
        Battle != null && Battle.Combatants.TryGetValue(id, out var marked) && marked.Marked;

    private void CheckConditions(int type, (int X, int Z)? interaction = null, (string Source, string Target)? participants = null)
    {
        if (!Controlled || _events.ChainPending || Battle?.GameOver == true) return;
        if (_conditions.Evaluate(Zone, Map, type, this, interaction, participants) is { } triggered) Play(triggered);
    }

    /// <summary>
    /// Places a box anchored to an actor (13) on the 320 by 240 screen: centred above the actor's head, or below it
    /// where there is no room above, kept 4 pixels inside the screen.
    /// </summary>
    private DialogueBoxLayout Anchor(DialogueBoxLayout geometry, EventActor speaker)
    {
        var head = EventActor.RetailSpace * (speaker.Position + new Vector3(0, -210, 0));
        var feet = EventActor.RetailSpace * speaker.Position;
        // Into the 320 by 240 screen, which stands centred in the window at the window's height (or width).
        var (scale, origin) = Pin(GetViewport().GetVisibleRect().Size, 1);
        Vector2 Screen(Vector3 point) => (Field.Camera.UnprojectPosition(point) - origin) / scale;
        int width = geometry.Width, height = geometry.Height;
        var top = Screen(head);
        float x = top.X - width / 2f, y = top.Y - height - 8;
        if (y < 4) y = Screen(feet).Y + 8;
        return geometry with
        {
            X = (int)Math.Clamp(x, 4, 320 - width - 4),
            Y = (int)Math.Clamp(y, 4, 236 - height),
        };
    }

    /// <summary>A retail state flag, as the view holds it.</summary>
    private int FlagValue(int index) => Flags[index];

    /// <summary>Sets a state flag (an unsigned byte), which the running event tests next.</summary>
    private void SetFlag(int index, int value) => Flags[index] = value & 0xFF;

    private void BeginChoice(PresentationReceipt id, DialogueChoose choice)
    {
        if (!_session.BeginChoice(id, choice.Mask, choice.InitialIndex, box => Field.Dialogues.ContainsKey("box" + box), _events.DialogueBoxY, ShowChoice))
            _events.CompleteDialogueChoice(id, null);
    }

    private void StepChoice()
    {
        if (_session.StepChoice(a => Input.IsActionJustPressed(a), ShowChoice) is not var (id, boxes, cursor)) return;
        foreach (int box in boxes) Field.SetDialogueShade("box" + box, Colors.White);
        _events.CompleteDialogueChoice(id, cursor);
    }

    private void ShowChoice(List<int> boxes, int cursor)
    {
        for (int i = 0; i < boxes.Count; i++)
            Field.SetDialogueShade("box" + boxes[i], i == cursor ? Colors.White : new Color(0.5f, 0.5f, 0.5f), i == cursor);
    }

    /// <summary>The actor created with a script id, by the retail lookup.</summary>
    private string? FindById(int id)
    {
        foreach (var actor in Actors.Values) if (actor.Character == id) return actor.Id;
        return null;
    }

    /// <summary>
    /// Places the sky panorama as retail's drawer does (BATTLE.PRG 0x8008ECB4, 0x8009147C): its top row stands on the
    /// 240-line screen at the camera's pitch (an angle of 4096 a turn, upward positive, as the look-at at 0x8007A850
    /// measures it) times the parallax (7e) over 4096, less the event's offset (7b), from the top of the screen.
    /// </summary>
    private void PlaceSky()
    {
        // The engine's dome is the backdrop of a room drawn without its panorama (BATTLE.PRG 0x8008EC48; its sphere,
        // 0x8009820C, is the room document's sky_dome).
        // Retail places the strip by the camera's yaw and pitch (0x8008ECB4, 0x8009147C), 4096 a turn, times the
        // parallax over 4096, less the event's offset; its yaw is measured in retail space, from half a turn of the
        // engine's heading and the other way.
        foreach (var layer in Field.BackgroundLayers)
            Field.SetBackgroundAngles(layer, new Vector2(-_skyParallax.X, _skyParallax.Y), _skyOffset, !_skyVisible, 0.5f, -1);
    }

    private void RunClipMovement(EventActor actor)
    {
        if (actor.Player == null) return;
        string clip = actor.Player.AssignedAnimation;
        var def = _content.Field.Character($"character_{actor.Character:X2}")?.Definition;
        var delta = ActorClipScript.StepMovementFromJson(def, clip, clip.Length > 0 ? actor.ClipFrame(clip) : 0, ref actor.MoveClip, ref actor.MoveFrame);
        if (delta != System.Numerics.Vector3.Zero) actor.Position += ToGodot(delta);
    }

    private void RunClipSounds(EventActor actor)
    {
        if (actor.Player == null || !actor.Visible) return;
        string clip = actor.Player.AssignedAnimation;
        var def = _content.Field.Character($"character_{actor.Character:X2}")?.Definition;
        ActorClipScript.CollectSoundsFromJson(def, clip, clip.Length > 0 ? actor.ClipFrame(clip) : 0, actor.Position.Y,
            ref actor.SoundClip, ref actor.SoundFrame, n => Random.Shared.Next(n), sound => PlayActorSound(actor, $"c{actor.Character:X2}_{sound}_p128"));
    }

    private void RunClipScript(EventActor actor)
    {
        if (actor.Player == null) return;
        string clip = actor.Player.AssignedAnimation;
        var def = _content.Field.Character($"character_{actor.Character:X2}")?.Definition;
        var (nextClip, weaponOut) = ActorClipScript.StepScriptFromJson(def, clip, clip.Length > 0 ? actor.ClipFrame(clip) : 0, Controlled, ref actor.ScriptClip, ref actor.ScriptFrame);
        if (weaponOut is { } shown) actor.WeaponOut = shown;
        if (nextClip != null) actor.Animate(nextClip, 0);
    }



    /// <summary>Gives the event camera to the shared field camera: retail map units become engine units, and the projection distance a field of view.</summary>
    private void ApplyCamera()
    {
        (System.Numerics.Vector3 Eye, System.Numerics.Vector3 Target, float Projection)? effectView = null;
        foreach (var effect in _effects)
            if (effect.View is { } v) { effectView = v; break; }
        var frame = Gameplay.ComputeCameraFrame(
            Controlled, _eventCamera, _eventNear, _eventFar, _hideFirstPerson,
            VisibleLines, Installation.MapConversion.UnitsPerMetre,
            effectView, _lookAround, Player is { } viewer ? ToNumeric(viewer.Position) : null, _lookYaw, _lookPitch, EyeHeight);
        var table = new OrderingTable(Installation.MapConversion.UnitsPerMetre * frame.OrderScale, 1 / 12f, 1 / 16f, 1 / 4f, 1,
            4 / (Installation.MapConversion.UnitsPerMetre * frame.OrderScale), new Rect2(-1048576, -1048576, 2097152, 2097152), float.MaxValue, LastEntry: 2046);
        if (Field.OrderingTable != table) Field.SetOrderingTable(table);
        if (frame.PixelCut != _roomNear)
        {
            _roomNear = frame.PixelCut;
            Field.SetFieldNearCut(frame.PixelCut);
            var groups = Document.GetValueOrDefault("room_groups", new GArray()).AsGodotArray();
            for (int group = 0; group < groups.Count; group++)
                Field.SetModelOrder(group.ToString(), _hideFirstPerson ? ModelOrder.Depth : ModelOrder.Farthest);
        }
        if (Controlled)
        {
            Field.CameraEye = EventActor.RetailSpace * ToGodot(frame.Eye);
            Field.CameraTarget = EventActor.RetailSpace * ToGodot(frame.Target);
            Field.Camera.KeepAspect = Camera3D.KeepAspectEnum.Height;
            Field.Camera.Fov = frame.FovDegrees;
            Field.Camera.Near = frame.Near;
            Field.Camera.Far = frame.Far;
            if (Field.CameraTracks[(int)Wol.Engine.World.CameraPart.Eye].Active || Field.CameraTracks[(int)Wol.Engine.World.CameraPart.Target].Active || Field.CameraAnchor != "")
            {
                Field.StopCameraPoints();
                Field.SetCameraAnchor("");
                Field.CameraEye = EventActor.RetailSpace * ToGodot(Gameplay.Eye);
                Field.CameraTarget = EventActor.RetailSpace * ToGodot(Gameplay.LookAt);
            }
            return;
        }
        if (!_eventCamera) return;
        Field.Camera.KeepAspect = Camera3D.KeepAspectEnum.Height;
        Field.Camera.Near = frame.Near;
        Field.Camera.Far = frame.Far;
    }

    /// <summary>
    /// Draws the room's geometry groups as the retail renderer does. With the cut-away on, a group is drawn only while
    /// its direction mask holds the bit for the camera's octant: its direction from what it looks at, where octant 0
    /// is -z, 2 is +x, 4 is +z and 6 is -x in map space. Scripts may also hide single groups, or the parts marked for
    /// first-person view.
    /// </summary>
    private readonly Wol.Engine.Models.RoomNearFaceCuller _roomFaces = new();

    /// <summary>Keeps each room group's surfaces as converted, with their faces, for <see cref="DropNearFaces"/>.</summary>
    private void ReadRoomFaces(GDictionary document)
    {
        _roomFaces.Clear();
        var models = document["models"].AsGodotArray();
        foreach (var value in document["objects"].AsGodotArray())
        {
            var item = value.AsGodotDictionary();
            int model = item.GetValueOrDefault("model", -1).AsInt32();
            if (model < 0 || model >= models.Count || !Field.Actors.TryGetValue(item["id"].AsInt32().ToString(), out var node)) continue;
            if (node.GetChildCount() == 0 || node.GetChild(0) is not MeshInstance3D view || view.Mesh is not ArrayMesh mesh || mesh.GetBlendShapeCount() > 0) continue;
            var faces = new List<int[]>();
            foreach (var block in models[model].AsGodotDictionary()["blocks"].AsGodotArray())
                foreach (var group in block.AsGodotDictionary()["groups"].AsGodotArray())
                {
                    var surface = group.AsGodotDictionary();
                    if (surface["vertices"].AsGodotArray().Count == 0) continue;
                    if (!surface.ContainsKey("faces")) { faces.Clear(); break; }
                    faces.Add(surface["faces"].AsInt32Array());
                }
            _roomFaces.Register(view, mesh, faces.ToArray());
        }
    }

    /// <summary>Leaves out the room faces retail's GTE/GPU would drop, delegating to <see cref="Wol.Engine.Models.RoomNearFaceCuller"/>.</summary>
    private void DropNearFaces()
    {
        bool staged = _eventCamera && !Controlled;
        _roomFaces.Update(
            Field.Camera,
            staged ? EventProjection : Gameplay.Projection,
            staged ? _eventFar : 4096f,
            staged ? _eventNear : 64f,
            Installation.MapConversion.UnitsPerMetre,
            _hideFirstPerson,
            Wol.Engine.PS1.Ps1GteProjection.Project,
            Wol.Engine.PS1.Ps1GteProjection.GpuDrops);
    }

    private void ShowRoomGroups()
    {
        var back = EventActor.RetailSpace.Basis.Inverse() * Field.Camera.GlobalBasis.Z;
        int octant = (int)Mathf.PosMod(Mathf.Round(Mathf.Atan2(back.X, -back.Z) / (Mathf.Pi / 4)), 8);
        if (_roomGroups == null)
        {
            var groups = Document.GetValueOrDefault("room_groups", new GArray()).AsGodotArray();
            _roomGroups = new (string, bool, int)[groups.Count];
            for (int group = 0; group < groups.Count; group++)
            {
                var entry = groups[group].AsGodotDictionary();
                _roomGroups[group] = (group.ToString(), entry["first_person"].AsBool(), entry["mask"].AsInt32());
            }
        }
        for (int group = 0; group < _roomGroups.Length; group++)
        {
            var (name, firstPerson, mask) = _roomGroups[group];
            if (!Field.Actors.ContainsKey(name)) continue;
            Field.SetActorVisible(name, !_hiddenGroups.Contains(group) && !(_hideFirstPerson && firstPerson) && (!_cutaway || (mask & (1 << octant)) != 0));
        }
    }

    /// <summary>The room's geometry groups as <see cref="ShowRoomGroups"/> reads them each frame (actor name, first-person only, octant mask), read from the document again after it changes.</summary>
    private (string Name, bool FirstPerson, int Mask)[]? _roomGroups;

    public Task PrepareForPresentation()
    {
        Field?.AdvancePresentation();
        Field?.ResetPhysicsInterpolation();
        return Task.CompletedTask;
    }
}
