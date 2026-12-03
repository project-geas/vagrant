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
/// (a tile), <c>--yaw=degrees</c>, <c>--frames=count</c> (how long to settle), <c>--capture=path</c> and
/// <c>--install-root=path</c>.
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
    private int _frame;
    private int _stage;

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
                field.LoadRoom(_room.Zone, _room.Map, resume: true);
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
                return;
            }
            if (field == null) return;
            if (_stage == 1 && _frame >= _frames + 2)
            {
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
