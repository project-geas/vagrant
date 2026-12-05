// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json.Nodes;
using Wol.Engine.Display;
using Wol.Engine.Imaging;
using Wol.Games.Vagrant.Installation;

namespace Wol.Games.Vagrant.Field;

/// <summary>One item or equipment piece in a chest/gadget bag.</summary>
public readonly record struct GadgetBagEntry(string Name, int Count, int Category, int Icon, string Help, int Material = 0);

/// <summary>Localized labels for the gadget bag window (MENU/MENUB.PRG).</summary>
public sealed record GadgetBagWords(string Title, string[] Categories, string Slash, string Get, string All, string End)
{
    public static GadgetBagWords? FromJson(JsonObject? words)
    {
        if (words == null) return null;
        var rawCats = words["categories"] as JsonArray;
        var cats = new string[rawCats?.Count ?? 0];
        for (int i = 0; i < cats.Length; i++) cats[i] = rawCats![i]?.GetValue<string>() ?? "";
        return new GadgetBagWords(
            words["title"]?.GetValue<string>() ?? "",
            cats,
            words["slash"]?.GetValue<string>() ?? "/",
            words["get"]?.GetValue<string>() ?? "",
            words["all"]?.GetValue<string>() ?? "",
            words["end"]?.GetValue<string>() ?? "");
    }
}

/// <summary>
/// Portable 2D overlay presenter for the gadget bag window (MENU/MENUB.PRG), emitting all bars, icons,
/// material letters, counts, command prompts and help lines into an <see cref="OverlayLayer"/> with zero Godot references.
/// </summary>
public sealed class GadgetBagPresenter
{
    public static readonly int[] Limits = WorkshopRules.BagLimits;
    // The retail prints the category names on rows 26, 38, 50, 62, 74, 86 and 98, so their letters' cells
    // start a row above those (m_047).
    private static readonly int[] CategoryTops = { 24, 36, 48, 60, 72, 84, 96 };
    private static readonly (int X, int Y, int W, int H)[] MaterialLetters =
    {
        (216, 200, 7, 7), (216, 208, 6, 7), (216, 216, 6, 7),
        (224, 200, 5, 7), (224, 208, 6, 7), (224, 216, 6, 7), (232, 200, 6, 7),
    };
    private static readonly Vector4 IconTint = new(0.42f, 1.25f, 1.2f, 1f);
    private static readonly Vector4 MaterialTint = new(1.9f, 1.1f, 0.35f, 1f);
    private static readonly Vector4 ChosenTint = new(0x50 / 255f, 0x70 / 255f, 1f, 1f);
    /// <summary>
    /// The gadget bag page's palette over the system's greyscale font: its names are a cool white (m_047, m_014)
    /// and the row the cursor is on is the page's gold.
    /// </summary>
    private static readonly Vector4 NameTint = new(1.005f, 1.072f, 1.099f, 1f);
    /// <summary>
    /// The grey the retail dims a category row to while the cursor is on the list of things: its rows read
    /// 122 where the bright ones read 253 (m_047), so the dimmed row keeps half of the bright one's ink.
    /// </summary>
    private static readonly Vector4 DimTint = new(0.48f, 0.48f, 0.48f, 1f);
    private static readonly Vector4 ChosenNameTint = new(0.914f, 1.068f, 0.356f, 1f);
    private static readonly Rgba32 IconBox = new(0x30, 0x9C, 0x98, 255);
    private static readonly Rgba32 BarLight = new(0x00, 0x32, 0x61, 255), BarDark = new(0x00, 0x02, 0x2E, 255);
    private static readonly Rgba32 ChosenLight = new(0x08, 0x34, 0x5C, 255), ChosenDark = new(0x00, 0x03, 0x2E, 255);
    private static readonly Rgba32 White = new(255, 255, 255, 255);

    private GadgetBagWords? _words;
    private HudLetteringLayout? _lettering;
    private IReadOnlyList<GadgetBagEntry> _entries = Array.Empty<GadgetBagEntry>();
    private int[] _carried = new int[7];
    private int _chosen;

    public void Configure(HudLetteringLayout? lettering, GadgetBagWords? words)
    {
        _lettering = lettering;
        _words = words;
    }

    public void Set(IReadOnlyList<GadgetBagEntry> entries, int chosen, int[] carried)
    {
        _entries = entries;
        _chosen = chosen;
        _carried = carried;
    }

    public void Compose(OverlayLayer layer, string labelsAtlasId, string cursorAtlasId, string fontId, DialogueConversion.FontSheet? fontSheet = null)
    {
        layer.Clear();
        if (_words == null || _lettering == null) return;
        void DrawText(string text, float x, float baselineY, bool rightAlign = false, Vector4? tint = null)
        {
            if (fontSheet != null)
                fontSheet.Draw(layer, fontId, text, x, baselineY - fontSheet.CellHeight, tint, rightAlign: rightAlign);
            else
                layer.Text(fontId, text, x, baselineY, 12, tint is { } t
                    ? new Rgba32((byte)(t.X * 255f), (byte)(t.Y * 255f), (byte)(t.Z * 255f), 255) : White, rightAlign: rightAlign);
        }

        // Left side: chest contents.
        for (int i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];
            float top = 50 + 16 * i;
            bool chosen = i == _chosen, equipment = entry.Count == 0;
            // The retail's equipment rows carry their icon at column 23 and start the name's bar at 46; its item rows
            // start the bar at 23 and inset the name by six columns.
            float barX = equipment ? 46 : 23, nameX = equipment ? 46 : 29;
            // The retail's selected row runs light to dark and every other row runs dark to light.
            var (from, to) = chosen ? (ChosenLight, ChosenDark) : (BarDark, BarLight);
            layer.Gradient(barX, top, 175 - barX, 12, from, to);
            if (equipment)
            {
                if (entry.Icon >= 0)
                    layer.Sprite(labelsAtlasId, entry.Icon % 16 * 16, 98 + entry.Icon / 16 * 16, 16, 16, 23, top - 2, 16, 16, IconTint);
                else
                    layer.Rect(23, top - 2, 16, 16, IconBox);
                if (entry.Material is >= 1 and <= 7)
                {
                    var m = MaterialLetters[entry.Material - 1];
                    layer.Sprite(labelsAtlasId, m.X, m.Y, m.W, m.H, 36, top - 3, m.W, m.H, MaterialTint);
                }
            }
            // The row the cursor is on is the retail's gold; the others are the page's cool white.
            DrawText(entry.Name, nameX, top + 12, tint: chosen ? ChosenNameTint : NameTint);
            if (!equipment) DrawText(entry.Count.ToString(), 166, top + 12, rightAlign: true);
        }
        // The retail's leaf pointer stands at column 8 and its ink ends twelve rows above the row's bar.
        if (_chosen >= 0 && _chosen < _entries.Count)
            layer.Sprite(cursorAtlasId, 31, 44, 17, 20, 8, 50 + 16 * _chosen - 12, 17, 20);

        // Right side: bag summary & commands.
        _lettering.DrawTo(layer, labelsAtlasId, _words.Title, 175, 12, Vector4.One);
        int chosenCategory = _chosen >= 0 && _chosen < _entries.Count ? _entries[_chosen].Category : -1;
        // While the cursor is on the list of things the retail greys the category rows and leaves the chosen
        // thing's own category bright, so the player sees where the thing would go (m_047: MISC stays white,
        // the other six grey). With the cursor off the list every row is bright (m_014, m_049, c_013).
        bool focused = chosenCategory >= 0;
        for (int c = 0; c < _words.Categories.Length && c < Limits.Length; c++)
        {
            // The retail names every category and prints every limit in white, and paints the count blue while
            // the category still has room, so a full category reads white like its limit.
            string most = Limits[c].ToString(), count = _carried[c].ToString();
            float slashAt = 295 - 2 * _lettering.Width("0") - _lettering.Width(_words.Slash);
            bool dimmed = focused && c != chosenCategory;
            Vector4 tint = dimmed ? DimTint : Vector4.One;
            _lettering.DrawTo(layer, labelsAtlasId, _words.Categories[c], 192, CategoryTops[c], tint);
            _lettering.DrawTo(layer, labelsAtlasId, most, 295 - _lettering.Width(most), CategoryTops[c], tint);
            _lettering.DrawTo(layer, labelsAtlasId, _words.Slash, slashAt, CategoryTops[c], tint);
            _lettering.DrawTo(layer, labelsAtlasId, count, slashAt - _lettering.Width(count), CategoryTops[c],
                _carried[c] < Limits[c] && !dimmed ? ChosenTint : tint);
        }
        layer.Sprite(labelsAtlasId, 32, 130, 16, 16, 175, 109, 16, 16, new Vector4(0xF0 / 255f, 0x90 / 255f, 0xB0 / 255f, 1f));
        _lettering.DrawTo(layer, labelsAtlasId, _words.Get, 190, 112, Vector4.One);
        layer.Sprite(labelsAtlasId, 16, 130, 16, 16, 233, 109, 16, 16, new Vector4(0xC0 / 255f, 0x90 / 255f, 0xE0 / 255f, 1f));
        _lettering.DrawTo(layer, labelsAtlasId, _words.All, 249, 112, Vector4.One);
        layer.Sprite(labelsAtlasId, 48, 130, 16, 16, 175, 125, 16, 16, new Vector4(0x90 / 255f, 0xB0 / 255f, 0xD0 / 255f, 1f));
        _lettering.DrawTo(layer, labelsAtlasId, _words.End, 190, 128, Vector4.One);

        // Left side: chosen entry description.
        if (chosenCategory >= 0 || _entries.Count > 0)
        {
            layer.Sprite(labelsAtlasId, 96, 153, 50, 7, 9, 181, 50, 7);
            string help = _chosen >= 0 && _chosen < _entries.Count ? _entries[_chosen].Help : "";
            var lines = help.Split('\n');
            for (int i = 0; i < lines.Length && i < 3; i++)
                DrawText(lines[i], 15, 190 + 13 * i + 12);
        }
    }
}
