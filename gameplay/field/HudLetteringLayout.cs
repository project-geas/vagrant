// SPDX-License-Identifier: AGPL-3.0-only
using System.Collections.Generic;
using System.Numerics;
using Wol.Engine.Display;
using Wol.Engine.Imaging;

namespace Wol.Games.Vagrant.Field;

/// <summary>
/// Portable layout for Vagrant Story's hand-lettered HUD alphabet (10-pixel-high glyphs on the HUD labels page,
/// row 76 or 86 by the column's low bit, with BATTLE.PRG's capital-pair kerning table). Emits
/// <see cref="OverlayGlyph"/> entries compatible with <see cref="IScreenOverlay"/> or any 2D presenter.
/// </summary>
public sealed class HudLetteringLayout
{
    private readonly int[] _widths, _columns, _kerning;
    /// <summary>
    /// The grid the glyphs stand on: a cell is <see cref="VagrantFieldController.PixelAspect"/> as wide as it is
    /// high, so a glyph's pixels stand that many columns wide and that much shorter in rows.
    /// </summary>
    private readonly float _cellAspect;

    public HudLetteringLayout(int[] widths, int[] columns, int[] kerning, float cellAspect = 1f)
    {
        _widths = widths;
        _columns = columns;
        _kerning = kerning;
        _cellAspect = cellAspect;
    }

    private const int SpaceAdvance = 4;

    /// <summary>Appends positioned glyphs for <paramref name="text"/> starting at (<paramref name="x"/>, <paramref name="y"/>) and returns the final X.</summary>
    public float Layout(string text, float x, float y, Rgba32 tint, ICollection<OverlayGlyph> destination)
    {
        for (int k = 0; k < text.Length; k++)
        {
            int c = text[k] - 32;
            if (c < 0 || c >= _widths.Length) continue;
            int width = _widths[c];
            if (width == 0) { if (text[k] == ' ') x += SpaceAdvance; continue; }
            int column = _columns[c];
            destination.Add(new OverlayGlyph(column & 0xFE, 76 + (column & 1) * 10, width, 10, x, y, tint));
            x += width - Kerning(text, k);
        }
        return x;
    }

    /// <summary>Appends sprite commands for <paramref name="text"/> directly into an <see cref="OverlayLayer"/> and returns the final X.</summary>
    public float DrawTo(OverlayLayer layer, string atlasId, string text, float x, float y, Vector4? tint = null)
    {
        var colour = tint ?? Vector4.One;
        for (int k = 0; k < text.Length; k++)
        {
            int c = text[k] - 32;
            if (c < 0 || c >= _widths.Length) continue;
            int width = _widths[c];
            if (width == 0) { if (text[k] == ' ') x += SpaceAdvance; continue; }
            int column = _columns[c];
            layer.Sprite(atlasId, column & 0xFE, 76 + (column & 1) * 10, width, 10, x, y, width, 10 * _cellAspect, colour);
            x += width - Kerning(text, k);
        }
        return x;
    }

    /// <summary>A line's width in screen pixels, as it prints.</summary>
    public float Width(string text)
    {
        float width = 0;
        for (int k = 0; k < text.Length; k++)
        {
            int c = text[k] - 32;
            if (c < 0 || c >= _widths.Length) continue;
            if (_widths[c] == 0) { if (text[k] == ' ') width += SpaceAdvance; continue; }
            width += _widths[c] - Kerning(text, k);
        }
        return width;
    }

    /// <summary>
    /// How far a glyph pulls the next one toward it: a pair of capitals closes by the table's kerning, and a pair of
    /// digits overlaps by a column, so the digits stand eight columns apart rather than nine (the footage's "16 / 16"
    /// counts: the count's first digit at column 254 and its second at 262, the limit's at 278 and 286).
    /// </summary>
    private int Kerning(string text, int k)
    {
        if (k + 1 >= text.Length) return 0;
        char a = text[k], b = text[k + 1];
        if (a is >= 'A' and <= 'Z' && b is >= 'A' and <= 'Z') return _kerning[(a - 'A') * 26 + b - 'A'];
        if (a is >= '0' and <= '9' && b is >= '0' and <= '9') return 1;
        return 0;
    }
}
