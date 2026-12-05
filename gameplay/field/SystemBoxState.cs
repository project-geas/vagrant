// SPDX-License-Identifier: AGPL-3.0-only
using System;
using Wol.Engine.Display;
using Wol.Engine.Imaging;
using Wol.Games.Vagrant.Installation;

namespace Wol.Games.Vagrant.Field;

/// <summary>Source rectangle on the HUD labels page for a system-box header word.</summary>
public readonly record struct SystemBoxHeaderRect(int X, int Y, int Width, int Height);

/// <summary>
/// Portable layout and state for the field's type-4 system box (text box 7, 0x800CCF08 lays it out):
/// 24 columns from x 16, 13-pixel line height, the first line's top at 242 less 13 a line for the lines it
/// opens with (3-line scene messages from 203, 4-line information boxes from 190), the black band from two
/// above that, the CAUTION/INFORMATION/CHECK header word nine above it at x 9, and the lines themselves
/// either centred (a message whose own string carries fb 04) or standing from x 16; a centred message with a
/// single line stands seven lower than the box's first line, the way retail's one-line battle box does.
/// </summary>
public sealed class SystemBoxState
{
    public const int Left = 16, Columns = 24, Cell = 12, LineHeight = 13;

    private static readonly SystemBoxHeaderRect[] HeaderRects =
    {
        default,
        new(64, 145, 33, 7),  // CAUTION
        new(96, 153, 50, 7),  // INFORMATION
        new(64, 153, 26, 7),  // CHECK
    };

    private string[] _lines = Array.Empty<string>();

    public int Lines { get; set; } = 3;
    public int Header { get; set; }

    /// <summary>Whether the box's lines are centred on its middle: a retail message centres them only when its own
    /// string carries fb 04 (the battle's messages do, the menu's notes do not).</summary>
    public bool Centred { get; private set; } = true;
    public string[] TextLines => _lines;
    public bool HasText => _lines.Length > 0;

    public int BoxTop => 242 - LineHeight * Lines;
    public int BandTop => BoxTop - 2;
    public int TextTop => BoxTop + (Centred && _lines.Length == 1 ? 7 : 0);
    public float CentreX => Left + Columns * Cell / 2f;
    public SystemBoxHeaderRect HeaderRect => Header is > 0 and <= 3 ? HeaderRects[Header] : default;

    public void Open(int lines, int header, bool centred = true)
    {
        Centred = centred;
        Lines = Math.Clamp(lines, 1, 4);
        Header = header is >= 0 and <= 3 ? header : 0;
    }

    public string Text
    {
        get => string.Join('\n', _lines);
        set => SetText(value);
    }

    /// <summary>Sets the box's text (split on '\n'); returns true if the text changed.</summary>
    public bool SetText(string value)
    {
        var lines = value.Length == 0 ? Array.Empty<string>() : value.Split('\n');
        if (string.Join('\n', lines) == string.Join('\n', _lines)) return false;
        _lines = lines;
        return true;
    }

    public float LineX(float measuredWidth) => Centred ? MathF.Floor(CentreX - measuredWidth / 2f) : Left;
    public int LineBaselineY(int lineIndex) => TextTop + LineHeight * lineIndex + Cell;

    /// <summary>Composes the system box (fade band, header word, and lines) into a portable <see cref="OverlayLayer"/>.</summary>
    public void Compose(OverlayLayer layer, string labelsAtlasId, string fontId, DialogueConversion.FontSheet? fontSheet = null)
    {
        layer.Clear();
        if (!HasText) return;
        int boxTop = BoxTop, band = BandTop;
        for (int i = 1; i < 4; i++)
            layer.Rect(0, band - i, 320, 1, new Rgba32(0, 0, 0, (byte)MathF.Round((1f - i * 0.25f) * 255f)));
        layer.Rect(0, band, 320, layer.VirtualHeight - band, new Rgba32(0, 0, 0, 255));
        if (Header != 0)
        {
            var h = HeaderRect;
            layer.Sprite(labelsAtlasId, h.X, h.Y, h.Width, h.Height, 9, boxTop - 9, h.Width, h.Height);
        }
        for (int i = 0; i < _lines.Length; i++)
        {
            if (fontSheet != null)
                fontSheet.Draw(layer, fontId, _lines[i], Centred ? CentreX : Left, TextTop + LineHeight * i, centerAlign: Centred);
            else
                layer.Text(fontId, _lines[i], Centred ? CentreX : Left, LineBaselineY(i), Cell, new Rgba32(255, 255, 255, 255), centerAlign: Centred);
        }
    }
}

/// <summary>Portable presenter driving <see cref="SystemBoxState"/> over <see cref="IScreenOverlay"/> with zero Godot references.</summary>
public sealed class SystemBoxPresenter
{
    private readonly SystemBoxState _state = new();
    private readonly IScreenOverlay _overlay;
    private readonly OverlayLayer _layer;
    private readonly Action? _bringToFront;
    private readonly DialogueConversion.FontSheet? _fontSheet;

    public SystemBoxPresenter(IScreenOverlay overlay, float visibleLines, float pixelAspect, Action? bringToFront = null, DialogueConversion.FontSheet? fontSheet = null)
    {
        _overlay = overlay;
        _layer = new OverlayLayer { VirtualWidth = 320f, VirtualHeight = visibleLines, PixelAspect = pixelAspect };
        _bringToFront = bringToFront;
        _fontSheet = fontSheet;
    }

    public int Lines { get => _state.Lines; set { _state.Lines = value; Redraw(); } }
    public int Header { get => _state.Header; set { _state.Header = value; Redraw(); } }
    public bool Centred => _state.Centred;

    public void Open(int lines, int header, bool centred = true)
    {
        _state.Open(lines, header, centred);
        Redraw();
    }

    public string Text
    {
        get => _state.Text;
        set
        {
            if (!_state.SetText(value)) return;
            if (_state.HasText) _bringToFront?.Invoke();
            Redraw();
        }
    }

    public void Redraw()
    {
        _state.Compose(_layer, "labels", _fontSheet != null ? "system_font" : "system", _fontSheet);
        _overlay.SetLayer("system_box", _layer);
    }
}
