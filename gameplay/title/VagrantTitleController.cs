// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using System.Numerics;
using System.Text.Json.Nodes;
using Wol.Engine.Display;
using Wol.Engine.Host;
using Wol.Engine.Imaging;
using Wol.Games.Vagrant.Audio;
using Wol.Games.Vagrant.Field;
using Wol.Games.Vagrant.Installation;
using Wol.Games.Vagrant.Runtime;

namespace Wol.Games.Vagrant.Title;

/// <summary>
/// 100% Godot-free controller for Vagrant Story's boot logos, opening STR movie, title menu wheel,
/// memory-card load/clear-save flow, and settings/demo handoffs over <see cref="IGameHost"/>.
/// </summary>
public sealed class VagrantTitleController : ITitleHost, IDisposable
{
    private static readonly (string Action, TitlePad Button)[] Buttons =
    {
        ("ps_up", TitlePad.Up), ("ps_down", TitlePad.Down), ("ps_left", TitlePad.Left), ("ps_right", TitlePad.Right),
        ("ps_circle", TitlePad.Circle), ("ps_cross", TitlePad.Cross),
        ("ps_start", TitlePad.Start), ("ps_select", TitlePad.Select), ("ps_l1", TitlePad.L1), ("ps_r1", TitlePad.R1), ("ps_l2", TitlePad.L2), ("ps_r2", TitlePad.R2),
    };

    private const float PixelAspect = 2.3125f * 3f / 4f / 1.99f;

    private readonly IGameHost _host;
    private readonly FieldContent _content;
    private readonly string _savesRoot;
    private readonly Action<int, int, JsonObject?, bool> _onLaunchField;

    private readonly IScreenOverlay _backdropOverlay;
    private readonly IScreenOverlay _glowOverlay;
    private readonly IScreenOverlay _opaqueOverlay;
    private readonly IScreenOverlay _additiveOverlay;
    private readonly IScreenOverlay _darkenOverlay;
    private readonly IScreenOverlay _cardsOverlay;
    private readonly IScreenOverlay _cardsGlowOverlay;

    private readonly OverlayLayer _backdropLayer = new() { VirtualWidth = 512f, VirtualHeight = 448f, PixelAspect = PixelAspect };
    private readonly OverlayLayer _bootLayer = new() { VirtualWidth = 320f, VirtualHeight = 224f, PixelAspect = PixelAspect };
    private readonly OverlayLayer _darkenLayer = new() { VirtualWidth = 512f, VirtualHeight = 448f, PixelAspect = 1f };

    private readonly VagrantSoundDriver _driver;
    private readonly TitleFlow _flow;
    private readonly TitleMenuPresenter _menuPresenter;
    private readonly MemoryCardController<JsonObject> _cards;

    private readonly (float X, float Y, float W, float H) _publisherRect;
    private readonly (float X, float Y, float W, float H) _developerRect;
    private readonly (float X, float Y, float W, float H) _copyrightRect;
    private readonly (float X, float Y, float W, float H) _panelRect;
    private readonly (float W, float H) _bgSize;

    private bool _demoActive;
    private bool _disposed;

    public VagrantTitleController(
        IGameHost host,
        FieldContent content,
        JsonObject? pendingClearSave,
        Action<int, int, JsonObject?, bool> onLaunchField)
    {
        _host = host;
        _content = content;
        _savesRoot = VagrantApp.SavesRootOverride ?? Path.Combine(host.UserDataRoot, "saves");
        _onLaunchField = onLaunchField;

        _backdropOverlay = host.CreateScreenOverlay("TitleBackdrop", 2);
        _glowOverlay = host.CreateScreenOverlay("TitleGlow", 3, OverlayBlend.Add);
        _opaqueOverlay = host.CreateScreenOverlay("TitleOpaque", 4);
        _additiveOverlay = host.CreateScreenOverlay("TitleAdditive", 5, OverlayBlend.Add);
        _darkenOverlay = host.CreateScreenOverlay("TitleDarken", 6, OverlayBlend.Subtract);
        _cardsOverlay = host.CreateScreenOverlay("TitleCards", 20);
        _cardsGlowOverlay = host.CreateScreenOverlay("TitleCardsGlow", 21, OverlayBlend.Add);

        var layout = content.Data("title_layout") ?? throw new InvalidDataException("Missing title_layout.");
        var pub = content.Image("publisher")!;
        var dev = content.Image("developer")!;
        var bg = content.Image("title_background")!;
        var panel = content.Image("title_panel")!;
        var copyright = content.Image("title_copyright")!;

        _backdropOverlay.RegisterAtlas("publisher", pub);
        _backdropOverlay.RegisterAtlas("developer", dev);
        _backdropOverlay.RegisterAtlas("title_background", bg);
        _backdropOverlay.RegisterAtlas("title_panel", panel);
        _backdropOverlay.RegisterAtlas("title_copyright", copyright);

        static (float X, float Y) Pt(JsonNode node) => ((float)(int)node[0]!, (float)(int)node[1]!);
        var pubO = Pt(layout["publisher_origin"]!);
        var devO = Pt(layout["developer_origin"]!);
        var copO = Pt(layout["copyright_origin"]!);
        var panO = Pt(layout["panel_origin"]!);

        _publisherRect = (pubO.X, pubO.Y, pub.Width, pub.Height);
        _developerRect = (devO.X, devO.Y, dev.Width, dev.Height);
        _copyrightRect = (copO.X, copO.Y - TitleMenuState.DisplayTop, copyright.Width, copyright.Height);
        _panelRect = (panO.X, panO.Y - TitleMenuState.DisplayTop, panel.Width, panel.Height);
        _bgSize = (bg.Width, bg.Height);

        var palettesJson = layout["palettes"]!.AsArray();
        var palettes = new ushort[palettesJson.Count][];
        for (int i = 0; i < palettes.Length; i++)
        {
            var colours = palettesJson[i]!.AsArray();
            palettes[i] = new ushort[colours.Count];
            for (int j = 0; j < colours.Count; j++) palettes[i][j] = (ushort)(int)colours[j]!;
        }

        int wordCount = layout["words"]!.AsArray().Count;
        var indexPlanes = new RasterImage[wordCount];
        var glowRects = new (float X, float Y, float W, float H)[wordCount];
        for (int i = 0; i < wordCount; i++)
        {
            var wordImg = content.Image($"title_word_{i}")!;
            indexPlanes[i] = ToLuminancePlane(wordImg);
            var glowImg = content.Image($"title_glow_{i}")!;
            _glowOverlay.RegisterAtlas($"glow_{i}", glowImg);
            var glow = layout["glows"]![i]!;
            glowRects[i] = ((int)glow["x"]!, (int)glow["y"]!, glowImg.Width, glowImg.Height);
        }

        _driver = new VagrantSoundDriver(host.CreatePs1AudioSandbox, host.CreatePcmAudioOutput(VagrantSoundDriver.SampleRate, 0.15f));
        try
        {
            _driver.Boot(
                content.Read("SLUS_010.40"),
                content.Read("SOUND/WAVE0000.DAT"),
                content.Read("SOUND/WAVE0005.DAT"),
                content.Read("SOUND/WAVE0200.DAT"),
                content.Read("SE/EFFECT00.DAT"));
        }
        catch (Exception error) when (error is IOException or InvalidDataException) { }

        BindCardAtlas("pictures", "memory_card_pictures");
        BindCardAtlas("digits", "hud_digits");
        BindCardAtlas("words", "hud_page_848");
        BindCardAtlas("labels", "hud_labels");
        BindCardAtlas("cursor", "hud_cursor");
        bool hasCardBg = BindCardAtlas("backdrop", "item_menu_backdrop");
        var cardSystemFont = content.Data("system_font") is JsonObject csf && BindCardAtlas("system_font", "system_font_image")
            ? new DialogueConversion.FontSheet(csf)
            : null;
        var cardStrings = content.Data("memory_card")?["strings"] as JsonArray;
        _cards = new MemoryCardController<JsonObject>(
            _cardsOverlay, _cardsGlowOverlay, cardStrings, hasCardBg,
            readSlot: (card, slot, text) =>
            {
                var file = SaveCardStore.ReadCard(_savesRoot, card, slot);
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
            writeSlot: (card, slot, location, saveData) =>
                saveData != null && SaveCardStore.WriteCard(_savesRoot, card, slot, location, saveData) > 0,
            systemFont: cardSystemFont);
        _cards.SaveData = pendingClearSave;

        _flow = new TitleFlow(this, palettes, pendingClearSave != null);
        _cards.Sound = _flow.PlaySound;
        _menuPresenter = new TitleMenuPresenter(_flow.Menu, _glowOverlay, _opaqueOverlay, _additiveOverlay, indexPlanes, glowRects);
    }

    public TitleFlow Flow => _flow;
    public TitleMenuState Menu => _flow.Menu;
    public string Screen => _flow.Stage switch
    {
        TitleStage.Publisher => "publisher", TitleStage.Developer => "developer", TitleStage.Intro => "intro", TitleStage.Menu => "menu",
        TitleStage.ClearSave => "clear_save", TitleStage.NewGame => "new_game", TitleStage.Field => "field", TitleStage.Continue => "continue", _ => "attract",
    };
    public int MenuSounds => _flow.MenuSounds;
    public bool MonoSound => _host.AudioMono;
    public bool Vibration => VibrationDriver.Enabled;
    public bool SettingsOpen => _host.SettingsOpen;
    public int SelectedItem => _flow.SelectedItem;
    public string CardStage => _cards.Showing;
    public long Frame => _flow.Frame;
    public string Failure => _flow.Failure;
    public bool NoticeVisible => _flow.Failure.Length > 0;
    public bool MusicPlaying => _flow.MusicPlaying;
    public double MusicPosition => _host.VideoPosition;
    public (int Zone, int Map)? ActiveDemo { get; private set; }
    public Func<bool>? DemoFinishedCheck;
    public Func<string>? DemoFailureCheck;
    public Action? OnEndDemo;

    public void Process(double delta)
    {
        if (_disposed) return;
        _driver.Advance(delta);
    }

    public void PhysicsProcess(double delta)
    {
        if (_disposed) return;
        TitlePad raw = TitlePad.None;
        foreach (var (action, button) in Buttons)
            if (_host.IsActionPressed(action)) raw |= button;
        _flow.Tick(raw);
        if (_disposed) return;
        SyncPresentation();
    }

    private void SyncPresentation()
    {
        if (_disposed) return;
        bool notice = _flow.Failure.Length > 0;
        _host.SetNoticeText(_flow.Failure);
        if (!_flow.Visible)
        {
            _backdropOverlay.ClearLayer("title_backdrop");
            _glowOverlay.ClearLayer("title_glow");
            _opaqueOverlay.ClearLayer("title_opaque");
            _additiveOverlay.ClearLayer("title_additive");
            _darkenOverlay.ClearLayer("title_darken");
            _host.SetStageLayout(showVideo: false, show2DScreen: false, showNotice: notice, showFrame: false, showField: false, showScenePicture: false);
            return;
        }
        if (_flow.Canvas == TitleCanvas.Boot)
        {
            _glowOverlay.ClearLayer("title_glow");
            _opaqueOverlay.ClearLayer("title_opaque");
            _additiveOverlay.ClearLayer("title_additive");
            _darkenOverlay.ClearLayer("title_darken");
            _host.SetStageLayout(showVideo: _flow.VideoVisible, show2DScreen: false, showNotice: notice, showFrame: _flow.VideoVisible, showField: false, showScenePicture: false);
            if (_flow.Logo != TitleLogo.None)
            {
                _bootLayer.Clear();
                _bootLayer.Pin(OverlayPin.Center);
                var (id, rect) = _flow.Logo == TitleLogo.Publisher ? ("publisher", _publisherRect) : ("developer", _developerRect);
                float a = _flow.LogoLevel;
                _bootLayer.Sprite(id, 0, 0, rect.W, rect.H, rect.X, rect.Y, rect.W, rect.H, new Vector4(a, a, a, 1f));
                _backdropOverlay.SetLayer("title_backdrop", _bootLayer);
            }
            else _backdropOverlay.ClearLayer("title_backdrop");
            return;
        }
        _host.SetStageLayout(showVideo: false, show2DScreen: false, showNotice: notice, showFrame: false, showField: false, showScenePicture: false);
        _backdropLayer.Clear();
        _backdropLayer.Pin(OverlayPin.Center);
        _backdropLayer.Sprite("title_background", 0, 0, _bgSize.W, _bgSize.H, 0, 0, _bgSize.W, _bgSize.H);
        if (_flow.CopyrightAlpha > 0f)
            _backdropLayer.Sprite("title_copyright", 0, 0, _copyrightRect.W, _copyrightRect.H, _copyrightRect.X, _copyrightRect.Y, _copyrightRect.W, _copyrightRect.H, new Vector4(1f, 1f, 1f, _flow.CopyrightAlpha));
        if (_flow.PanelAlpha > 0f)
            _backdropLayer.Sprite("title_panel", 0, 0, _panelRect.W, _panelRect.H, _panelRect.X, _panelRect.Y, _panelRect.W, _panelRect.H, new Vector4(1f, 1f, 1f, _flow.PanelAlpha));
        _backdropOverlay.SetLayer("title_backdrop", _backdropLayer);
        _menuPresenter.Redraw();
        _darkenLayer.Clear();
        if (_flow.Darkening > 0f)
        {
            byte level = (byte)Math.Clamp((int)MathF.Round(_flow.Darkening * 255f), 0, 255);
            _darkenLayer.Pin(OverlayPin.Stretch);
            _darkenLayer.Rect(0, 0, 512f, 448f, new Rgba32(level, level, level, 255));
        }
        _darkenOverlay.SetLayer("title_darken", _darkenLayer);
    }

    public void NotifyDemoFinished() => _demoActive = false;

    private bool BindCardAtlas(string id, string name)
    {
        if (_content.Image(name) is not { } img) return false;
        _cardsOverlay.RegisterAtlas(id, img);
        return true;
    }

    private static RasterImage ToLuminancePlane(RasterImage src)
    {
        if (src.Format == RasterFormat.Luminance8) return src;
        var plane = new byte[src.Width * src.Height];
        for (int i = 0; i < plane.Length; i++)
            plane[i] = src.Pixels[i * 4];
        return new RasterImage(src.Width, src.Height, RasterFormat.Luminance8, plane);
    }

    // --- ITitleHost implementation ---
    bool ITitleHost.HasSave => SaveCardStore.ReadNewest(_savesRoot) != null;
    bool ITitleHost.MonoSound { get => _host.AudioMono; set => _host.AudioMono = value; }
    bool ITitleHost.Vibration { get => VibrationDriver.Enabled; set => VibrationDriver.Enabled = value; }
    bool ITitleHost.MusicPlaying => _host.VideoPlaying;
    bool ITitleHost.SettingsOpen => _host.SettingsOpen;
    void ITitleHost.OpenSettings() => _host.OpenSettings();
    void ITitleHost.PlayIntro() => _host.PlayPs1StrVideo(_content.DiscFile("MOV/TITLE.STR"));
    void ITitleHost.StopMusic() => _host.StopVideo();
    void ITitleHost.PlaySound(int id, int voice, int pan, int volume) => _driver.PlayResident(id, voice, pan, volume);
    void ITitleHost.PreviewVibration(float weak, float strong, float seconds) => _host.SetJoyVibration(weak, strong, seconds);
    void ITitleHost.OpenLoad() => _cards.OpenLoad(fadeOut: true);
    void ITitleHost.OpenClearSave(int location) => _cards.OpenSave(location);

    TitleCardResult ITitleHost.StepCards(TitlePad pressed)
    {
        int result = _cards.Step(action => Array.Find(Buttons, b => b.Action == action) is var (_, button)
            && button != TitlePad.None && (pressed & button) != 0);
        return result == 0 ? TitleCardResult.Pending : result < 0 ? TitleCardResult.Cancelled
            : _cards.Loaded != null ? TitleCardResult.Loaded : TitleCardResult.Saved;
    }

    void ITitleHost.CloseClearSave() => _cards.SaveData = null;

    void ITitleHost.ResumeGame()
    {
        var save = _cards.Loaded ?? throw new InvalidOperationException("The card UI reported a load without a saved game.");
        _onLaunchField(save["zone"]?.GetValue<int>() ?? 1, save["map"]?.GetValue<int>() ?? 0, save, false);
    }

    void ITitleHost.StartNewGame() => _onLaunchField(1, 0, null, false);

    void ITitleHost.StartDemo(int zone, int map)
    {
        _demoActive = true;
        ActiveDemo = (zone, map);
        _onLaunchField(zone, map, null, true);
    }

    bool ITitleHost.DemoFinished => DemoFinishedCheck?.Invoke() ?? !_demoActive;
    string ITitleHost.DemoFailure => DemoFailureCheck?.Invoke() ?? "";
    void ITitleHost.EndDemo()
    {
        _demoActive = false;
        ActiveDemo = null;
        OnEndDemo?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.StopVideo();
        _driver.Dispose();
        _backdropOverlay.ClearLayer("title_backdrop");
        _glowOverlay.ClearLayer("title_glow");
        _opaqueOverlay.ClearLayer("title_opaque");
        _additiveOverlay.ClearLayer("title_additive");
        _darkenOverlay.ClearLayer("title_darken");
        _cardsOverlay.ClearLayer("memory_card");
        _cardsGlowOverlay.ClearLayer("memory_card_glow");
    }
}
