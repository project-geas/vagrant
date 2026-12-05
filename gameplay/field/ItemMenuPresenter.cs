// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Numerics;
using Wol.Engine.Display;
using Wol.Engine.Imaging;
using Wol.Games.Vagrant.Battle;
using Wol.Games.Vagrant.Installation;

namespace Wol.Games.Vagrant.Field;

public readonly record struct ItemMenuRow(string Name, int Count, int Icon, string Help, int Material = 0, bool Greyed = false, bool Caution = false, int Badge = 0);

public sealed record ItemMenuStats(
    int Dp, int MaxDp, int Pp, int MaxPp, string DpWord, string PpWord,
    int Page, string[] Pages, string[] Labels, int[] Values,
    string OrgEqp, (string Label, int Org, int Eqp, int Now)[] Rows, bool Ranged);

public sealed record ItemMenuNaming(
    string Value, int Caret, string[] Grid, string[] Commands, int Column, int Row, int Command,
    string Question, string[] Answers, int Answer);

public sealed record ItemMenuContainer(
    string[] Categories, int[] BagCounts, int[] BagLimits, int[] BoxCounts, int[] BoxLimits,
    string BagWord, string BoxWord, string Slash, string Ok, string[] Buttons,
    (string Question, string Yes, string No, int Chosen)? Confirm, string Empty);

public sealed record ItemMenuStatusLimb(string Name, int Condition, int Bone);

public sealed record ItemMenuDefences(int Page, string[] Pages, bool[] Enabled, string[] Labels, int[] Values, int Row);

public sealed record ItemMenuStatus(
    int Hp, int MaxHp, int Mp, int MaxMp, int Risk,
    IReadOnlyList<ItemMenuStatusLimb> Limbs, string[] Conditions, Rgba32[] ConditionColours,
    IReadOnlyList<int> Icons, int[] IconCells, string OrgEqp, (string Label, int Org, int Eqp)[] Stats,
    int Chosen, int Icon, string Help, ItemMenuDefences? Shown = null, string Name = "", bool Known = true);

/// <summary>
/// Portable state and 320×240 overlay presenter for Vagrant Story's item, equip, setup, data, container, status,
/// and naming menus (MENU3/MENU4/MENU7/MENU8/MENU12/MENUD).
/// </summary>
public sealed class ItemMenuPresenter
{
    public const int Options = 7;

    private enum Mode { Items, Slots, List, ContainerTop, ContainerList, Header, Data, Setup, Status, Naming }

    private static readonly int[] Ease = { 0, 1, 2, 4, 8, 16, 32, 56, 80, 104, 128, 152, 176, 200, 224, 248 };
    private static readonly (float X, float Y, float W, float H)[] MaterialLetters =
    {
        (216, 200, 7, 7), (216, 208, 6, 7), (216, 216, 6, 7), (224, 200, 5, 7), (224, 208, 6, 7), (224, 216, 6, 7), (232, 200, 6, 7),
    };
    private static readonly Vector4 MaterialTint = new(1.9f, 1.1f, 0.35f, 1f);
    private static readonly Vector4 IconTint = new(0.42f, 1.25f, 1.2f, 1f);
    private static readonly Vector4 HalfTint = new(0.5f, 0.5f, 0.5f, 1f);
    private static readonly Vector4 BlueTint = new(0x50 / 255f, 0x70 / 255f, 1f, 1f);
    private static readonly Vector4 HigherTint = new(0x60 / 255f, 0xA0 / 255f, 1f, 1f);
    private static readonly Vector4 LowerTint = new(1f, 0x90 / 255f, 0x30 / 255f, 1f);

    private static readonly Rgba32 Black = new(0, 0, 0, 255);
    private static readonly Rgba32 White = new(255, 255, 255, 255);
    private static readonly Rgba32 ChosenName = new(214, 219, 115, 255);
    private static readonly Rgba32 PlusFrom = new(24, 115, 129, 255), PlusTo = new(48, 224, 208, 255);
    private static readonly Rgba32 MinusFrom = new(110, 63, 105, 255), MinusTo = new(220, 120, 159, 255);
    private static readonly Rgba32 Lit = new(0xF0, 0xC8, 0x28, 255);
    private static readonly Rgba32 GaugeCenter = new(0x80, 0x90, 0xC0, 255);
    private static readonly Rgba32 OliveStart = new(64, 56, 32, 255), OliveEnd = new(16, 16, 8, 255);
    private static readonly Rgba32 LeaderBright = new(0x30, 0xE0, 0xD0, 255);
    private static readonly Rgba32 LeaderDim = new(0x18, 0x70, 0x68, 128);
    private static readonly Rgba32 NamingCaret = new(128, 204, 255, 128);
    private static readonly Rgba32 NamingHighlight = new(26, 102, 179, 153);
    private const uint SecondPalette = 0x0F0F906A;

    private Mode _mode, _previous;
    private string _header = "", _title = "", _count = "";
    private IReadOnlyList<ItemMenuRow> _rows = Array.Empty<ItemMenuRow>();
    private int _category = Options, _chosen, _first, _frames, _modeFrames, _ticks;
    private bool _browsing = true;
    private ItemMenuNaming? _naming;
    private ItemMenuContainer? _container;
    private string[] _slotLabels = Array.Empty<string>();
    private ItemMenuStats? _stats;
    private IReadOnlyList<ItemMenuRow>? _actions;
    private int _action;
    private string _playLabel = "", _playTime = "";
    private IReadOnlyList<string> _headers = Array.Empty<string>();
    private bool _iconRows, _assembly, _strip = true;
    private int _setupRowTop = -1;
    private string _setupCaution = "", _headerCaution = "";
    private int _defencesFrames = 99;
    private ItemMenuStatus? _status;
    private int _statusYaw, _statusPitch;

    public IReadOnlyList<ItemMenuRow> Rows => _rows;
    public bool MenuWordShown { get; set; } = true;

    private ItemMenuRow? Helped =>
        _mode is Mode.Items or Mode.ContainerList && _actions is { } shown && _action < shown.Count ? shown[_action]
        : _chosen >= 0 && _chosen < _rows.Count ? _rows[_chosen] : null;

    public (string Text, bool Caution) Help =>
        _mode == Mode.Naming ? (_naming is { Answer: >= 0 } name ? (name.Question, true) : ("", false))
        : _mode == Mode.Status ? (_status?.Help ?? "", false)
        : _mode == Mode.Setup && _setupCaution.Length > 0 ? (_setupCaution, true)
        : (Helped?.Help ?? "", Helped is { Caution: true });

    private void EnterMode(Mode mode)
    {
        if (mode == _mode) return;
        (_previous, _mode, _modeFrames) = (_mode, mode, 0);
    }

    public void Enter()
    {
        _frames = 0;
        MenuWordShown = true;
        (_mode, _previous, _modeFrames) = (Mode.Items, Mode.Items, 0);
    }

    public void Set(string header, int category, string title, string count, IReadOnlyList<ItemMenuRow> rows, int chosen, bool browsing, IReadOnlyList<ItemMenuRow>? actions = null, int action = 0)
    {
        EnterMode(Mode.Items);
        (_header, _category, _title, _count, _rows, _chosen, _browsing) = (header, category, title, count, rows, chosen, browsing && actions == null);
        (_actions, _action) = (actions, action);
        if (_chosen < _first) _first = Math.Max(0, _chosen);
        if (_chosen >= _first + 8) _first = _chosen - 7;
        if (_first > Math.Max(0, rows.Count - 8)) _first = Math.Max(0, rows.Count - 8);
    }

    public void SetSlots(string header, string[] labels, IReadOnlyList<ItemMenuRow> slots, int chosen, bool strip = true)
    {
        EnterMode(Mode.Slots);
        (_header, _slotLabels, _rows, _chosen, _browsing, _strip) = (header, labels, slots, chosen, false, strip);
    }

    public void SetList(string header, IReadOnlyList<ItemMenuRow> rows, int chosen, ItemMenuStats? stats = null)
    {
        _stats = stats;
        EnterMode(Mode.List);
        (_header, _rows, _chosen, _browsing) = (header, rows, chosen, false);
        if (_chosen >= 1 && _chosen < _first + 1) _first = _chosen - 1;
        if (_chosen >= _first + 7) _first = _chosen - 6;
        if (_chosen == 0) _first = 0;
    }

    public void SetContainerTop(string header, IReadOnlyList<ItemMenuRow> rows, int chosen, ItemMenuContainer container)
    {
        EnterMode(Mode.ContainerTop);
        (_header, _rows, _chosen, _browsing, _container) = (header, rows, chosen, false, container);
    }

    public void SetContainerList(string header, int category, string title, string count, IReadOnlyList<ItemMenuRow> rows, int chosen, ItemMenuContainer container, IReadOnlyList<ItemMenuRow>? actions = null, int action = 0)
    {
        EnterMode(Mode.ContainerList);
        (_header, _category, _title, _count, _rows, _chosen, _browsing, _container) = (header, category, title, count, rows, chosen, container.Confirm == null && actions == null, container);
        (_actions, _action) = (actions, action);
        if (_chosen < _first) _first = Math.Max(0, _chosen);
        if (_chosen >= _first + 8) _first = _chosen - 7;
        if (_first > Math.Max(0, rows.Count - 8)) _first = Math.Max(0, rows.Count - 8);
    }

    public void SetData(string header, IReadOnlyList<ItemMenuRow> rows, int chosen, string label, string time)
    {
        if (_mode != Mode.Data) EnterMode(Mode.Data);
        (_header, _rows, _chosen, _browsing, _playLabel, _playTime) = (header, rows, chosen, false, label, time);
    }

    public void SetSetup(IReadOnlyList<string> headers, IReadOnlyList<ItemMenuRow> rows, int chosen, bool icons, int rowTop = -1, string caution = "", ItemMenuStats? stats = null, bool assembly = false)
    {
        if (_mode != Mode.Setup) EnterMode(Mode.Setup);
        (_headers, _rows, _chosen, _browsing, _iconRows) = (headers, rows, chosen, false, icons);
        (_setupRowTop, _setupCaution, _assembly) = (rowTop, caution, assembly);
        _stats = stats;
        if (_chosen < _first) _first = Math.Max(0, _chosen);
        if (_chosen >= _first + 8) _first = _chosen - 7;
        if (_first > Math.Max(0, rows.Count - 8)) _first = Math.Max(0, rows.Count - 8);
    }

    public void SetStatus(ItemMenuStatus status)
    {
        if (_mode != Mode.Status) { _statusYaw = 0; _statusPitch = 0; }
        if ((status.Shown != null) != (_status?.Shown != null) && _mode == Mode.Status) _defencesFrames = 0;
        EnterMode(Mode.Status);
        _status = status;
    }

    public void TurnModel(int yaw, int pitch)
    {
        _statusYaw += yaw;
        _statusPitch = Math.Clamp(_statusPitch - pitch, 0, 896);
    }

    public void SetHeader(string header, string caution = "", IReadOnlyList<ItemMenuRow>? answers = null, int chosen = -1)
    {
        EnterMode(Mode.Header);
        (_header, _rows, _chosen, _browsing, _headerCaution) = (header, answers ?? Array.Empty<ItemMenuRow>(), chosen, false, caution);
    }

    public void SetNaming(ItemMenuNaming naming)
    {
        EnterMode(Mode.Naming);
        _naming = naming;
        _rows = Array.Empty<ItemMenuRow>();
        _actions = null;
        _stats = null;
    }

    /// <summary>Advances the 30 Hz menu clock. Returns whether camera pose and/or overlay need refresh.</summary>
    public (bool UpdateCamera, bool Redraw) Step(bool stageShown)
    {
        if ((++_ticks & 1) != 0) return (false, false);
        _frames++;
        _modeFrames++;
        bool cam = false;
        if (_defencesFrames < 99) { _defencesFrames++; if (_defencesFrames <= 11) cam = true; }
        if (_frames <= 11 || _modeFrames <= 11) cam = true;
        bool redraw = _frames <= 16 || _browsing || stageShown;
        return (cam, redraw);
    }

    /// <summary>Computes the retail-space camera eye and look-at target for the 3D character preview stage.</summary>
    public (Vector3 Eye, Vector3 Look) ComputeCameraPose()
    {
        const float Distance = 204f, Height = 217f;
        float angle = (0x300 + (_mode == Mode.Status ? _statusYaw : 0)) * MathF.Tau / 4096f;
        float pitch = _mode == Mode.Status ? _statusPitch * MathF.Tau / 4096f : 0f;
        float k = _mode == Mode.Status && _status != null
            ? (_status.Shown != null ? Ease[Math.Max(0, 10 - _defencesFrames)] : _defencesFrames < 10 ? 128 - Ease[10 - _defencesFrames] : 128)
            : _mode == Mode.List ? Ease[Math.Max(0, 10 - _modeFrames)]
            : _previous == Mode.List && _modeFrames < 10 ? 128 - Ease[10 - _modeFrames]
            : _frames >= 10 ? 128 : 128 + Ease[10 - _frames];
        var look = new Vector3(-MathF.Sin(angle) * k / 256f * Distance, -Height / 2f, MathF.Cos(angle) * k / 256f * Distance);
        var eye = look + new Vector3(
            MathF.Cos(angle) * MathF.Cos(pitch) * 4f * Distance,
            -MathF.Sin(pitch) * 4f * Distance,
            MathF.Sin(angle) * MathF.Cos(pitch) * 4f * Distance);
        return (EffectGeometry.RetailToWorld(eye), EffectGeometry.RetailToWorld(look));
    }

    private static Rgba32 Lerp(Rgba32 a, Rgba32 b, float t) => new(
        (byte)Math.Clamp(MathF.Round(a.Red + (b.Red - a.Red) * t), 0, 255),
        (byte)Math.Clamp(MathF.Round(a.Green + (b.Green - a.Green) * t), 0, 255),
        (byte)Math.Clamp(MathF.Round(a.Blue + (b.Blue - a.Blue) * t), 0, 255),
        (byte)Math.Clamp(MathF.Round(a.Alpha + (b.Alpha - a.Alpha) * t), 0, 255));

    public void Compose(
        OverlayLayer layer,
        HudLetteringLayout? lettering,
        bool stageShown,
        bool hasDigits,
        Func<string, float> measureSystemText,
        Func<int, Vector2?> projectBone,
        DialogueConversion.FontSheet? systemFont = null)
    {
        layer.Clear();
        // The console's screen is 320 by 224 lines (the frame's lines 224 to 239 are never shown), and every other
        // panel of the field is laid out on it, so the item menu is too: one screen, one grid.
        layer.VirtualWidth = 320f;
        layer.VirtualHeight = 224f;

        // Full-viewport black background.
        layer.Pin(OverlayPin.Stretch);
        layer.Rect(0, 0, 320, 240, Black);

        // Backdrop and Ashley stage centered.
        layer.Pin(OverlayPin.Center);
        float fade = Math.Min(8, _frames) / 8f;
        layer.Sprite("backdrop", 0, 0, 192, 240, 64, 0, 192, 240, new Vector4(fade, fade, fade, 1f));
        if (stageShown) layer.Sprite("stage", 0, 0, 640, 576, 0, -16, 320, 256);

        int menuSlide = Math.Min(12, _frames * 2);
        if (MenuWordShown) layer.Sprite("menu_page", 64, 64, 36, 10, 275, menuSlide - 4, 36, 10);

        if (_mode == Mode.List)
        {
            layer.Sprite("chosen_icons", 120 + 16 * _category, 128, 16, 16, 0, 14, 16, 16);
        }
        else if (_mode == Mode.Slots && !_strip) { }
        else if (_mode is Mode.ContainerTop or Mode.Header or Mode.Data or Mode.Setup or Mode.Status or Mode.Naming) { }
        else
        {
            float iconsY = Math.Min(4, _frames) * 8 - 16;
            for (int i = 0; i < 8; i++)
                layer.Sprite(i == _category ? "chosen_icons" : "icons", 120 + 16 * i, 128, 16, 16, ((i + 1) & 7) * 16 + 32, iconsY, 16, 16);
            int wobble = _browsing ? (_frames % 12) switch { < 3 => 0, < 6 => 1, < 9 => 2, _ => 1 } : 0;
            string arrows = _browsing ? "arrows_live" : "arrows_idle";
            layer.Sprite(arrows, 0, 48, 16, 16, 16 - wobble, iconsY, 16, 16);
            layer.Sprite(arrows, 16, 48, 16, 16, 162 + wobble, iconsY + 1, 16, 16);

            float statusX = -Ease[Math.Max(0, 10 - Math.Min(10, _frames))];
            DrawOliveBand(layer, statusX + 8, 38, 88);
            if (_mode == Mode.ContainerList && _container != null && lettering != null)
            {
                DrawOliveBand(layer, statusX + 8, 54, 68);
                DrawOliveBand(layer, statusX + 80, 38, 70);
                layer.Sprite("button", 0, 128, 16, 16, statusX + 80, 36, 16, 16);
                layer.Sprite("button", 48, 128, 16, 16, statusX + 8, 52, 16, 16);
                lettering.DrawTo(layer, "labels", _container.Buttons[1], statusX + 100, 38);
                lettering.DrawTo(layer, "labels", _container.Buttons[2], statusX + 28, 54, _container.Confirm != null ? HalfTint : null);
            }
            layer.Sprite("button", 16, 128, 16, 16, statusX + 8, 36, 16, 16);
            if (lettering != null)
            {
                bool lit = _mode == Mode.ContainerList ? _container?.Confirm == null && _rows.Count > 0 && _category < 6 : _category != Options;
                lettering.DrawTo(layer, "labels", "STATUS", statusX + 28, 38, lit ? null : HalfTint);
            }
        }

        static void Bar(OverlayLayer l, float x, float y, float width, Rgba32 from, Rgba32 to, float height = 12f) =>
            l.Gradient(x, y, width, height, from, to);

        void Text(OverlayLayer l, string text, float x, float y, Rgba32? colour = null)
        {
            var c = colour ?? White;
            if (systemFont != null)
                systemFont.Draw(l, "system_font", text, x, y, new Vector4(c.Red / 255f, c.Green / 255f, c.Blue / 255f, c.Alpha / 255f));
            else
                l.Text("system", text, x, y + 12, 12, c);
        }

        void Count(string text, float right, float y)
        {
            if (lettering == null) return;
            int slash = text.IndexOf('/');
            string held = slash < 0 ? text : text[..(slash + 1)];
            string limit = slash < 0 ? "" : text[(slash + 1)..].Trim();
            float end = right - 6;
            if (limit.Length > 0)
            {
                lettering.DrawTo(layer, "labels", limit, end - lettering.Width(limit), y + 1);
                end -= lettering.Width(limit) + 6;
            }
            lettering.DrawTo(layer, "labels", held, end - lettering.Width(held), y + 1);
        }

        float slide = Ease[Math.Max(0, 10 - Math.Min(10, _frames))];

        // The page's own title, on the console's top line of the panel: a bar from column 180 to the screen's edge,
        // twelve lines high, with the page's word six columns in.
        void Header(string text, float y)
        {
            Bar(layer, 180 + slide, y, 140, MenuListPresenter.HeaderLight, MenuListPresenter.HeaderDark);
            Text(layer, text, 185 + slide, y);
        }

        // The category's bar: the console's is a dim gradient from column 180 to the screen's edge, twelve lines
        // high, with the category's name five columns in and its counts ending at column 306.
        void Category(string text, float y, string count)
        {
            Bar(layer, 180 + slide, y, 140, MenuListPresenter.HeaderLight, MenuListPresenter.HeaderDark);
            Text(layer, text, 185 + slide, y);
            // The category's count ends with its ink at column 307 (the longplay's s_0600: the ink on columns 292 to 306).
            if (count.Length > 0) Count(count, 314 + slide, y);
        }

        void Row(ItemMenuRow row, float x, float y, float width, bool chosen, bool held = false, float nameX = -1f)
        {
            Bar(layer, x, y, width,
                chosen ? MenuListPresenter.ChosenLight : MenuListPresenter.BarDark,
                chosen ? MenuListPresenter.ChosenDark : MenuListPresenter.BarLight);
            if (row.Icon >= 0)
                layer.Sprite("labels", row.Icon % 16 * 16, 98 + row.Icon / 16 * 16, 16, 16, x + 3, y - 5, 16, 16, IconTint);
            if (row.Icon >= 0 && row.Material is >= 1 and <= 7)
            {
                var ml = MaterialLetters[row.Material - 1];
                layer.Sprite("labels", ml.X, ml.Y, ml.W, ml.H, x + 13, y - 3, ml.W, ml.H, MaterialTint);
            }
            if (row.Badge == 1) layer.Sprite("chosen_icons", 80, 129, 16, 13, x - 21, y - 4, 16, 13);
            else if (row.Badge == 2) layer.Sprite("chosen_icons", 96, 128, 16, 16, x - 21, y - 5, 16, 16);
            Text(layer, row.Name, nameX >= 0 ? nameX : x + (row.Icon >= 0 ? 22 : 6), y, held ? ChosenName : row.Greyed ? MenuListPresenter.Greyed : null);
            // The count is the disc's system font at eight twelfths: four columns wide and six lines high, its
            // digits five columns apart with the last one's cell at column 304, so the ink ends at column 308
            // (the longplay's item page). The HUD's own big digits are not what the console prints here.
            if (row.Count >= 0 && systemFont != null)
            {
                string digits = row.Count.ToString();
                for (int k = 0; k < digits.Length; k++)
                    systemFont.Draw(layer, "system_font", digits[k].ToString(), 304 - 5 * (digits.Length - 1 - k), y + 3,
                        new Vector4(1f, 1f, 1f, 1f), scale: 8f / 12f);
            }
        }

        void Pointer(float x, float y) =>
            layer.Sprite("cursor", 31, 44, 17, 20, x, y, 17, 20);

        // The list of things has its own pointer: the cursor page's bright yellow triangle (the longplay's
        // item page, s_0600: a yellow right triangle at column 155, seven above its row), where the command
        // list's amber leaf (31, 44) stands for the list of commands (the longplay's s_1107).
        void ThingPointer(float x, float y) =>
            layer.Sprite("cursor", 16, 49, 15, 13, x, y, 15, 13);

        if (_mode == Mode.Slots)
        {
            Header(_header, 18);
            for (int i = 0; i < _rows.Count; i++)
            {
                float y = 34 + 16 * i;
                Row(_rows[i], 169 + slide, y, 151, i == _chosen);
                if (i < _slotLabels.Length && lettering != null)
                    lettering.DrawTo(layer, "labels", _slotLabels[i], 159 + slide - lettering.Width(_slotLabels[i]), y + 1);
            }
            if (_chosen >= 0 && _chosen < _rows.Count) Pointer(155, 34 + 16 * _chosen - 10);
        }
        else if (_mode == Mode.List)
        {
            Bar(layer, 16, 18, 164, MenuListPresenter.HeaderLight, MenuListPresenter.HeaderDark);
            Text(layer, _header, 20, 18);
            if (_rows.Count > 0) Row(_rows[0], 155, 18, 165, _chosen == 0);
            for (int i = Math.Max(1, _first); i < _rows.Count && i < _first + 7; i++)
                Row(_rows[i], 169, 34 + 16 * (i - Math.Max(1, _first)), 151, i == _chosen);
            if (_chosen == 0) Pointer(141, 8);
            else if (_chosen >= Math.Max(1, _first) && _chosen < _rows.Count) Pointer(155, 34 + 16 * (_chosen - Math.Max(1, _first)) - 10);
            if (_stats is { } stats) { ComposeStats(layer, stats, lettering, hasDigits, measureSystemText, systemFont); }
        }
        else if (_mode == Mode.Header)
        {
            if (_header.Length > 0)
            {
                Bar(layer, 180, 18, 140, MenuListPresenter.HeaderLight, MenuListPresenter.HeaderDark);
                Text(layer, _header, 186, 18);
            }
            for (int i = 0; i < _rows.Count; i++) Row(_rows[i], 194, 148 + 16 * i, 126, i == _chosen);
            if (_chosen >= 0 && _chosen < _rows.Count) Pointer(180, 148 + 16 * _chosen - 10);
            if (_headerCaution.Length > 0)
            {
                layer.Sprite("labels", 64, 145, 33, 7, 9, 181, 33, 7);
                var lines = _headerCaution.Split('\n');
                for (int i = 0; i < lines.Length && i < 3; i++) Text(layer, lines[i], 15, 190 + 13 * i);
            }
            return;
        }
        else if (_mode == Mode.Naming && _naming is { } naming)
        {
            layer.Pin(OverlayPin.Center);
            for (int i = 0; i < naming.Commands.Length; i++)
            {
                if (naming.Command == i) Bar(layer, 24, 36 + i * 16, 72, MenuListPresenter.ChosenLight, MenuListPresenter.ChosenDark);
                Text(layer, naming.Commands[i], 40, 36 + i * 16);
            }
            Bar(layer, 156, 48, 164, MenuListPresenter.HeaderLight, MenuListPresenter.HeaderDark);
            for (int i = 0; i < naming.Value.Length && i < 20; i++) Text(layer, naming.Value[i].ToString(), 162 + i * 6, 48);
            float cx = 161 + naming.Caret * 6, cy = 48;
            layer.Polyline(new[] { new Vector2(cx, cy), new Vector2(cx + 8, cy), new Vector2(cx + 8, cy + 12), new Vector2(cx, cy + 12), new Vector2(cx, cy) },
                new[] { NamingCaret, NamingCaret, NamingCaret, NamingCaret, NamingCaret });
            if (naming.Command < 0 && naming.Answer < 0)
                layer.Rect(128 + naming.Column * 12, 76 + naming.Row * 16, 10, 18, NamingHighlight);
            for (int row = 0; row < naming.Grid.Length; row++)
                for (int col = 0; col < naming.Grid[row].Length; col++)
                    Text(layer, naming.Grid[row][col].ToString(), 130 + col * 12, 78 + row * 16);
            if (naming.Answer < 0)
                Pointer(naming.Command >= 0 ? 24 : 112 + naming.Column * 12, naming.Command >= 0 ? 26 + naming.Command * 16 : 66 + naming.Row * 16);
            else
            {
                layer.Rect(190, 120, 130, 56, Black);
                for (int i = 0; i < naming.Answers.Length; i++)
                {
                    Bar(layer, 194, 128 + i * 16, 126,
                        i == naming.Answer ? MenuListPresenter.ChosenLight : MenuListPresenter.HeaderLight,
                        i == naming.Answer ? MenuListPresenter.ChosenDark : MenuListPresenter.HeaderDark);
                    Text(layer, naming.Answers[i], 200, 128 + i * 16);
                }
                Pointer(180, 118 + naming.Answer * 16);
                layer.Rect(0, 176, 320, 48, Black);
            }
        }
        else if (_mode == Mode.Setup)
        {
            if (_stats is { } stats) { ComposeStats(layer, stats, lettering, hasDigits, measureSystemText, systemFont); }
            for (int h = 0; h < _headers.Count; h++)
            {
                Bar(layer, (_assembly ? 155 : 180) + slide, 18 + 16 * h, _assembly ? 165 : 140, MenuListPresenter.HeaderLight, MenuListPresenter.HeaderDark);
                Text(layer, _headers[h], (_assembly ? 161 : 186) + slide, 18 + 16 * h);
            }
            float top = _setupRowTop >= 0 ? _setupRowTop : 18 + 16 * _headers.Count;
            float x = _assembly ? 162 : _iconRows ? 169 : 194;
            for (int i = _first; i < _rows.Count && i < _first + 8; i++)
                Row(_rows[i], x + slide, top + 16 * (i - _first), _assembly ? 158 : _iconRows ? 151 : 126, i == _chosen);
            if (_chosen >= _first && _chosen < _rows.Count) Pointer(x - 14, top + 16 * (_chosen - _first) - 10);
        }
        else if (_mode == Mode.Data)
        {
            Header(_header, 18);
            for (int i = 0; i < _rows.Count; i++) Row(_rows[i], 194 + slide, 34 + 16 * i, 126, i == _chosen);
            if (_chosen >= 0 && _chosen < _rows.Count) Pointer(180, 34 + 16 * _chosen - 10);
            if (lettering != null)
            {
                lettering.DrawTo(layer, "labels", _playLabel, 224, 188);
                lettering.DrawTo(layer, "labels", _playTime, 224, 200);
            }
        }
        else if (_mode == Mode.Status && _status is { } status)
        {
            ComposeStatus(layer, status, lettering, hasDigits, measureSystemText, projectBone, systemFont);
        }
        else if (_mode == Mode.ContainerTop && _container is { } top)
        {
            Header(_header, 18);
            for (int i = 0; i < _rows.Count; i++)
            {
                if (i < _rows.Count - 1) Row(_rows[i], 194 + slide, 34 + 16 * i, 126, i == _chosen);
                else Text(layer, _rows[i].Name, 200 + slide, 34 + 16 * i);
            }
            if (_chosen >= 0 && _chosen < _rows.Count) Pointer(180, 34 + 16 * _chosen - 10);
            layer.Pin(OverlayPin.Center);
            ComposeCounts(layer, top, lettering, both: true);
        }
        else if (_mode == Mode.ContainerList && _container is { } list)
        {
            Header(_header, 18);
            Category(_title, 34, _count);
            for (int i = _first; i < _rows.Count && i < _first + 8; i++)
                Row(_rows[i], 168 + slide, 50 + 16 * (i - _first), 151, i == _chosen && list.Confirm == null && _actions == null, i == _chosen && _actions != null);
            if (list.Confirm == null && _actions == null && _chosen >= _first && _chosen < _rows.Count)
                ThingPointer(155, 50 + 16 * (_chosen - _first) - 7);
            if (list.Confirm == null && _actions == null) ComposeCounts(layer, list, lettering, both: false);
            if (_actions is { } boxActions && list.Confirm == null)
            {
                for (int k = 0; k < boxActions.Count; k++)
                    Row(boxActions[k], 0, 162 - 16 * (boxActions.Count - 1 - k), 125, k == _action, nameX: 21);
                Pointer(-2, 162 - 16 * (boxActions.Count - 1 - _action) - 10);
            }
            if (list.Confirm is { } ask)
            {
                Row(new ItemMenuRow(ask.Yes, -1, -1, ""), 0, 146, 125, ask.Chosen == 0);
                Row(new ItemMenuRow(ask.No, -1, -1, ""), 0, 162, 125, ask.Chosen == 1);
                Pointer(-2, 146 + 16 * ask.Chosen - 10);
                layer.Sprite("labels", 64, 145, 33, 7, 9, 181, 33, 7);
                var lines = ask.Question.Split('\n');
                for (int i = 0; i < lines.Length && i < 3; i++) Text(layer, lines[i], 15, 190 + 13 * i);
                return;
            }
            if (_rows.Count == 0 && list.Empty.Length > 0)
            {
                layer.Sprite("labels", 96, 153, 50, 7, 9, 181, 50, 7);
                var lines = list.Empty.Split('\n');
                for (int i = 0; i < lines.Length && i < 3; i++) Text(layer, lines[i], 15, 190 + 13 * i);
                return;
            }
        }
        else
        {
            Header(_header, 18);
            Category(_title, 34, _count);
            bool options = _category == Options;
            float rowX = options ? 194 : 168, rowWidth = options ? 126 : 151;
            for (int i = _first; i < _rows.Count && i < _first + 8; i++)
                Row(_rows[i], rowX + slide, 50 + 16 * (i - _first), rowWidth, i == _chosen && _actions == null, i == _chosen && _actions != null);
            if (_actions == null && _chosen >= _first && _chosen < _rows.Count)
                if (options) Pointer(180, 50 + 16 * (_chosen - _first) - 10);
                else ThingPointer(155, 50 + 16 * (_chosen - _first) - 7);
            if (_actions is { } actions)
            {
                for (int k = 0; k < actions.Count; k++)
                    Row(actions[k], 0, 162 - 16 * (actions.Count - 1 - k), 125, k == _action, nameX: 21);
                Pointer(-2, 162 - 16 * (actions.Count - 1 - _action) - 10);
            }
        }

        var (help, caution) = Help;
        if (help.Length > 0)
        {
            if (caution) layer.Sprite("labels", 64, 145, 33, 7, 9, 181, 33, 7);
            else layer.Sprite("labels", 96, 153, 50, 7, 9, 181, 50, 7);
            var lines = help.Split('\n');
            for (int i = 0; i < lines.Length && i < 4; i++) Text(layer, lines[i], 15, 190 + 13 * i);
        }
    }

    private static void DrawOliveBand(OverlayLayer layer, float x, float y, float width)
    {
        for (int i = 0; i < 10; i++)
        {
            var c = Lerp(OliveStart, OliveEnd, i / 9f);
            layer.Rect(x, y + i, width - i, 1f, c);
        }
    }

    private static void ComposeStats(OverlayLayer layer, ItemMenuStats stats, HudLetteringLayout? lettering, bool hasDigits, Func<string, float> measureSystemText, DialogueConversion.FontSheet? systemFont)
    {
        if (lettering == null) return;
        if (hasDigits)
        {
            lettering.DrawTo(layer, "labels", stats.DpWord, 10, 31);
            BattleHudPresenter.ComposeReading(layer, 10, 40, (stats.Dp + 99) / 100, (stats.MaxDp + 99) / 100, BattleHudPresenter.HpColour);
            if (stats.MaxPp > 0 || stats.Pp > 0)
            {
                lettering.DrawTo(layer, "labels", stats.PpWord, 80, 31);
                BattleHudPresenter.ComposeReading(layer, 80, 40, stats.Pp, stats.MaxPp, BattleHudPresenter.MpColour);
            }
        }
        ComposePage(layer, stats.Page, stats.Pages, null, stats.Labels, stats.Values, lettering, measureSystemText, systemFont);
        ComposeOrgEqp(layer, stats.OrgEqp, stats.Rows, stats.Ranged, lettering);
    }

    private static void ComposePage(OverlayLayer layer, int page, string[] pages, bool[]? enabled, string[] labels, int[] values, HudLetteringLayout? lettering, Func<string, float> measureSystemText, DialogueConversion.FontSheet? systemFont)
    {
        if (lettering == null) return;
        layer.Gradient(24, 49, 135, 12, MenuListPresenter.ChosenLight, MenuListPresenter.ChosenDark);
        layer.Sprite("button", 16, 128, 16, 16, 16, 46, 16, 16);
        float x = 34;
        for (int i = 0; i < pages.Length; i++)
        {
            if (i > 0)
            {
                if (systemFont != null) systemFont.Draw(layer, "system_font", "/", x, 46);
                else layer.Text("system", "/", x, 58, 12, White);
                x += measureSystemText("/");
            }
            var colour = i == page ? Lit : enabled != null && i < enabled.Length && !enabled[i] ? MenuListPresenter.Greyed : White;
            if (systemFont != null)
                systemFont.Draw(layer, "system_font", pages[i], x, 46, new Vector4(colour.Red / 255f, colour.Green / 255f, colour.Blue / 255f, colour.Alpha / 255f));
            else
                layer.Text("system", pages[i], x, 58, 12, colour);
            x += measureSystemText(pages[i]);
        }
        for (int j = 0; j < labels.Length && j < values.Length; j++)
        {
            float y = 64 + 16 * j;
            layer.Gradient(0, y, 84, 12, MenuListPresenter.BarDark, MenuListPresenter.BarLight);
            layer.Polygon(new[] { new Vector2(90, y), new Vector2(144, y), new Vector2(140, y + 12), new Vector2(86, y + 12) }, MenuListPresenter.BarDark);
            lettering.DrawTo(layer, "labels", labels[j], 64 - lettering.Width(labels[j]), y + 1);
            string valStr = values[j].ToString();
            lettering.DrawTo(layer, "labels", valStr, 88 - lettering.Width(valStr), y + 1);
            int length = Math.Clamp(values[j] * 24 / 100, -24, 24);
            if (length != 0)
            {
                var (from, to) = length > 0 ? (PlusFrom, PlusTo) : (MinusFrom, MinusTo);
                var end = Lerp(from, to, Math.Abs(length) / 24f);
                float a = 116, b = 116 + length;
                layer.Gradient(Math.Min(a, b), y + 2, Math.Abs(length), 4, length > 0 ? from : end, length > 0 ? end : from);
            }
            layer.Rect(116, y - 2, 1, 10, GaugeCenter);
        }
    }

    private static void ComposeOrgEqp(OverlayLayer layer, string word, (string Label, int Org, int Eqp, int Now)[] rows, bool ranged, HudLetteringLayout? lettering, bool known = true)
    {
        if (lettering == null) return;
        float top = ranged ? 126 : 146;
        lettering.DrawTo(layer, "labels", word, 252, top);
        for (int i = 0; i < rows.Length; i++)
        {
            var (label, org, eqp, now) = rows[i];
            float y = ranged ? 136 + 10 * i : 156 + 10 * i;
            lettering.DrawTo(layer, "labels", label, 248 - lettering.Width(label), y);
            string orgText = known ? org.ToString() : "??";
            string eqpText = known ? eqp.ToString() : "??";
            lettering.DrawTo(layer, "labels", orgText, 276 - lettering.Width(orgText), y);
            Vector4? tint = known ? eqp > now ? HigherTint : eqp < now ? LowerTint : null : null;
            lettering.DrawTo(layer, "labels", eqpText, 308 - lettering.Width(eqpText), y, tint);
        }
    }

    private static void ComposeStatus(OverlayLayer layer, ItemMenuStatus status, HudLetteringLayout? lettering, bool hasDigits, Func<string, float> measureSystemText, Func<int, Vector2?> projectBone, DialogueConversion.FontSheet? systemFont)
    {
        if (lettering == null || !hasDigits) return;
        BattleHudPresenter.ComposeBlock(layer, lettering, 1, status.Mp, status.MaxMp, status.Known);
        BattleHudPresenter.ComposeBlock(layer, lettering, 0, status.Hp, status.MaxHp, status.Known);
        BattleHudPresenter.ComposeRisk(layer, lettering, status.Risk);

        for (int n = 0; n < status.Icons.Count; n++)
        {
            int i = status.Icons[n];
            if (i < 0 || i >= status.IconCells.Length) continue;
            float ax = (n & 7) * 16, ay = 144 + (n >> 3) * 16;
            int cell = status.IconCells[i];
            layer.Sprite(((SecondPalette >> i) & 1) != 0 ? "arrows_idle" : "arrows_live", cell & 0xFF, cell >> 8, 16, 16, ax, ay, 16, 16);
            if (i >= 16) layer.Sprite("elements", (i & 3) * 8 + 0x68, 0x30, 8, 8, ax + 8, ay, 8, 8);
        }

        var defences = status.Shown;
        if (defences == null)
        {
            DrawOliveBand(layer, 8, 38, 88);
            layer.Sprite("button", 16, 128, 16, 16, 8, 36, 16, 16);
            lettering.DrawTo(layer, "labels", "STATUS", 28, 38, status.Chosen < status.Limbs.Count ? null : HalfTint);
        }
        else
        {
            ComposePage(layer, defences.Page, defences.Pages, defences.Enabled, defences.Labels, defences.Values, lettering, measureSystemText, systemFont);
        }

        if (status.Name.Length > 0)
        {
            layer.Gradient(180, 18, 140, 12, MenuListPresenter.HeaderLight, MenuListPresenter.HeaderDark);
            if (systemFont != null) systemFont.Draw(layer, "system_font", status.Name, 186, 18);
            else layer.Text("system", status.Name, 186, 30, 12, White);
        }

        layer.Pin(OverlayPin.Center);
        for (int i = 0; i < status.Limbs.Count; i++)
        {
            var limb = status.Limbs[i];
            float y = 34 + 16 * i;
            if (defences == null && projectBone(limb.Bone) is { } from)
            {
                float foot = y + 8;
                var knee = new Vector2(from.X + MathF.Abs(foot - from.Y), foot);
                var colour = i == status.Chosen ? LeaderBright : LeaderDim;
                layer.Polyline(new[] { from, knee, new Vector2(216, foot) }, new[] { colour, colour, colour });
            }
            string name = limb.Name.TrimStart('#');
            bool dim = defences != null && i != status.Chosen;
            Vector4? shade = dim ? HalfTint : null;
            lettering.DrawTo(layer, "labels", name, 216 - lettering.Width(name), y, shade);
            var c = limb.Condition < status.ConditionColours.Length ? status.ConditionColours[limb.Condition] : White;
            if (dim) c = new Rgba32((byte)(c.Red / 2), (byte)(c.Green / 2), (byte)(c.Blue / 2), 255);
            layer.Rect(216, y + 2, 7, 7, c);
            var inner = new Rgba32((byte)Math.Min(255, c.Red * 2), (byte)Math.Min(255, c.Green * 2), (byte)Math.Min(255, c.Blue * 2), 255);
            layer.Rect(217, y + 3, 5, 5, inner);
            if (limb.Condition < status.Conditions.Length) lettering.DrawTo(layer, "labels", status.Conditions[limb.Condition], 224, y, shade);
        }

        var rows = new (string, int, int, int)[status.Stats.Length];
        for (int i = 0; i < rows.Length; i++) rows[i] = (status.Stats[i].Label, status.Stats[i].Org, status.Stats[i].Eqp, status.Stats[i].Eqp);
        ComposeOrgEqp(layer, status.OrgEqp, rows, false, lettering, status.Known);

        Vector2? pointer = defences != null ? new Vector2(0, 50 + 16 * defences.Row) : status.Chosen switch
        {
            >= 0 and < 6 => new Vector2(160, 28 + 16 * status.Chosen),
            >= 6 and < 9 => new Vector2(152, 146 + 10 * (status.Chosen - 6)),
            9 => new Vector2(-4, 4),
            10 => new Vector2(66, 4),
            11 => new Vector2(-4, 12),
            13 => new Vector2((status.Icon & 7) * 16, 144 + (status.Icon >> 3) * 16 - 8),
            _ => null,
        };
        if (pointer is { } p)
        {
            layer.Pin(defences != null ? OverlayPin.Left : status.Chosen < 6 ? OverlayPin.Center : status.Chosen < 9 ? OverlayPin.Right : OverlayPin.Left);
            layer.Sprite(defences != null || status.Chosen < status.Limbs.Count ? "arrows_live" : "grey_cursor", 32, 48, 16, 16, p.X, p.Y, 16, 16);
        }
    }

    private static void ComposeCounts(OverlayLayer layer, ItemMenuContainer c, HudLetteringLayout? lettering, bool both)
    {
        if (lettering == null) return;
        void Word(string word, float x, float y, Vector4? tint = null) => lettering.DrawTo(layer, "labels", word, x, y, tint);
        void Count(int count, int limit, float countRight, float limitRight, float y)
        {
            string a = count.ToString(), b = limit.ToString();
            Word(a, countRight - lettering.Width(a), y, BlueTint);
            Word(c.Slash, countRight, y);
            Word(b, Math.Max(limitRight - lettering.Width(b), countRight + lettering.Width(c.Slash)), y);
        }
        if (both)
        {
            Word(c.BagWord, 57, 85);
            Word(c.BoxWord, 186, 85);
            for (int i = 0; i < c.Categories.Length && i < 7; i++)
            {
                float y = 98 + 12 * i;
                Count(c.BagCounts[i], c.BagLimits[i], 77, 110, y);
                Word(c.Categories[i], 159 - lettering.Width(c.Categories[i]) / 2f, y);
                Count(c.BoxCounts[i], c.BoxLimits[i], 207, 247, y);
            }
            return;
        }
        Word(c.BoxWord, 15, 73);
        for (int i = 0; i < c.Categories.Length && i < 7; i++)
        {
            float y = 85 + 12 * i;
            Word(c.Categories[i], 22, y);
            Count(c.BoxCounts[i], c.BoxLimits[i], 96, 125, y);
        }
    }
}

/// <summary>
/// Portable item/status/workshop/container menu controller driving <see cref="ItemMenuPresenter"/> over
/// <see cref="IScreenOverlay"/> and <see cref="IModelPreviewStage"/> with zero Godot references.
/// </summary>
public sealed class ItemMenuController
{
    private readonly ItemMenuPresenter _presenter = new();
    private readonly OverlayLayer _layer;
    private readonly IScreenOverlay _overlay;
    private readonly IModelPreviewStage _stage;
    private readonly HudLetteringLayout? _lettering;
    private readonly bool _hasDigits;
    private readonly Func<string, float> _measureSystemText;
    private readonly DialogueConversion.FontSheet? _systemFont;
    private bool _visible;

    public ItemMenuController(
        IScreenOverlay overlay,
        IModelPreviewStage stage,
        HudLetteringLayout? lettering,
        bool hasDigits,
        Func<string, float> measureSystemText,
        DialogueConversion.FontSheet? systemFont,
        float pixelAspect)
    {
        _layer = new OverlayLayer { Order = 0, VirtualWidth = 320f, VirtualHeight = 224f, PixelAspect = pixelAspect };
        _overlay = overlay;
        _stage = stage;
        _lettering = lettering;
        _hasDigits = hasDigits;
        _measureSystemText = measureSystemText;
        _systemFont = systemFont;
    }

    public IReadOnlyList<ItemMenuRow> Rows => _presenter.Rows;
    public (string Text, bool Caution) Help => _presenter.Help;

    public bool MenuWordShown
    {
        get => _presenter.MenuWordShown;
        set => _presenter.MenuWordShown = value;
    }

    public bool Visible
    {
        get => _visible;
        set
        {
            if (_visible == value) return;
            _visible = value;
            if (!value) _overlay.ClearLayer("item_menu");
            else Refresh();
        }
    }

    public void Enter() { _presenter.Enter(); Refresh(); }

    public void UpdateStageCamera()
    {
        if (!_stage.HasSubject) { Refresh(); return; }
        PlaceEye();
        Refresh();
    }

    public void Set(string header, int category, string title, string count, IReadOnlyList<ItemMenuRow> rows, int chosen, bool browsing, IReadOnlyList<ItemMenuRow>? actions = null, int action = 0)
    {
        _presenter.Set(header, category, title, count, rows, chosen, browsing, actions, action);
        Refresh();
    }

    public void SetSlots(string header, string[] labels, IReadOnlyList<ItemMenuRow> slots, int chosen, bool strip = true)
    {
        _presenter.SetSlots(header, labels, slots, chosen, strip);
        Refresh();
    }

    public void SetList(string header, IReadOnlyList<ItemMenuRow> rows, int chosen, ItemMenuStats? stats = null)
    {
        _presenter.SetList(header, rows, chosen, stats);
        Refresh();
    }

    public void SetContainerTop(string header, IReadOnlyList<ItemMenuRow> rows, int chosen, ItemMenuContainer container)
    {
        _presenter.SetContainerTop(header, rows, chosen, container);
        Refresh();
    }

    public void SetContainerList(string header, int category, string title, string count, IReadOnlyList<ItemMenuRow> rows, int chosen, ItemMenuContainer container, IReadOnlyList<ItemMenuRow>? actions = null, int action = 0)
    {
        _presenter.SetContainerList(header, category, title, count, rows, chosen, container, actions, action);
        Refresh();
    }

    public void SetData(string header, IReadOnlyList<ItemMenuRow> rows, int chosen, string label, string time)
    {
        _presenter.SetData(header, rows, chosen, label, time);
        Refresh();
    }

    public void SetSetup(IReadOnlyList<string> headers, IReadOnlyList<ItemMenuRow> rows, int chosen, bool icons, int rowTop = -1, string caution = "", ItemMenuStats? stats = null, bool assembly = false)
    {
        _presenter.SetSetup(headers, rows, chosen, icons, rowTop, caution, stats, assembly);
        Refresh();
    }

    public void SetStatus(ItemMenuStatus status)
    {
        _presenter.SetStatus(status);
        PlaceEye();
        Refresh();
    }

    public void TurnModel(int yaw, int pitch)
    {
        _presenter.TurnModel(yaw, pitch);
        PlaceEye();
    }

    public void SetHeader(string header, string caution = "", IReadOnlyList<ItemMenuRow>? answers = null, int chosen = -1)
    {
        _presenter.SetHeader(header, caution, answers, chosen);
        Refresh();
    }

    public void SetNaming(ItemMenuNaming naming)
    {
        _presenter.SetNaming(naming);
        Refresh();
    }

    public void Step()
    {
        if (!_visible) return;
        var (cam, redraw) = _presenter.Step(_stage.HasSubject);
        if (cam) PlaceEye();
        if (redraw) Refresh();
    }

    private void PlaceEye()
    {
        var (eye, look) = _presenter.ComputeCameraPose();
        _stage.SetCameraPose(eye, look);
    }

    private void Refresh()
    {
        if (!_visible) return;
        _presenter.Compose(_layer, _lettering, _stage.HasSubject, _hasDigits, _measureSystemText,
            bone => bone < 0 ? null : _stage.ProjectBone($"b{bone}", 320f, 256f, -16f), _systemFont);
        _overlay.SetLayer("item_menu", _layer);
    }
}
