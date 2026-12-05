// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json.Nodes;
using Godot;
using Wol.Engine.Host;
using Wol.Games.Vagrant.Field;
using Wol.Games.Vagrant.Runtime;
using Vector3 = System.Numerics.Vector3;

namespace Wol.Games.Vagrant.Tests;

/// <summary>
/// A chest's lid and a door's leaves swing open on the Cross press, and the passage or the bag appears
/// only once that room animation has finished: byte 9 of a door or chest record names the animation
/// (BATTLE.PRG 0x8008bf98) and the collision changes after it ends (0x8008c200). A door that needs a key
/// stays shut and says so without it.
/// </summary>
public partial class LidContracts : Node
{
    private GodotGameHost _host = null!;
    private VagrantApp _app = null!;
    private int _frame;
    private int _stage;
    private int _stageStart;
    private int _lid;
    private JsonObject _record = null!;
    private (int X, int Z) _doorTile;

    public override void _Ready()
    {
        string saves = Path.Combine(Path.GetTempPath(), "vagrant-lid-contracts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(saves);
        VagrantApp.SavesRootOverride = saves;
        _host = new GodotGameHost { Name = "Host" };
        AddChild(_host);
        _app = (VagrantApp)_host.App;
        GD.Print("LID_CONTRACTS_STARTED");
    }

    private void ReleaseAction(string action) => Input.ActionRelease(action);

    private VagrantFieldController? GetField() =>
        typeof(VagrantApp).GetField("_field", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(_app) as VagrantFieldController;

    private static RoomMechanics Mechanics(VagrantFieldController field) =>
        typeof(VagrantFieldController).GetField("_mechanics", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(field) as RoomMechanics
        ?? throw new InvalidOperationException("the field has no room mechanics");

    /// <summary>Where Ashley stands to face a tile, and the way she faces it.</summary>
    private static bool Place(VagrantFieldController field, int x, int z, out string why)
    {
        why = "";
        foreach (var (dx, dz, facing) in new[] { (0, -1, 2048f), (-1, 0, 3072f), (0, 1, 0f), (1, 0, 1024f) })
        {
            int ax = x + dx, az = z + dz;
            var at = new Vector3(ax * 128 + 64, 0, az * 128 + 64);
            if (field.FloorAt(at) is not { } floor) continue;
            at.Y = floor;
            field.Player!.MapPosition = at;
            field.Player.Facing = facing;
            field.Gameplay.Place(at);
            return true;
        }
        why = "no floor beside the tile";
        return false;
    }

    private JsonObject? Lock(VagrantFieldController field, Func<JsonObject, bool> wanted) =>
        (field.RoomDocument?["locks"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(wanted);

    public override void _PhysicsProcess(double delta)
    {
        _frame++;
        try
        {
            var field = GetField();
            if (_stage == 0)
            {
                if (field == null)
                {
                    if (_frame > 40 && _frame % 15 == 0) { Input.ActionPress("ps_circle"); CallDeferred(nameof(ReleaseAction), "ps_circle"); }
                    if (_frame > 1200) throw new InvalidOperationException("the field never started");
                    return;
                }
                field.LoadRoom(9, 9, resume: true);
                ((IFieldHost)field).EnterPlayerControl();
                Advance(1);
                return;
            }
            if (field == null) throw new InvalidOperationException("the field went away");

            // Stage 1: the chest's lid swings before its bag appears.
            if (_stage == 1)
            {
                var chest = (field.RoomDocument?["chests"] as JsonArray)?.OfType<JsonObject>()
                    .FirstOrDefault(c => (c["index"]?.GetValue<int>() ?? 0) < 0x40 && (c["lock"]?.GetValue<int>() ?? 0) == 0)
                    ?? throw new InvalidOperationException("the room has no unlocked chest");
                _lid = chest["object"]?.GetValue<int>() ?? -1;
                if (_lid < 0) throw new InvalidOperationException("the chest record names no lid animation");
                var tile = chest["tile"]!.AsArray();
                int cx = tile[0]!.GetValue<int>(), cz = tile[1]!.GetValue<int>();
                int facing = chest["facing"]?.GetValue<int>() ?? 0;
                int quad = (facing / 1024) & 3;
                int ax = cx - (quad == 1 ? -1 : quad == 3 ? 1 : 0);
                int az = cz - (quad == 0 ? -1 : quad == 2 ? 1 : 0);
                var at = new Vector3(ax * 128 + 64, 0, az * 128 + 64);
                at.Y = field.FloorAt(at) ?? 0;
                field.Player!.MapPosition = at;
                field.Player.Facing = facing;
                field.Gameplay.Place(at);
                ((IFieldHost)field).Interact();
                if (!Mechanics(field).IsAnimationRunning(_lid, -1))
                    throw new InvalidOperationException("the chest lid did not start swinging");
                if (((IFieldHost)field).MenuOpen)
                    throw new InvalidOperationException("the bag appeared before the lid finished");
                Advance(2);
                return;
            }
            if (_stage == 2)
            {
                if (((IFieldHost)field).LidWaiting) return;
                if (!((IFieldHost)field).MenuOpen)
                    throw new InvalidOperationException("the bag did not appear after the lid finished");
                GD.Print("LID_CONTRACTS_CHEST_OK: the lid swung before the bag appeared");
                var menu = typeof(VagrantFieldController).GetField("_menu", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(field) as FieldMenuController;
                menu?.Show(false);
                field.LoadRoom(9, 1, resume: true);
                ((IFieldHost)field).EnterPlayerControl();
                Advance(3);
                return;
            }

            // Stage 3: an unlocked door swings open and its tile becomes passable.
            if (_stage == 3)
            {
                _record = Lock(field, l => (l["lock"]?.GetValue<int>() ?? 0) == 0 && (l["opened"]?.GetValue<bool>() ?? false) == false)
                    ?? throw new InvalidOperationException("the room has no closed door");
                _lid = _record["object"]?.GetValue<int>() ?? -1;
                if (_lid < 0) throw new InvalidOperationException("the door record names no animation");
                var tile = _record["tile"]!.AsArray();
                _doorTile = (tile[0]!.GetValue<int>(), tile[1]!.GetValue<int>());
                if (!Place(field, _doorTile.X, _doorTile.Z, out string why))
                    throw new InvalidOperationException("Ashley could not stand at the door: " + why);
                int frontX = (int)MathF.Floor(field.Player!.MapPosition.X / 128f);
                int frontZ = (int)MathF.Floor(field.Player!.MapPosition.Z / 128f);
                int facing = (int)field.Player.Facing;
                int quadrant = (int)MathF.Floor(((facing + 512f) % 4096f + 4096f) % 4096f / 1024f) & 3;
                int tx = frontX + (quadrant == 1 ? -1 : quadrant == 3 ? 1 : 0);
                int tz = frontZ + (quadrant == 0 ? -1 : quadrant == 2 ? 1 : 0);
                GD.Print($"LID_CONTRACTS_DOOR_SETUP: at=({frontX},{frontZ}) facing={facing} quadrant={quadrant} front=({tx},{tz}) door=({_doorTile.X},{_doorTile.Z}) lid={_lid} controlled={field.Controlled}");
                ((IFieldHost)field).Interact();
                if (!Mechanics(field).IsAnimationRunning(_lid, -1))
                    throw new InvalidOperationException($"the door did not start swinging (controlled={field.Controlled}, lid={_lid}, front=({tx},{tz}))");
                Advance(4);
                return;
            }
            if (_stage == 4)
            {
                if (((IFieldHost)field).LidWaiting) return;
                if (!(_record["opened"]?.GetValue<bool>() ?? false))
                    throw new InvalidOperationException("the door did not stand open after its animation");
                var collision = typeof(VagrantFieldController).GetField("_collision", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?.GetValue(field) as RoomCollision;
                if (collision?.Blocked(_doorTile.X, _doorTile.Z) == true)
                    throw new InvalidOperationException("the door tile stayed solid after it opened");
                GD.Print("LID_CONTRACTS_DOOR_OK: the door swung open and its tile became passable");
                field.LoadRoom(9, 4, resume: true);
                ((IFieldHost)field).EnterPlayerControl();
                Advance(5);
                return;
            }

            // Stage 5: a door that needs a key stays shut without it.
            if (_stage == 5)
            {
                var locked = Lock(field, l => (l["lock"]?.GetValue<int>() ?? 0) != 0)
                    ?? throw new InvalidOperationException("the room has no locked door");
                int lid = locked["object"]?.GetValue<int>() ?? -1;
                var tile = locked["tile"]!.AsArray();
                var at = new Vector3(tile[0]!.GetValue<int>() * 128 + 64, 0, tile[1]!.GetValue<int>() * 128 + 64);
                if (!Place(field, tile[0]!.GetValue<int>(), tile[1]!.GetValue<int>(), out string why))
                    throw new InvalidOperationException("Ashley could not stand at the locked door: " + why);
                ((IFieldHost)field).Interact();
                if (lid >= 0 && Mechanics(field).IsAnimationRunning(lid, -1))
                    throw new InvalidOperationException("the locked door swung open without its key");
                if (locked["opened"]?.GetValue<bool>() == true)
                    throw new InvalidOperationException("the locked door stood open without its key");
                if (string.IsNullOrEmpty(((IFieldMenuHost)field).SystemBoxText))
                    throw new InvalidOperationException("the locked door said nothing");
                GD.Print("LID_CONTRACTS_LOCKED_OK: the locked door stayed shut and said why");
                GD.Print("LID_CONTRACTS_OK: chest lid, door leaf and locked door");
                GetTree().Quit();
                return;
            }
        }
        catch (Exception error)
        {
            GD.PrintErr("LID_CONTRACTS_FAILED: " + (error.InnerException ?? error).Message);
            GetTree().Quit(1);
        }
    }

    private void Advance(int nextStage)
    {
        _stage = nextStage;
        _stageStart = _frame;
    }
}
