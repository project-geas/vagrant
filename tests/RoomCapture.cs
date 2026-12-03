// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Godot;
using Wol.Engine.Host;
using Wol.Games.Vagrant.Field;
using Wol.Games.Vagrant.Runtime;
using Vector3 = System.Numerics.Vector3;

namespace Wol.Games.Vagrant.Tests;

/// <summary>
/// Captures the shipping field in one room, so it can be compared with retail footage: the room, the place
/// Ashley stands in, the way she faces and the frames that follow. <c>--room=zone,map</c>, <c>--at=x,z</c>
/// (a tile), <c>--yaw=degrees</c>, <c>--frames=count</c> (how long to settle), <c>--dismiss=count</c> (how long
/// to press the button, which closes a room script's dialogue and hands the player back), <c>--walk=count</c>
/// (how long to walk, so the room's script finishes), <c>--hud=1</c> (hold the field's own HUD up while the script
/// runs), <c>--menu=1</c> (open the command menu with the triangle, the way the player opens it), <c>--menu-item=1</c>
/// (pick Items from it, which opens the gadget bag), <c>--capture=path</c>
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
    private bool _menu;
    private bool _menuItem;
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
            else if (arg.StartsWith("--menu=", StringComparison.Ordinal)) _menu = arg["--menu=".Length..] == "1";
            else if (arg.StartsWith("--menu-item=", StringComparison.Ordinal)) _menuItem = arg["--menu-item=".Length..] == "1";
        }
        string saves = Path.Combine(Path.GetTempPath(), "vagrant-room-capture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(saves);
        VagrantApp.SavesRootOverride = saves;
        _host = new GodotGameHost { Name = "Host" };
        AddChild(_host);
        _app = (VagrantApp)_host.App;
        GD.Print($"ROOM_CAPTURE_STARTED: z{_room.Zone:d3}_m{_room.Map:d2}");
    }

    private VagrantFieldController? GetField() =>
        typeof(VagrantApp).GetField("_field", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(_app) as VagrantFieldController;

    private void ReleaseAction(string action) => Input.ActionRelease(action);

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
                if (field.Player is not { Visible: true }) return;
                // A fresh room, as a new game loads it: resuming would restore the saved HUD flag with it.
                field.LoadRoom(_room.Zone, _room.Map, resume: false);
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
                if (since <= _dismiss && since % 15 == 0) { Input.ActionPress("ps_circle"); CallDeferred(nameof(ReleaseAction), "ps_circle"); }
                // Walking lets a room's script finish, which hands the field's own HUD back.
                if (_walk > 0 && since == _dismiss + 1) Input.ActionPress("ps_up");
                if (_walk > 0 && since == _dismiss + _walk) Input.ActionRelease("ps_up");
                // The gadget bag opens with the triangle, the way the player opens it in the field.
                int menu = _dismiss + _walk + 30;
                if (_menu && since == menu) { Input.ActionPress("ps_triangle"); CallDeferred(nameof(ReleaseAction), "ps_triangle"); }
                // The command menu opens on Items, so the circle picks the gadget bag.
                if (_menuItem && since == menu + 20) { Input.ActionPress("ps_circle"); CallDeferred(nameof(ReleaseAction), "ps_circle"); }
                if (since < (_menu ? menu : _dismiss + _walk) + _frames) return;
            }
            if (_stage == 1)
            {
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
