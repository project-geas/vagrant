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
public readonly record struct GadgetBagEntry(string Name, int Count, int Category, int Icon, string Help, int Material = 0, bool Key = false);

/// <summary>Localized labels for the gadget bag window (MENU/MENUB.PRG).</summary>
public sealed record GadgetBagWords(string Title, string[] Categories, string Slash, string Get, string All, string End, string Leave)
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
            words["end"]?.GetValue<string>() ?? "",
            words["leave"]?.GetValue<string>() ?? "");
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
    /// <summary>
    /// The retail greys a thing it cannot take with the same blue-violet its command list greys BREAK ARTS
    /// with (the disc's 104, 108, 176 over the system's white).
    /// </summary>
    private static readonly Vector4 GreyedTint = new(104f / 222f, 108f / 222f, 176f / 222f, 1f);
    /// <summary>
    /// The orange the retail paints a count with when the chosen thing needs that category and the category
    /// is full, so the player sees that the thing cannot be taken (the footage's 243, 124, 65).
    /// </summary>
    private static readonly Vector4 OrangeTint = new(243f / 222f, 124f / 222f, 65f / 222f, 1f);
    private static readonly Rgba32 IconBox = new(0x30, 0x9C, 0x98, 255);
    private static readonly Rgba32 BarLight = new(0x00, 0x32, 0x61, 255), BarDark = new(0x00, 0x02, 0x2E, 255);
    private static readonly Rgba32 ChosenLight = new(0x08, 0x34, 0x5C, 255), ChosenDark = new(0x00, 0x03, 0x2E, 255);
    private static readonly Rgba32 White = new(255, 255, 255, 255);

    private GadgetBagWords? _words;
    private HudLetteringLayout? _lettering;
    private IReadOnlyList<GadgetBagEntry> _entries = Array.Empty<GadgetBagEntry>();
    private int[] _carried = new int[7];
    private int _chosen;
    private bool _focused = true;

    public void Configure(HudLetteringLayout? lettering, GadgetBagWords? words)
    {
        _lettering = lettering;
        _words = words;
    }

    /// <summary>
    /// The list of things, the thing under the cursor, the bag's counts and whether the cursor is on the
    /// list at all: while the retail asks whether to leave the chest the cursor is on its prompt, the list
    /// loses its leaf and its bright category (m_014, g_0194).
    /// </summary>
    public void Set(IReadOnlyList<GadgetBagEntry> entries, int chosen, int[] carried, bool focused = true)
    {
        _entries = entries;
        _chosen = chosen;
        _carried = carried;
        _focused = focused;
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
            var (from, to) = chosen && _focused ? (ChosenLight, ChosenDark) : (BarDark, BarLight);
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
            // The retail draws a key item (the disc's keys and sigils) in the page's gold, a thing whose bag
            // category is full in its blue-violet, and every other thing in the page's cool white; the row
            // under the cursor is no different from the rest (m_047's sigil is a key, and the footage's
            // other chests show the cursor's row in white, g_0193, g2_0604).
            bool full = entry.Category >= 0 && entry.Category < Limits.Length && _carried[entry.Category] >= Limits[entry.Category];
            DrawText(entry.Name, nameX, top + 12, tint: entry.Key ? ChosenNameTint : full ? GreyedTint : NameTint);
            // The retail prints the count in the HUD's own serif digits (m_047's sigil count is a serif
            // one at columns 161 to 163), so it is drawn with the HUD's lettering and not the page's font.
            if (!equipment) DrawText(entry.Count.ToString(), 166, top + 12, rightAlign: true);
        }
        // The retail's leaf pointer stands at column 8 and its ink ends twelve rows above the row's bar.
        if (_focused && _chosen >= 0 && _chosen < _entries.Count)
            layer.Sprite(cursorAtlasId, 31, 44, 17, 20, 8, 50 + 16 * _chosen - 12, 17, 20);

        // Right side: bag summary & commands.
        _lettering.DrawTo(layer, labelsAtlasId, _words.Title, 175, 12, Vector4.One);
        int chosenCategory = _chosen >= 0 && _chosen < _entries.Count ? _entries[_chosen].Category : -1;
        // While the cursor is on the list of things the retail brightens the categories the chosen thing would
        // go into and greys the rest, so the player sees where the thing would go (m_047: MISC stays white, the
        // other six grey). A weapon needs the weapon, the blade and the grip slots, so it brightens all three
        // (the footage's Pink Squirrel, g2_0030). With the cursor off the list every row is bright (m_014,
        // m_049, c_013).
        bool focused = _focused && chosenCategory >= 0;
        for (int c = 0; c < _words.Categories.Length && c < Limits.Length; c++)
        {
            // The retail names every category and prints every limit in white, and paints the count blue while
            // the category still has room, so a full category reads white like its limit.
            string most = Limits[c].ToString(), count = _carried[c].ToString();
            float slashAt = 295 - 2 * _lettering.Width("0") - _lettering.Width(_words.Slash);
            bool bright = focused && (c == chosenCategory || (chosenCategory == 0 && c is 1 or 2));
            bool dimmed = focused && !bright;
            Vector4 tint = dimmed ? DimTint : Vector4.One;
            _lettering.DrawTo(layer, labelsAtlasId, _words.Categories[c], 192, CategoryTops[c], tint);
            _lettering.DrawTo(layer, labelsAtlasId, most, 295 - _lettering.Width(most), CategoryTops[c], tint);
            _lettering.DrawTo(layer, labelsAtlasId, _words.Slash, slashAt, CategoryTops[c], tint);
            // A count the chosen thing needs and that is full turns orange: the retail's warning that the
            // thing cannot be taken (the footage's WEAPON, BLADE and GRIP counts, g2_0030).
            Vector4 countTint = dimmed ? tint : bright && _carried[c] >= Limits[c] ? OrangeTint
                : _carried[c] < Limits[c] ? ChosenTint : Vector4.One;
            _lettering.DrawTo(layer, labelsAtlasId, count, slashAt - _lettering.Width(count), CategoryTops[c], countTint);
        }
        // The retail draws a soft olive band behind each button row, on the rows the words sit on (the GET
        // row's band is rows 112 to 121 and the END row's 128 to 137, m_047) and fading out to the right: the
        // GET row's band is still olive at column 274 and gone by 312, the END row's is gone by 247.
        layer.Gradient(175f, 112f, 137f, 10f, new Rgba32(50, 44, 22, 255), new Rgba32(50, 44, 22, 0));
        layer.Gradient(175f, 128f, 72f, 10f, new Rgba32(50, 44, 22, 255), new Rgba32(50, 44, 22, 0));
        // While the retail asks whether to leave the chest its commands grey with the rest (m_014: the words
        // read 122 where they read 251).
        Vector4 commandTint = _focused ? Vector4.One : DimTint;
        // The retail's buttons stand twenty columns after their icon: the GET icon at 175 and its word at
        // 195, the ALL icon at 231 and its word at 251 (m_047, g_0193).
        layer.Sprite(labelsAtlasId, 32, 130, 16, 16, 175, 109, 16, 16, new Vector4(0xF0 / 255f, 0x90 / 255f, 0xB0 / 255f, 1f));
        _lettering.DrawTo(layer, labelsAtlasId, _words.Get, 195, 112, commandTint);
        layer.Sprite(labelsAtlasId, 16, 130, 16, 16, 231, 109, 16, 16, new Vector4(0xC0 / 255f, 0x90 / 255f, 0xE0 / 255f, 1f));
        _lettering.DrawTo(layer, labelsAtlasId, _words.All, 251, 112, commandTint);
        layer.Sprite(labelsAtlasId, 48, 130, 16, 16, 175, 125, 16, 16, new Vector4(0x90 / 255f, 0xB0 / 255f, 0xD0 / 255f, 1f));
        _lettering.DrawTo(layer, labelsAtlasId, _words.End, 195, 128, commandTint);

        // Left side: chosen entry description. While the retail asks whether to leave the chest its CAUTION
        // box stands where the help does (m_014, g_0194), so the page gives the place up.
        if (_focused && _entries.Count > 0)
        {
            layer.Sprite(labelsAtlasId, 96, 153, 50, 7, 9, 181, 50, 7);
            string help = _chosen >= 0 && _chosen < _entries.Count ? _entries[_chosen].Help : "";
            var lines = help.Split('\n');
            for (int i = 0; i < lines.Length && i < 3; i++)
                DrawText(lines[i], 15, 190 + 13 * i + 12);
        }
    }
}
