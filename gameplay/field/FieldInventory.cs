// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Wol.Games.Vagrant.Battle;
using Wol.Games.Vagrant.Installation;

namespace Wol.Games.Vagrant.Field;

/// <summary>An assembled weapon (or shield holder for gem operations) referencing its live portable records.</summary>
public sealed class WeaponAssembly
{
    public JsonObject Blade { get; }
    public JsonObject Grip { get; }
    public string Name { get; set; }
    public JsonObject Entry { get; }
    public bool IsShield { get; }

    public WeaponAssembly(JsonObject blade, JsonObject grip, string name, JsonObject entry, bool isShield = false)
    {
        Blade = blade;
        Grip = grip;
        Name = name;
        Entry = entry;
        IsShield = isShield;
    }

    public static WeaponAssembly ForShield(JsonObject entry, string name) =>
        new(new JsonObject(), new JsonObject(), name, entry, isShield: true);
}

/// <summary>A loose equipment entry or a blade drawn from an assembled weapon for workshop combining.</summary>
public sealed record CombinePart(JsonObject Entry, WeaponAssembly? Assembly = null)
{
    public string Kind => Assembly != null ? "blade" : Entry["kind"]?.GetValue<string>() ?? "";
    public JsonObject Record => Assembly != null ? Assembly.Blade : Entry["record"] as JsonObject ?? new JsonObject();
}

/// <summary>
/// Portable player inventory, equipment, container storage, workshop operations, bag/chest helpers,
/// spells, arts, abilities, button bindings, visited rooms, permanent stat gains, and teleport/results-music rules
/// owned by <c>Vagrant.Gameplay</c> with zero Godot references.
/// </summary>
public sealed class FieldInventory
{
    public Dictionary<int, int> Items { get; } = new();
    public Dictionary<int, int> StoredItems { get; } = new();
    public List<JsonObject> Equipment { get; } = new();
    public List<JsonObject> Stored { get; } = new();
    public WeaponAssembly? EquippedWeapon { get; set; }
    public Dictionary<int, JsonObject> EquippedArmour { get; } = new();
    public bool Unarmed { get; set; }
    public List<int> Abilities { get; } = new();
    public int[] ChainButtons { get; } = new int[3];
    public int[] DefenseButtons { get; } = new int[3];
    public HashSet<(int Zone, int Map)> Visited { get; } = new();
    public List<int> Spells { get; } = new();
    public HashSet<int> Mastered { get; } = new();
    public List<int> Arts { get; } = new();
    public int[] Gains { get; } = new int[5];

    private static int Int(JsonObject? obj, string key, int fallback = 0) => obj?[key]?.GetValue<int>() ?? fallback;
    private static string Str(JsonObject? obj, string key, string fallback = "") => obj?[key]?.GetValue<string>() ?? fallback;
    private static bool Bool(JsonObject? obj, string key, bool fallback = false) => obj?[key]?.GetValue<bool>() ?? fallback;
    private static JsonObject Obj(JsonObject? obj, string key) => obj?[key] as JsonObject ?? new JsonObject();
    private static JsonArray Arr(JsonObject? obj, string key) => obj?[key] as JsonArray ?? new JsonArray();

    private static int[] ToInts(JsonArray? list)
    {
        if (list == null) return Array.Empty<int>();
        var values = new int[list.Count];
        for (int i = 0; i < list.Count; i++) values[i] = list[i]?.GetValue<int>() ?? 0;
        return values;
    }

    private static JsonArray FromInts(int[] values)
    {
        var array = new JsonArray();
        foreach (int v in values) array.Add(v);
        return array;
    }

    private static JsonNode? DetachProperty(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node)) return null;
        obj.Remove(key);
        return node;
    }

    /// <summary>Loads the New Game inventory from the installed <c>inventory</c> document.</summary>
    public void LoadInitial(JsonObject inventory)
    {
        foreach (var node in Arr(inventory, "items"))
        {
            if (node is not JsonObject item) continue;
            int id = Int(item, "id");
            Items[id] = Items.GetValueOrDefault(id) + Int(item, "count");
        }
        foreach (string kind in new[] { "weapons", "blades", "grips", "armour" })
        {
            foreach (var node in Arr(inventory, kind))
            {
                if (node == null) continue;
                Equipment.Add(new JsonObject { ["kind"] = kind, ["record"] = node.DeepClone() });
            }
        }
        foreach (var entry in Equipment)
        {
            if (Str(entry, "kind") != "armour") continue;
            var record = Obj(entry, "record");
            int worn = Int(record, "limb") switch { 1 => 0, 2 => 1, 3 => 2, 4 => 3, 5 => 4, 6 => -3, 7 => -1, _ => int.MinValue };
            if (worn != int.MinValue) EquippedArmour[worn] = record;
        }
    }

    /// <summary>Ensures Ashley's default equipped weapon is bound when not unarmed.</summary>
    public void EnsureDefaultWeapon()
    {
        if (EquippedWeapon != null || Unarmed) return;
        foreach (var weapon in Weapons())
        {
            if (Bool(Obj(weapon.Entry, "record"), "equipped"))
            {
                EquippedWeapon = weapon;
                break;
            }
        }
    }

    /// <summary>How many of <paramref name="itemId"/> Ashley carries (item 0 always counts as held), capped at 255.</summary>
    public int ItemCount(int itemId)
    {
        int held = itemId == 0 ? 1 : Items.GetValueOrDefault(itemId);
        foreach (var entry in Equipment)
            if (Int(Obj(entry, "record"), "id", -1) == itemId) held++;
        return Math.Min(255, held);
    }

    /// <summary>Finds the live carried equipment record matching a saved record, or returns the saved record.</summary>
    public JsonObject FindCarried(JsonObject savedRecord)
    {
        foreach (var entry in Equipment)
        {
            var record = Obj(entry, "record");
            if (JsonNode.DeepEquals(record, savedRecord)) return record;
            if (Str(entry, "kind") == "weapon")
            {
                if (JsonNode.DeepEquals(Obj(record, "blade"), savedRecord)) return Obj(record, "blade");
                if (JsonNode.DeepEquals(Obj(record, "grip"), savedRecord)) return Obj(record, "grip");
            }
        }
        return savedRecord;
    }

    /// <summary>Whether Ashley holds this weapon: the one she took up, or else the inventory's equipped one.</summary>
    public bool Holds(WeaponAssembly weapon)
    {
        if (Unarmed) return false;
        if (EquippedWeapon is { } held) return JsonNode.DeepEquals(held.Blade, weapon.Blade);
        return Bool(Obj(weapon.Entry, "record"), "equipped");
    }

    /// <summary>Resolves which limb slot (-3 shield, -1 accessory, 0..4 body limbs, -2 unwearable) an armour record fits.</summary>
    public int ResolveArmourLimb(JsonObject record, int? arm = null)
    {
        int id = Int(record, "id");
        return id switch
        {
            >= 127 and <= 142 => -3,
            >= 143 and <= 158 => 2,
            >= 159 and <= 174 => 3,
            >= 175 and <= 190 => 4,
            >= 191 and <= 206 => arm ?? (EquippedArmour.TryGetValue(0, out var right) && !JsonNode.DeepEquals(right, record) ? 1 : 0),
            >= 207 and <= 253 => -1,
            _ => -2,
        };
    }

    /// <summary>Whether a workshop of <paramref name="workshopKind"/> works <paramref name="record"/>'s material.</summary>
    public static bool Works(JsonObject? combining, int workshopKind, JsonObject record)
    {
        if (combining == null || combining["workshop_materials"] is not JsonArray materials) return true;
        return WorkshopRules.WorkshopWorks(workshopKind, Int(record, "material"), ToInts(materials));
    }

    /// <summary>The loose gems Ashley carries.</summary>
    public List<JsonObject> Gems()
    {
        var list = new List<JsonObject>();
        foreach (var entry in Equipment) if (Str(entry, "kind") == "gem") list.Add(entry);
        return list;
    }

    /// <summary>The weapons Ashley carries, assembled: each with its blade and grip records and a name.</summary>
    public List<WeaponAssembly> Weapons()
    {
        var list = new List<WeaponAssembly>();
        var blades = new Dictionary<int, JsonObject>();
        var grips = new Dictionary<int, JsonObject>();
        foreach (var entry in Equipment)
        {
            var record = Obj(entry, "record");
            string kind = Str(entry, "kind");
            if (kind == "blades") blades[Int(record, "slot")] = record;
            if (kind == "grips") grips[Int(record, "slot")] = record;
        }
        foreach (var entry in Equipment)
        {
            var record = Obj(entry, "record");
            string kind = Str(entry, "kind");
            if (kind == "weapons" && blades.TryGetValue(Int(record, "blade"), out var blade) && grips.TryGetValue(Int(record, "grip"), out var grip))
                list.Add(new WeaponAssembly(blade, grip, Str(record, "name"), entry));
            if (kind == "weapon")
                list.Add(new WeaponAssembly(Obj(record, "blade"), Obj(record, "grip"), Str(record, "name"), entry));
        }
        return list;
    }

    /// <summary>The gems set in a weapon or shield.</summary>
    public static JsonArray GemsOf(WeaponAssembly holder) => Arr(Obj(holder.Entry, "record"), "gems");

    /// <summary>A weapon's gem slots (its grip's byte 4), or a shield's (its record's byte 12).</summary>
    public static int GemSlots(WeaponAssembly holder) => holder.IsShield
        ? Int(Obj(holder.Entry, "record"), "gem_slots")
        : Int(holder.Grip, "gem_slots");

    /// <summary>Whether <paramref name="holder"/> is currently equipped.</summary>
    public bool InUse(WeaponAssembly holder) => holder.IsShield
        ? EquippedArmour.TryGetValue(-3, out var shield) && JsonNode.DeepEquals(shield, Obj(holder.Entry, "record"))
        : Holds(holder);

    /// <summary>The blades and grips (by kind and slot) the carried weapons are assembled from.</summary>
    public HashSet<(string, int)> SetParts()
    {
        var used = new HashSet<(string, int)>();
        foreach (var entry in Equipment)
        {
            if (Str(entry, "kind") != "weapons") continue;
            var record = Obj(entry, "record");
            used.Add(("blades", Int(record, "blade")));
            used.Add(("grips", Int(record, "grip")));
        }
        return used;
    }

    /// <summary>Whether a carried entry is a blade or grip assembled into a carried weapon.</summary>
    public bool InSet(JsonObject entry) =>
        Str(entry, "kind") is "blades" or "grips" && SetParts().Contains((Str(entry, "kind"), Int(Obj(entry, "record"), "slot")));

    /// <summary>Whether a carried entry is currently worn.</summary>
    public bool IsWorn(JsonObject entry)
    {
        var record = Obj(entry, "record");
        foreach (var worn in EquippedArmour.Values)
            if (ReferenceEquals(worn, record) || ReferenceEquals(worn, entry) || JsonNode.DeepEquals(worn, record)) return true;
        return false;
    }

    /// <summary>Badge shown beside an item in MAINMENU lists: 2 EQP, 1 SET, 0 none.</summary>
    public int Badge(JsonObject entry)
    {
        string kind = Str(entry, "kind");
        var record = Obj(entry, "record");
        if (kind is "shield" or "armour" or "accessory") return IsWorn(entry) ? 2 : 0;
        if (kind is not ("blades" or "grips")) return 0;
        int slot = Int(record, "slot");
        foreach (var weapon in Equipment)
        {
            if (Str(weapon, "kind") != "weapons") continue;
            var assembled = Obj(weapon, "record");
            if (Int(assembled, kind == "blades" ? "blade" : "grip") != slot) continue;
            bool holds = !Unarmed && (EquippedWeapon is { } held
                ? JsonNode.DeepEquals(kind == "blades" ? held.Blade : held.Grip, record)
                : Bool(assembled, "equipped"));
            return holds ? 2 : 1;
        }
        return 0;
    }

    /// <summary>Loose blades or grips (or blades including assembled weapons when <paramref name="includeSet"/> is true).</summary>
    public List<CombinePart> Parts(JsonObject? blade, bool includeSet = false, bool grips = false)
    {
        var used = SetParts();
        int family = blade == null ? 0 : WorkshopRules.GripFamily(Int(Obj(blade, "record"), "category"));
        var list = new List<CombinePart>();
        foreach (var entry in Equipment)
        {
            string kind = Str(entry, "kind");
            var record = Obj(entry, "record");
            if (!includeSet && kind is "blades" or "grips" && used.Contains((kind, Int(record, "slot")))) continue;
            if (grips ? kind is "grip" or "grips" : blade == null ? kind is "blade" or "blades" : kind is "grip" or "grips" && Int(record, "category") == family)
                list.Add(new CombinePart(entry));
        }
        if (includeSet && blade == null)
        {
            foreach (var weapon in Weapons())
                if (Str(weapon.Entry, "kind") == "weapon")
                    list.Add(new CombinePart(weapon.Entry, weapon));
        }
        return list;
    }

    /// <summary>Combines two blades, shields, or pieces of armour according to MENUC's tables.</summary>
    public string Combine(
        JsonObject? table,
        int workshopKind,
        Func<string, bool> hasAsset,
        Func<int, string> itemName,
        CombinePart first,
        CombinePart second,
        out JsonObject? result,
        bool commit = true,
        Action? onUnequip = null,
        Action<int>? onTakeOff = null,
        Action<WeaponAssembly, bool>? onRefit = null)
    {
        result = null;
        if (table == null) return "Nothing can be combined in this installation.";
        var a = first.Record;
        var b = second.Record;
        if (!Works(table, workshopKind, a) || !Works(table, workshopKind, b)) return "This workshop cannot work that material.";
        if (WorkshopRules.CombineCells(
            first.Kind, Int(a, "id"), Int(a, "material"), Int(a, "category"),
            second.Kind, Int(b, "id"), Int(b, "material"), Int(b, "category")) is not var (subtable, cell, materialCell, idOffset))
            return "These cannot be combined.";
        bool blades = subtable == "blades", shields = subtable == "shields";
        var source = blades ? table : Obj(table, subtable);
        var results = Arr(source, "results");
        var materials = Arr(source, "materials");
        var kinds = Arr(source, "kinds");
        if (cell < 0 || cell >= results.Count || (results[cell]?.GetValue<int>() ?? 0) == 0)
            return blades ? "These blades cannot be combined." : "These cannot be combined.";
        int id = (results[cell]?.GetValue<int>() ?? 0) + idOffset;
        int material = materialCell >= 0 && materialCell < materials.Count ? (materials[materialCell]?.GetValue<int>() ?? Int(a, "material")) : Int(a, "material");
        var kind = kinds[Math.Clamp(blades ? id : id - 126, 0, kinds.Count - 1)] as JsonObject ?? new JsonObject();
        var bonus = Arr(table, "material_stats")[Math.Clamp(material, 0, 7)] as JsonArray ?? new JsonArray();
        var made = (JsonObject)a.DeepClone();
        made.Remove("gems");
        made["id"] = id;
        made["material"] = material;
        foreach (string key in blades ? new[] { "model", "category", "cost", "cost_kind", "damage_type", "range" } : shields ? new[] { "category", "model", "gem_slots" } : new[] { "category" })
            made[key] = kind[key]?.DeepClone();
        made["strength"] = Int(kind, "strength") + (bonus[0]?.GetValue<int>() ?? 0);
        made["intelligence"] = Int(kind, "intelligence") + (bonus[1]?.GetValue<int>() ?? 0);
        made["agility"] = Int(kind, "agility") + (bonus[2]?.GetValue<int>() ?? 0);
        int dp = (Int(a, "max_dp") + Int(b, "max_dp")) / 2;
        made["dp"] = dp;
        made["max_dp"] = dp;
        if (blades)
        {
            made["max_pp"] = (Int(a, "max_pp") + Int(b, "max_pp")) / 2;
            made["pp"] = (Int(a, "pp") + Int(b, "pp")) / 2;
        }
        bool two = Int(a, "material") != Int(b, "material");
        var weights = ToInts(Arr(table, two ? "two_materials" : "same_material"));
        made["classes"] = FromInts(WorkshopRules.MixAttributes(ToInts(Arr(a, "classes")), ToInts(Arr(b, "classes")), 6, ToInts(Arr(table, "class_positions")), weights));
        made["affinities"] = FromInts(WorkshopRules.MixAttributes(ToInts(Arr(a, "affinities")), ToInts(Arr(b, "affinities")), 7, ToInts(Arr(table, "affinity_positions")), weights));
        if (!blades) made["types"] = FromInts(WorkshopRules.MixTypes(ToInts(Arr(a, "types")), ToInts(Arr(b, "types")), ToInts(Arr(table, two ? "types_two_materials" : "types_same_material"))));
        if (blades || shields)
        {
            int palette = Arr(table, "palettes")[Math.Clamp(material, 0, 7)]?.GetValue<int>() ?? 0;
            int model = Int(made, "model");
            made["asset"] = model > 0 && hasAsset($"weapon_{model:X2}_{palette}") ? $"weapon_{model:X2}_{palette}" : "";
        }
        result = new JsonObject { ["kind"] = blades ? "blade" : first.Kind, ["record"] = made };
        if (commit)
        {
            foreach (var input in new[] { first, second })
            {
                var record = input.Record;
                if (input.Assembly != null)
                {
                    Disassemble(input.Assembly, itemName, detachedBlade: null, onUnequip: onUnequip, onRefit: onRefit);
                    // Remove the detached loose blade entry that Disassemble just added.
                    var loose = Equipment.LastOrDefault(e => Str(e, "kind") == "blade" && ReferenceEquals(e["record"], record));
                    if (loose != null) Equipment.Remove(loose);
                }
                else
                {
                    if (input.Kind == "blades")
                    {
                        var assembled = Weapons().Find(weapon => JsonNode.DeepEquals(weapon.Blade, record));
                        if (assembled != null) Disassemble(assembled, itemName, onUnequip: onUnequip, onRefit: onRefit);
                    }
                    else if (input.Kind is "armour" or "shield")
                    {
                        foreach (int limb in new List<int>(EquippedArmour.Keys))
                            if (JsonNode.DeepEquals(EquippedArmour[limb], record)) onTakeOff?.Invoke(limb);
                        var holder = WeaponAssembly.ForShield(input.Entry, EquipmentName(input.Entry, itemName));
                        while (GemsOf(holder).Count > 0) Detach(holder, itemName, onRefit);
                    }
                    Equipment.Remove(input.Entry);
                }
            }
            Equipment.Add(result);
        }
        return $"The {itemName(Int(a, "id"))} and the {itemName(Int(b, "id"))} made a {itemName(id)}.";
    }

    /// <summary>The workshop's Rename: twenty character cells (MENU8 0x80105394), with trailing blanks trimmed.</summary>
    public string Rename(WeaponAssembly weapon, string name)
    {
        name = name.TrimEnd();
        if (name.Length == 0) return "The name was kept.";
        if (name.Length > 20) name = name[..20];
        Obj(weapon.Entry, "record")["name"] = name;
        weapon.Name = name;
        if (EquippedWeapon is { } held && Holds(weapon)) held.Name = name;
        return $"The weapon is now called {name}.";
    }

    /// <summary>Sets a loose gem in a weapon or shield, up to its gem slots.</summary>
    public string Attach(WeaponAssembly holder, JsonObject gem, Func<int, string> itemName, Action<WeaponAssembly, bool>? onRefit = null)
    {
        var record = Obj(holder.Entry, "record");
        if (record["gems"] is not JsonArray gems)
        {
            gems = new JsonArray();
            record["gems"] = gems;
        }
        int slots = GemSlots(holder);
        string kind = holder.IsShield ? "shield" : "weapon";
        if (gems.Count >= slots) return slots == 0 ? $"Gems cannot be attached to this {kind}." : $"This {kind} has no free gem slot.";
        bool inUse = InUse(holder);
        var gemRecord = DetachProperty(gem, "record") as JsonObject ?? new JsonObject();
        gems.Add(gemRecord);
        Equipment.Remove(gem);
        onRefit?.Invoke(holder, inUse);
        return $"The {itemName(Int(gemRecord, "id"))} was set in the {holder.Name}.";
    }

    /// <summary>Takes the last gem set in a weapon or shield back out.</summary>
    public string Detach(WeaponAssembly holder, Func<int, string> itemName, Action<WeaponAssembly, bool>? onRefit = null)
    {
        var record = Obj(holder.Entry, "record");
        if (record["gems"] is not JsonArray gems || gems.Count == 0)
            return $"No gems are attached to this {(holder.IsShield ? "shield" : "weapon")}.";
        bool inUse = InUse(holder);
        var gem = gems[^1] as JsonObject ?? new JsonObject();
        gems.RemoveAt(gems.Count - 1);
        Equipment.Add(new JsonObject { ["kind"] = "gem", ["record"] = gem });
        onRefit?.Invoke(holder, inUse);
        return $"The {itemName(Int(gem, "id"))} was taken out.";
    }

    /// <summary>The blade category selects the grip family in MENUC.</summary>
    public static bool Fits(JsonObject blade, JsonObject grip) =>
        WorkshopRules.GripFamily(Int(Obj(blade, "record"), "category")) == Int(Obj(grip, "record"), "category");

    /// <summary>Fits a loose grip to a loose blade, making a weapon named for its blade.</summary>
    public string Assemble(JsonObject blade, JsonObject grip, Func<int, string> itemName)
    {
        var bladeRecord = DetachProperty(blade, "record") as JsonObject ?? new JsonObject();
        var gripRecord = DetachProperty(grip, "record") as JsonObject ?? new JsonObject();
        string name = itemName(Int(bladeRecord, "id"));
        Equipment.Remove(blade);
        Equipment.Remove(grip);
        Equipment.Add(new JsonObject
        {
            ["kind"] = "weapon",
            ["record"] = new JsonObject { ["blade"] = bladeRecord, ["grip"] = gripRecord, ["name"] = name },
        });
        return $"The {name} was assembled.";
    }

    /// <summary>Takes a weapon apart into its blade and grip, detaching any gems first.</summary>
    public string Disassemble(WeaponAssembly weapon, Func<int, string> itemName, JsonObject? detachedBlade = null, Action? onUnequip = null, Action<WeaponAssembly, bool>? onRefit = null)
    {
        while (GemsOf(weapon).Count > 0) Detach(weapon, itemName, onRefit);
        if (Holds(weapon)) onUnequip?.Invoke();
        Equipment.Remove(weapon.Entry);
        if (Str(weapon.Entry, "kind") == "weapon")
        {
            var record = Obj(weapon.Entry, "record");
            var bladeNode = DetachProperty(record, "blade") ?? weapon.Blade.DeepClone();
            var gripNode = DetachProperty(record, "grip") ?? weapon.Grip.DeepClone();
            Equipment.Add(detachedBlade ?? new JsonObject { ["kind"] = "blade", ["record"] = bladeNode });
            Equipment.Add(new JsonObject { ["kind"] = "grip", ["record"] = gripNode });
        }
        return $"The {weapon.Name} was taken apart.";
    }

    /// <summary>The workshop's Repair (MENU/MENUC.PRG): restores DP to max, spending 1 PP per 100 DP restored.</summary>
    public static string Repair(JsonObject record, string name, Action<JsonObject>? onRepaired = null)
    {
        var (newDp, newPp, repaired) = WorkshopRules.Repair(Int(record, "dp"), Int(record, "max_dp"), Int(record, "pp"));
        if (!repaired) return $"The {name} needs no repair.";
        record["pp"] = newPp;
        record["dp"] = newDp;
        onRepaired?.Invoke(record);
        return $"The {name} was repaired.";
    }

    /// <summary>SETUP's Repair, MENUC 0x8010740c: repairs all carried blades, shields, and armour (skipping accessories).</summary>
    public void RepairAll(Func<int, string> itemName, Action<JsonObject>? onRepaired = null)
    {
        foreach (var entry in Equipment)
        {
            string kind = Str(entry, "kind");
            var record = Obj(entry, "record");
            if (kind == "weapon") record = Obj(record, "blade");
            else if (kind is not ("blade" or "blades" or "shield" or "armour")) continue;
            if (kind is "shield" or "armour" && Int(record, "category") == 7) continue;
            Repair(record, itemName(Int(record, "id")), onRepaired);
        }
    }

    /// <summary>Equipment Ashley could put in a container: not held/worn, and not a carried weapon's own parts.</summary>
    public List<JsonObject> Storable()
    {
        var list = new List<JsonObject>();
        var heldEntry = Weapons().Find(Holds)?.Entry;
        var parts = SetParts();
        foreach (var entry in Equipment)
        {
            string kind = Str(entry, "kind");
            var record = Obj(entry, "record");
            if (kind is "blades" or "grips" && parts.Contains((kind, Int(record, "slot")))) continue;
            if (heldEntry != null && JsonNode.DeepEquals(heldEntry, entry)) continue;
            if (kind is "armour" or "shield" && EquippedArmour.Values.Any(worn => JsonNode.DeepEquals(worn, record))) continue;
            list.Add(entry);
        }
        return list;
    }

    /// <summary>An equipment entry's name: a weapon's own, otherwise its item's.</summary>
    public static string EquipmentName(JsonObject entry, Func<int, string> itemName)
    {
        var record = Obj(entry, "record");
        return Str(entry, "kind") is "weapons" or "weapon" ? Str(record, "name") : itemName(Int(record, "id"));
    }

    /// <summary>Puts a piece of equipment in the container; an inventory weapon goes whole with its blade and grip.</summary>
    public void Store(JsonObject entry)
    {
        Equipment.Remove(entry);
        if (Str(entry, "kind") != "weapons") { Stored.Add(entry); return; }
        var record = Obj(entry, "record");
        JsonObject? blade = null, grip = null;
        foreach (var part in Equipment.ToList())
        {
            var partRecord = Obj(part, "record");
            string pKind = Str(part, "kind");
            if (pKind == "blades" && Int(partRecord, "slot") == Int(record, "blade"))
            {
                blade = DetachProperty(part, "record") as JsonObject;
                Equipment.Remove(part);
            }
            if (pKind == "grips" && Int(partRecord, "slot") == Int(record, "grip"))
            {
                grip = DetachProperty(part, "record") as JsonObject;
                Equipment.Remove(part);
            }
        }
        var gems = DetachProperty(record, "gems") as JsonArray ?? new JsonArray();
        Stored.Add(new JsonObject
        {
            ["kind"] = "weapon",
            ["record"] = new JsonObject
            {
                ["blade"] = blade ?? new JsonObject(),
                ["grip"] = grip ?? new JsonObject(),
                ["name"] = Str(record, "name"),
                ["gems"] = gems,
            },
        });
    }

    /// <summary>Takes a piece of equipment back out of the container.</summary>
    public void Retrieve(JsonObject entry)
    {
        Stored.Remove(entry);
        Equipment.Add(entry);
    }

    /// <summary>Moves a whole stack of an item into the container (<paramref name="store"/>=true) or back to the bag.</summary>
    public void MoveItems(int id, bool store)
    {
        var (from, to) = store ? (Items, StoredItems) : (StoredItems, Items);
        if (!from.Remove(id, out int count)) return;
        to[id] = to.GetValueOrDefault(id) + count;
    }

    /// <summary>What the bag carries in each of its seven categories.</summary>
    public int[] BagCounts()
    {
        var counts = new int[7];
        foreach (var entry in Equipment)
            counts[WorkshopRules.BagCategory(Str(entry, "kind") switch { "weapons" => "weapon", "blades" => "blade", "grips" => "grip", var k => k })]++;
        foreach (var (_, count) in Items) if (count > 0) counts[6]++;
        return counts;
    }

    /// <summary>A chest entry as the gadget bag shows it: name, count, category, icon, description, and material letter.</summary>
    public static GadgetBagEntry BagEntry(JsonObject entry, JsonArray? help, Func<int, string> itemName)
    {
        string kind = Str(entry, "kind");
        string Help(int index) => help != null && index >= 0 && index < help.Count && help[index] is JsonObject obj ? RetailText.Fill(obj) : "";
        if (kind == "item")
        {
            int id = Int(entry, "id");
            return new GadgetBagEntry(itemName(id), Int(entry, "count"), 6, -1, Help(id - 140), Key: id >= InventoryConversion.KeyItemId);
        }
        var record = Obj(entry, "record");
        var bladeObj = record["blade"] as JsonObject;
        string name = record.ContainsKey("name") ? Str(record, "name") : itemName(Int(record, "id", Int(bladeObj, "id")));
        int category = Int(record, "category", Int(bladeObj, "category"));
        int icon = kind switch
        {
            "weapon" or "blade" => category is >= 1 and <= 12 ? 3 + category : -1,
            "grip" => 3,
            "gem" => 2,
            "shield" => 20,
            "armour" => category is >= 1 and <= 5 ? 19 + category : 26,
            _ => -1,
        };
        bool armour = kind is "armour" or "shield";
        string word = Help(armour ? 392 : 383);
        if (kind is "weapon" or "blade" or "shield" or "armour")
        {
            var totals = new int[13];
            static void Add(int[] totals, JsonObject part)
            {
                var classes = Arr(part, "classes");
                var affinities = Arr(part, "affinities");
                for (int i = 0; i < 6 && i < classes.Count; i++) totals[i] += classes[i]?.GetValue<int>() ?? 0;
                for (int i = 0; i < 7 && i < affinities.Count; i++) totals[6 + i] += affinities[i]?.GetValue<int>() ?? 0;
            }
            Add(totals, kind == "weapon" ? Obj(record, "blade") : record);
            foreach (var gem in Arr(record, "gems")) if (gem is JsonObject gemObj) Add(totals, gemObj);
            var (rank, tier, which) = WorkshopRules.RankEquipment(totals);
            string noun = tier > 0 ? Help((armour ? 583 : 557) + tier + 2 * which) : armour ? Help(392) : Help(category is >= 1 and <= 9 ? 382 + category : 383);
            word = Help(372 + rank) + noun;
        }
        string second = "\n" + name;
        var blade = kind == "weapon" ? bladeObj : kind == "blade" ? record : null;
        if (blade != null && blade.Count > 0 && help != null && help.Count > 652 && help[652] is JsonObject fill652)
        {
            string list = Help(441);
            var materials = list[(list.IndexOf(':') + 1)..].Replace("\n", "").Trim().Split('/');
            int material = Int(blade, "material"), type = Int(blade, "damage_type");
            bool twoHanded = WorkshopRules.IsTwoHanded(category);
            var slots = new string[10];
            slots[9] = material >= 1 && material <= materials.Length ? materials[material - 1].Trim() : "";
            slots[8] = category is >= 1 and <= 10 ? Help(398 + category) : "";
            slots[7] = type is >= 1 and <= 3 ? Help(408 + type) : "";
            slots[6] = Help(twoHanded ? 413 : 412);
            second = RetailText.Fill(fill652, slots);
        }
        string classLine = help != null && help.Count > 651 && help[651] is JsonObject fill651
            ? RetailText.Fill(fill651, new[] { word, second })
            : word + second;
        int itemId = Int(record, "id");
        if (kind == "grip") classLine = Help(itemId - 6) + (category is >= 1 and <= 4 ? "\n" + Help(640 + category) : "");
        else if (kind == "gem") classLine = Help(itemId - 140);
        else if (kind == "armour" && itemId is >= 223 and <= 253) classLine = Help(itemId + 387);
        int materialLetter = kind switch
        {
            "weapon" or "blade" => blade != null ? Int(blade, "material") : 0,
            "shield" => Int(record, "material"),
            "armour" when itemId is not (>= 223 and <= 253) => Int(record, "material"),
            _ => 0,
        };
        return new GadgetBagEntry(name, 0, WorkshopRules.BagCategory(kind), icon, classLine, materialLetter);
    }

    /// <summary>Takes a chest entry if its bag category has room; marks the chest collected when empty.</summary>
    public bool TakeFromChest(JsonObject chest, int index, Action<int, int> setFlag)
    {
        var contents = ChestContents(chest);
        if (index < 0 || index >= contents.Count || contents[index] is not JsonObject entry) return false;
        string kind = Str(entry, "kind");
        int category = WorkshopRules.BagCategory(kind);
        bool stacking = kind == "item" && Items.GetValueOrDefault(Int(entry, "id")) > 0;
        if (!stacking && BagCounts()[category] >= WorkshopRules.BagLimits[category]) return false;
        if (kind == "item")
        {
            int id = Int(entry, "id");
            Items[id] = Items.GetValueOrDefault(id) + Int(entry, "count");
            if (id >= 458) setFlag(0x1B6 + id, 1);
        }
        else
        {
            var record = DetachProperty(entry, "record") ?? new JsonObject();
            Equipment.Add(new JsonObject { ["kind"] = kind, ["record"] = record });
        }
        contents.RemoveAt(index);
        if (contents.Count == 0 && Int(chest, "index", -1) >= 0) setFlag(0x3C0 + Int(chest, "index"), 1);
        return true;
    }

    /// <summary>A chest's contents as the gadget bag lists them, built once from its loot and kept on the chest.</summary>
    public static JsonArray ChestContents(JsonObject chest)
    {
        if (chest["contents"] is JsonArray kept) return kept;
        var loot = Obj(chest, "loot");
        var contents = new JsonArray();
        foreach (string kind in new[] { "weapon", "blade", "grip", "shield", "gem" })
            if (loot[kind] is JsonNode record) contents.Add(new JsonObject { ["kind"] = kind, ["record"] = record.DeepClone() });
        foreach (var value in Arr(loot, "armour"))
            if (value != null) contents.Add(new JsonObject { ["kind"] = "armour", ["record"] = value.DeepClone() });
        foreach (var value in Arr(loot, "items"))
            if (value is JsonObject item) contents.Add(new JsonObject { ["kind"] = "item", ["id"] = Int(item, "id"), ["count"] = Int(item, "count") });
        chest["contents"] = contents;
        return contents;
    }

    public void ReclaimArt(int art)
    {
        if (!Arts.Contains(art)) Arts.Add(art);
    }

    public bool ReclaimAbility(int id)
    {
        if (Abilities.Contains(id)) return false;
        Abilities.Add(id);
        return true;
    }

    /// <summary>
    /// Permanently raises/lowers one of Ashley's stats (0 STR, 1 INT, 2 AGL, 3 MaxHP, 4 MaxMP),
    /// clamped to [0, 999], optionally filling HP/MP, and accumulates the delta in <see cref="Gains"/>.
    /// </summary>
    public int Grow(BattleFighter? ashley, int stat, int amount, bool fill = true)
    {
        if (ashley == null || amount == 0 || stat is < 0 or > 4) return 0;
        ref int value = ref ashley.Strength;
        switch (stat)
        {
            case 1: value = ref ashley.Intelligence; break;
            case 2: value = ref ashley.Agility; break;
            case 3: value = ref ashley.MaxHp; break;
            case 4: value = ref ashley.MaxMp; break;
        }
        amount = Math.Clamp(amount, -value, 999 - value);
        if (amount == 0) return 0;
        value += amount;
        if (fill && stat == 3) ashley.Hp = Math.Clamp(ashley.Hp + amount, 0, ashley.MaxHp);
        if (fill && stat == 4) ashley.Mp = Math.Clamp(ashley.Mp + amount, 0, ashley.MaxMp);
        Gains[stat] += amount;
        return amount;
    }

    /// <summary>Maps a CONGRATULATIONS bonus sprite (13 STR, 14 AGL, 15 INT, 16 HP, 17 MP) to its <see cref="Gains"/> index.</summary>
    public static int BonusStatIndex(int bonusSprite) => bonusSprite switch { 13 => 0, 15 => 1, 14 => 2, 16 => 3, 17 => 4, _ => -1 };

    /// <summary>MENUF 0x80103748: maps the playing music asset to its results theme (31..39 or 45..49 -> +100, else 128).</summary>
    public static string ResultsMusicAsset(string currentMusicAsset)
    {
        int playing = currentMusicAsset.StartsWith("music_", StringComparison.Ordinal) && int.TryParse(currentMusicAsset[6..], out int piece) ? piece : 0;
        return $"music_{(playing is >= 31 and <= 39 or >= 45 and <= 49 ? playing + 100 : 128):d3}";
    }

    /// <summary>Discovered teleport circles (0..47) in MENU0's order.</summary>
    public static List<int> TeleportChoices(IReadOnlyList<int> flags)
    {
        var list = new List<int>();
        for (int i = 0; i < 48; i++)
            if (0x156 + i < flags.Count && flags[0x156 + i] != 0) list.Add(i);
        return list;
    }

    /// <summary>MENU0 offers discovered destinations on a save circle unless sealed by the paling.</summary>
    public static bool TeleportAvailable(IReadOnlyList<int> flags, int savePoint) =>
        flags.Count > 0xB5 && flags[0xB5] != 0 && flags[0xB5] != 2 && savePoint > 0 && TeleportChoices(flags).Count > 0;

    /// <summary>Whether destination <paramref name="destination"/> can be selected (paling, silence, MP).</summary>
    public static bool CanTeleport(IReadOnlyList<int> flags, int savePoint, int destination, BattleFighter? ashley, int cost) =>
        destination is >= 0 and < 48 && TeleportAvailable(flags, savePoint)
        && flags[0x156 + destination] != 0 && flags[0x156 + destination] != 2
        && ashley != null && !ashley.Has(BattleStatus.Silence) && ashley.Mp >= cost;

    /// <summary>MENU0 0x80102a68: 15 MP plus the table's costs between the current room's circle and the destination.</summary>
    public static int TeleportCost(Runtime.FieldContent content, int zone, int map, int destination)
    {
        var destinations = content.Data("magic_menu")?["teleport_destinations"] as JsonArray;
        var rooms = content.Data("memory_card")?["rooms"] as JsonArray;
        if (destinations == null || rooms == null) return 15;
        int current = 48;
        var stepCosts = new int[destinations.Count];
        for (int i = 0; i < destinations.Count; i++)
        {
            var dest = destinations[i] as JsonObject;
            stepCosts[i] = dest?["step_cost"]?.GetValue<int>() ?? 0;
            int roomIndex = dest?["room"]?.GetValue<int>() ?? -1;
            if (current == 48 && roomIndex >= 0 && roomIndex < rooms.Count && rooms[roomIndex] is JsonArray pair && pair.Count >= 2
                && (pair[0]?.GetValue<int>() ?? -1) == zone && (pair[1]?.GetValue<int>() ?? -1) == map)
                current = i;
        }
        return WorkshopRules.TeleportCost(current, destination, stepCosts);
    }

    /// <summary>An item's name from the installed <c>item_names</c> table.</summary>
    public static string ItemName(Runtime.FieldContent content, int id) =>
        content.Data("item_names")?["list"] is JsonArray list && id >= 0 && id < list.Count
            ? list[id]?.GetValue<string>() ?? $"item {id}"
            : $"item {id}";

    /// <summary>Rolls what a felled enemy drops (BATTLE.PRG's loot roll). Returns null when nothing dropped.</summary>
    public static JsonObject? RollDrop(JsonObject? drops, JsonArray? dropItems, Func<int, int> nextRandom)
    {
        if (drops == null) return null;
        bool Rolls(JsonObject entry) => nextRandom(255) < Int(entry, "rate");
        var loot = new JsonObject();
        var armour = new JsonArray();
        if (drops["weapon"] is JsonObject weapon && weapon.Count > 0 && Rolls(weapon))
            loot["weapon"] = new JsonObject
            {
                ["blade"] = weapon["blade"]?.DeepClone(),
                ["grip"] = weapon["grip"]?.DeepClone(),
                ["name"] = weapon["name"]?.DeepClone(),
            };
        if (drops["shield"] is JsonObject shield && shield.Count > 0 && Rolls(shield))
            loot["shield"] = shield["record"]?.DeepClone();
        if (drops["accessory"] is JsonObject accessory && accessory.Count > 0 && Rolls(accessory))
            armour.Add(accessory["record"]?.DeepClone());
        if (drops["armour"] is JsonArray pieces)
            foreach (var node in pieces)
                if (node is JsonObject piece && Rolls(piece) && armour.Count < 2)
                    armour.Add(piece["record"]?.DeepClone());
        var items = new JsonArray();
        if (dropItems != null)
            foreach (var node in dropItems)
                if (node is JsonObject item && Int(item, "id") != 0 && Int(item, "count") > 0 && (Int(item, "rate") > 255 || Rolls(item)))
                    items.Add(new JsonObject { ["id"] = Int(item, "id"), ["count"] = Int(item, "count") });
        loot["armour"] = armour;
        loot["items"] = items;
        return loot.ContainsKey("weapon") || loot.ContainsKey("shield") || armour.Count > 0 || items.Count > 0 ? loot : null;
    }

    /// <summary>Merges queued enemy drops into one chest-loot offer, leaving any extra weapon/shield for the next offer.</summary>
    public static JsonObject CollectDrops(List<JsonObject> dropped)
    {
        var allItems = new JsonArray();
        var allArmour = new JsonArray();
        var all = new JsonObject { ["armour"] = allArmour, ["items"] = allItems };
        var leftover = new JsonObject();
        foreach (var loot in dropped)
        {
            foreach (var (key, value) in loot)
            {
                if (value == null) continue;
                if (key == "items" && value is JsonArray itemArray)
                {
                    foreach (var node in itemArray)
                    {
                        if (node is not JsonObject item) continue;
                        int id = Int(item, "id");
                        JsonObject? held = null;
                        foreach (var kept in allItems)
                            if (kept is JsonObject k && Int(k, "id") == id) { held = k; break; }
                        if (held != null) held["count"] = Int(held, "count") + Int(item, "count");
                        else allItems.Add(item.DeepClone());
                    }
                }
                else if (key == "armour" && value is JsonArray armourArray)
                {
                    foreach (var entry in armourArray) if (entry != null) allArmour.Add(entry.DeepClone());
                }
                else if (!all.ContainsKey(key)) all[key] = value.DeepClone();
                else leftover[key] = value.DeepClone();
            }
        }
        dropped.Clear();
        if (leftover.Count > 0)
        {
            leftover["armour"] = new JsonArray();
            leftover["items"] = new JsonArray();
            dropped.Add(leftover);
        }
        return new JsonObject { ["loot"] = all, ["index"] = -1 };
    }
}
