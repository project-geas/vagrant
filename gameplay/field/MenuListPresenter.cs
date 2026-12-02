// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Numerics;
using Wol.Engine.Display;
using Wol.Engine.Imaging;
using Wol.Games.Vagrant.Installation;

namespace Wol.Games.Vagrant.Field;

/// <summary>
/// Portable 2D overlay presenter for field menu lists (COMMAND, MENU, submenus, prompts, cost box and help),
/// emitting all draw commands into an <see cref="OverlayLayer"/> with zero Godot references.
/// </summary>
public sealed class MenuListPresenter
{
    public static readonly Rgba32 BarDark = new(0x00, 0x02, 0x2E, 255), BarLight = new(0x00, 0x32, 0x61, 255);
    public static readonly Rgba32 ChosenLight = new(0x08, 0x34, 0x5C, 255), ChosenDark = new(0x00, 0x03, 0x2E, 255);
    public static readonly Rgba32 HeaderLight = new(0x06, 0x51, 0x50, 255), HeaderDark = new(0x00, 0x1D, 0x22, 255);
    public static readonly Rgba32 Greyed = new(0x68, 0x6C, 0xB0, 255), ChosenName = new(214, 219, 115, 255), White = new(255, 255, 255, 255);
    private static readonly Rgba32 OliveDark = new(0x08, 0x07, 0x05, 255), OliveLight = new(0x36, 0x2C, 0x1B, 255);
    private static readonly Rgba32 Dimmed = new(0x70, 0x90, 0x90, 255), CostDark = new(0x04, 0x03, 0x1B, 255), CostLight = new(0x36, 0x25, 0x5D, 255);
    private static readonly Vector4 IconTint = new(0.92f, 2.8f, 2.6f, 1f);
    private static readonly Vector4 DimIconTint = new(0.92f * 0.48f, 2.8f * 0.48f, 2.6f * 0.48f, 1f);
    private static readonly Vector4[] ButtonTints = { new(0.7f, 1.5f, 0.9f, 1f), new(1.5f, 0.8f, 1.5f, 1f), new(1.7f, 0.7f, 0.7f, 1f), new(0.8f, 1.0f, 1.6f, 1f) };

    private IReadOnlyList<string> _entries = Array.Empty<string>();
    private string? _header;
    private string _help = "";
    private IReadOnlyList<int>? _icons, _buttons, _kinds;
    private bool _headerDimmed, _titled = true;
    private int _chosen;
    private (string Left, string Right) _note = ("", "");
    private (float Left, float Top)? _prompt;
    private (string Name, int Icon)? _sub;
    private (string Label, string Value)? _cost;
    private HudLetteringLayout? _lettering;

    public void Configure(HudLetteringLayout? lettering) => _lettering = lettering;

    public void Set(
        IReadOnlyList<string> entries, int chosen, string? header = null, string help = "",
        (string Left, string Right)? note = null, (float Left, float Top)? prompt = null, bool titled = true,
        (string Name, int Icon)? sub = null, IReadOnlyList<int>? kinds = null, (string Label, string Value)? cost = null,
        IReadOnlyList<int>? icons = null, bool? headerDimmed = null, IReadOnlyList<int>? buttons = null)
    {
        _titled = titled;
        _icons = icons;
        _buttons = buttons;
        _headerDimmed = headerDimmed ?? sub != null;
        _sub = sub;
        _kinds = kinds;
        _cost = cost;
        _prompt = prompt;
        _entries = entries;
        _chosen = chosen;
        _header = header;
        _help = help;
        _note = note ?? ("", "");
    }

    public void Compose(OverlayLayer layer, string labelsAtlasId, string cursorAtlasId, string fontId, DialogueConversion.FontSheet? fontSheet = null)
    {
        layer.Clear();
        layer.Pin(OverlayPin.Right);
        void Bar(int row, float left, Rgba32 from, Rgba32 to) { if (320f - left > 0.5f) layer.Gradient(left, 18 + 16 * row, 320 - left, 12, from, to); }
        void DrawText(string text, float x, float baselineY, Rgba32 colour)
        {
            if (fontSheet != null)
                fontSheet.Draw(layer, fontId, text, x, baselineY - DialogueConversion.Cell, new Vector4(colour.Red / 255f, colour.Green / 255f, colour.Blue / 255f, colour.Alpha / 255f));
            else
                layer.Text(fontId, text, x, baselineY, 12, colour);
        }
        void Name(string text, float x, int row, Rgba32? colour = null) => DrawText(text, x, 18 + 16 * row + 13, colour ?? White);

        if (_prompt is { } at)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                bool lit = i == _chosen;
                float top = at.Top + 16 * i;
                if (320f - at.Left > 0.5f)
                    layer.Gradient(at.Left, top, 320 - at.Left, 12, lit ? ChosenLight : BarDark, lit ? ChosenDark : BarLight);
                DrawText(_entries[i], at.Left + 6, top + 13, White);
            }
            if (_chosen >= 0 && _chosen < _entries.Count)
                layer.Sprite(cursorAtlasId, 31, 44, 17, 20, at.Left - 14, at.Top + 16 * _chosen - 10, 17, 20);
            return;
        }

        if (_titled)
        {
            if (_header == null) layer.Sprite(labelsAtlasId, 1, 65, 60, 8, 313 - 60, 6, 60, 8);
            else layer.Sprite(labelsAtlasId, 65, 65, 33, 8, 313 - 33, 6, 33, 8);
        }

        int first = 0;
        if (_header != null)
        {
            if (_sub == null) Bar(0, 181, HeaderLight, HeaderDark);
            else Bar(0, 181, HeaderDark, HeaderLight);
            Name(_header, _sub == null ? 191 : 186, 0, _headerDimmed ? Dimmed : null);
            first = 1;
        }
        float left = 200;
        if (_sub is { } sub)
        {
            Bar(1, 181, HeaderLight, HeaderDark);
            if (sub.Icon >= 0)
                layer.Sprite(labelsAtlasId, sub.Icon % 16 * 16, 98 + sub.Icon / 16 * 16, 16, 16, 181, 32, 16, 16, IconTint);
            Name(sub.Name, 202, 1);
            first = 2;
            left = 195;
        }
        for (int i = 0; i < _entries.Count; i++)
        {
            bool chosen = i == _chosen;
            int kind = _kinds != null && i < _kinds.Count ? _kinds[i] : 0;
            int icon = _icons != null && i < _icons.Count ? _icons[i] : -1;
            float barLeft = icon >= 0 ? left + 16 : left;
            float nameLeft = icon >= 0 ? left + 24 : _buttons != null ? 218 : left + 2 + (_sub != null ? 2 : 0);
            if (icon >= 0)
                layer.Sprite(labelsAtlasId, icon % 16 * 16, 98 + icon / 16 * 16, 16, 16, left, 18 + 16 * (first + i) - 2, 16, 16, chosen ? IconTint : DimIconTint);
            if (kind == 2) Bar(first + i, barLeft, chosen ? OliveLight : OliveDark, chosen ? OliveDark : OliveLight);
            else Bar(first + i, barLeft, chosen ? ChosenLight : BarDark, chosen ? ChosenDark : BarLight);
            if (_buttons != null && i < _buttons.Count && _buttons[i] is >= 0 and < 4 and var button)
                layer.Sprite(labelsAtlasId, 16 * button, 128, 16, 16, 202, 18 + 16 * (first + i) + 1, 12, 12, ButtonTints[button]);
            Name(_entries[i], nameLeft, first + i, kind == 1 ? Greyed : kind == 3 ? ChosenName : null);
        }
        if (_chosen >= 0 && _chosen < _entries.Count)
            layer.Sprite(cursorAtlasId, 31, 44, 17, 20, left - 20, 18 + 16 * (first + _chosen) - 7, 17, 20);

        if (_cost is { } cost && _lettering != null)
        {
            layer.Pin(OverlayPin.Left);
            layer.Gradient(0, 164, 78, 12, CostDark, CostLight);
            _lettering.DrawTo(layer, labelsAtlasId, cost.Label, 6, 165);
            _lettering.DrawTo(layer, labelsAtlasId, cost.Value, 72 - _lettering.Width(cost.Value), 165);
            layer.Pin(OverlayPin.Right);
        }
        if (_note.Left.Length + _note.Right.Length > 0 && _lettering != null)
        {
            float y = 18 + 16 * (first + _entries.Count);
            _lettering.DrawTo(layer, labelsAtlasId, _note.Left, 206, y);
            _lettering.DrawTo(layer, labelsAtlasId, _note.Right, 302 - _lettering.Width(_note.Right), y);
        }
        if (_help.Length > 0)
        {
            layer.Pin(OverlayPin.Left);
            layer.Sprite(labelsAtlasId, 93, 151, 52, 7, 10, 182, 52, 7);
            var lines = _help.Split('\n');
            for (int i = 0; i < lines.Length && i < 4; i++)
                DrawText(lines[i], 16, 190 + 13 * i + 12, White);
        }
    }
}
