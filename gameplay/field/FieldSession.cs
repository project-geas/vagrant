// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json.Nodes;
using Wol.Engine.Flow;
using Wol.Games.Vagrant.Battle;
using Wol.Games.Vagrant.Runtime;

namespace Wol.Games.Vagrant.Field;

/// <summary>
/// Engine-agnostic host port for <see cref="FieldSession"/> (parallel to <see cref="Title.ITitleHost"/>):
/// owns scene/actor/UI/audio presentation while <see cref="FieldSession"/> drives the 30 Hz field control loop
/// (door transitions, event-to-control handoff, menu/shortcut/free-look/interact routing, battle + game-over
/// transitions, player pace/locomotion, gameplay camera, conditions, traps, doors, and pit falls).
/// </summary>
public interface IFieldHost
{
    bool Controlled { get; set; }
    bool Settled { get; }
    bool HasPlayer { get; }
    bool HasControl { get; }
    bool PlayerBusy { get; }
    bool CarryingCrate { get; }
    bool DoorActive { get; }
    bool LidWaiting { get; }
    bool MenuOpen { get; }
    bool EventChainPending { get; }
    bool GameplayCameraInEvent { get; }
    bool BattleBusy { get; }
    bool BattleDrawn { get; }
    bool BattleGameOver { get; }
    bool HasGameOverEvent { get; }
    bool HasBattle { get; }
    BattleFighter? Ashley { get; }
    Vector3 PlayerPosition { get; }
    bool OddFrame { get; }
    (int X, int Z) LastTile { get; set; }
    int SavePoint { set; }

    void StepDoor();
    void OpenGameOverLoad();
    void EnterPlayerControl();
    bool StepMenu(Func<string, bool> pressed);
    void FreezeActors(bool frozen);
    void OpenMenu();
    void StepGameplayCameraInEvent();
    void StepMessage();
    void StepAfterLid();
    void OfferDrops();
    void CheckReclaim();
    bool StepShortcuts();
    void SetLookAround(bool on);
    Vector2 ReadStick();
    bool ReadWalkHeld();
    int ReadCameraTurn();
    void HaltPlayer();
    void Interact();
    void StepBattle(Func<string, bool> pressed);
    void StartGameOverEvent();
    void ShowGameOverNotice();
    void StepPlayerLocomotion(float pace, Vector2 stick, bool walk, bool jump);
    void StepGameplayCamera(int turn, bool zoomPressed);
    void StepTimer();
    void CheckConditions(int kind);
    int PlatformLevelUnderPlayer();
    long TileAttributes(int x, int z, int level);
    void StepOnTrap((int X, int Z) tile);
    void EnterDoor((int X, int Z) tile, int level);
    bool HasFloorSupportUnderPlayer();
    void FallInPit();
}

/// <summary>
/// Portable 30 Hz field gameplay controller (parallel to <see cref="Title.TitleFlow"/>):
/// owns accumulated pad presses, zoom edge, free-look yaw/pitch, game-over event flags, and the
/// authoritative field control tick over <see cref="IFieldHost"/>.
/// </summary>
public sealed class FieldSession
{
    public HashSet<string> Presses { get; } = new(StringComparer.Ordinal);
    public bool ZoomPressed { get; set; }
    public bool LookAround { get; set; }
    public float LookYaw { get; set; }
    public float LookPitch { get; set; }
    public bool GameOverShown { get; set; }
    public bool GameOverEvent { get; set; }

    public void ResetRoom()
    {
        LookAround = false;
        Presses.Clear();
    }

    public static float PaceFor(BattleFighter? fighter) =>
        fighter == null ? 1f : (fighter.Status & 0x8010) != 0 ? 0.5f : fighter.Has(BattleStatus.Quicken) ? 1.25f : 1f;

    /// <summary>Unlocks a door or chest lock using a key or sigil in <paramref name="inventory"/> or already used.</summary>
    public static bool TryUnlock(
        int lockType,
        int key,
        bool door,
        FieldInventory inventory,
        Func<int, int> flagValue,
        Action<int, int> setFlag,
        Func<int, string> itemName,
        Func<int, string[], string> retailMessage,
        out string message)
    {
        bool sigil = key >= 466;
        if (lockType == 0) { message = ""; return true; }
        if (lockType == 2) { message = retailMessage(door ? 5 : 1, Array.Empty<string>()); return false; }
        if (key > 0 && inventory.Items.GetValueOrDefault(key) > 0)
        {
            setFlag(0x1B6 + key, sigil ? 2 : 1);
            if (sigil && --inventory.Items[key] == 0) inventory.Items.Remove(key);
            message = retailMessage(door ? sigil ? 9 : 7 : 4, new[] { itemName(key) });
            return true;
        }
        if (key > 0 && flagValue(0x1B6 + key) != 0) { message = ""; return true; }
        message = key > 0 ? retailMessage(door ? sigil ? 8 : 6 : 2, new[] { itemName(key) }) : retailMessage(door ? 10 : 3, Array.Empty<string>());
        return false;
    }

    public static string RetailMessage(Runtime.FieldContent content, int index, params string[] strings) =>
        content.Data("battle_text")?["messages"] is System.Text.Json.Nodes.JsonArray messages && index >= 0 && index < messages.Count
            ? RetailText.Fill(messages[index] as System.Text.Json.Nodes.JsonObject, strings)
            : "";

    public static (string Text, int Header, int Frames, bool Centred)? Announcement(Runtime.FieldContent content, int kind, string name)
    {
        if (content.Data("battle_text")?["announcements"] is not System.Text.Json.Nodes.JsonArray lines) return null;
        int index = kind - 23;
        if (index < 0 || index >= lines.Count) return null;
        var entry = lines[index] as System.Text.Json.Nodes.JsonObject;
        string text = RetailText.Fill(entry, new[] { name });
        bool centred = RetailText.IsCentred(entry);
        return kind == 30 ? (text, 3, 120, centred) : (text, 0, 87, centred);
    }

    public const float ShortcutDim = 0.5f;
    private static readonly string[] ShortcutButtons = { "ps_up", "ps_left", "ps_right", "ps_down", "ps_triangle", "ps_square", "ps_circle", "ps_cross" };
    private int _shortcutFrames = -1;
    public bool ShortcutOpen => _shortcutFrames >= 0;

    /// <summary>Advances the L2 shortcut menu for one frame; returns true while open.</summary>
    public bool StepShortcuts(
        bool canOpen,
        Func<int, string> shortcutName,
        Func<int, bool> shortcutUsable,
        Action haltPlayer,
        Action<bool> freezeActors,
        Action<float> dimField,
        Action<string[]?, bool[], int> showShortcuts,
        Action<int> menuSound,
        Action<int> openShortcut)
    {
        if (!canOpen)
        {
            if (_shortcutFrames < 0) return false;
            _shortcutFrames = -1;
            dimField(0);
            showShortcuts(null, Array.Empty<bool>(), 0);
            freezeActors(false);
            return false;
        }
        if (_shortcutFrames < 0) { haltPlayer(); freezeActors(true); }
        _shortcutFrames++;
        var names = new string[8];
        var usable = new bool[8];
        for (int i = 0; i < 8; i++) { names[i] = shortcutName(i); usable[i] = shortcutUsable(i); }
        dimField(ShortcutDim);
        showShortcuts(names, usable, _shortcutFrames / 2);
        for (int i = 0; i < 8; i++)
        {
            if (!Presses.Contains(ShortcutButtons[i]) || names[i].Length == 0) continue;
            if (!usable[i]) { menuSound(FieldMenuController.MenuInvalid); break; }
            _shortcutFrames = -1;
            dimField(0);
            showShortcuts(null, Array.Empty<bool>(), 0);
            menuSound(FieldMenuController.MenuSelect);
            openShortcut(i);
            break;
        }
        return true;
    }

    /// <summary>Runs one 30 Hz field control tick over <paramref name="host"/>.</summary>
    public void StepControl(IFieldHost host)
    {
        if (host.DoorActive) { host.StepDoor(); return; }
        if (!host.Controlled && host.Settled && GameOverEvent)
        {
            GameOverEvent = false;
            host.OpenGameOverLoad();
            return;
        }
        if (!host.Controlled && host.Settled && host.HasPlayer)
        {
            host.Controlled = true;
            Presses.Clear();
            host.EnterPlayerControl();
        }
        if (!host.Controlled && host.MenuOpen)
        {
            host.StepMenu(Presses.Contains);
            Presses.Clear();
            return;
        }
        if (host.GameplayCameraInEvent && !host.Controlled && host.HasPlayer)
            host.StepGameplayCameraInEvent();

        if (!host.Controlled || !host.HasPlayer || !host.HasControl)
        {
            Presses.Clear();
            host.StepMessage();
            return;
        }

        host.StepMessage();
        if (host.LidWaiting) { host.StepAfterLid(); Presses.Clear(); return; }

        host.OfferDrops();
        if (!host.MenuOpen)
        {
            host.CheckReclaim();
            if (host.MenuOpen) host.FreezeActors(true);
        }
        if (host.MenuOpen)
        {
            if (!host.StepMenu(Presses.Contains) || !host.MenuOpen) host.FreezeActors(false);
            Presses.Clear();
            return;
        }
        if (host.StepShortcuts()) { Presses.Clear(); return; }

        if (Presses.Contains("ps_triangle") && host.HasBattle && !host.BattleBusy && !host.PlayerBusy)
        {
            Presses.Clear();
            host.HaltPlayer();
            host.FreezeActors(true);
            host.OpenMenu();
            return;
        }

        if (LookAround)
        {
            if (Presses.Contains("ps_start") || Presses.Contains("ps_cross") || Presses.Contains("ps_triangle"))
            {
                LookAround = false;
                host.SetLookAround(false);
            }
            else
            {
                var look = host.ReadStick();
                LookYaw = ((LookYaw - look.X * 32f) % 4096f + 4096f) % 4096f;
                LookPitch = Math.Clamp(LookPitch - look.Y * 24f, -0x300, 0x300);
            }
            Presses.Clear();
            return;
        }
        if (Presses.Contains("ps_start") && host.HasBattle && !host.BattleDrawn && !host.BattleBusy && !host.PlayerBusy && !host.CarryingCrate)
        {
            Presses.Clear();
            host.HaltPlayer();
            LookAround = true;
            host.SetLookAround(true);
            return;
        }

        if (Presses.Contains("ps_cross") && host.HasBattle && !host.BattleDrawn && !host.BattleBusy && !host.PlayerBusy)
        {
            Presses.Remove("ps_cross");
            host.Interact();
            if (!host.Controlled || host.EventChainPending) { Presses.Clear(); return; }
        }

        if (host.HasBattle)
        {
            host.StepBattle(button => !host.PlayerBusy && Presses.Contains(button));
            if (host.BattleGameOver && !GameOverShown)
            {
                GameOverShown = true;
                if (host.HasGameOverEvent) { GameOverEvent = true; host.StartGameOverEvent(); }
                else host.ShowGameOverNotice();
            }
        }

        bool jumpPressed = Presses.Contains("ps_square") && !host.BattleBusy;
        Presses.Clear();

        if (!host.BattleBusy && !host.BattleGameOver)
        {
            var fighter = host.Ashley;
            var stick = fighter?.Has(BattleStatus.Paralysis) == true ? Vector2.Zero : host.ReadStick();
            host.StepPlayerLocomotion(PaceFor(fighter), stick, host.ReadWalkHeld() || host.CarryingCrate, jumpPressed && !host.CarryingCrate);
        }

        host.StepGameplayCamera(host.ReadCameraTurn(), ZoomPressed);
        ZoomPressed = false;
        if (host.OddFrame) host.StepTimer();
        host.CheckConditions(0x20);

        var pos = host.PlayerPosition;
        var tile = ((int)MathF.Floor(pos.X / 128f), (int)MathF.Floor(pos.Z / 128f));
        int platformLevel = host.PlatformLevelUnderPlayer();
        long attributes = host.TileAttributes(tile.Item1, tile.Item2, platformLevel >= 2 ? platformLevel : 0);
        if ((attributes & 1L << 13) != 0) host.CheckConditions(0x02);
        if ((tile != host.LastTile || platformLevel >= 2) && host.Controlled)
        {
            host.LastTile = tile;
            host.SavePoint = 0;
            if (host.Controlled && (attributes & 1L << 16) != 0) host.StepOnTrap(tile);
            if (host.Controlled && (attributes & 1L << 14) != 0) host.EnterDoor(tile, platformLevel >= 2 ? platformLevel : 0);
        }
        if (host.Controlled && (attributes & 1L << 17) != 0 && pos.Y > 16f && !host.HasFloorSupportUnderPlayer())
            host.FallInPit();
    }

    /// <summary>Finds the first door in a room's JSON matching <paramref name="tile"/>, <paramref name="level"/>, and room flags.</summary>
    public static JsonObject? FindDoor(JsonObject? room, (int X, int Z) tile, int level, int[] flags)
    {
        if (room?["doors"] is not JsonArray doors) return null;
        foreach (var node in doors)
        {
            if (node is not JsonObject door) continue;
            int doorLevel = door["level"]?.GetValue<int>() ?? 0;
            if (level >= 2 ? doorLevel != level : doorLevel >= 2) continue;
            var at = door["tile"] as JsonArray;
            if (level < 2 && ((at?[0]?.GetValue<int>() ?? -1) != tile.X || (at?[1]?.GetValue<int>() ?? -1) != tile.Z)) continue;
            int flagIndex = door["flag"]?.GetValue<int>() ?? 0;
            int flagMin = door["flag_value"]?.GetValue<int>() ?? 0;
            if (flagIndex >= 0 && flagIndex < flags.Length && flags[flagIndex] < flagMin) continue;
            return door;
        }
        return null;
    }

    /// <summary>Builds a synthetic door record for a Teleport circle destination.</summary>
    public static JsonObject TeleportDoor(FieldContent content, int destination, float facing)
    {
        var record = (content.Data("magic_menu")?["teleport_destinations"] as JsonArray)?[destination] as JsonObject;
        int roomIndex = record?["room"]?.GetValue<int>() ?? 0;
        var room = (content.Data("memory_card")?["rooms"] as JsonArray)?[roomIndex] as JsonArray;
        var tile = record?["tile"] as JsonArray;
        return new JsonObject
        {
            ["zone"] = room?[0]?.GetValue<int>() ?? 0,
            ["map"] = room?[1]?.GetValue<int>() ?? 0,
            ["destination"] = new JsonArray(tile?[0]?.GetValue<int>() ?? 0, tile?[1]?.GetValue<int>() ?? 0),
            ["facing"] = facing,
            ["half"] = false,
            ["walk_in"] = false,
        };
    }

    /// <summary>Decodes a door's arrival coordinates, destination room, and area-map entry marker.</summary>
    public static (int Zone, int Map, int DestX, int DestZ, float Facing, int DestLevel, bool Half, bool WalkIn, int EnteredMarker)
        ResolveDoor(JsonObject door, int currentZone, JsonObject? areaRoom)
    {
        int zone = door["zone"]?.GetValue<int>() ?? 0;
        int map = door["map"]?.GetValue<int>() ?? 0;
        var dest = door["destination"] as JsonArray;
        int dx = dest?[0]?.GetValue<int>() ?? 0;
        int dz = dest?[1]?.GetValue<int>() ?? 0;
        float facing = door["facing"]?.GetValue<float>() ?? 0;
        int destLevel = door["destination_level"]?.GetValue<int>() ?? 0;
        bool half = door["half"]?.GetValue<bool>() ?? false;
        bool walkIn = door["walk_in"]?.GetValue<bool>() ?? false;
        int entered = -1;
        int marker = door["marker"]?.GetValue<int>() ?? -1;
        if (areaRoom?["markers"] is JsonArray markers && marker >= 0 && marker < markers.Count && markers[marker] is JsonArray m && m.Count > 1)
            entered = m[1]?.GetValue<int>() ?? -1;
        return (zone == 0 ? currentZone : zone, map, dx, dz, facing, destLevel, half, walkIn, entered);
    }

    private static readonly string[] ChoiceConfirmButtons = { "ps_circle", "ps_cross", "ps_triangle", "ps_square", "ps_l1", "ps_r1", "ps_l2", "ps_r2" };
    private (PresentationReceipt Id, List<int> Boxes, int Cursor)? _choice;

    public bool ChoiceActive => _choice != null;
    public void ClearChoice() => _choice = null;

    public List<int>? CancelChoice(PresentationReceipt receipt)
    {
        if (_choice is not { } c || c.Id != receipt) return null;
        _choice = null;
        return c.Boxes;
    }

    public bool BeginChoice(PresentationReceipt id, int mask, int initialIndex, Func<int, bool> hasBox, Func<int, int> boxY, Action<List<int>, int> showChoice)
    {
        var boxes = new List<int>();
        for (int box = 0; box < 8; box++) if (((mask >> box) & 1) != 0 && hasBox(box)) boxes.Add(box);
        if (boxes.Count == 0) return false;
        boxes.Sort((a, b) => boxY(a).CompareTo(boxY(b)));
        int cursor = initialIndex >= 0 && initialIndex < boxes.Count ? initialIndex : 0;
        _choice = (id, boxes, cursor);
        showChoice(boxes, cursor);
        return true;
    }

    public (PresentationReceipt Id, List<int> Boxes, int Cursor)? StepChoice(Func<string, bool> justPressed, Action<List<int>, int> showChoice)
    {
        if (_choice is not var (id, boxes, cursor)) return null;
        if (justPressed("ps_up")) cursor = (cursor + boxes.Count - 1) % boxes.Count;
        if (justPressed("ps_down")) cursor = (cursor + 1) % boxes.Count;
        _choice = (id, boxes, cursor);
        showChoice(boxes, cursor);
        foreach (string button in ChoiceConfirmButtons)
            if (justPressed(button)) { _choice = null; return (id, boxes, cursor); }
        return null;
    }

    /// <summary>Evaluates a room actor's retail spawn-condition tests (BATTLE.PRG 0x8008911c).</summary>
    public static bool ShouldSpawnRoomActor(int sceneTest, int flagTest, int flagValue, int statTest, int statValue, int[] flags)
    {
        int Flag(int index) => flags[index];
        bool absent = sceneTest switch { 1 => Flag(1) != 0, 2 => Flag(1) != 1, 3 => Flag(2) != 1, _ => false }
            || flagTest switch { 1 => Flag(0x82) != flagValue, 2 => Flag(0x82) > flagValue, 3 => Flag(0x82) < flagValue, _ => false }
            || statTest switch { 3 => Flag(statValue & 0x3FF) != statValue >> 10, 4 => Flag(statValue & 0x3FF) > statValue >> 10, 5 => Flag(statValue & 0x3FF) < statValue >> 10, _ => false };
        return !absent;
    }

    /// <summary>Allocates a room-actor slot (2..9 when requested is 0, respecting reserved slots).</summary>
    public static int AllocateRoomActorSlot(int requestedSlot, HashSet<int> reserved, Func<string, bool> hasActor)
    {
        int slot = requestedSlot;
        if (slot == 0) for (slot = 2; slot < 10 && (hasActor("slot:" + slot) || reserved.Contains(slot)); slot++) { }
        return slot;
    }

    /// <summary>Selects the nearest interactable actor within 160 across, 128 vertically, and a forward half-turn.</summary>
    public static T? FindInteractableActor<T>(
        T ashley, Vector3 ashleyPos, float ashleyFacing, IEnumerable<T> actors,
        Func<T, int> flagsOf, Func<T, Vector3> posOf, Func<Vector3, float> facingToward) where T : class
    {
        T? nearest = null;
        float closest = 160f * 160f;
        foreach (var actor in actors)
        {
            if (ReferenceEquals(actor, ashley) || (flagsOf(actor) & 1) == 0) continue;
            var pos = posOf(actor);
            if (MathF.Abs(pos.Y - ashleyPos.Y) > 128f) continue;
            float dx = pos.X - ashleyPos.X, dz = pos.Z - ashleyPos.Z;
            float distance = dx * dx + dz * dz;
            if (distance > closest) continue;
            float diff = ((facingToward(pos) - ashleyFacing + 2048f) % 4096f + 4096f) % 4096f - 2048f;
            if (MathF.Abs(diff) > 1024f) continue;
            nearest = actor;
            closest = distance;
        }
        return nearest;
    }

    /// <summary>Second tile of a multi-tile door lock (kinds 4..7 span N/E/S/W), or the primary tile itself.</summary>
    public static (int X, int Z) LockSecondTile(int tx, int tz, int kind) =>
        kind switch { 4 => (tx, tz - 1), 5 => (tx + 1, tz), 6 => (tx, tz + 1), 7 => (tx - 1, tz), _ => (tx, tz) };

    /// <summary>
    /// Evaluates non-combat field spells (Eureka = 33, Fixate = 36, Unlock = 39).
    /// Returns <see langword="null"/> when the spell should proceed to normal battle casting; otherwise returns
    /// empty string on success or an error message.
    /// </summary>
    public static string? TryFieldSpell(
        FieldContent content,
        int spell,
        Battle.BattleFighter? caster,
        Func<int, string> retailMessage,
        Action<int> castEureka,
        Func<IReadOnlyList<Vector3>> platformPoints,
        Action<int, Vector3> castFixateAt,
        Func<int, string> unseal,
        Action? confirmed)
    {
        var action = (content.Data("spells")?["actions"] as JsonObject)?[spell.ToString()] as JsonObject;
        var effects = action?["effects"] as JsonArray;
        int firstEffect = effects is { Count: > 0 } && effects[0] is JsonObject e0 ? e0["effect"]?.GetValue<int>() ?? 0 : 0;
        int cost = action?["cost"]?.GetValue<int>() ?? 0;
        int visual = action?["visual"]?.GetValue<int>() ?? 0;

        if (firstEffect == 33)
        {
            if (caster == null) return "Not now.";
            if (caster.Mp < cost) return "Not enough MP.";
            caster.Mp -= cost;
            castEureka(visual);
            confirmed?.Invoke();
            return "";
        }
        if (firstEffect == 36)
        {
            if (caster == null) return "Not now.";
            if (caster.Mp < cost) return "Not enough MP.";
            if (caster.Has(Battle.BattleStatus.Silence)) return "Ashley is silenced.";
            var platforms = platformPoints();
            if (platforms.Count == 0) return retailMessage(0);
            caster.Mp -= cost;
            foreach (var point in platforms) castFixateAt(visual, point);
            confirmed?.Invoke();
            return "";
        }
        if (firstEffect == 39)
        {
            string note = unseal(cost);
            if (note.Length == 0) confirmed?.Invoke();
            return note;
        }
        return null;
    }

    /// <summary>Loads room camera bounds and music-slot bindings from the room JSON document.</summary>
    public static void LoadRoomMetadata(JsonObject? room, GameplayCamera camera, EventInterpreter events)
    {
        if (room?["camera_bounds"] is JsonArray bounds && bounds.Count == 4)
            camera.Bounds = new CameraBounds(
                bounds[0]?.GetValue<float>() ?? 0f,
                bounds[1]?.GetValue<float>() ?? 0f,
                bounds[2]?.GetValue<float>() ?? 0f,
                bounds[3]?.GetValue<float>() ?? 0f);
        else
            camera.Bounds = default;
        camera.Pitch = GameplayCamera.DefaultPitch;
        camera.Distance = camera.TargetDistance;
        if (room?["music"] is JsonObject music)
            foreach (var (slot, asset) in music)
                if (int.TryParse(slot, System.Globalization.CultureInfo.InvariantCulture, out int slotId) && asset?.GetValue<string>() is { } assetName)
                    events.SetMusicSlot(slotId, assetName);
    }

    /// <summary>A remembered room enemy's HP, MP, limb HP, position, facing, death state, and standing.</summary>
    public sealed record RememberedEnemy(int Hp, int Mp, int[] Limbs, Vector3 Position, float Facing, bool Dead, int Standing);

    /// <summary>
    /// The 4-room enemy cache (BATTLE.PRG's zone enemy cache: four rooms of eight characters, oldest evicted first).
    /// </summary>
    private readonly List<(int Zone, int Map, Dictionary<int, RememberedEnemy> States)> _enemyMemory = new();

    public Dictionary<int, RememberedEnemy> EnterRoomEnemyMemory(int zone, int map)
    {
        int memory = _enemyMemory.FindIndex(room => room.Zone == zone && room.Map == map);
        var remembered = memory >= 0 ? _enemyMemory[memory].States : new Dictionary<int, RememberedEnemy>();
        if (memory >= 0) _enemyMemory.RemoveAt(memory);
        _enemyMemory.Add((zone, map, remembered));
        if (_enemyMemory.Count > 4) _enemyMemory.RemoveAt(0);
        return remembered;
    }

    public Dictionary<int, RememberedEnemy>? FindRoomEnemyMemory(int zone, int map)
    {
        int at = _enemyMemory.FindIndex(room => room.Zone == zone && room.Map == map);
        return at >= 0 ? _enemyMemory[at].States : null;
    }

    public void ForgetRoomEnemyMemory(int zone, int map) =>
        _enemyMemory.RemoveAll(room => room.Zone == zone && room.Map == map);

    private static readonly (uint Bit, int Name, int Choices)[] FieldGameOptions = { (0x40, 4, 30), (0x80, 6, 34) };

    /// <summary>Builds the in-field OPTIONS menu toggle descriptors (WEAPON STATUS, ARMOR STATUS) from retail strings.</summary>
    public static List<(string Name, string Description, string OnLabel, string OnDesc, string OffLabel, string OffDesc, bool Value, Action<bool> OnChanged)>?
        BuildOptionsMenuToggles(FieldContent content, Func<uint> getOptions, Action<uint> setOptions)
    {
        if (content.Data("options_menu")?["strings"] is not JsonArray strings) return null;
        string Entry(int index) => index >= 0 && index < strings.Count ? RetailText.Fill(strings[index] as JsonObject) : "";
        var toggles = new List<(string, string, string, string, string, string, bool, Action<bool>)>(FieldGameOptions.Length);
        foreach (var (bit, name, choices) in FieldGameOptions)
        {
            uint b = bit;
            toggles.Add((
                Entry(name), Entry(name + 1),
                Entry(choices), Entry(choices + 1),
                Entry(choices + 2), Entry(choices + 3),
                (getOptions() & b) != 0,
                on => setOptions(on ? getOptions() | b : getOptions() & ~b)));
        }
        return toggles;
    }

    /// <summary>Finds the area-map room JSON record for (<paramref name="zone"/>, <paramref name="map"/>), or null.</summary>
    public static JsonObject? FindAreaRoom(FieldContent content, JsonObject? currentRoom, int currentZone, int currentMap, int zone, int map)
    {
        int scene = zone == currentZone && map == currentMap ? currentRoom?["scene"]?.GetValue<int>() ?? -1 : -1;
        for (int area = scene > 0 ? scene : 1; area < (scene > 0 ? scene + 1 : 32); area++)
        {
            if (content.Data($"area_{area:d2}")?["rooms"] is not JsonArray rooms) continue;
            foreach (var node in rooms)
                if (node is JsonObject room && (room["zone"]?.GetValue<int>() ?? -1) == zone && (room["map"]?.GetValue<int>() ?? -1) == map)
                    return room;
        }
        return null;
    }

    /// <summary>Whether the current room is a workshop (by room metadata or area-map marker bit 8).</summary>
    public static bool IsWorkshopRoom(FieldContent content, JsonObject? roomDocument, int zone, int map)
    {
        if (roomDocument?["workshop"] != null) return (roomDocument["workshop"]?.GetValue<int>() ?? 0) > 0;
        if (FindAreaRoom(content, roomDocument, zone, map, zone, map)?["markers"] is not JsonArray markers) return false;
        foreach (var node in markers)
            if (node is JsonArray m && m.Count > 2 && ((m[2]?.GetValue<int>() ?? 0) & 8) != 0) return true;
        return false;
    }
}
