// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Numerics;
using Wol.Engine.Display;
using Wol.Engine.Imaging;
using Wol.Games.Vagrant.Field;
using Wol.Games.Vagrant.Installation;

namespace Wol.Games.Vagrant.Battle;

/// <summary>Projected screen-space damage number for <see cref="BattleHudPresenter"/>.</summary>
public readonly record struct HudDamageNumber(Vector2 ScreenPos, int Value, int Age);

/// <summary>
/// Portable 2D overlay presenter for Vagrant Story's 320×224 field battle HUD (BATTLE.PRG 0x800CA2EC).
/// Emits HP/MP/RISK bars, digits, limb silhouette, BATTLE MODE banner, timing/chain labels, damage numbers,
/// chain cue, status icons, gear notices, target part lists, and shortcut cluster into an <see cref="OverlayLayer"/>.
/// </summary>
public sealed class BattleHudPresenter
{
    // Retail's blocks: the HP bar's track runs from column 9 and the MP bar's from column 79, both on row 18
    // (the 4K field frame at 30:08 and the battle frame at 48:00, measured on the console's 320 by 224 grid, whose
    // rows are 2160 / 224 pixels high in the footage).
    private static readonly (int X, int Y)[] Blocks = { (9, 18), (79, 18) };
    // The blocks' labels are the HUD's own lettering font (BATTLE.PRG 0x800C6540), not the angular words on the
    // HUD page: "HP" and "MP" in capitals, with their cells where the footage shows them (the 4K field frame at
    // 30:08 and the battle frame at 48:00 put HP's cell at (10, 9) and MP's at (78, 9) - each letter's dark outline
    // sits in the cell's first column, so the ink starts a column later, and its ink runs over rows 11 to 17).
    private static readonly (int X, int Y)[] LabelAt = { (10, 9), (78, 9) };
    private static readonly string[] LabelText = { "HP", "MP" };
    public static readonly Rgba32 HpColour = new(0x2D, 0xE0, 0xCF, 255);
    public static readonly Rgba32 MpColour = new(0xDC, 0x78, 0x9F, 255);
    private static readonly Rgba32[] BarColours = { HpColour, MpColour };
    private static readonly Rgba32 RiskColour = new(0x42, 0xCF, 0x34, 255);
    private static readonly Rgba32 Track = new(0x00, 0x28, 0x40, 255), Light = new(0xFF, 0xF0, 0x9E, 255);

    private static readonly (int X, int Y)[] PieceAt = { (8, 8), (24, 8), (16, 0), (16, 8), (8, 16), (0, 8), (24, 8), (16, 0), (16, 8), (8, 16) };
    private static readonly (int W, int H)[] PieceSize = { (12, 20), (12, 18), (12, 12), (12, 14), (28, 24), (18, 20), (16, 22), (12, 12), (12, 14), (28, 24) };
    private static readonly (int U, int V)[] PieceSource = { (0x10, 0xB8), (0x20, 0xA0), (0x00, 0xA0), (0x00, 0xAC), (0x2C, 0xA0), (0x0C, 0xA0), (0x20, 0xB8), (0x00, 0xA0), (0x00, 0xAC), (0x2C, 0xA0) };
    private static readonly Vector4[] LimbTints =
    {
        new(0x58 * 2 / 255f, 0f, 0x18 * 2 / 255f, 1f),
        new(0x70 * 2 / 255f, 0x40 * 2 / 255f, 0f, 1f),
        new(0x78 * 2 / 255f, 0x70 * 2 / 255f, 0x08 * 2 / 255f, 1f),
        new(0x20 * 2 / 255f, 0x68 * 2 / 255f, 0x18 * 2 / 255f, 1f),
        new(0x18 * 2 / 255f, 0x70 * 2 / 255f, 0x68 * 2 / 255f, 1f),
    };
    private static readonly Vector4[] GradeTints = { new(0, 1, 1, 1), new(0.25f, 1, 0.75f, 1), new(0.5f, 1, 0.5f, 1), new(0.75f, 1, 0.25f, 1), new(1, 1, 0, 1) };
    private static readonly Rgba32 BarDark = new(0x00, 0x04, 0x2C, 255), BarLight = new(0x00, 0x3C, 0x66, 255);
    private static readonly Rgba32 ChosenLight = new(0x18, 0x54, 0x7C, 255), ChosenDark = new(0x04, 0x0A, 0x30, 255), PointerColour = new(0x78, 0x74, 0x7E, 255);
    private static readonly (float X, float Y)[] ShortcutAt = { (96, 109), (70, 122), (105, 122), (80, 136), (245, 109), (213, 122), (256, 122), (222, 136) };
    private static readonly (float X, float Y)[] ShortcutButtons = { (225, 108), (216, 117), (235, 117), (225, 127) };
    private static readonly Vector4[] ButtonTints = { new(0.7f, 1.5f, 0.9f, 1f), new(1.5f, 0.8f, 1.5f, 1f), new(1.7f, 0.7f, 0.7f, 1f), new(0.8f, 1.0f, 1.6f, 1f) };
    private static readonly Rgba32 ShortcutGrey = new(0x80, 0x80, 0x80, 255), White = new(255, 255, 255, 255);
    private static readonly Vector4 ShortcutGreyTint = new(0.5f, 0.5f, 0.5f, 1f);

    private static Rgba32 Lerp(Rgba32 a, Rgba32 b, float t) => new(
        (byte)Math.Clamp(MathF.Round(a.Red + (b.Red - a.Red) * t), 0, 255),
        (byte)Math.Clamp(MathF.Round(a.Green + (b.Green - a.Green) * t), 0, 255),
        (byte)Math.Clamp(MathF.Round(a.Blue + (b.Blue - a.Blue) * t), 0, 255),
        255);

    public void Compose(
        OverlayLayer layer,
        BattleHudState state,
        HudLetteringLayout? lettering,
        IReadOnlyList<HudDamageNumber> numbers,
        Vector2? aimRightVirtual,
        Vector2? aimLeftVirtual,
        bool hasCue,
        bool hasBanner,
        bool hasStatusPage,
        bool hasNoticePage)
    {
        layer.Clear();

        // Damage numbers (center-pinned).
        if (numbers.Count > 0)
        {
            layer.Pin(OverlayPin.Center);
            foreach (var n in numbers)
            {
                string text = n.Value.ToString();
                float left = n.ScreenPos.X - (text.Length * 6 + 1) / 2f;
                for (int i = 0; i < text.Length; i++)
                {
                    int digit = text[i] - '0';
                    float drop = BattleHudState.DigitDrop(n.Age, i);
                    layer.Sprite("digits", 64 + 8 * digit, 0, 7, 12, left + i * 6, n.ScreenPos.Y - 6 - drop, 7, 12);
                }
            }
        }

        // Chain cue (center-pinned).
        if (hasCue && state.CueDrawPosition() is var (cx, cy))
        {
            layer.Pin(OverlayPin.Center);
            layer.Sprite("cue", 0, 0, 22, 32, cx - 11, cy - 32, 22, 32, new Vector4(240 / 128f, 64 / 128f, 32 / 128f, 1f));
        }

        // Timing & chain labels, at the console screen's left edge.
        if (lettering != null && (state.Timing != null || state.Chains != null))
        {
            if (state.Timing is { } t)
            {
                string text = BattleHudState.TimingText(t.Grade, t.Word);
                float x = 44 - BattleHudState.TimingSlide(t.Age, 45, true) - lettering.Width(text) / 2f;
                lettering.DrawTo(layer, "labels", text, x, 48, GradeTints[t.Grade]);
            }
            if (state.Chains is { } c)
            {
                string text = BattleHudState.ChainsText(c.Count);
                float x = 44 - BattleHudState.TimingSlide(c.Age, 90, c.Count == 1) - lettering.Width(text) / 2f;
                lettering.DrawTo(layer, "labels", text, x, 64, new Vector4(1.25f, 0.5f, 0.125f, 1f));
            }
        }

        // Puzzle timer (center-pinned).
        if (state.Timer is { } time && lettering != null)
        {
            layer.Pin(OverlayPin.Center);
            lettering.DrawTo(layer, "labels", $"{time.Minutes:d2}:{time.Seconds:d2}:{time.Hundredths:d2}", 128, 200);
        }

        if (state.MaxHp == 0 || state.Acting) return;

        // At the console screen's left edge: notices, RISK/MP/HP blocks, status icons.
        if (hasNoticePage)
        {
            foreach (var n in state.Notices)
            {
                if (n.Wait >= 0) continue;
                var tint = new Vector4(n.R, n.G, n.B, n.A);
                float y = 172 - n.Lift, x = 8;
                layer.Sprite("notices", n.PieceX, n.PieceY, n.PieceW, n.PieceH, x, y, n.PieceW, n.PieceH, tint);
                x += 2 + n.PieceW;
                layer.Sprite("notices", n.ValueX, n.ValueY, n.ValueW, n.ValueH, x, y, n.ValueW, n.ValueH, tint);
                x += 2 + n.ValueW;
                layer.Sprite("notices", n.Raised ? 128 : 120, 208, 8, 8, x, y - 1, 8, 8, tint);
                x += 7;
                layer.Sprite("digits", 6, 0, 6, 10, x, y - 1, 6, 10, tint);
            }
        }

        // The blocks first: the risk gauge's track covers the HP block's shadow row, and the risk's number
        // is drawn over the gauge.
        ComposeBlock(layer, lettering, 1, state.Mp, state.MaxMp);
        ComposeBlock(layer, lettering, 0, state.Hp, state.MaxHp);
        ComposeRisk(layer, lettering, state.Risk);

        if (hasStatusPage)
        {
            var statuses = state.Statuses;
            for (int i = 0; i < statuses.Count; i++)
                layer.Sprite("statuses", BattleHudState.StatusColumns[statuses[i]], 16, 16, 16, 169 + 16 * i, 8, 16, 16);
        }

        // Target part lists, at the console screen's right edge, then its left.
        if (state.Parts != null || state.LeftParts != null)
            ComposeParts(layer, state, lettering, aimRightVirtual, aimLeftVirtual);

        // Shortcut cluster (center-pinned).
        if (state.Shortcuts != null && lettering != null)
            ComposeShortcuts(layer, state, lettering);

        // Limb silhouette, at the console screen's left edge.
        if (state.Parts == null && state.LeftParts == null && !state.FigureHidden)
            ComposeFigure(layer, state.Limbs, state.Drawn);

        // BATTLE MODE banner, at the console screen's right edge.
        if (state.Slide > 0 && hasBanner && !state.Covered && !state.BannerHidden)
        {
            var (r, g, b) = state.BannerTint();
            // The banner art's ink runs from its third to its seventy-first column, so retail's text, which
            // sits at columns 237 to 305, is that art drawn at column 235 (the 4K battle frame at 48:00).
            layer.Sprite("banner", 0, 0, 73, 10, 235, state.BannerY, 73, 10, new Vector4(r, g, b, 1f));
        }
    }

    /// <summary>
    /// The body-condition figure at the console screen's left edge: the HUD page's five limb pieces, each tinted
    /// by its limb's health tier (BATTLE.PRG 0x800C9E5C). The battle draws the body it is aimed at, the field
    /// draws Ashley's.
    /// </summary>
    public static void ComposeFigure(OverlayLayer layer, IReadOnlyList<int> limbs, bool drawn)
    {
        for (int i = 4; i >= 0; i--)
        {
            int piece = i + (drawn ? 5 : 0);
            var (pu, pv) = PieceSource[piece];
            var (pw, ph) = PieceSize[piece];
            var (px, py) = PieceAt[piece];
            layer.Sprite("digits", pu, pv, pw, ph, 7 + px, 184 + py, pw, ph, LimbTints[limbs[i]]);
        }
    }

    private static void ComposeParts(OverlayLayer layer, BattleHudState state, HudLetteringLayout? lettering, Vector2? aimRight, Vector2? aimLeft)
    {
        float first = state.PartsFirstRow();
        var parts = state.Parts;
        if (parts != null)
        {
            for (int i = 0; i < parts.Count; i++)
            {
                float top = first + 11 * i;
                bool chosen = i == state.Chosen;
                float dx = BattleHudState.RowSlide(i, state.SlideFrames);
                var (left, right) = chosen ? (ChosenLight, ChosenDark) : (BarDark, BarLight);
                // Retail's part rows are a blue bar at columns 248 to 318 and eight rows tall, with the row's
                // name in the HUD lettering at column 255, its ink a row below the bar's top (the 4K battle
                // frame at 48:00: the four bars at rows 98, 109, 120 and 131).
                layer.Gradient(248 + dx, top - 2, 71, 8, left, right);
                if (chosen && dx == 0)
                {
                    layer.Polyline(new[] { new Vector2(226, top + 2), new Vector2(248, top + 2) }, new[] { PointerColour, PointerColour }, 1f);
                    if (aimRight is { } pt)
                        layer.Polyline(new[] { new Vector2(226, top + 2), pt }, new[] { PointerColour, PointerColour }, 1f);
                }
                lettering?.DrawTo(layer, "labels", parts[i], 255 + dx, top - 1);
            }
        }
        var leftParts = state.LeftParts;
        if (leftParts != null)
        {
            for (int i = 0; i < leftParts.Count; i++)
            {
                float top = first + 11 * i;
                bool chosen = i == state.LeftChosen;
                float dx = -BattleHudState.RowSlide(i, state.SlideFrames);
                var (outer, inner) = chosen ? (ChosenLight, ChosenDark) : (BarLight, BarDark);
                layer.Gradient(dx, top - 2, 71, 8, outer, inner);
                if (chosen && dx == 0)
                {
                    layer.Polyline(new[] { new Vector2(72, top + 2), new Vector2(94, top + 2) }, new[] { PointerColour, PointerColour }, 1f);
                    if (aimLeft is { } pt)
                        layer.Polyline(new[] { new Vector2(94, top + 2), pt }, new[] { PointerColour, PointerColour }, 1f);
                }
                if (lettering != null)
                    lettering.DrawTo(layer, "labels", leftParts[i], 64 - lettering.Width(leftParts[i]) + dx, top - 1);
            }
        }
    }

    private static void ComposeShortcuts(OverlayLayer layer, BattleHudState state, HudLetteringLayout lettering)
    {
        var shortcuts = state.Shortcuts!;
        float slide = state.ShortcutSlide;
        layer.Pin(OverlayPin.Center);
        layer.Sprite("labels", 184, 160, 31, 30, 72 - slide, 110, 31, 30);
        for (int b = 0; b < 4; b++)
            layer.Sprite("labels", 16 * b, 128, 16, 16, ShortcutButtons[b].X + slide, ShortcutButtons[b].Y, 16, 16, ButtonTints[b]);
        for (int i = 0; i < 8 && i < shortcuts.Length; i++)
        {
            string name = shortcuts[i];
            if (name.Length == 0) continue;
            float dx = i < 4 ? -slide : slide;
            bool usable = i < state.ShortcutUsable.Length && state.ShortcutUsable[i];
            var dotCol = usable ? White : ShortcutGrey;
            var tint = usable ? Vector4.One : ShortcutGreyTint;
            float ax = ShortcutAt[i].X + dx, ay = ShortcutAt[i].Y;
            if (i % 4 is 0 or 2)
            {
                layer.Rect(ax - 4, ay + 4, 1.5f, 1.5f, dotCol);
                lettering.DrawTo(layer, "labels", name, ax, ay, tint);
            }
            else
            {
                lettering.DrawTo(layer, "labels", name, ax - lettering.Width(name), ay, tint);
                layer.Rect(ax + 2, ay + 4, 1.5f, 1.5f, dotCol);
            }
        }
    }

    /// <summary>
    /// The risk line. With no risk the game prints RISK  ZERO in the lettering font on row 22; with a risk it
    /// prints RISK on row 25 with the number in the HUD page's large digits beside it, and the gauge under the
    /// HP block shows how far the risk has risen - the 4K field frame at 30:08 puts the zero text's cell at
    /// (11, 22) and the battle frame at 48:00 puts RISK's cell at (9, 25), the number's at (63, 25) and the
    /// gauge's green fill in rows 23 to 25 of the track below the HP bar.
    /// </summary>
    public static void ComposeRisk(OverlayLayer layer, HudLetteringLayout? lettering, int risk)
    {
        if (risk == 0)
        {
            lettering?.DrawTo(layer, "labels", "RISK  ZERO", 11, 22);
            return;
        }
        // The gauge is a track five rows deep like the bars', its green fill three rows deep inside it.
        layer.Rect(9, 22, 66, 5, Track);
        int length = BattleHudState.BarLength(risk, 100);
        for (int i = 0; i < length; i++) layer.Rect(10 + i, 23, 1, 3, RiskColour);
        lettering?.DrawTo(layer, "labels", "RISK", 9, 25);
        DrawNumber(layer, 1, 63, 25, Math.Max(0, risk));
    }

    /// <summary>
    /// One of the HUD's HP and MP blocks: the lettering font's label, the value and the maximum beside it, the
    /// separator between them, and the bar under them.
    /// </summary>
    public static void ComposeBlock(OverlayLayer layer, HudLetteringLayout? lettering, int i, int value, int most, bool known = true)
    {
        lettering?.DrawTo(layer, "labels", LabelText[i], LabelAt[i].X, LabelAt[i].Y);
        if (!known)
        {
            float ax = Blocks[i].X + 57, ay = Blocks[i].Y - 8;
            for (int k = 0; k < 3; k++) { layer.Sprite("digits", 228, 0, 6, 9, ax, ay, 6, 9); ax -= 5; }
            layer.Sprite("digits", 32, 11, 5, 10, ax - 1, ay + 2, 5, 10);
            ax -= 8;
            ay -= 1;
            for (int k = 0; k < 3; k++) { layer.Sprite("digits", 234, 0, 7, 10, ax, ay, 7, 10); ax -= 6; }
            ComposeBar(layer, Blocks[i].X, Blocks[i].Y, 1, 1, BarColours[i]);
            return;
        }
        ComposeReading(layer, Blocks[i].X, Blocks[i].Y, value, most, BarColours[i]);
    }

    public static void ComposeReading(OverlayLayer layer, float bx, float by, int value, int most, Rgba32 colour)
    {
        float x = bx + 57 - 5 * Math.Max(1, Math.Max(0, most).ToString().Length);
        DrawNumber(layer, 1, x - 8, by - 9, value);
        // The plus between the value and the maximum is the HUD page's own cross at (32, 11) - five texels
        // wide, the bright three at 33 to 35 - drawn a column left of the value's place, so that its bright
        // centre lands on column 52 and its arms on columns 51 and 53, as they do in retail (the 240p field
        // frame at 30:00 and the 4K battle frame at 48:00).
        layer.Sprite("digits", 32, 11, 5, 10, x - 1, by - 6, 5, 10);
        // The maximum is the page's small digits, five apart, right to left from the block's x + 56 (the field
        // footage's HP block: the maxima's cells at columns 66, 61 and 56, the separator's five-column cell ending
        // just before them at 51, and the value's large digits from 44).
        DrawNumber(layer, 0, bx + 56, by - 8, most);
        ComposeBar(layer, bx, by, value, most, colour);
    }

    private static void DrawNumber(OverlayLayer layer, int kind, float x, float y, int number)
    {
        number = Math.Max(0, number);
        do
        {
            int digit = number % 10;
            if (kind == 0) layer.Sprite("digits", 6 * digit, 0, 6, 10, x, y, 6, 10);
            else layer.Sprite("digits", 64 + 8 * digit, 0, 7, 12, x, y, 7, 12);
            x -= 5 + kind;
            number /= 10;
        }
        while (number != 0);
    }

    private static void ComposeBar(OverlayLayer layer, float x, float y, int value, int most, Rgba32 colour)
    {
        // The track is five rows deep and the fill three rows deep inside it (the 4K field frame at 30:08: the
        // bar's ink runs from row 19 to row 21, with the track's navy showing at rows 18 and 22).
        layer.Rect(x, y, 66, 5, Track);
        int length = BattleHudState.BarLength(value, most);
        if (length <= 0) return;
        // Retail ramps the bar a column at a time (BATTLE.PRG 0x800C99DC): each column's colour is the block's
        // colour toward (0xff, 0xf0, 0x9e) by the fill's length over 64. The engine blends its gradients in
        // linear light, so the ramp is drawn as single columns of the colour each one has.
        for (int i = 0; i < length; i++)
        {
            float t = length > 1 ? length / 64f * (1f - i / (length - 1f)) : length / 64f;
            Rgba32 fill = Lerp(colour, Light, t);
            layer.Rect(x + 1 + i, y + 1, 1, 3, fill);
        }
    }

    private static readonly Vector2[] PointerPoints = { new(-8, -8), new(0, -11), new(7, -8), new(10, 0), new(7, 7), new(0, 10), new(-8, 7), new(-11, 0) };
    private static readonly Vector2[] PointerUvs = { new(48 / 256f, 48 / 224f), new(64 / 256f, 48 / 224f), new(48 / 256f, 64 / 224f), new(64 / 256f, 64 / 224f) };
    private static readonly (float X, float Y, float W, float H)[] BalloonCorners = { (-6, -22, 24, 23), (-17, -22, 24, 23), (-10, -29, 30, 30), (-19, -29, 28, 30), (-9, -16, 20, 13), (-10, -16, 20, 13) };
    private static readonly (float X, float Y, float W, float H)[] BalloonTexels = { (64, 16, 24, 23), (64, 16, 24, 23), (121, 17, 30, 30), (121, 17, 30, 30), (160, 17, 20, 13), (160, 17, 20, 13) };
    private static readonly (int X, int Y)[] MarkOffsets = { (-2, -16), (-14, -16), (0, -21), (-7, -21) };

    public static void ComposeBalloons(
        OverlayLayer layer, IReadOnlyList<(Vector2 Point, int Kind, int Side)> balloons, bool hasEmotes, bool hasPointer)
    {
        if (!hasEmotes || balloons.Count == 0) return;
        layer.Pin(OverlayPin.Center);
        foreach (var (rawPoint, kind, side) in balloons)
        {
            var point = new Vector2(MathF.Round(rawPoint.X), MathF.Round(rawPoint.Y));
            if (kind == 4)
            {
                var (offscreen, px, py, index) = BattleHudState.ClampEdgePointer(point.X, point.Y);
                if (offscreen)
                {
                    point = new Vector2(px, py);
                    if (index >= 0 && hasPointer)
                        layer.TexturedQuad("pointer", new[]
                        {
                            point + PointerPoints[index],
                            point + PointerPoints[(index + 2) & 7],
                            point + PointerPoints[(index + 6) & 7],
                            point + PointerPoints[(index + 4) & 7],
                        }, PointerUvs);
                    continue;
                }
            }
            if (kind == 7) { layer.Sprite("emotes", 183, 17, 7, 12, point.X, point.Y - 22, 7, 12); continue; }
            int shape = kind == 4 ? 2 + side : kind == 6 ? 4 + side : side;
            var bc = BalloonCorners[shape];
            var bt = BalloonTexels[shape];
            float dx = point.X + bc.X + (side == 1 ? bc.W : 0f);
            float dw = side == 1 ? -bc.W : bc.W;
            layer.Sprite("emotes", bt.X, bt.Y, bt.W, bt.H, dx, point.Y + bc.Y, dw, bc.H);
            if (kind <= 5)
            {
                var mark = MarkOffsets[kind == 4 ? shape : side];
                var (rx, ry, rw, rh) = kind <= 3 ? (90f, 18f, 5f, 5f) : kind == 4 ? (152f, 17f, 7f, 12f) : (152f, 32f, 16f, 16f);
                for (int k = 0; k < (kind <= 3 ? kind : 1); k++)
                {
                    int ox = kind <= 3 ? k * 6 : kind == 5 ? 2 : 0, oy = kind == 5 ? -3 : 0;
                    var (mx, my) = BattleHudState.PackedOffset((int)point.X, (int)point.Y, mark.X, mark.Y, ox, oy);
                    layer.Sprite("emotes", rx, ry, rw, rh, mx, my, rw, rh);
                }
            }
        }
    }
}

/// <summary>
/// Portable battle HUD controller driving <see cref="BattleHudState"/> and <see cref="BattleHudPresenter"/>
/// over an <see cref="IScreenOverlay"/>.
/// </summary>
public sealed class BattleHudController
{
    public const float VisibleLines = 224f;
    /// <summary>How wide a cell of the console's screen is shown for its height (the field's own).</summary>
    private readonly float _pixelAspect;

    public BattleHudState State { get; } = new();
    private readonly BattleHudPresenter _presenter = new();
    private readonly OverlayLayer _layer;
    private readonly IScreenOverlay _overlay;
    private readonly Func<Vector2> _viewportSize;
    private readonly List<HudDamageNumber> _projectedNumbers = new();
    private readonly List<(Vector2 Point, int Kind, int Side)> _projectedBalloons = new();

    private readonly HudLetteringLayout? _lettering;
    private readonly bool _hasEmotes, _hasPointer, _hasBanner;
    private bool _hasCue, _hasStatusPage, _hasNoticePage;
    private bool _visible = true;
    private Vector3? _aimedAt;
    private Func<Vector3, Vector2?>? _aimProject;
    private List<(Vector3 Head, int Kind, int Side)> _balloons = new();
    private Func<Vector3, Vector2?>? _project;
    private List<(Vector3 At, int Value, int Age)> _numbers = new();
    private Func<Vector3, Vector2?>? _numberProject;

    public BattleHudController(
        IScreenOverlay overlay,
        Func<Vector2> viewportSize,
        HudLetteringLayout? lettering,
        float pixelAspect,
        bool hasBanner,
        bool hasEmotes,
        bool hasPointer,
        bool hasCue,
        bool hasStatusPage,
        bool hasNoticePage)
    {
        _overlay = overlay;
        _viewportSize = viewportSize;
        _lettering = lettering;
        _pixelAspect = pixelAspect;
        _layer = new OverlayLayer { VirtualWidth = 320f, VirtualHeight = VisibleLines, PixelAspect = pixelAspect };
        _hasBanner = hasBanner;
        _hasEmotes = hasEmotes;
        _hasPointer = hasPointer;
        _hasCue = hasCue;
        _hasStatusPage = hasStatusPage;
        _hasNoticePage = hasNoticePage;
    }

    public bool Visible
    {
        get => _visible;
        set
        {
            if (_visible == value) return;
            _visible = value;
            if (!value) _overlay.ClearLayer("battle_hud");
            else Redraw();
        }
    }

    public int Hp => State.Hp;
    public int MaxHp => State.MaxHp;
    public int Mp => State.Mp;
    public int MaxMp => State.MaxMp;
    public int Risk => State.Risk;
    public bool Covered { get => State.Covered; set { State.Covered = value; Redraw(); } }
    public bool FigureHidden { get => State.FigureHidden; set { State.FigureHidden = value; Redraw(); } }
    public bool BannerHidden { get => State.BannerHidden; set { State.BannerHidden = value; Redraw(); } }
    public bool Acting { get => State.Acting; set { if (State.Acting == value) return; State.Acting = value; Redraw(); } }
    public (int Minutes, int Seconds, int Hundredths)? Timer { get => State.Timer; set { if (State.Timer != value) { State.Timer = value; Redraw(); } } }
    public int NoticesShown => State.NoticesShown;

    public void Set(int hp, int maxHp, int mp, int maxMp, int risk, bool drawn, IReadOnlyList<(int Hp, int MaxHp)> limbs)
    {
        if (State.SetValues(hp, maxHp, mp, maxMp, risk, drawn, limbs)) Redraw();
    }

    public void Targets(List<string>? parts, int chosen, List<string>? left = null, int leftChosen = -1) { State.SetTargets(parts, chosen, left, leftChosen); Redraw(); }
    public void AimedAt(Vector3? point, Func<Vector3, Vector2?>? project) { _aimedAt = point; _aimProject = project; Redraw(); }
    public void Cue(Vector3 head, int frames, Func<Vector3, Vector2?> project)
    {
        if (project(head) is not { } point) return;
        var (scale, origin) = Pin(_viewportSize(), 1);
        if (scale.X <= 0 || scale.Y <= 0) return;
        var rounded = new Vector2(MathF.Round((point.X - origin.X) / scale.X), MathF.Round((point.Y - origin.Y) / scale.Y));
        State.SetCue(rounded.X, rounded.Y, frames);
        Redraw();
    }
    public void Timing(int grade, int word) { State.SetTiming(grade, word); Redraw(); }
    public void Chains(int count) { State.SetChains(count); Redraw(); }
    public void StepLabels() { State.StepLabels(); Redraw(); }
    public void Numbers(List<(Vector3 At, int Value, int Age)> numbers, Func<Vector3, Vector2?> project) { _numbers = numbers; _numberProject = project; Redraw(); }
    public void Balloons(List<(Vector3 Head, int Kind, int Side)> balloons, Func<Vector3, Vector2?> project) { _balloons = balloons; _project = project; Redraw(); }
    public void Shortcuts(string[]? names, bool[] usable, int frames) { if (State.SetShortcuts(names, usable, frames)) Redraw(); }
    public void ShowStatuses(uint statuses) { if (State.SetStatuses(statuses)) Redraw(); }
    public void AddNotice(float pu, float pv, float pw, float ph, float vu, float vv, float vw, float vh, bool raised, float r, float g, float b, float a) =>
        State.AddNotice(pu, pv, pw, ph, vu, vv, vw, vh, raised, r, g, b, a);

    public void Step30Hz()
    {
        if (State.Step30Hz()) Redraw();
    }

    public void Clear() => _overlay.ClearLayer("battle_hud");

    private (Vector2 Unit, Vector2 Offset) Pin(Vector2 size, int side)
    {
        float scale = MathF.Min(size.X / (320f * _pixelAspect), size.Y / VisibleLines);
        var unit = new Vector2(scale * _pixelAspect, scale);
        var spare = size - new Vector2(320f * unit.X, VisibleLines * unit.Y);
        return (unit, new Vector2(spare.X * side / 2f, spare.Y / 2f));
    }

    private void Redraw()
    {
        if (!_visible) return;
        var viewSize = _viewportSize();
        var (scale, origin) = Pin(viewSize, 1);
        _projectedNumbers.Clear();
        if (_numberProject != null && scale.X > 0 && scale.Y > 0)
        {
            foreach (var (at, value, age) in _numbers)
                if (_numberProject(at) is { } pt)
                {
                    var c = new Vector2(MathF.Round((pt.X - origin.X) / scale.X), MathF.Round((pt.Y - origin.Y) / scale.Y));
                    _projectedNumbers.Add(new HudDamageNumber(c, value, age));
                }
        }
        Vector2? aimRight = null, aimLeft = null;
        if (_aimedAt is { } aim && _aimProject?.Invoke(aim) is { } aimPt && scale.X > 0 && scale.Y > 0)
        {
            var rOff = Pin(viewSize, 2).Offset;
            var lOff = Pin(viewSize, 0).Offset;
            aimRight = new Vector2((aimPt.X - rOff.X) / scale.X, (aimPt.Y - rOff.Y) / scale.Y);
            aimLeft = new Vector2((aimPt.X - lOff.X) / scale.X, (aimPt.Y - lOff.Y) / scale.Y);
        }
        _presenter.Compose(_layer, State, _lettering, _projectedNumbers, aimRight, aimLeft, _hasCue, _hasBanner, _hasStatusPage, _hasNoticePage);
        _projectedBalloons.Clear();
        if (_project != null && scale.X > 0 && scale.Y > 0)
        {
            foreach (var (head, kind, side) in _balloons)
                if (_project(head) is { } pt)
                    _projectedBalloons.Add((new Vector2((pt.X - origin.X) / scale.X, (pt.Y - origin.Y) / scale.Y), kind, side));
        }
        BattleHudPresenter.ComposeBalloons(_layer, _projectedBalloons, _hasEmotes, _hasPointer);
        _overlay.SetLayer("battle_hud", _layer);
    }
}
