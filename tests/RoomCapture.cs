// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using Godot;
using Wol.Engine.Host;
using Wol.Games.Vagrant.Field;
using Wol.Games.Vagrant.Installation;
using Wol.Games.Vagrant.Runtime;
using Vector3 = System.Numerics.Vector3;

namespace Wol.Games.Vagrant.Tests;

/// <summary>
/// Captures the shipping field in one room, so it can be compared with retail footage: the room, the place
/// Ashley stands in, the way she faces and the frames that follow. <c>--room=zone,map</c>, <c>--at=x,z</c>
/// (a tile), <c>--yaw=degrees</c>, <c>--risk=count</c> (the area's risk, so the RISK line's block form shows),
/// <c>--frames=count</c> (how long to settle), <c>--dismiss=count</c> (how long
/// to press the button, which closes a room script's dialogue and hands the player back), <c>--walk=count</c>
/// (how long to walk, so the room's script finishes), <c>--hud=1</c> (hold the field's own HUD up while the script
/// runs), <c>--menu=1</c> (open the command menu with the triangle, the way the player opens it), <c>--menu-item=1</c>
/// (pick the row that many down from the one the menu opens on, MAGIC, so 4 opens the gadget bag),
/// <c>--menu-left=count</c> (move that far along the item page's category strip), <c>--menu-up=count</c> (walk
/// that far up the command list), <c>--chest=1</c> (open the chest's window, the retail's GADGET BAG page, so its category rows can be
/// compared with the footage), <c>--menu-seq=up,down,circle,left</c> (a whole sequence of presses, ten frames
/// apart, so a page under a command can be reached), <c>--series=count</c> (take that many captures,
/// <c>--series-step=frames</c> apart, <c>--series-start=frames</c> after the room's first frame, each
/// written beside the last), <c>--capture=path</c>
/// and <c>--install-root=path</c>.
/// </summary>
public partial class RoomCapture : Node
{
    private GodotGameHost _host = null!;
    private VagrantApp _app = null!;
    private string _capture = "";
    private (int Zone, int Map) _room = (9, 0);
    private int _atX = -1, _atZ = -1;
    private float _yaw = float.NaN;
    private int _frames = 30;
    private int _dismiss;
    private int _walk;
    private bool _hud;
    private int _risk;
    private bool _menu;
    private bool _spells;
    private bool _chest;
    private int _menuItem;
    private int _menuLeft;
    private int _menuUp;
    private string[] _menuSeq = Array.Empty<string>();
    private int _series;
    private int _seriesStep = 10;
    private int _seriesStart;
    private int _seriesIndex;
    private bool _asked;
    private int _frame;
    private int _stage;
    private int _stageFrame;

    public override void _Ready()
    {
        foreach (string arg in OS.GetCmdlineUserArgs())
        {
            if (arg.StartsWith("--capture-to=", StringComparison.Ordinal)) _capture = arg["--capture-to=".Length..];
            else if (arg.StartsWith("--install-root=", StringComparison.Ordinal)) continue;
            else if (arg.StartsWith("--room=", StringComparison.Ordinal) && arg["--room=".Length..].Split(',') is [var z, var m])
                _room = (int.Parse(z), int.Parse(m));
            else if (arg.StartsWith("--at=", StringComparison.Ordinal) && arg["--at=".Length..].Split(',') is [var x, var zz])
                (_atX, _atZ) = (int.Parse(x), int.Parse(zz));
            else if (arg.StartsWith("--yaw=", StringComparison.Ordinal)) _yaw = float.Parse(arg["--yaw=".Length..]);
            else if (arg.StartsWith("--frames=", StringComparison.Ordinal)) _frames = int.Parse(arg["--frames=".Length..]);
            else if (arg.StartsWith("--dismiss=", StringComparison.Ordinal)) _dismiss = int.Parse(arg["--dismiss=".Length..]);
            else if (arg.StartsWith("--walk=", StringComparison.Ordinal)) _walk = int.Parse(arg["--walk=".Length..]);
            else if (arg.StartsWith("--hud=", StringComparison.Ordinal)) _hud = arg["--hud=".Length..] == "1";
            else if (arg.StartsWith("--risk=", StringComparison.Ordinal)) _risk = int.Parse(arg["--risk=".Length..]);
            else if (arg.StartsWith("--menu=", StringComparison.Ordinal)) _menu = arg["--menu=".Length..] == "1";
            else if (arg.StartsWith("--spells=", StringComparison.Ordinal)) _spells = arg["--spells=".Length..] == "1";
            else if (arg.StartsWith("--chest=", StringComparison.Ordinal)) _chest = arg["--chest=".Length..] == "1";
            else if (arg.StartsWith("--menu-item=", StringComparison.Ordinal)) _menuItem = int.Parse(arg["--menu-item=".Length..]);
            else if (arg.StartsWith("--menu-left=", StringComparison.Ordinal)) _menuLeft = int.Parse(arg["--menu-left=".Length..]);
            else if (arg.StartsWith("--menu-up=", StringComparison.Ordinal)) _menuUp = int.Parse(arg["--menu-up=".Length..]);
            else if (arg.StartsWith("--menu-seq=", StringComparison.Ordinal)) _menuSeq = arg["--menu-seq=".Length..].Split(',');
            // --series=count takes that many captures, --series-step=frames apart, so a timed sequence can be compared.
            else if (arg.StartsWith("--series=", StringComparison.Ordinal)) _series = int.Parse(arg["--series=".Length..]);
            else if (arg.StartsWith("--series-step=", StringComparison.Ordinal)) _seriesStep = int.Parse(arg["--series-step=".Length..]);
            else if (arg.StartsWith("--series-start=", StringComparison.Ordinal)) _seriesStart = int.Parse(arg["--series-start=".Length..]);
        }
        string saves = Path.Combine(Path.GetTempPath(), "vagrant-room-capture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(saves);
        VagrantApp.SavesRootOverride = saves;
        _host = new GodotGameHost { Name = "Host" };
        // The startup scene gives the host the whole window; a host made here must be given it too, or the
        // frame it draws the picture in has no size and the room never reaches the screen.
        _host.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        AddChild(_host);
        _app = (VagrantApp)_host.App;
        GD.Print($"ROOM_CAPTURE_STARTED: z{_room.Zone:d3}_m{_room.Map:d2}");
    }

    private VagrantFieldController? GetField() =>
        typeof(VagrantApp).GetField("_field", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(_app) as VagrantFieldController;

    private void ReleaseAction(string action) => Input.ActionRelease(action);

    private Wol.Engine.World.FieldScene? FindFieldScene()
    {
        Wol.Engine.World.FieldScene? found = null;
        Walk(this, node => { if (found == null && node is Wol.Engine.World.FieldScene scene) found = scene; });
        return found;
    }

    private static void Walk(Node node, Action<Node> visit)
    {
        visit(node);
        foreach (Node child in node.GetChildren()) Walk(child, visit);
    }


    /// <summary>The disc's own spell list, so the command menu offers MAGIC and the page can be compared.</summary>
    private void GrantSpells(VagrantFieldController field)
    {
        var found = typeof(VagrantFieldController).GetField("_content", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(field) as FieldContent;
        if (found?.Data("magic_menu")?["classes"] is not JsonArray classes) { GD.Print("ROOM_CAPTURE_NO_CLASSES"); return; }
        foreach (var classIds in classes)
        {
            if (classIds is not JsonArray ids) continue;
            foreach (var id in ids) field.Inventory.Spells.Add(id?.GetValue<int>() ?? 0);
        GD.Print($"ROOM_CAPTURE_SPELLS: {field.Inventory.Spells.Count}");
        }
    }

    /// <summary>
    /// Opens the chest's window with a weapon and a piece of armour in the chest and a bag full of weapons,
    /// so the page shows a chosen row, an icon and both a full category and one with room left in it.
    /// </summary>
    private static void OpenChestWindow(VagrantFieldController field)
    {
        static JsonObject Weapon(string name, int bladeId, int category)
            => new()
            {
                ["kind"] = "weapon",
                ["record"] = new JsonObject
                {
                    ["name"] = name,
                    ["blade"] = new JsonObject
                    {
                        ["id"] = bladeId, ["category"] = category, ["material"] = 1, ["damage_type"] = 1,
                        ["classes"] = new JsonArray { 1, 0, 0, 0, 0, 0 },
                    },
                },
            };
        // The chest of the footage's gadget bag frame (m_047): the sigil and the two grimoires, each one.
        JsonObject Item(int id) => new() { ["kind"] = "item", ["id"] = id, ["count"] = 1 };
        var chest = new JsonObject
        {
            ["contents"] = new JsonArray { Item(466), Item(425), Item(432) },
        };
        typeof(VagrantFieldController).GetField("_menuChest", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(field, chest);
        for (int i = 0; i < WorkshopRules.BagLimits[0]; i++)
            field.Inventory.Equipment.Add(Weapon("Seventh Heaven", 10, 1));
        var chestMenu = typeof(VagrantFieldController).GetField("_menu", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(field);
        chestMenu?.GetType().GetMethod("OpenChest")?.Invoke(chestMenu, null);
        GD.Print("ROOM_CAPTURE_CHEST: the chest's window is up");
    }
    public override void _PhysicsProcess(double delta)
    {
        _frame++;
        try
        {
            var field = GetField();
            if (_stage == 0)
            {
                if (_app.Title != null)
                {
                    if (_frame > 40 && _frame % 15 == 0) { Input.ActionPress("ps_circle"); CallDeferred(nameof(ReleaseAction), "ps_circle"); }
                    if (_frame % 120 == 0) GD.Print($"ROOM_CAPTURE_WAIT: frame={_frame} (the title is still up)");
                    if (_frame > 2400) throw new InvalidOperationException("the title never handed over to the field");
                    return;
                }
                if (field == null) throw new InvalidOperationException("the field went away");
                if (field.RoomDocument == null) return;
                // The room asked for is loaded over the one the game opened with, so its own script is the one that
                // runs; the opening room's script would otherwise run for as long as its cutscene lasts.
                if (!_asked)
                {
                    _asked = true;
                    field.LoadRoom(_room.Zone, _room.Map, resume: false);
                    GD.Print($"ROOM_CAPTURE_LOADED: z{_room.Zone:d3}_m{_room.Map:d2}");
                    return;
                }
                if (_atX >= 0 && field.Player is { } player)
                {
                    var at = new Vector3(_atX * 128 + 64, 0, _atZ * 128 + 64);
                    at.Y = field.FloorAt(at) ?? 0;
                    player.MapPosition = at;
                    if (!float.IsNaN(_yaw)) player.Facing = _yaw;
                    field.Gameplay.Place(at);
                }
                ((IFieldHost)field).EnterPlayerControl();
                _stage = 1;
                _stageFrame = _frame;
                return;
            }
            if (field == null) return;
            if (_stage == 1)
            {
                // A room script's dialogue waits for the player, and the field's own HUD is hidden while it is up.
                int since = _frame - _stageFrame;
                // A room script can hide the field's own HUD; the option keeps it up for the comparison.
                if (_hud) ((IFieldEventHost)field).HudShown = true;
                // The area's risk, so the RISK line takes its block form and can be compared with the footage.
                if (_risk > 0 && field.Battle?.Ashley is { } ashley) ashley.Risk = _risk;
                // The magic page needs spells, so the harness can hand Ashley the disc's own spell list.
                if (_spells && field.Inventory.Spells.Count == 0) GrantSpells(field);
                if (since <= _dismiss && since % 15 == 0) { Input.ActionPress("ps_circle"); CallDeferred(nameof(ReleaseAction), "ps_circle"); }
                // Walking lets a room's script finish, which hands the field's own HUD back.
                if (_walk > 0 && since == _dismiss + 1) Input.ActionPress("ps_up");
                if (_walk > 0 && since == _dismiss + _walk) Input.ActionRelease("ps_up");
                // The chest's window: the retail calls it GADGET BAG, and it is the page whose category rows
                // carry the bag's counts, so it can be compared with the footage's own page.
                if (_chest && since == 30) OpenChestWindow(field);
                // The gadget bag opens with the triangle, the way the player opens it in the field.
                int menu = _dismiss + _walk + 30;
                if (_menu && since == menu) { Input.ActionPress("ps_triangle"); CallDeferred(nameof(ReleaseAction), "ps_triangle"); }
                // The command menu opens on Items; the choice moves down the list and the circle picks it.
                if (_menuItem > 1 && since >= menu + 20 && since < menu + 20 + 2 * (_menuItem - 1) && (since - menu - 20) % 2 == 0)
                { Input.ActionPress("ps_down"); CallDeferred(nameof(ReleaseAction), "ps_down"); }
                // The cursor can also walk up the list, so a page above the opening row (the MAGIC command) can be reached.
                // A whole sequence of presses (up, down, circle), so a page under a command can be reached.
                for (int step = 0; step < _menuSeq.Length; step++)
                {
                    string action = _menuSeq[step];
                    if (since != menu + 20 + step * 10) continue;
                    string input = action switch { "up" => "ps_up", "down" => "ps_down", "left" => "ps_left",
                        "right" => "ps_right", "circle" => "ps_circle", "triangle" => "ps_triangle", _ => "" };
                    if (input == "") continue;
                    Input.ActionPress(input); CallDeferred(nameof(ReleaseAction), input);
                }
                for (int up = 0; up < _menuUp; up++)
                    if (since == menu + 25 + 2 * up) { Input.ActionPress("ps_up"); CallDeferred(nameof(ReleaseAction), "ps_up"); }
                if (_menuItem > 0 && since == menu + 40) { Input.ActionPress("ps_circle"); CallDeferred(nameof(ReleaseAction), "ps_circle"); }
                // The item page's category strip: left moves back along it, so a capture can stand on a category
                // that carries counts (the MISC one, next to the options page the strip opens on).
                for (int left = 0; left < _menuLeft; left++)
                    if (since == menu + 60 + 10 * left) { Input.ActionPress("ps_left"); CallDeferred(nameof(ReleaseAction), "ps_left"); }
                // A timed sequence: a capture every few frames, each written beside the last, from the room's
                // first frame, so a story's cards and pages are all caught.
                if (_series > 0)
                {
                    if (since < _seriesStart) return;
                    if ((since - _seriesStart) % _seriesStep == 0 && _seriesIndex < _series)
                    {
                        string path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_capture))!,
                            Path.GetFileNameWithoutExtension(_capture) + $"_{_seriesIndex:d3}.png");
                        if (_host.CaptureViewport() is { } shot)
                        {
                            File.WriteAllBytes(path, _host.AssetBackend.EncodeImage(shot));
                            GD.Print($"ROOM_CAPTURE_OK: {path} ({shot.Width}x{shot.Height}) frame={since}");
                        }
                        else GD.PrintErr("ROOM_CAPTURE_FAILED: the viewport could not be captured");
                        _seriesIndex++;
                    }
                    if (_seriesIndex >= _series) GetTree().Quit();
                    return;
                }
                if (since < (_menu ? menu : _dismiss + _walk) + _frames) return;
                GD.Print($"ROOM_CAPTURE_STATE: controlled={field.Controlled} hud={field.HudShown}");
                if (_host.CaptureViewport() is { } image)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_capture))!);
                    File.WriteAllBytes(_capture, _host.AssetBackend.EncodeImage(image));
                    GD.Print($"ROOM_CAPTURE_OK: {_capture} ({image.Width}x{image.Height}) room=z{_room.Zone:d3}_m{_room.Map:d2}");
                }
                else GD.PrintErr("ROOM_CAPTURE_FAILED: the viewport could not be captured");
                GetTree().Quit();
            }
        }
        catch (Exception error)
        {
            GD.PrintErr("ROOM_CAPTURE_FAILED: " + (error.InnerException ?? error).Message);
            GetTree().Quit(1);
        }
    }
}
