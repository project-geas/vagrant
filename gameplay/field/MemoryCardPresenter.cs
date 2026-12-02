// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Numerics;
using Wol.Engine.Display;
using Wol.Engine.Imaging;
using Wol.Games.Vagrant.Installation;

namespace Wol.Games.Vagrant.Field;

/// <summary>Portable summary of one memory-card save slot for <see cref="MemoryCardPresenter"/>.</summary>
public sealed record MemoryCardSlotSummary(
    int Location,
    string LocationName,
    int MapPercent,
    int SaveCount,
    int ClearCount,
    long Frames,
    int Hp,
    int MaxHp,
    int Mp,
    int MaxMp);

/// <summary>
/// Portable 2D overlay presenter for the memory card SAVE/LOAD screens, driving an <see cref="OverlayLayer"/>
/// from <see cref="MemoryCardState"/> and <see cref="MemoryCardSlotSummary"/> with zero Godot references.
/// </summary>
public sealed class MemoryCardPresenter
{
    private static readonly Rgba32 BlueBright = new(0, 65, 107, 255), BlueDark = new(0, 5, 51, 255);
    private static readonly Rgba32 TealBright = new(25, 130, 108, 255), TealDark = new(1, 40, 38, 255);
    private static readonly Rgba32 Dim = new(80, 110, 170, 255), White = new(255, 255, 255, 255);
    private static readonly Rgba32 Black = new(0, 0, 0, 255), Shadow = new(0, 0, 0, 128);
    private static readonly Rgba32 GaugeBg = new(0, 40, 64, 255), HpColour = new(45, 224, 207, 255), MpColour = new(220, 120, 159, 255), GaugeTip = new(255, 240, 158, 255);

    private static Rgba32 Lerp(Rgba32 a, Rgba32 b, float t) => new(
        (byte)Math.Clamp(MathF.Round(a.Red + (b.Red - a.Red) * t), 0, 255),
        (byte)Math.Clamp(MathF.Round(a.Green + (b.Green - a.Green) * t), 0, 255),
        (byte)Math.Clamp(MathF.Round(a.Blue + (b.Blue - a.Blue) * t), 0, 255),
        (byte)Math.Clamp(MathF.Round(a.Alpha + (b.Alpha - a.Alpha) * t), 0, 255));

    private static Rgba32 BarColour(int outer, int inner) =>
        Lerp(Lerp(BlueBright, TealBright, inner / 8f), Lerp(BlueDark, TealDark, inner / 8f), outer / 8f);

    public static Vector2? CursorAt(MemoryCardState state) => state.Stage switch
    {
        MemoryCardStage.Slots => new Vector2(180, (state.Slot + 2) * 16 + 10),
        MemoryCardStage.Files => new Vector2(24, state.Slot * 40 + 62),
        MemoryCardStage.Overwrite when state.Settled() => new Vector2(0, state.Confirm * 16 + 10),
        _ => null,
    };

    public void Compose(
        OverlayLayer layer,
        MemoryCardState state,
        MemoryCardSlotSummary?[] files,
        bool hasBackdrop,
        string emptyLabel,
        string newSaveLabel,
        DialogueConversion.FontSheet? systemFont = null)
    {
        layer.Clear();
        if (!state.Open) return;

        if (hasBackdrop)
        {
            layer.Pin(OverlayPin.Stretch);
            layer.Rect(0, 0, 320, 240, Black);
            layer.Pin(OverlayPin.Center);
            layer.Sprite("backdrop", 0, 0, 192, 240, 64, 0, 192, 240);
        }

        var elements = state.Elements;
        for (int id = 0; id < elements.Length; id++)
        {
            if (elements[id] is not { } e || e.Motion == MemoryCardMotion.Off) continue;
            if (e.File >= 0 && (e.Y < 72 || e.Y > 152)) continue;
            layer.Pin(e.File >= 0 ? OverlayPin.Center : id is 3 or 4 ? OverlayPin.Left : OverlayPin.Right);
            layer.Rect(e.X + 2, e.Y + 2, e.Width, e.Height, Shadow);
            layer.Gradient(e.X, e.Y, e.Width, e.Height, BarColour(8 - e.Outer, e.Inner), BarColour(e.Outer, e.Inner));
            Print(layer, e.Text, e.X + 6, e.Y, White, systemFont);
            if (e.File >= 0) ComposeFile(layer, state, e, files[e.File], emptyLabel, newSaveLabel, systemFont);
        }

        layer.Pin(OverlayPin.Stretch);
        for (int i = 1; i < 4; i++)
            layer.Rect(0, 187 - i, 320, 1, new Rgba32(0, 0, 0, (byte)MathF.Round((1f - i * 0.25f) * 255f)));
        layer.Rect(0, 187, 320, 60, Black);

        layer.Pin(OverlayPin.Left);
        layer.Sprite("labels", 64, 145, 33, 7, 10, 181, 33, 7);

        if (CursorAt(state) is { } at)
        {
            int pulse = state.Frames & 15;
            float bright = 1f + (pulse switch { 0 => 0, 1 => 56, 2 => 112, _ => 128 - 8 * pulse }) / 128f;
            layer.Pin(state.Stage == MemoryCardStage.Overwrite ? OverlayPin.Left : state.Stage == MemoryCardStage.Slots ? OverlayPin.Right : OverlayPin.Center);
            layer.Sprite("cursor", 32, 48, 16, 16, at.X, at.Y, 16, 16, new Vector4(bright, bright, bright, 1f));
        }

        layer.Pin(OverlayPin.Left);
        Print(layer, state.Message, 16, 192, White, systemFont);
    }

    private static void Print(OverlayLayer layer, string text, float x, float y, Rgba32 colour, DialogueConversion.FontSheet? systemFont)
    {
        if (text.Length == 0) return;
        var lines = text.Split('\n');
        var tint = new Vector4(colour.Red / 255f, colour.Green / 255f, colour.Blue / 255f, colour.Alpha / 255f);
        for (int i = 0; i < lines.Length; i++)
            if (systemFont != null) systemFont.Draw(layer, "system_font", lines[i], x, y + 13 * i, tint);
            else layer.Text("system", lines[i], x, y + 12 + 13 * i, 12, colour);
    }

    private static void Digits(OverlayLayer layer, int value, int places, float x, float y)
    {
        for (int divisor = (int)Math.Pow(10, places - 1); divisor > 0; divisor /= 10, x += 5)
            layer.Sprite("digits", value / divisor % 10 * 6, 0, 6, 10, x, y, 6, 10);
    }

    private static void ComposeFile(OverlayLayer layer, MemoryCardState state, MemoryCardElement e, MemoryCardSlotSummary? save, string emptyLabel, string newSaveLabel, DialogueConversion.FontSheet? systemFont)
    {
        float x = e.X, y = e.Y;
        int location = save == null ? state.Saving ? -1 : -5 : save.Location - 1;
        if (location >= 48) location = -3;
        float cellX = location < 0 ? 0 : 64 * (1 + ((location >> 3) & 1) + 2 * ((location >> 4) & 3));
        float cellY = location < 0 ? (~location) * 32 : (location & 7) * 32;
        float shade = (128 - (8 - e.Outer) * 8) / 128f;
        layer.Sprite("pictures", cellX, cellY, 64, 32, x - 64, y, 64, 32, new Vector4(shade, shade, shade, 1f));
        layer.Sprite("digits", 242, 0, 13, 8, x - 22, y, 13, 8);
        Digits(layer, e.File + 1, 2, x - 9, y);
        if (save == null)
        {
            Print(layer, state.Saving ? newSaveLabel : emptyLabel, x + 6, y + 10, state.Saving ? White : Dim, systemFont);
            return;
        }
        Print(layer, save.LocationName, x + 6, y + 4, White, systemFont);
        float line = y + 4;
        layer.Sprite("words", 224, 120, 17, 8, 172, line, 17, 8);
        layer.Sprite("digits", 248, 8, 3, 8, 189, line, 3, 8);
        Digits(layer, save.MapPercent, save.MapPercent == 100 ? 3 : 2, 192, line);
        layer.Sprite("labels", 170, 76, 10, 10, save.MapPercent == 100 ? 207 : 202, line - 1, 10, 10);
        layer.Sprite("words", 128, 56, 22, 8, 217, line, 22, 8);
        layer.Sprite("digits", 248, 8, 3, 8, 239, line, 3, 8);
        Digits(layer, save.SaveCount, 4, 242, line);
        layer.Sprite("words", 224, 112, 26, 8, 267, line, 26, 8);
        layer.Sprite("digits", 248, 8, 3, 8, 293, line, 3, 8);
        Digits(layer, save.ClearCount, 2, 296, line);
        line += 13;
        long seconds = save.Frames / 60;
        int hours = (int)Math.Min(100, seconds / 3600);
        layer.Sprite("words", 104, 56, 19, 8, 240, line, 19, 8);
        Digits(layer, hours, hours == 100 ? 3 : 2, hours == 100 ? 263 : 268, line);
        layer.Sprite("digits", 248, 8, 3, 8, 279, line, 3, 8);
        Digits(layer, (int)(seconds / 60 % 60), 2, 282, line);
        layer.Sprite("digits", 248, 8, 3, 8, 293, line, 3, 8);
        Digits(layer, (int)(seconds % 60), 2, 296, line);
        Gauge(layer, 88, line, 0, save.Hp, save.MaxHp);
        Gauge(layer, 158, line, 1, save.Mp, save.MaxMp);
    }

    private static void Gauge(OverlayLayer layer, float x, float y, int stat, int value, int maximum)
    {
        int fill = maximum > 0 ? (value * 64 + maximum - 1) / maximum : 0;
        var colour = stat == 0 ? HpColour : MpColour;
        var near = Lerp(colour, GaugeTip, fill / 64f);
        layer.Rect(x, y + 8, 66, 5, GaugeBg);
        if (fill > 0) layer.Gradient(x + 1, y + 9, fill, 3, near, colour);
        if (stat == 0) layer.Sprite("labels", 144, 0, 16, 9, x, y, 16, 9);
        else layer.Sprite("labels", 160, 0, 18, 9, x, y, 18, 9);
        string valStr = value.ToString(), maxStr = maximum.ToString();
        float at = x + 1 - valStr.Length * 6 + 55 - maxStr.Length * 5;
        foreach (char digit in valStr) { layer.Sprite("digits", (digit - '0') * 8 + 64, 0, 7, 12, at, y - 1, 7, 12); at += 6; }
        layer.Sprite("digits", 32, 9, 5, 7, at + 1, y, 5, 7);
        at += 6;
        foreach (char digit in maxStr) { layer.Sprite("digits", (digit - '0') * 6, 0, 6, 10, at, y, 6, 10); at += 5; }
    }

    public static void ComposeGlow(OverlayLayer layer, MemoryCardState state)
    {
        layer.Clear();
        int chosen = state.ChosenFileIndex;
        if (!state.Open || chosen > 4 || state.Elements[5 + chosen] is not { } e) return;
        float y = e.Y;
        if (y < 72 || y > 152) return;
        layer.Pin(OverlayPin.Center);
        var black = new Rgba32(0, 0, 0, 255);
        if (state.Stage == MemoryCardStage.Saving)
        {
            float front = 64 + (320 + 16 - 64) * state.StageFrames / (float)(state.Saving ? MemoryCardState.SaveFrames : MemoryCardState.LoadFrames);
            var pink = state.Saving ? new Rgba32(255, 0, 127, 255) : new Rgba32(224, 255, 0, 255);
            float left = MathF.Max(64, front - 48);
            layer.Gradient(left, y, front - left, 32, black, pink);
            layer.Gradient(front, y, 16, 32, pink, black);
        }
        else if (state.Stage == MemoryCardStage.Saved && state.StageFrames <= 16 && state.Result > 0)
        {
            int k = state.StageFrames - 1;
            int c = k switch { 0 => 56, 1 => 112, _ => Math.Max(0, 120 - 8 * k) };
            var flash = state.Saving ? new Rgba32((byte)c, 0, (byte)(c / 2), 255) : new Rgba32((byte)(c - c / 8), (byte)c, 0, 255);
            layer.Gradient(64, y - 8, 256, 8, black, flash, vertical: true);
            layer.Rect(64, y, 256, 32, flash);
            if (y + 32 < 184)
            {
                float h = MathF.Min(8, 184 - y - 32);
                layer.Gradient(64, y + 32, 256, h, flash, Lerp(flash, black, h / 8f), vertical: true);
            }
        }
    }
}

/// <summary>
/// Portable memory-card screen controller driving <see cref="MemoryCardState"/> and <see cref="MemoryCardPresenter"/>
/// over main and additive-glow <see cref="IScreenOverlay"/>s.
/// </summary>
public sealed class MemoryCardController<TSave> where TSave : class
{
    private readonly MemoryCardState _state = new();
    private readonly MemoryCardPresenter _presenter = new();
    private readonly OverlayLayer _layer = new() { VirtualWidth = 320f, VirtualHeight = 224f, PixelAspect = 14f / 15f };
    private readonly OverlayLayer _glowLayer = new() { VirtualWidth = 320f, VirtualHeight = 224f, PixelAspect = 14f / 15f };
    private readonly IScreenOverlay _overlay;
    private readonly IScreenOverlay _glowOverlay;
    private readonly System.Text.Json.Nodes.JsonArray? _strings;
    private readonly bool _hasBackdrop;
    private readonly Func<int, int, Func<int, string>, (int Generation, MemoryCardSlotSummary Summary, TSave Raw)?> _readSlot;
    private readonly Func<int, int, int, TSave?, bool>? _writeSlot;
    private readonly TSave?[] _files = new TSave?[5];
    private readonly MemoryCardSlotSummary?[] _summaries = new MemoryCardSlotSummary?[5];

    public Action<int>? Sound;
    public TSave? Loaded { get; private set; }
    public TSave? SaveData;
    private readonly DialogueConversion.FontSheet? _systemFont;

    public MemoryCardController(
        IScreenOverlay overlay,
        IScreenOverlay glowOverlay,
        System.Text.Json.Nodes.JsonArray? strings,
        bool hasBackdrop,
        Func<int, int, Func<int, string>, (int Generation, MemoryCardSlotSummary Summary, TSave Raw)?> readSlot,
        Func<int, int, int, TSave?, bool>? writeSlot = null,
        DialogueConversion.FontSheet? systemFont = null)
    {
        _overlay = overlay;
        _glowOverlay = glowOverlay;
        _strings = strings;
        _hasBackdrop = hasBackdrop;
        _readSlot = readSlot;
        _writeSlot = writeSlot;
        _systemFont = systemFont;
    }

    public bool Open => _state.Open;
    public string Showing => _state.Open ? _state.Showing : "";

    private string Text(int index) =>
        _strings != null && index >= 0 && index < _strings.Count
            ? RetailText.Fill(_strings[index] as System.Text.Json.Nodes.JsonObject)
            : "";

    public void OpenSave(int location, bool access = false)
    {
        Array.Clear(_files);
        Array.Clear(_summaries);
        _state.OpenSave(location, access, Text);
        Redraw();
    }

    public void OpenLoad(bool fadeOut)
    {
        Loaded = null;
        Array.Clear(_files);
        Array.Clear(_summaries);
        _state.OpenLoad(fadeOut, Text);
        Redraw();
    }

    public int Step(Func<string, bool> pressed)
    {
        if (!_state.Open) return _state.Result;
        int result = _state.Step(
            pressed,
            Text,
            Sound,
            readCardSlot: (card, slot) =>
            {
                var entry = _readSlot(card, slot, Text);
                if (entry == null)
                {
                    _files[slot - 1] = null;
                    _summaries[slot - 1] = null;
                    return null;
                }
                _files[slot - 1] = entry.Value.Raw;
                _summaries[slot - 1] = entry.Value.Summary;
                return entry.Value.Generation;
            },
            writeCardSlot: _writeSlot != null
                ? (card, slot, location) => _writeSlot(card, slot, location, SaveData)
                : null,
            onLoaded: (_, fileIndex) => Loaded = _files[fileIndex]);
        if (!_state.Open)
        {
            _overlay.ClearLayer("memory_card");
            _glowOverlay.ClearLayer("memory_card_glow");
            return result;
        }
        Redraw();
        return 0;
    }

    private void Redraw()
    {
        _presenter.Compose(_layer, _state, _summaries, _hasBackdrop, Text(19), Text(20), _systemFont);
        if (_state.FadeAlpha > 0f)
        {
            _layer.Pin(OverlayPin.Stretch);
            _layer.Rect(0, 0, 320f, 224f, new Rgba32(0, 0, 0, (byte)Math.Clamp((int)MathF.Round(_state.FadeAlpha * 255f), 0, 255)));
        }
        _overlay.SetLayer("memory_card", _layer);
        if (_state.FadeAlpha > 0f)
            _glowOverlay.ClearLayer("memory_card_glow");
        else
        {
            MemoryCardPresenter.ComposeGlow(_glowLayer, _state);
            _glowOverlay.SetLayer("memory_card_glow", _glowLayer);
        }
    }
}
