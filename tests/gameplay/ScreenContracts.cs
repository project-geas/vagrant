// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json.Nodes;
using Wol.Engine.Display;
using Wol.Engine.Imaging;
using Wol.Engine.PS1;
using Wol.Games.Vagrant.Battle;
using Wol.Games.Vagrant.Ending;
using Wol.Games.Vagrant.Field;
using Wol.Games.Vagrant.Installation;

internal static class ScreenContracts
{
    private sealed class MemoryPs1Screen : IPs1ScreenHost
    {
        public bool Visible { get; set; } = true;
        public int Presents { get; private set; }
        public int LastWidth { get; private set; }
        public int LastHeight { get; private set; }
        public int LastLevels { get; private set; }

        public void Present(int width, int height, int levels, ReadOnlySpan<byte> pixels)
        {
            Presents++;
            LastWidth = width;
            LastHeight = height;
            LastLevels = levels;
            if (pixels.Length < width * height * levels * 4)
                throw new InvalidOperationException("Transfer buffer smaller than declared dimensions.");
        }

        public void Clear() => Presents = 0;
    }

    private sealed class FakeOverlay : IScreenOverlay
    {
        public string? LastLayerId { get; private set; }
        public OverlayLayer? LastLayer { get; private set; }
        public int AtlasesRegistered { get; private set; }
        public void SetDefocusQuads(float w, float h, IReadOnlyList<OverlayQuad> q) { }
        public void ClearDefocusQuads() { }
        public void SetBitmapGlyphs(string id, RasterImage? a, float w, float h, IReadOnlyList<OverlayGlyph> g, Rgba32? o = null) { }
        public void ClearBitmapGlyphs() { }
        public void SetFade(Rgba32 c, float a) { }
        public void ClearFade() { }
        public void SetCircles(IReadOnlyList<OverlayCircle> c) { }
        public void ClearCircles() { }
        public void RegisterAtlas(string id, RasterImage img) => AtlasesRegistered++;
        public void SetLayer(string id, OverlayLayer layer) { LastLayerId = id; LastLayer = layer; }
        public void ClearLayer(string id) { if (LastLayerId == id) LastLayer = null; }
    }

    public static void Check()
    {
        CheckHudLetteringLayout();
        CheckBagCounts();
        CheckRiskNumber();
        CheckSystemBoxState();
        CheckResultsRenderer();
        CheckEndingSession();
        CheckWeaponTrails();
        CheckOverlayPresenters();
        CheckMenuScroll();
        CheckCommandList();
        CheckGadgetBagCategories();
        CheckGadgetBagFocus();
        Console.WriteLine("SCREEN_CONTRACTS_OK: HudLetteringLayout, the gadget bag's counts, SystemBoxState, ResultsRenderer, EndingSession, WeaponTrails, the menu list's scroll, the command list's dimmed rows, the gadget bag's category colours and 2D OverlayLayer presenters without Godot");
    }

    private static void CheckHudLetteringLayout()
    {
        var widths = new int[96];
        var columns = new int[96];
        var kerning = new int[26 * 26];
        widths['A' - 32] = 8; columns['A' - 32] = 10; // even -> row 76
        widths['V' - 32] = 9; columns['V' - 32] = 21; // odd  -> row 86, col 20
        kerning[('A' - 'A') * 26 + ('V' - 'A')] = 2;

        var layout = new HudLetteringLayout(widths, columns, kerning);
        var glyphs = new List<OverlayGlyph>();
        float end = layout.Layout("AV", 10f, 20f, new Rgba32(255, 255, 255, 255), glyphs);
        if (glyphs.Count != 2 || glyphs[0].SrcX != 10 || glyphs[0].SrcY != 76 || glyphs[1].SrcX != 20 || glyphs[1].SrcY != 86)
            throw new InvalidOperationException("HudLetteringLayout produced unexpected glyph atlas coordinates.");
        if (MathF.Abs(glyphs[1].DestX - 16f) > 1e-4f || MathF.Abs(end - 25f) > 1e-4f || MathF.Abs(layout.Width("AV") - 15f) > 1e-4f)
            throw new InvalidOperationException("HudLetteringLayout kerning or total width mismatch.");

        // A pair of digits overlaps by a column, so the digits stand eight columns apart (the footage's "16 / 16").
        widths['1' - 32] = 9; columns['1' - 32] = 64;
        widths['6' - 32] = 9; columns['6' - 32] = 114;
        var digits = new List<OverlayGlyph>();
        layout.Layout("16", 254f, 20f, new Rgba32(255, 255, 255, 255), digits);
        if (digits.Count != 2 || MathF.Abs(digits[1].DestX - 262f) > 1e-4f || MathF.Abs(layout.Width("16") - 17f) > 1e-4f)
            throw new InvalidOperationException("HudLetteringLayout did not overlap the digits by a column.");
    }

    /// <summary>
    /// The risk line: with a risk the label is the HUD lettering's RISK with its cell at (9, 25) and the number is
    /// the HUD page's large digit with its cell at (63, 25) (the 4K battle frame at 48:00); with no risk the line
    /// reads RISK  ZERO with its cell at (11, 22) (the 4K field frame at 30:08). The gauge's green fill lies in
    /// the track under the HP block, four columns in for a risk of six.
    /// </summary>
    private static void CheckRiskNumber()
    {
        var widths = new int[96];
        var columns = new int[96];
        for (int i = 0; i < 96; i++) { widths[i] = 6; columns[i] = i * 2; }
        var layer = new OverlayLayer { VirtualWidth = 320f, VirtualHeight = 224f };
        BattleHudPresenter.ComposeRisk(layer, new HudLetteringLayout(widths, columns, new int[26 * 26]), 6);
        bool label = false, number = false;
        foreach (var command in layer.Commands)
            if (command is OverlaySpriteCommand sprite)
            {
                if (sprite.AtlasId == "labels" && MathF.Abs(sprite.DestX - 9f) <= 0.01f && MathF.Abs(sprite.DestY - 25f) <= 0.01f) label = true;
                if (sprite.AtlasId == "digits" && MathF.Abs(sprite.DestX - 63f) <= 0.01f && MathF.Abs(sprite.DestY - 25f) <= 0.01f) number = true;
            }
        if (!label) throw new InvalidOperationException("The risk label is not the lettering font's RISK at (9, 25).");
        if (!number) throw new InvalidOperationException("The risk number is not the HUD page's large digit at (63, 25).");

        bool gauge = false, track = false;
        foreach (var command in layer.Commands)
            if (command is OverlayRectCommand rect)
            {
                if (MathF.Abs(rect.X - 10f) <= 0.01f && MathF.Abs(rect.Y - 23f) <= 0.01f && MathF.Abs(rect.Width - 1f) <= 0.01f && MathF.Abs(rect.Height - 3f) <= 0.01f) gauge = true;
                if (MathF.Abs(rect.X - 9f) <= 0.01f && MathF.Abs(rect.Y - 22f) <= 0.01f && MathF.Abs(rect.Width - 66f) <= 0.01f && MathF.Abs(rect.Height - 5f) <= 0.01f) track = true;
            }
        if (!gauge) throw new InvalidOperationException("The risk gauge does not fill four columns of the track under the HP block.");
        if (!track) throw new InvalidOperationException("The risk gauge has no track under the HP block.");

        var zero = new OverlayLayer { VirtualWidth = 320f, VirtualHeight = 224f };
        BattleHudPresenter.ComposeRisk(zero, new HudLetteringLayout(widths, columns, new int[26 * 26]), 0);
        bool zeroText = false;
        foreach (var command in zero.Commands)
            if (command is OverlaySpriteCommand sprite && sprite.AtlasId == "labels" && MathF.Abs(sprite.DestX - 11f) <= 0.01f && MathF.Abs(sprite.DestY - 22f) <= 0.01f)
                zeroText = true;
        if (!zeroText) throw new InvalidOperationException("The risk line with no risk does not read RISK  ZERO at (11, 22).");
    }

    /// <summary>
    /// The gadget bag's counts, as the footage shows them (the 4K frame's "WEAPON 8/ 8" and "BLADE 16/ 16"): the
    /// carried count is right-aligned in the field that ends at column 271, the slash stands at 271 and the limit in the
    /// field that ends at 295, with the digits eight columns apart.
    /// </summary>
    private static void CheckBagCounts()
    {
        var widths = new int[96];
        var columns = new int[96];
        for (int i = 0; i < 96; i++) { widths[i] = 9; columns[i] = i * 2; }
        widths['/' - 32] = 6;
        var lettering = new HudLetteringLayout(widths, columns, new int[26 * 26]);
        var layer = new OverlayLayer { VirtualWidth = 320f, VirtualHeight = 224f };
        var bag = new GadgetBagPresenter();
        bag.Configure(lettering, new GadgetBagWords("GADGET BAG", ["WEAPON", "BLADE", "GRIP", "SHIELD", "ARMOR", "GEM", "MISC"], "/", "GET", "ALL", "END", ""));
        bag.Set([], -1, [0, 6, 0, 0, 0, 0, 0]);
        bag.Compose(layer, "labels", "cursor", "system");
        var blade = new List<float>();
        foreach (var command in layer.Commands)
            if (command is OverlaySpriteCommand sprite && MathF.Abs(sprite.DestY - 36f) < 0.01f) blade.Add(sprite.DestX);
        foreach (float x in new[] { 262f, 271f, 278f, 286f })
            if (!blade.Exists(v => MathF.Abs(v - x) < 0.01f))
                throw new InvalidOperationException("The bag's counts are not at the footage's column " + x + ".");
        foreach (float x in new[] { 261f, 270f, 277f, 285f })
            if (blade.Exists(v => MathF.Abs(v - x) < 0.01f))
                throw new InvalidOperationException("The bag's counts stand a column off the footage's " + x + ".");
    }

    private static void CheckSystemBoxState()
    {
        var box = new SystemBoxState();
        box.Open(3, 1, centred: true);
        // The disc's box layout (BATTLE.PRG 0x800CCF08): the first line's top at 242 less 13 a line, the black band
        // two above it (retail's wine-cellar frame puts the band at 188 for the four-line box, so 201 for this one).
        if (box.BoxTop != 203 || box.BandTop != 201 || box.HeaderRect.Width != 33)
            throw new InvalidOperationException("SystemBoxState 3-line CAUTION layout mismatch.");
        if (!box.SetText("No target in range!") || box.SetText("No target in range!"))
            throw new InvalidOperationException("SystemBoxState.SetText change detection failed.");
        if (box.TextTop != 210 || box.LineBaselineY(0) != 222)
            throw new InvalidOperationException("SystemBoxState single-line header offset mismatch.");
        // A centred one-line message stands seven lower than the box's first line (the footage's CAUTION box), and a
        // left-aligned one stands at it (the menu's help under INFORMATION).
        box.Open(4, 1, centred: true);
        box.SetText("No target in range!");
        if (box.BoxTop != 190 || box.BandTop != 188 || box.TextTop != 197)
            throw new InvalidOperationException("SystemBoxState centred one-line layout mismatch.");
        box.Open(4, 2, centred: false);
        box.SetText("Help");
        if (box.BoxTop != 190 || box.TextTop != 190 || MathF.Abs(box.LineX(100f) - 16f) > 1e-4f)
            throw new InvalidOperationException("SystemBoxState 4-line left-aligned layout mismatch.");
        // The header words are the HUD page's own words, each in its own box on the page (CAUTION at (64, 145) by
        // 33, INFORMATION at (96, 153) by 50, CHECK at (64, 153) by 26), and every one of them stands with its
        // box's left edge on column 9 (the longplay's fifty menu frames all put the word's ink from column 9.4).
        var header = new SystemBoxState();
        header.Open(4, 2);
        header.SetText("Help");
        if (header.HeaderRect.X != 96 || header.HeaderRect.Y != 153 || header.HeaderRect.Width != 50 || header.HeaderRect.Height != 7)
            throw new InvalidOperationException("SystemBoxState INFORMATION header rect mismatch.");
        var headerLayer = new OverlayLayer();
        header.Compose(headerLayer, "labels", "system");
        var word = headerLayer.Commands.Find(c => c is OverlaySpriteCommand s && s.AtlasId == "labels") as OverlaySpriteCommand;
        if (word is null || word.DestX != 9f || word.DestY != 181f || word.SrcX != 96f || word.SrcY != 153f || word.SrcW != 50f)
            throw new InvalidOperationException("The system box's header word is not where retail's is.");
    }

    private static void CheckResultsRenderer()
    {
        var canvas = new Ps1GpuCanvas();
        var renderer = new ResultsRenderer(canvas);
        var state = new ResultsState(() => 0x20);
        var reel = new (int, int)[16];
        for (int i = 0; i < 16; i++) reel[i] = (13, 2);
        state.Configure(new ResultsTables([10], [10], [0], [0L], [reel, reel, reel]));
        state.Open(12345, 50, 0, 100, 100, 100, ending: false);
        renderer.Compose(state);
        canvas.EndFrame();
        if (canvas.Levels < 1 || canvas.Pixels.Length != Ps1GpuCanvas.FrameWidth * canvas.ImageHeight * 4)
            throw new InvalidOperationException("ResultsRenderer failed to produce a valid PS1 canvas transfer buffer.");
    }

    private static void CheckEndingSession()
    {
        var canvas = new Ps1GpuCanvas();
        var screen = new MemoryPs1Screen();
        var session = new EndingSession(canvas, screen);
        // Advance 2 frames at 60 Hz against a loaded-empty EndingPlayer (no tasks -> immediately finishes after fade or runs frames).
        session.Advance(EndingPlayer.FrameTime * 2.5, startPressed: false);
        if (session.Frames != 2 || screen.Presents != 2 || screen.LastWidth != Ps1GpuCanvas.FrameWidth || screen.LastHeight != Ps1GpuCanvas.FrameHeight)
            throw new InvalidOperationException($"EndingSession presented {screen.Presents} frames (expected 2).");
    }

    private static void CheckWeaponTrails()
    {
        var trails = new WeaponTrails();
        trails.Add("ashley", 0x40, 128f, style: 17, rgb: (128, 64, 32));
        var quads = new List<TrailQuad>();
        for (int step = 0; step < 5; step++)
        {
            quads.Clear();
            trails.Step((_, _, len) => (new System.Numerics.Vector3(step * 10, 0, 0), new System.Numerics.Vector3(step * 10 - len, 0, 0)), quads);
        }
        if (quads.Count != 5 || !quads[0].Subtract || quads[0].Strip != 1)
            throw new InvalidOperationException($"WeaponTrails emitted {quads.Count} quads (expected 5, subtract=true, strip=1).");
        trails.EndAll();
        for (int i = 0; i < 9; i++)
        {
            quads.Clear();
            trails.Step((_, _, len) => (System.Numerics.Vector3.Zero, new System.Numerics.Vector3(-len, 0, 0)), quads);
        }
        if (trails.ActiveCount != 0)
            throw new InvalidOperationException("WeaponTrails did not retire ended trail after 8 frames.");
    }

    /// <summary>
    /// The magic list's pointer and its scroll markers, as the longplay shows them: the amber leaf on the chosen row
    /// (the magic page's s_0461 puts the leaf's ink on columns 179 to 193 and rows 138 to 153) and the blue wedges at
    /// the head and the tail of a scrolled list (rows 47 to 59 and 164 to 176), whose rows are dimmed.
    /// </summary>
    private static void CheckMenuScroll()
    {
        var widths = new int[96];
        var columns = new int[96];
        for (int i = 0; i < 96; i++) { widths[i] = 6; columns[i] = i * 2; }
        var menu = new MenuListPresenter();
        menu.Configure(new HudLetteringLayout(widths, columns, new int[26 * 26]));
        menu.Set(
            ["Silence", "Magic Ward", "Stun Cloud", "Poison Mist", "Curse", "Fixate", "Dispel", "Unlock"],
            5, header: "MAGIC", help: "Support Magic", moreAbove: true, moreBelow: true);
        var layer = new OverlayLayer { VirtualWidth = 320f, VirtualHeight = 224f };
        menu.Compose(layer, "labels", "cursor", "digits", "system");

        bool leaf = false, up = false, down = false;
        foreach (var command in layer.Commands)
            if (command is OverlaySpriteCommand sprite)
            {
                if (sprite.AtlasId == "cursor" && sprite.SrcX == 31 && sprite.SrcY == 44
                    && MathF.Abs(sprite.DestX - 177f) <= 0.01f && MathF.Abs(sprite.DestY - 103f) <= 0.01f) leaf = true;
                if (sprite.AtlasId == "digits" && sprite.SrcX == 0 && sprite.SrcY == 49
                    && MathF.Abs(sprite.DestX - 179f) <= 0.01f && MathF.Abs(sprite.DestY - 31f) <= 0.01f) up = true;
                if (sprite.AtlasId == "digits" && sprite.SrcX == 16 && sprite.SrcY == 49
                    && MathF.Abs(sprite.DestX - 180f) <= 0.01f && MathF.Abs(sprite.DestY - 147f) <= 0.01f) down = true;
            }
        if (!leaf) throw new InvalidOperationException("The menu list's pointer is not the amber leaf on the chosen row.");
        if (!up) throw new InvalidOperationException("The menu list has no wedge at the head of a scrolled list.");
        if (!down) throw new InvalidOperationException("The menu list has no wedge at the tail of a scrolled list.");

        string first = "", chosen = "";
        foreach (var command in layer.Commands)
            if (command is OverlayTextCommand text)
            {
                if (text.Text == "Silence") first = $"{text.Colour.Red},{text.Colour.Green},{text.Colour.Blue}";
                if (text.Text == "Dispel") chosen = $"{text.Colour.Red},{text.Colour.Green},{text.Colour.Blue}";
            }
        if (first != "104,108,176") throw new InvalidOperationException("The menu list's first row is not dimmed when the list scrolls.");
        if (chosen != "255,255,255") throw new InvalidOperationException("The menu list's chosen row is dimmed.");
    }

    /// <summary>
    /// The command menu lists every command and dims the ones that cannot be used: the retail's own frame
    /// (the longplay's s_0248) shows all ten commands with BREAK ARTS dim under the bright MAGIC and
    /// BATTLE ABILITIES, so the list holds ten rows and a command that cannot be used is drawn dimmed.
    /// </summary>
    private static void CheckCommandList()
    {
        bool All(int row) => true;
        if (FieldMenuPages.CommandKind(FieldMenuController.Arts, weaponDrawn: true, usable: row => row != FieldMenuController.Arts) != 1)
            throw new InvalidOperationException("A command that cannot be used is not dimmed in the command menu.");
        if (FieldMenuPages.CommandKind(FieldMenuController.Arts, weaponDrawn: false, usable: All) != 1)
            throw new InvalidOperationException("BREAK ARTS is not dimmed without a weapon drawn.");
        if (FieldMenuPages.CommandKind(FieldMenuController.Arts, weaponDrawn: true, usable: All) != 0)
            throw new InvalidOperationException("BREAK ARTS is dimmed with a weapon drawn and arts to use.");
        if (FieldMenuPages.CommandKind(FieldMenuController.Magic, weaponDrawn: true, usable: All) != 0)
            throw new InvalidOperationException("A command that can be used is dimmed in the command menu.");

        var names = new[] { "MAGIC", "BREAK ARTS", "BATTLE ABILITIES", "ITEMS", "STATUS", "MAP", "DATA", "OPTIONS", "SCORE", "QUICK MANUAL" };
        var kinds = new List<int>();
        for (int i = 0; i < names.Length; i++) kinds.Add(FieldMenuPages.CommandKind(i, weaponDrawn: true, usable: row => row != FieldMenuController.Arts));
        var widths = new int[96];
        var columns = new int[96];
        for (int i = 0; i < 96; i++) { widths[i] = 6; columns[i] = i * 2; }
        var menu = new MenuListPresenter();
        menu.Configure(new HudLetteringLayout(widths, columns, new int[26 * 26]));
        menu.Set(names, 0, kinds: kinds);
        var layer = new OverlayLayer { VirtualWidth = 320f, VirtualHeight = 224f };
        menu.Compose(layer, "labels", "cursor", "digits", "system");

        var drawn = new List<(string Text, float X, float Y, string Colour)>();
        foreach (var command in layer.Commands)
            if (command is OverlayTextCommand text)
                drawn.Add((text.Text, text.X, text.Y, $"{text.Colour.Red},{text.Colour.Green},{text.Colour.Blue}"));
        if (drawn.Count != names.Length)
            throw new InvalidOperationException("The command menu does not list all ten commands.");
        for (int i = 0; i < names.Length; i++)
        {
            if (drawn[i].Text != names[i]) throw new InvalidOperationException("The command menu's rows are out of order.");
            if (MathF.Abs(drawn[i].X - 198f) > 0.01f || MathF.Abs(drawn[i].Y - (30f + 16f * i)) > 0.01f)
                throw new InvalidOperationException("A command menu row does not stand sixteen rows from the one above it.");
        }
        if (drawn[1].Colour != "104,108,176")
            throw new InvalidOperationException("The command menu does not dim a command that cannot be used.");
        if (drawn[0].Colour != "255,255,255" || drawn[2].Colour != "255,255,255")
            throw new InvalidOperationException("The command menu dims a command that can be used.");
    }

    /// <summary>The gadget bag's category rows: every name and every limit in white, and the count blue while the category still has room.</summary>
    private static void CheckGadgetBagCategories()
    {
        var widths = new int[96];
        var columns = new int[96];
        for (int i = 0; i < 96; i++) { widths[i] = 6; columns[i] = i * 2; }
        var categories = new[] { "WEAPON", "BLADE", "GRIP", "SHIELD", "ARMOR", "GEM", "MISC" };
        var bag = new GadgetBagPresenter();
        bag.Configure(new HudLetteringLayout(widths, columns, new int[26 * 26]),
            new GadgetBagWords("GADGET BAG", categories, "/", "GET", "ALL", "END", ""));
        int[] carried = { 8, 16, 16, 8, 6, 48, 4 };
        bag.Set(Array.Empty<GadgetBagEntry>(), 0, carried);
        var layer = new OverlayLayer { VirtualWidth = 320f, VirtualHeight = 224f };
        bag.Compose(layer, "labels", "cursor", "system");

        int[] tops = { 24, 36, 48, 60, 72, 84, 96 };
        for (int c = 0; c < categories.Length; c++)
        {
            var row = new List<OverlaySpriteCommand>();
            foreach (var command in layer.Commands)
                if (command is OverlaySpriteCommand sprite && sprite.AtlasId == "labels"
                    && MathF.Abs(sprite.DestY - tops[c]) < 0.01f) row.Add(sprite);
            var names = row.FindAll(s => s.DestX < 260f);
            var counts = row.FindAll(s => s.DestX >= 260f && s.DestX < 277f);
            var limits = row.FindAll(s => s.DestX > 277f);
            if (names.Count != categories[c].Length)
                throw new InvalidOperationException("The gadget bag does not name every category.");
            if (counts.Count != carried[c].ToString().Length
                || limits.Count != GadgetBagPresenter.Limits[c].ToString().Length)
                throw new InvalidOperationException("The gadget bag's count and limit are not printed.");
            foreach (var sprite in names)
                if (TintColour(sprite.Tint) != "255,255,255")
                    throw new InvalidOperationException("The gadget bag dims a category name.");
            foreach (var sprite in limits)
                if (TintColour(sprite.Tint) != "255,255,255")
                    throw new InvalidOperationException("The gadget bag dims a category limit.");
            string wanted = carried[c] < GadgetBagPresenter.Limits[c] ? "80,112,255" : "255,255,255";
            foreach (var sprite in counts)
                if (TintColour(sprite.Tint) != wanted)
                    throw new InvalidOperationException("The gadget bag does not paint a count that still has room blue.");
        }

        // While the cursor is on the list of things the retail greys every category but the chosen thing's own
        // and leaves that one bright, so the player sees where the thing would go (m_047: MISC stays white and
        // the other six grey).
        var focusedBag = new GadgetBagPresenter();
        focusedBag.Configure(new HudLetteringLayout(widths, columns, new int[26 * 26]),
            new GadgetBagWords("GADGET BAG", categories, "/", "GET", "ALL", "END", ""));
        focusedBag.Set([new GadgetBagEntry("Chamomile Sigil", 1, 6, -1, "")], 0, carried);
        var focusedLayer = new OverlayLayer { VirtualWidth = 320f, VirtualHeight = 224f };
        focusedBag.Compose(focusedLayer, "labels", "cursor", "system");
        foreach (var command in focusedLayer.Commands)
            if (command is OverlaySpriteCommand sprite && sprite.AtlasId == "labels" && sprite.DestX < 260f)
            {
                int row = Array.IndexOf(tops, (int)sprite.DestY);
                if (row < 0) continue;
                string want = row == 6 ? "255,255,255" : "122,122,122";
                if (TintColour(sprite.Tint) != want)
                    throw new InvalidOperationException("The gadget bag does not grey the categories the chosen thing does not belong to.");
            }

        // The gadget bag's names are the page's cool white, a thing whose bag category is full is the retail's
        // blue-violet (m_014's Seventh Heaven, whose WEAPON category is 8/8, and m_049's Pelta Shield) and a key
        // item is its gold (m_047's Chamomile Sigil); the selected row's bar runs light to dark while every
        // other row runs dark to light.
        var bagGlyphs = new JsonObject();
        for (int code = 32; code < 127; code++)
            bagGlyphs[code.ToString()] = new JsonObject { ["rect"] = new JsonArray { (code - 32) * 12, 0, 12, 12 }, ["advance"] = 6 };
        var bagFont = new DialogueConversion.FontSheet(new JsonObject { ["glyphs"] = bagGlyphs });
        var named = new GadgetBagPresenter();
        named.Configure(new HudLetteringLayout(widths, columns, new int[26 * 26]),
            new GadgetBagWords("GADGET BAG", categories, "/", "GET", "ALL", "END", ""));
        named.Set([new GadgetBagEntry("Seventh Heaven", 0, 0, -1, ""), new GadgetBagEntry("Reinforced Glove", 0, 4, -1, "")], 0, carried);
        var namedLayer = new OverlayLayer { VirtualWidth = 320f, VirtualHeight = 224f };
        named.Compose(namedLayer, "labels", "cursor", "system", bagFont);
        var selected = new List<OverlaySpriteCommand>();
        var beside = new List<OverlaySpriteCommand>();
        foreach (var command in namedLayer.Commands)
        {
            if (command is OverlaySpriteCommand chosenGlyph && chosenGlyph.AtlasId == "system" && MathF.Abs(chosenGlyph.DestY - 50f) < 0.01f) selected.Add(chosenGlyph);
            if (command is OverlaySpriteCommand otherGlyph && otherGlyph.AtlasId == "system" && MathF.Abs(otherGlyph.DestY - 66f) < 0.01f) beside.Add(otherGlyph);
        }
        static int Letters(string text) { int n = 0; foreach (char c in text) if (c != ' ') n++; return n; }
        if (selected.Count != Letters("Seventh Heaven") || TintColour(selected[0].Tint) != "119,124,202")
            throw new InvalidOperationException("The gadget bag does not grey a thing whose bag category is full.");
        if (beside.Count != Letters("Reinforced Glove") || TintColour(beside[0].Tint) != "256,273,280")
            throw new InvalidOperationException("The gadget bag does not draw the names beside the cursor in its cool white.");
        if (MathF.Abs(selected[0].DestX - 46f) > 0.01f || MathF.Abs(beside[0].DestX - 46f) > 0.01f)
            throw new InvalidOperationException("The gadget bag's equipment rows do not print their names at column 46.");
        var bars = new List<OverlayGradientCommand>();
        var bands = new List<OverlayGradientCommand>();
        OverlaySpriteCommand? leaf = null;
        foreach (var command in namedLayer.Commands)
        {
            if (command is OverlayGradientCommand gradient)
            {
                if (gradient.X < 100f) bars.Add(gradient); else bands.Add(gradient);
            }
            if (command is OverlaySpriteCommand sprite && sprite.AtlasId == "cursor") leaf = sprite;
        }
        if (bars.Count != 2)
            throw new InvalidOperationException("The gadget bag does not draw a bar under every row.");

        // The retail's soft olive band sits on the rows the button words are on and fades out to the right: the
        // GET row's band is rows 112 to 121 and runs to column 312, the END row's is rows 128 to 137 and runs to
        // 247 (m_047).
        if (bands.Count != 2)
            throw new InvalidOperationException("The gadget bag does not draw a band behind each button row.");
        if (MathF.Abs(bands[0].X - 175f) > 0.01f || MathF.Abs(bands[0].Y - 112f) > 0.01f
            || MathF.Abs(bands[0].Width - 137f) > 0.01f || MathF.Abs(bands[0].Height - 10f) > 0.01f)
            throw new InvalidOperationException("The gadget bag's GET row does not draw its band on rows 112 to 121.");
        if (MathF.Abs(bands[1].X - 175f) > 0.01f || MathF.Abs(bands[1].Y - 128f) > 0.01f
            || MathF.Abs(bands[1].Width - 72f) > 0.01f || MathF.Abs(bands[1].Height - 10f) > 0.01f)
            throw new InvalidOperationException("The gadget bag's END row does not draw its band on rows 128 to 137.");
        if (TintColour(bands[0].From) != "50,44,22" || bands[0].From.Alpha != 255 || bands[0].To.Alpha != 0)
            throw new InvalidOperationException("The gadget bag's band does not fade out to the right.");

        // The retail's buttons stand twenty columns after their icons: the GET word at 195, the ALL icon at 231
        // and its word at 251, the END word at 195 (m_047, g_0193).
        int atGet = 0, atAll = 0;
        var icons = new List<OverlaySpriteCommand>();
        foreach (var command in namedLayer.Commands)
        {
            if (command is not OverlaySpriteCommand sprite) continue;
            if (sprite.AtlasId == "labels" && sprite.DestW == 16f) icons.Add(sprite);
            else if (sprite.AtlasId == "labels" && sprite.DestW == 6f)
            {
                if (MathF.Abs(sprite.DestX - 195f) < 0.01f) atGet++;
                if (MathF.Abs(sprite.DestX - 251f) < 0.01f) atAll++;
            }
        }
        if (atGet != 2 || atAll != 1)
            throw new InvalidOperationException("The gadget bag's button words do not stand twenty columns after their icons.");
        if (icons.Count != 3 || MathF.Abs(icons[1].DestX - 231f) > 0.01f)
            throw new InvalidOperationException("The gadget bag's ALL button does not stand at column 231.");
        if (TintColour(bars[0].From) != "8,52,92" || TintColour(bars[0].To) != "0,3,46")
            throw new InvalidOperationException("The gadget bag's selected row does not run light to dark.");
        if (TintColour(bars[1].From) != "0,2,46" || TintColour(bars[1].To) != "0,50,97")
            throw new InvalidOperationException("The gadget bag's other rows do not run dark to light.");
        if (MathF.Abs(bars[0].X - 46f) > 0.01f || MathF.Abs(bars[1].X - 46f) > 0.01f)
            throw new InvalidOperationException("The gadget bag's equipment rows do not start their bar at column 46.");
        if (leaf == null || MathF.Abs(leaf.DestX - 8f) > 0.01f || MathF.Abs(leaf.DestY - 38f) > 0.01f)
            throw new InvalidOperationException("The gadget bag's leaf pointer is not at column 8, twelve rows above the bar.");

        // An item row starts its bar at column 23, insets its name by six columns and prints its count at 163.
        var items = new GadgetBagPresenter();
        items.Configure(new HudLetteringLayout(widths, columns, new int[26 * 26]),
            new GadgetBagWords("GADGET BAG", categories, "/", "GET", "ALL", "END", ""));
        items.Set([new GadgetBagEntry("Chamomile Sigil", 1, 6, -1, "", Key: true)], 0, carried);
        var itemLayer = new OverlayLayer { VirtualWidth = 320f, VirtualHeight = 224f };
        items.Compose(itemLayer, "labels", "cursor", "system", bagFont);
        OverlayGradientCommand? itemBar = null;
        OverlaySpriteCommand? itemName = null, itemCount = null;
        foreach (var command in itemLayer.Commands)
        {
            if (command is OverlayGradientCommand gradient && gradient.X < 100f) itemBar = gradient;
            if (command is OverlaySpriteCommand nameGlyph && nameGlyph.AtlasId == "system" && MathF.Abs(nameGlyph.DestY - 50f) < 0.01f
                && MathF.Abs(nameGlyph.DestX - 29f) < 0.01f) itemName = nameGlyph;
            if (command is OverlaySpriteCommand countGlyph && countGlyph.AtlasId == "system" && MathF.Abs(countGlyph.DestY - 50f) < 0.01f
                && MathF.Abs(countGlyph.DestX - 160f) < 0.01f) itemCount = countGlyph;
        }
        if (itemBar == null || MathF.Abs(itemBar.X - 23f) > 0.01f)
            throw new InvalidOperationException("The gadget bag's item rows do not start their bar at column 23.");
        if (itemName == null || TintColour(itemName.Tint) != "233,272,91")
            throw new InvalidOperationException("The gadget bag's item row does not print a key item's name in gold at column 29.");
        if (itemCount == null)
            throw new InvalidOperationException("The gadget bag's item row does not right-align its count at column 163.");
    }

    /// <summary>
    /// The gadget bag's list of things: while the retail asks whether to leave the chest the cursor is on its
    /// prompt, so the list loses its leaf, its bright category and its bright commands (m_014, g_0194). A weapon
    /// needs the weapon, the blade and the grip slots, so it brightens all three and their full counts turn
    /// orange (the footage's Pink Squirrel, g2_0030).
    /// </summary>
    private static void CheckGadgetBagFocus()
    {
        var widths = new int[96];
        var columns = new int[96];
        for (int i = 0; i < 96; i++) { widths[i] = 6; columns[i] = i * 2; }
        var categories = new[] { "WEAPON", "BLADE", "GRIP", "SHIELD", "ARMOR", "GEM", "MISC" };
        var words = new GadgetBagWords("GADGET BAG", categories, "/", "GET", "ALL", "END", "Leave?");
        int[] carried = { 8, 16, 16, 8, 6, 48, 4 };
        int[] tops = { 24, 36, 48, 60, 72, 84, 96 };

        // A weapon under the cursor brightens the weapon, the blade and the grip categories, and their full
        // counts turn orange; the other categories are grey.
        var weapon = new GadgetBagPresenter();
        weapon.Configure(new HudLetteringLayout(widths, columns, new int[26 * 26]), words);
        weapon.Set([new GadgetBagEntry("Pink Squirrel", 0, 0, -1, "")], 0, carried);
        var weaponLayer = new OverlayLayer { VirtualWidth = 320f, VirtualHeight = 224f };
        weapon.Compose(weaponLayer, "labels", "cursor", "system");
        foreach (var command in weaponLayer.Commands)
        {
            if (command is not OverlaySpriteCommand sprite || sprite.AtlasId != "labels") continue;
            int row = Array.IndexOf(tops, (int)sprite.DestY);
            if (row < 0) continue;
            bool bright = row is 0 or 1 or 2;
            if (sprite.DestX < 260f && TintColour(sprite.Tint) != (bright ? "255,255,255" : "122,122,122"))
                throw new InvalidOperationException("The gadget bag does not brighten the categories a weapon needs.");
            if (sprite.DestX >= 260f && sprite.DestX < 277f && bright && TintColour(sprite.Tint) != "279,142,75")
                throw new InvalidOperationException("The gadget bag does not paint a full count the chosen thing needs orange.");
        }

        // While the retail asks whether to leave the chest the list loses its leaf and its bright commands.
        var asking = new GadgetBagPresenter();
        asking.Configure(new HudLetteringLayout(widths, columns, new int[26 * 26]), words);
        asking.Set([new GadgetBagEntry("Pelta Shield", 0, 3, -1, "")], 0, carried, focused: false);
        var askingLayer = new OverlayLayer { VirtualWidth = 320f, VirtualHeight = 224f };
        asking.Compose(askingLayer, "labels", "cursor", "system");
        foreach (var command in askingLayer.Commands)
            if (command is OverlaySpriteCommand sprite && sprite.AtlasId == "cursor")
                throw new InvalidOperationException("The gadget bag keeps its leaf while the retail asks whether to leave.");
        foreach (var command in askingLayer.Commands)
        {
            if (command is not OverlaySpriteCommand sprite || sprite.AtlasId != "labels") continue;
            int row = Array.IndexOf(tops, (int)sprite.DestY);
            if (row >= 0 && sprite.DestX < 260f && TintColour(sprite.Tint) != "255,255,255")
                throw new InvalidOperationException("The gadget bag greys a category while the retail asks whether to leave.");
        }
        foreach (var command in askingLayer.Commands)
            if (command is OverlaySpriteCommand sprite && sprite.AtlasId == "labels" && sprite.DestY is 112f or 128f
                && TintColour(sprite.Tint) != "122,122,122")
                throw new InvalidOperationException("The gadget bag keeps its commands bright while the retail asks whether to leave.");
    }

    private static string TintColour(Vector4 tint) =>
        $"{MathF.Round(tint.X * 255f)},{MathF.Round(tint.Y * 255f)},{MathF.Round(tint.Z * 255f)}";

    private static string TintColour(Rgba32 colour) => $"{colour.Red},{colour.Green},{colour.Blue}";

    private static void CheckOverlayPresenters()
    {
        var layer = new OverlayLayer { VirtualWidth = 320f, VirtualHeight = 224f };
        var widths = new int[96];
        var columns = new int[96];
        for (int i = 0; i < 96; i++) { widths[i] = 6; columns[i] = i * 2; }
        var lettering = new HudLetteringLayout(widths, columns, new int[26 * 26]);

        var box = new SystemBoxState();
        box.Open(3, 1, centred: true);
        box.SetText("Test");
        box.Compose(layer, "labels", "system");
        if (layer.Commands.Count < 6) throw new InvalidOperationException("SystemBoxState.Compose emitted too few commands.");

        var bag = new GadgetBagPresenter();
        bag.Configure(lettering, new GadgetBagWords("GADGET BAG", ["WEAPON", "BLADE", "GRIP", "SHIELD", "ARMOR", "GEM", "MISC"], "/", "GET", "ALL", "END", ""));
        bag.Set([new GadgetBagEntry("Fandango", 0, 0, 1, "Sword", 4)], 0, [1, 0, 0, 0, 0, 0, 0]);
        bag.Compose(layer, "labels", "cursor", "system");
        if (layer.Commands.Count < 10) throw new InvalidOperationException("GadgetBagPresenter.Compose emitted too few commands.");

        var menu = new MenuListPresenter();
        menu.Configure(lettering);
        menu.Set(["ITEMS", "STATUS"], 0, header: "COMMAND", help: "Pick one");
        menu.Compose(layer, "labels", "cursor", "digits", "system");
        if (layer.Commands.Count < 8) throw new InvalidOperationException("MenuListPresenter.Compose emitted too few commands.");

        var mcState = new MemoryCardState();
        mcState.OpenLoad(false, i => $"T{i}");
        var mcPresenter = new MemoryCardPresenter();
        mcPresenter.Compose(layer, mcState, new MemoryCardSlotSummary?[5], hasBackdrop: true, "NO DATA", "NEW SAVE");
        if (layer.Commands.Count < 6) throw new InvalidOperationException("MemoryCardPresenter.Compose emitted too few commands.");

        var minimap = new MinimapState();
        minimap.Set(true, 0f, true);
        minimap.Step30Hz();
        minimap.ComposeArea(layer, [new MinimapRoomData(true, [new(0, 0, 0), new(64, 0, 0), new(64, 0, 64), new(0, 0, 64)], [(0, 1)], [(0, 1), (1, 2)], [(0, 1, 2, 3)], [], [(0, 0, 0)])], -1, _ => true, "cursor");
        if (layer.Commands.Count < 5 || minimap.FrameColours().Length != 5)
            throw new InvalidOperationException("MinimapState.ComposeArea emitted too few commands.");

        var hudState = new BattleHudState();
        hudState.SetValues(120, 200, 40, 80, 10, true, [(100, 100), (100, 100), (100, 100), (100, 100), (100, 100)]);
        hudState.Step30Hz();
        var hudPresenter = new BattleHudPresenter();
        hudPresenter.Compose(layer, hudState, lettering, [new HudDamageNumber(new(160, 100), 42, 0)], null, null, false, true, false, false);
        if (layer.Commands.Count < 15) throw new InvalidOperationException("BattleHudPresenter.Compose emitted too few commands.");

        var mapState = new MapScreenState();
        mapState.Open(0f);
        mapState.LoadArea(1, [new MapRoomNode(0, 0, true, Vector3.Zero)], 0, -1);
        var mapPresenter = new MapCanvasPresenter();
        mapPresenter.Compose(
            layer,
            mapState,
            [new MapCanvasRoom("Wine Cellar", true, [new(-64, 0, -64), new(64, 0, -64), new(64, 0, 64), new(-64, 0, 64)], [], [(0, 1, 2, 3)], [(0, 1)], [], [(0, 0, 0)])],
            [1],
            ["", "Wine Cellar"],
            ["Unknown"],
            ["BACK", "NEXT", "ROTATION", "ZOOM", "MENU"],
            lettering,
            hasBackdrop: true);
        if (layer.Commands.Count < 15) throw new InvalidOperationException("MapCanvasPresenter.Compose emitted too few commands.");

        var itemMenu = new ItemMenuPresenter();
        itemMenu.Enter();
        itemMenu.Set("ITEMS", 0, "MISC", "64/64", [new ItemMenuRow("SILVER ORE", 12, -1, "Equip gear"), new ItemMenuRow("POT OF HERBS", -1, -1, "Set up")], 0, true);
        // The count on an item row is the disc's system font at eight twelfths, so the sheet the contract composes
        // with has the digits in twelve by twelve cells six columns apart.
        var countGlyphs = new JsonObject();
        for (int code = 32; code < 127; code++)
            countGlyphs[code.ToString()] = new JsonObject { ["rect"] = new JsonArray { (code - 32) * 12, 0, 12, 12 }, ["advance"] = 6 };
        var countFont = new DialogueConversion.FontSheet(new JsonObject { ["glyphs"] = countGlyphs });
        itemMenu.Compose(layer, lettering, stageShown: true, hasDigits: true, s => s.Length * 6f, _ => null, countFont);
        if (layer.Commands.Count < 15) throw new InvalidOperationException("ItemMenuPresenter.Compose emitted too few commands.");

        // The item page stands where retail's does, read on the console's 320 by 224 screen from the longplay's
        // item page: the MENU word's ink on rows 8 to 17 at columns 276 to 309, the page's title bar on rows 18 to 29
        // from column 180, the category's bar on rows 34 to 45 from column 180, and the item rows sixteen apart from
        // row 50.
        for (int i = 0; i < 24; i++) itemMenu.Step(false);
        itemMenu.Compose(layer, lettering, stageShown: false, hasDigits: true, s => s.Length * 6f, _ => null, countFont);
        if (layer.VirtualWidth != 320f || layer.VirtualHeight != 224f)
            throw new InvalidOperationException("The item menu's overlay is not on the console's 320 by 224 screen.");
        OverlaySpriteCommand? menuWord = null, information = null, thingPointer = null;
        float titleX = -1f;
        OverlayGradientCommand? title = null, category = null, firstRow = null, secondRow = null;
        foreach (var command in layer.Commands)
        {
            if (command is OverlaySpriteCommand sprite)
            {
                if (sprite.AtlasId == "menu_page") menuWord = sprite;
                else if (sprite.AtlasId == "labels" && sprite.SrcX == 96f) information = sprite;
                else if (sprite.AtlasId == "cursor" && sprite.SrcX == 16f) thingPointer = sprite;
                else if (sprite.AtlasId == "system_font" && titleX < 0f) titleX = sprite.DestX;
            }
            if (command is OverlayTextCommand word && word.X == 185f) titleX = word.X;
            if (command is not OverlayGradientCommand bar) continue;
            if (bar.Y == 18f) title = bar;
            else if (bar.Y == 34f) category = bar;
            else if (bar.Y == 50f) firstRow = bar;
            else if (bar.Y == 66f) secondRow = bar;
        }
        if (menuWord is null || menuWord.DestX != 275f || menuWord.DestY != 8f)
            throw new InvalidOperationException("The item menu's MENU word is not where retail's is.");
        if (title is null || title.X != 180f || title.Y != 18f || title.Width != 140f || title.Height != 12f)
            throw new InvalidOperationException("The item menu's title bar is not where retail's is.");
        if (category is null || category.X != 180f || category.Y != 34f || category.Width != 140f || category.Height != 12f)
            throw new InvalidOperationException("The item menu's category bar is not where retail's is.");
        // The rows' bar starts at column 168 and runs to the screen's edge (the longplay's s_0600: the bar's dark
        // end at 168, its light end at 318 and the name's ink from 174), and the list of things has the cursor page's
        // yellow triangle at column 155 (the longplay's s_0600: the triangle's ink on rows 107 to 120).
        if (firstRow is null || secondRow is null || firstRow.X != 168f || firstRow.Y != 50f || secondRow.Y != 66f)
            throw new InvalidOperationException("The item menu's rows are not sixteen apart where retail's are.");
        if (thingPointer is null || thingPointer.DestX != 155f || thingPointer.DestY != 43f || thingPointer.SrcY != 49f || thingPointer.SrcW != 15f)
            throw new InvalidOperationException("The item menu's pointer is not where retail's is.");
        if (information is null || information.DestX != 9f || information.DestY != 181f || information.SrcX != 96f || information.SrcY != 153f || information.SrcW != 50f)
            throw new InvalidOperationException("The item menu's INFORMATION heading is not where retail's is.");
        if (titleX != 185f)
            throw new InvalidOperationException("The item menu's page word is not where retail's is.");

        // The count on an item row: the disc's system font at eight twelfths, four columns wide and six lines high,
        // the digits five columns apart with the last one's cell at column 304 so the ink ends at column 308.
        var counts = new List<OverlaySpriteCommand>();
        foreach (var command in layer.Commands)
            if (command is OverlaySpriteCommand sprite && sprite.AtlasId == "system_font" && sprite.DestY == 53f) counts.Add(sprite);
        if (counts.Count != 2 || counts[0].DestX != 299f || counts[1].DestX != 304f
            || counts[0].DestW != 8f || counts[0].DestH != 8f || counts[0].SrcX != 204f || counts[1].SrcX != 216f)
            throw new InvalidOperationException("The item row's count is not where retail's is.");

        var emitter = new int[0xCC];
        emitter[0x24] = 64; // extent.X low byte
        emitter[0x28] = 32; // extent.Y low byte
        var ring = EffectGeometry.Create("closed_ring", emitter, lifetime: 4, parameter: 0, Array.Empty<int[]>());
        ring.Record = 0;
        var ctx = new EffectRendererContext
        {
            Curves = Array.Empty<int[]>(),
            Frames = Array.Empty<int[][]>(),
            Programs = Array.Empty<uint[]>(),
            RecordBlend = _ => 1,
            RecordRect = _ => [0, 0, 16, 16],
            AtlasSize = new(256, 256),
            StandardColours = Array.Empty<int[]>(),
            Pages = new Dictionary<string, int>(),
            PageSize = _ => Vector2.One,
            RandomRange = (a, _) => a,
            RandomFloat = () => 0.5f,
        };
        EffectGeometry.Step(ring, ctx, () => Vector3.Zero, _ => Vector3.Zero, null, (_, _, _) => { });
        if (ring.Triangles.Count != 64 || !ring.Alive)
            throw new InvalidOperationException($"EffectGeometry closed_ring emitted {ring.Triangles.Count} triangles (expected 64).");

        // Portable screen controllers over IScreenOverlay (zero Godot).
        var battleOverlay = new FakeOverlay();
        var hudCtrl = new BattleHudController(battleOverlay, () => new Vector2(1280, 720), lettering, 14f / 15f, true, true, true, false, false, false);
        hudCtrl.Set(100, 200, 30, 80, 0, true, [(100, 100), (100, 100), (100, 100), (100, 100), (100, 100)]);
        if (battleOverlay.LastLayerId != "battle_hud" || battleOverlay.LastLayer == null || battleOverlay.LastLayer.Commands.Count < 10)
            throw new InvalidOperationException("BattleHudController did not submit battle_hud layer.");
        hudCtrl.Visible = false;
        if (battleOverlay.LastLayer != null) throw new InvalidOperationException("BattleHudController did not clear layer when hidden.");

        var mcOverlay = new FakeOverlay();
        var mcGlow = new FakeOverlay();
        var mcCtrl = new MemoryCardController<string>(mcOverlay, mcGlow, null, hasBackdrop: true, (_, _, _) => null);
        mcCtrl.OpenLoad(false);
        if (!mcCtrl.Open || mcOverlay.LastLayerId != "memory_card")
            throw new InvalidOperationException("MemoryCardController did not open and submit memory_card layer.");

        var palettes = new ushort[11][];
        for (int i = 0; i < palettes.Length; i++) palettes[i] = new ushort[16];
        var titleMenuState = new Wol.Games.Vagrant.Title.TitleMenuState(palettes);
        titleMenuState.Show(0, 64);
        var titlePlanes = new RasterImage[11];
        var titleGlows = new (float, float, float, float)[11];
        for (int i = 0; i < 11; i++) { titlePlanes[i] = new RasterImage(16, 16, RasterFormat.Luminance8, new byte[256]); titleGlows[i] = (0, 0, 16, 16); }
        var tg = new FakeOverlay();
        var to = new FakeOverlay();
        var ta = new FakeOverlay();
        var titlePresenter = new Wol.Games.Vagrant.Title.TitleMenuPresenter(titleMenuState, tg, to, ta, titlePlanes, titleGlows);
        if (to.LastLayerId != "title_opaque" || ta.LastLayerId != "title_additive" || tg.LastLayerId != "title_glow")
            throw new InvalidOperationException("TitleMenuPresenter did not submit all three title layers.");

        var cam = new GameplayCamera();
        cam.Place(Vector3.Zero);
        var camFrame = cam.ComputeCameraFrame(true, false, 64, 4096, false, 224f, 128f, null, true, new Vector3(0, 0, 0), 0f, 0f, 160f);
        if (camFrame.Eye.Y != -160f || camFrame.FovDegrees <= 10f)
            throw new InvalidOperationException($"GameplayCamera.ComputeCameraFrame produced unexpected frame: {camFrame}.");

        // Verify VagrantApp descriptor and installation gate without Godot.
        using var app = new Wol.Games.Vagrant.Runtime.VagrantApp();
        if (app.Descriptor.RequiredNativeClass != "NativePs1AudioSandbox"
            || app.Descriptor.ExtraNativeClasses is not { Length: 2 }
            || app.Descriptor.DisallowedDigests is not { Count: > 0 })
            throw new InvalidOperationException("VagrantApp.Descriptor missing PS1 native/package metadata.");
        if (app.IsInstalled(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vagrant_missing_" + Guid.NewGuid().ToString("N")), "", out string reason) || reason.Length == 0)
            throw new InvalidOperationException("VagrantApp.IsInstalled must reject a missing install root.");

        // Verify portable FieldActor retail-space math, facing, and sound mix without Godot.
        var actor = new FieldActor("slot:0", 0) { MapPosition = new Vector3(128, -256, 384), Facing = 1024 };
        var enginePos = Vector3.Transform(actor.MapPosition, FieldActor.RetailSpaceMatrix);
        var roundTrip = Vector3.Transform(enginePos, FieldActor.InverseRetailSpaceMatrix);
        if (Vector3.Distance(actor.MapPosition, roundTrip) > 0.001f)
            throw new InvalidOperationException($"FieldActor retail space round-trip mismatch: {roundTrip}.");
        actor.MixSounds(1, 32, 96, 2, 64, 127);
        actor.StepSounds();
        if (actor.SoundMode != 1)
            throw new InvalidOperationException("FieldActor sound mix did not preserve mode 1.");
        var gameplayAsm = typeof(Wol.Games.Vagrant.Runtime.VagrantApp).Assembly;
        if (typeof(VagrantFieldController).Assembly != gameplayAsm
            || typeof(Wol.Games.Vagrant.Battle.FieldBattleController<FieldActor>).Assembly != gameplayAsm)
            throw new InvalidOperationException("Portable field and battle controllers must live in Vagrant.Gameplay.");
        foreach (var asmRef in gameplayAsm.GetReferencedAssemblies())
            if (asmRef.Name is "GodotSharp" or "WolEngine" or "WolEngine.PS2")
                throw new InvalidOperationException($"Vagrant.Gameplay must not reference {asmRef.Name}.");
    }
}
