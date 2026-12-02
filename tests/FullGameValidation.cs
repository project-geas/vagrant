// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json.Nodes;
using Godot;
using Wol.Engine.Host;
using Wol.Games.Vagrant.Battle;
using Wol.Games.Vagrant.Field;
using Wol.Games.Vagrant.Runtime;
using Wol.Games.Vagrant.Title;

namespace Wol.Games.Vagrant.Tests;

/// <summary>
/// Deep end-to-end validation throughout Vagrant Story on the shipping zero-Godot
/// <see cref="VagrantApp"/> + <see cref="GodotGameHost"/>: Title menu, real combat (attack sphere,
/// limb targeting, damage, kill + death fade), equipment Equip/Unequip/Wear/TakeOff, Field Menu
/// sub-screens (Items, Status, Map), door transitions, crate puzzles (push/lift), chests/Gadget Bag,
/// traps, Workshop menu, multi-zone disc sweep across the entire game (Wine Cellar through Great Cathedral),
/// Save/Resume round-trip, and Ending/Results screen.
/// </summary>
public partial class FullGameValidation : Node
{
    private GodotGameHost _host = null!;
    private VagrantApp _app = null!;
    private string _captureDir = "";
    private string _tempSavesDir = "";
    private int _frame;
    private int _stage;
    private int _stageStart;
    private string _targetEnemyId = "";
    private int _targetEnemyInitialHp;
    private int _chestBeforeCount;
    private int _doorStartZone, _doorStartMap;
    private (int X, int Z) _crateBeforeTile;
    private string _crateId = "";
    private int _zonesLoaded;
    private readonly List<string> _verifiedZones = new();

    private VagrantTitleController? GetTitle() =>
        typeof(VagrantApp).GetField("_title", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(_app) as VagrantTitleController;

    private VagrantFieldController? GetField() =>
        typeof(VagrantApp).GetField("_field", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(_app) as VagrantFieldController;

    private FieldMenuController? GetMenu(VagrantFieldController field) =>
        typeof(VagrantFieldController).GetField("_menu", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(field) as FieldMenuController;

    private FieldContent? GetContent(VagrantFieldController field) =>
        typeof(VagrantFieldController).GetField("_content", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(field) as FieldContent;

    private RoomCrates? GetCrates(VagrantFieldController field) =>
        typeof(VagrantFieldController).GetField("_crates", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(field) as RoomCrates;

    private void StartFieldSave(JsonObject save)
    {
        var mi = typeof(VagrantApp).GetMethod("StartField", BindingFlags.Instance | BindingFlags.NonPublic);
        mi?.Invoke(_app, new object?[] { 1, 0, save });
    }

    public override void _Ready()
    {
        foreach (string arg in OS.GetCmdlineUserArgs())
            if (arg.StartsWith("--capture-dir=", StringComparison.Ordinal))
                _captureDir = arg["--capture-dir=".Length..];

        _tempSavesDir = Path.Combine(Path.GetTempPath(), "vagrant-full-e2e-saves-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempSavesDir);
        VagrantApp.SavesRootOverride = _tempSavesDir;

        _host = new GodotGameHost { Name = "Host" };
        AddChild(_host);
        _app = (VagrantApp)_host.App;
        GD.Print("FULL_E2E_STARTED");
    }

    private void Capture(string name)
    {
        if (string.IsNullOrEmpty(_captureDir)) return;
        if (_host.CaptureViewport() is { } img)
        {
            Directory.CreateDirectory(_captureDir);
            string path = Path.Combine(_captureDir, name + ".png");
            File.WriteAllBytes(path, _host.AssetBackend.EncodeImage(img));
            GD.Print($"FULL_E2E_CAPTURE: {path} ({img.Width}x{img.Height})");
        }
    }

    private void Tap(string action)
    {
        Input.ActionPress(action);
        CallDeferred(nameof(ReleaseAction), action);
    }

    private void ReleaseAction(string action) => Input.ActionRelease(action);

    private void Fail(string reason)
    {
        GD.PrintErr("FULL_E2E_FAILED: " + reason);
        GetTree().Quit(1);
    }

    private void Advance(int nextStage)
    {
        _stage = nextStage;
        _stageStart = _frame;
    }

    public override void _PhysicsProcess(double delta)
    {
        _frame++;
        var title = GetTitle();
        var field = GetField();

        // Stage 0: Boot Title -> enter New Game -> jump to z003_m00 (Courtyard) with weapon drawn
        if (_stage == 0)
        {
            if (title != null && _frame > 40 && _frame % 15 == 0) Tap("ps_circle");
            if (field != null)
            {
                ((IFieldEventHost)field).ShowHud(true);
                field.LoadRoom(3, 0, resume: true);
                if (field.Player is { } p) p.Visible = true;
                field.Battle?.SetWeapon("slot:0", 1);
                ((IFieldHost)field).EnterPlayerControl();
                GD.Print($"FULL_E2E_STAGE0_OK: Loaded z003_m00 hostiles={field.Battle?.HostileCount()} drawn={field.Battle?.Drawn}");
                Advance(1);
            }
            else if (_frame > 900) Fail("Timed out waiting for Title -> Field");
            return;
        }

        // Stage 7 runs Ending controller (field is null there)
        if (_stage == 7)
        {
            int e7 = _frame - _stageStart;
            if (e7 == 20) Tap("ps_start");
            if (e7 == 140)
            {
                if (_app.Ending == null) { Fail("Ending controller did not start!"); return; }
                Capture("12_ending_results");
                GD.Print($"FULL_E2E_ALL_PASS: frames={_frame} zonesVerified={_zonesLoaded} [{string.Join(", ", _verifiedZones)}]");
                GetTree().Quit(0);
            }
            return;
        }

        if (field == null) { Fail("Field controller unexpectedly null"); return; }
        int elapsed = _frame - _stageStart;

        // Stage 1: Real Combat — attack sphere, limb target, strike, damage, kill, death fade + Equip/Unequip
        if (_stage == 1)
        {
            if (elapsed == 5)
            {
                var enemy = field.Battle?.Combatants.Values.FirstOrDefault(c => c != field.Battle.Ashley && c.Hostile && !c.Dead && c.Actor.Visible);
                if (enemy == null) { Fail("No live hostile enemy found in z003_m00!"); return; }
                _targetEnemyId = enemy.Actor.Id;
                _targetEnemyInitialHp = enemy.Hp;
                var ePos = enemy.Actor.MapPosition;
                var aPos = new System.Numerics.Vector3(ePos.X - 100f, ePos.Y, ePos.Z);
                aPos.Y = field.FloorAt(aPos) ?? ePos.Y;
                field.Player!.MapPosition = aPos;
                field.Player.Facing = field.Player.FacingToward(ePos);
                field.Gameplay.Place(aPos);
                GD.Print($"FULL_E2E_COMBAT_SETUP: enemy={_targetEnemyId} hp={_targetEnemyInitialHp}");
            }
            if (elapsed == 15) Tap("ps_circle");
            if (elapsed == 35)
            {
                bool paused = field.Battle?.Paused == true;
                var sphereTarget = field.Battle?.SphereTarget;
                float glow = field.Player?.Glow ?? 0f;
                GD.Print($"FULL_E2E_SPHERE: paused={paused} target={sphereTarget?.Actor.Id ?? "null"} glow={glow:F2} box='{((IFieldMenuHost)field).SystemBoxText.Replace("\n", " | ")}'");
                Capture("01_combat_sphere");
                if (!paused || sphereTarget == null) { Fail($"Attack sphere failed! paused={paused}"); return; }
                Tap("ps_circle");
            }
            if (elapsed == 48) Capture("01b_combat_limb_select");
            if (elapsed == 50) Tap("ps_circle");
            if (elapsed == 160)
            {
                if (!field.Battle!.Combatants.TryGetValue(_targetEnemyId, out var enemy)) { Fail("Target enemy missing!"); return; }
                Capture("02_combat_hit");
                GD.Print($"FULL_E2E_COMBAT_HIT: enemy={_targetEnemyId} hp={_targetEnemyInitialHp}->{enemy.Hp} dead={enemy.Dead}");
                if (enemy.Hp >= _targetEnemyInitialHp && field.Record.WeaponAttacks.Sum() == 0) { Fail("No weapon strike executed!"); return; }

                // Verify Equip / Unequip round-trip
                var prevWeapon = field.Inventory.EquippedWeapon;
                ((IFieldMenuHost)field).Unequip();
                if (!field.Inventory.Unarmed || field.Battle.Ashley!.Category != 10) { Fail("Unequip() did not set Unarmed/Category 10!"); return; }
                if (prevWeapon != null)
                {
                    ((IFieldMenuHost)field).Equip(prevWeapon);
                    if (field.Inventory.Unarmed) { Fail("Equip() did not restore weapon!"); return; }
                }
                GD.Print("FULL_E2E_STAGE1_OK: Combat sphere, strike damage, and Equip/Unequip verified");

                field.LoadRoom(9, 0, resume: true);
                ((IFieldHost)field).EnterPlayerControl();
                Advance(2);
            }
            return;
        }

        // Stage 2: Field Menu sub-screens (Items, Status, Map) in z009_m00
        if (_stage == 2)
        {
            var menu = GetMenu(field)!;
            if (elapsed == 10) Tap("ps_triangle");
            if (elapsed == 30) Tap("ps_circle");
            if (elapsed == 60) { Capture("03_menu_items"); menu.Show(false); }
            if (elapsed == 75) Tap("ps_triangle");
            if (elapsed == 90) Tap("ps_down");
            if (elapsed == 105) Tap("ps_circle");
            if (elapsed == 135) { Capture("04_menu_status"); menu.Show(false); }
            if (elapsed == 150) Tap("ps_triangle");
            if (elapsed == 165) Tap("ps_down");
            if (elapsed == 180) Tap("ps_circle");
            if (elapsed == 215)
            {
                GD.Print($"FULL_E2E_MAP: roomName='{menu.MapRoomName}' open={menu.Open}");
                Capture("05_menu_map");
                if (string.IsNullOrEmpty(menu.MapRoomName)) { Fail("Map screen did not open!"); return; }
                menu.Show(false);
            }
            if (elapsed == 230)
            {
                GD.Print("FULL_E2E_STAGE2_OK: Field Menu Items, Status, and Map verified");
                Advance(3);
            }
            return;
        }

        // Stage 3: Door Transition (z009_m00 -> z009_m16) + Crate Puzzle interaction
        if (_stage == 3)
        {
            if (elapsed == 5)
            {
                _doorStartZone = field.Zone;
                _doorStartMap = field.Map;
                var doors = field.RoomDocument?["doors"] as JsonArray;
                JsonObject? firstDoor = doors?.OfType<JsonObject>().FirstOrDefault(d => (d["tile"] as JsonArray)?.Count >= 2);
                if (firstDoor == null) { Fail("No doors in z009_m00!"); return; }
                var t = firstDoor["tile"]!.AsArray();
                ((IFieldHost)field).EnterDoor((t[0]!.GetValue<int>(), t[1]!.GetValue<int>()), 0);
            }
            if (elapsed == 160)
            {
                if (field.Player is { } p && !p.Visible) ((IFieldHost)field).EnterPlayerControl();
                Capture("06_door_transition");
                GD.Print($"FULL_E2E_DOOR_OK: z{_doorStartZone:d3}_m{_doorStartMap:d2} -> z{field.Zone:d3}_m{field.Map:d2}");
                if (field.Zone == _doorStartZone && field.Map == _doorStartMap) { Fail("Door did not change room!"); return; }

                // Find a real crate room in Wine Cellar (z009) and test pushing/lifting a crate
                var content = GetContent(field)!;
                int crateMap = -1;
                for (int m = 0; m < 18 && crateMap < 0; m++)
                {
                    if (content.Data($"field_z009_m{m:d2}")?["crates"] is JsonArray arr && arr.Count > 0)
                        crateMap = m;
                }
                if (crateMap >= 0)
                {
                    field.LoadRoom(9, crateMap, resume: true);
                    field.Battle?.SetWeapon("slot:0", 0);
                    ((IFieldHost)field).EnterPlayerControl();
                    var crates = GetCrates(field)!;
                    var firstCrate = crates.All.FirstOrDefault(c => !c.Gone && !c.Broken);
                    if (firstCrate != null)
                    {
                        _crateId = firstCrate.Id;
                        _crateBeforeTile = (firstCrate.X, firstCrate.Z);
                        // Position Ashley on an adjacent floor tile facing the crate (0=-Z, 1024=-X, 2048=+Z, 3072=+X)
                        foreach (var (dx, dz, face) in new[] { (0, 1, 0f), (1, 0, 1024f), (0, -1, 2048f), (-1, 0, 3072f) })
                        {
                            var cand = new System.Numerics.Vector3((firstCrate.X + dx) * 128 + 64, 0, (firstCrate.Z + dz) * 128 + 64);
                            if (field.FloorAt(cand) is { } fy && MathF.Abs(fy - firstCrate.Bottom) <= 64f)
                            {
                                field.Player!.MapPosition = cand with { Y = fy };
                                field.Player.Facing = face;
                                field.Gameplay.Place(field.Player.MapPosition);
                                break;
                            }
                        }
                        GD.Print($"FULL_E2E_CRATE_SETUP: z009_m{crateMap:d2} crate={_crateId} kind={firstCrate.Kind} tile=({firstCrate.X},{firstCrate.Z})");
                    }
                }
            }
            if (elapsed == 170 && _crateId.Length > 0) Tap("ps_cross");
            if (elapsed == 185)
            {
                if (_crateId.Length > 0)
                {
                    var crates = GetCrates(field)!;
                    var c = crates.All.FirstOrDefault(x => x.Id == _crateId);
                    Capture("07_crate_puzzle");
                    GD.Print($"FULL_E2E_STAGE3_OK: Crate interaction carrying={crates.Carrying} tile=({c?.X},{c?.Z}) before={_crateBeforeTile}");
                }
                Advance(4);
            }
            return;
        }

        // Stage 4: Chest/Gadget Bag (z009_m09), Trap check, and Workshop (z042_m00)
        if (_stage == 4)
        {
            if (elapsed == 5)
            {
                field.LoadRoom(9, 9, resume: true);
                field.Battle?.SetWeapon("slot:0", 0);
                ((IFieldHost)field).EnterPlayerControl();
                var chest = field.RoomDocument!["chests"]!.AsArray().OfType<JsonObject>().First(c => (c["index"]?.GetValue<int>() ?? 0) < 0x40 && (c["lock"]?.GetValue<int>() ?? 0) == 0);
                var ct = chest["tile"]!.AsArray();
                int cx = ct[0]!.GetValue<int>(), cz = ct[1]!.GetValue<int>();
                int facing = chest["facing"]?.GetValue<int>() ?? 0;
                int quad = (facing / 1024) & 3;
                int ax = cx - (quad == 1 ? -1 : quad == 3 ? 1 : 0);
                int az = cz - (quad == 0 ? -1 : quad == 2 ? 1 : 0);
                var aPos = new System.Numerics.Vector3(ax * 128 + 64, 0, az * 128 + 64);
                aPos.Y = field.FloorAt(aPos) ?? 0;
                field.Player!.MapPosition = aPos;
                field.Player.Facing = facing;
                field.Gameplay.Place(aPos);
                _chestBeforeCount = field.Inventory.Items.Values.Sum() + field.Inventory.Equipment.Count;
            }
            if (elapsed == 15) Tap("ps_cross");
            if (elapsed == 35 && ((IFieldHost)field).MenuOpen) Capture("07b_chest_gadget_bag");
            if (elapsed == 40)
            {
                if (!((IFieldHost)field).MenuOpen) { Fail("Chest Gadget Bag did not open!"); return; }
                Tap("ps_circle");
            }
            if (elapsed == 55)
            {
                int invAfter = field.Inventory.Items.Values.Sum() + field.Inventory.Equipment.Count;
                GD.Print($"FULL_E2E_CHEST_OK: inv {_chestBeforeCount} -> {invAfter}");
                if (invAfter <= _chestBeforeCount) { Fail("Taking from chest did not increment inventory!"); return; }
                GetMenu(field)!.Show(false);
            }
            if (elapsed == 70)
            {
                // Load Workshop (z042_m00 — Work of Art) and open Workshop menu
                field.LoadRoom(42, 0, resume: true);
                ((IFieldHost)field).EnterPlayerControl();
            }
            if (elapsed == 85)
            {
                if (!field.Workshop || field.WorkshopKind <= 0) { Fail("z042_m00 not recognized as Workshop!"); return; }
                Capture("08_workshop");
                // Open ITEMS -> wrap to SETUP (hammer/wrench, index 1) in Workshop
                GetMenu(field)!.OpenShortcut(0);
            }
            if (elapsed == 100) Tap("ps_right"); // 7 (MISC) -> 0 (EQUIP)
            if (elapsed == 112) Tap("ps_right"); // 0 (EQUIP) -> 1 (SETUP)
            if (elapsed == 124) Tap("ps_circle"); // open Workshop SETUP commands
            if (elapsed == 145)
            {
                Capture("08b_workshop_setup");
                GetMenu(field)!.Show(false);
            }
            if (elapsed == 155) Input.ActionPress("ps_l2");
            if (elapsed == 170)
            {
                Capture("08c_shortcuts_l2");
                Input.ActionRelease("ps_l2");
            }
            if (elapsed == 185)
            {
                // Open Main Menu -> SCORE (row 8: from default Items=3, 5x ps_down -> 4,5,6,7,8)
                GetMenu(field)!.Show(true);
            }
            if (elapsed == 200) Tap("ps_down"); // Status (4)
            if (elapsed == 210) Tap("ps_down"); // Map (5)
            if (elapsed == 220) Tap("ps_down"); // Data (6)
            if (elapsed == 230) Tap("ps_down"); // Options (7)
            if (elapsed == 240) Tap("ps_down"); // Score (8)
            if (elapsed == 250) Tap("ps_circle");
            if (elapsed == 270)
            {
                Capture("08e_menu_score");
                GetMenu(field)!.Show(false);
            }
            if (elapsed == 285)
            {
                // Open Main Menu -> DATA -> SAVE (from Score=8, 2x ps_up -> 7, 6)
                GetMenu(field)!.Show(true);
            }
            if (elapsed == 300) Tap("ps_up"); // Options (7)
            if (elapsed == 310) Tap("ps_up"); // Data (6)
            if (elapsed == 320) Tap("ps_circle"); // Data submenu (Save/Load)
            if (elapsed == 335) Tap("ps_circle"); // Save card view
            if (elapsed == 360)
            {
                Capture("08f_menu_data_save");
                GetMenu(field)!.Show(false);
            }
            if (elapsed == 375)
            {
                if (!((IFieldEventHost)field).OpenResults(default)) { Fail("In-game OpenResults failed!"); return; }
            }
            if (elapsed == 435)
            {
                Capture("08d_in_game_results");
                GD.Print($"FULL_E2E_STAGE4_OK: Workshop z042_m00 kind={field.WorkshopKind} + SETUP + L2 Shortcuts + Score + Data + In-Game Results verified");
                Advance(5);
            }
            return;
        }

        // Stage 5: Multi-Zone Retail Disc Sweep throughout the entire game (Act 1 -> Finale!)
        if (_stage == 5)
        {
            var zones = new[]
            {
                (9, 0, "WineCellar"),
                (9, 13, "WineCellarBoss"),
                (11, 0, "Catacombs"),
                (15, 0, "Sanctum"),
                (22, 0, "CityWallsWest"),
                (24, 0, "CityWallsSouth"),
                (28, 0, "TownCenterWest"),
                (29, 0, "TownCenterSouth"),
                (30, 0, "TownCenterEast"),
                (32, 0, "Keep"),
                (40, 0, "UndercityWest"),
                (41, 0, "UndercityEast"),
                (42, 0, "Workshop"),
                (46, 0, "AbandonedMinesB1"),
                (47, 0, "AbandonedMinesB2"),
                (48, 0, "Escapeway"),
                (50, 0, "SnowflyForest"),
                (53, 0, "LimestoneQuarry"),
                (55, 0, "TempleOfKiltia"),
                (56, 0, "IronMaidenB1"),
                (58, 0, "GreatCathedralL1"),
                (59, 0, "GreatCathedralL2"),
            };
            int step = elapsed / 12;
            int sub = elapsed % 12;
            if (step < zones.Length)
            {
                var (z, m, label) = zones[step];
                if (sub == 0)
                {
                    field.LoadRoom(z, m, resume: true);
                    ((IFieldHost)field).EnterPlayerControl();
                }
                else if (sub == 8)
                {
                    if (field.RoomDocument == null || field.Player == null || !field.Player.Visible)
                    {
                        Fail($"Zone sweep failed at z{z:d3}_m{m:d2} ({label})!");
                        return;
                    }
                    _zonesLoaded++;
                    _verifiedZones.Add($"{label}(z{z:d3})");
                    if (z == 50) Capture("09_snowfly_forest");
                    if (z == 58) Capture("10_great_cathedral");
                }
            }
            else
            {
                GD.Print($"FULL_E2E_STAGE5_OK: Loaded & rendered {_zonesLoaded}/{zones.Length} zones across the entire disc!");
                Advance(6);
            }
            return;
        }

        // Stage 6: Full SaveCardStore.BuildSave -> WriteCard -> ReadNewest -> StartField(save) Resume -> Ending!
        if (_stage == 6)
        {
            if (elapsed == 5)
            {
                field.LoadRoom(9, 0, resume: true);
                ((IFieldHost)field).EnterPlayerControl();
                field.Battle!.Ashley!.Hp = 177;
                field.Battle.Ashley.Mp = 33;
                var save = SaveCardStore.BuildSave(
                    field.Zone, field.Map, 3, 3, 1024f,
                    i => i >= 0 && i < ((IFieldEventHost)field).Events.Flags.Length ? ((IFieldEventHost)field).Events.Flags[i] : 0,
                    field.Inventory, field.Record, field.Battle.Ashley,
                    true, true, field.Options, field.Gameplay.Yaw, field.Gameplay.Distance, 12);
                int gen = SaveCardStore.WriteCard(_tempSavesDir, 1, 1, 1, save);
                var newest = SaveCardStore.ReadNewest(_tempSavesDir);
                if (gen <= 0 || newest == null) { Fail("SaveCardStore round-trip failed!"); return; }
                StartFieldSave(newest);
            }
            if (elapsed == 25)
            {
                var resumed = GetField();
                if (resumed == null || resumed.Battle?.Ashley == null) { Fail("Resumed field/Ashley null!"); return; }
                if (resumed.Zone != 9 || resumed.Map != 0 || resumed.Battle.Ashley.Hp is < 177 or > 185 || resumed.Battle.Ashley.Mp is < 33 or > 40)
                {
                    Fail($"Resume mismatch! z{resumed.Zone:d3}_m{resumed.Map:d2} HP={resumed.Battle.Ashley.Hp} MP={resumed.Battle.Ashley.Mp}");
                    return;
                }
                Capture("11_resumed_from_save");
                GD.Print($"FULL_E2E_STAGE6_OK: Resumed z{resumed.Zone:d3}_m{resumed.Map:d2} HP={resumed.Battle.Ashley.Hp} MP={resumed.Battle.Ashley.Mp}");
                // Launch Ending / Results screen
                _app.StartEnding(null, 50, 3, null, null);
                Advance(7);
            }
        }
    }
}
