// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Wol.Engine.Imaging;
using Wol.Games.Vagrant.Battle;
using Wol.Games.Vagrant.Runtime;

namespace Wol.Games.Vagrant.Field;

/// <summary>Portable payload for <see cref="MenuListPresenter.Set"/>.</summary>
public sealed record MenuListPage(
    IReadOnlyList<string> Entries,
    int Chosen,
    string? Header = null,
    string Help = "",
    (string Left, string Right)? Note = null,
    (float Left, float Top)? Prompt = null,
    bool Titled = true,
    (string Name, int Icon)? Sub = null,
    IReadOnlyList<int>? Kinds = null,
    (string Label, string Value)? Cost = null,
    IReadOnlyList<int>? Icons = null,
    bool? HeaderDimmed = null,
    IReadOnlyList<int>? Buttons = null,
    // The list's scroll: the retail marks the window's head and tail with blue wedges and dims those rows.
    bool MoreAbove = false,
    bool MoreBelow = false);

/// <summary>Portable weapon/armour stat snapshot for <see cref="FieldMenuPages.ComputeSlotStats"/>.</summary>
public readonly record struct EquipStatPiece(
    int Dp, int MaxDp, int Pp, int MaxPp,
    int Strength, int Intelligence, int Agility,
    int Range, int Cost,
    int[] Classes, int[] Affinities, int[] Types);

/// <summary>
/// Portable page builders and retail menu string queries for the field menu (MENU0/MENU1/MENU2/MENU3/MENU4/MENU7/MENUE),
/// reading directly from <see cref="FieldContent"/>'s <see cref="JsonObject"/> tables without Godot types.
/// </summary>
public static class FieldMenuPages
{
    public static readonly string[] CommandRows = { "Magic", "Break Arts", "Battle Abilities", "Items", "Status", "Map", "Data", "Options", "Score", "Quick Manual" };
    public static readonly int[] ShortcutClasses = { 1, 2, 0, 3 };

    public static string Entry(FieldContent content, string doc, string key, int index, params string[] values) =>
        RetailText.Entry(content.Data(doc)?[key] as JsonArray, index, values);

    public static string AbilityName(FieldContent content, int id) =>
        (content.Data("abilities")?[id.ToString()] as JsonObject)?["name"]?.GetValue<string>() ?? "";

    public static int SpellCost(FieldContent content, int spell) =>
        (content.Data("spells")?["actions"] as JsonObject)?[spell.ToString()]?["cost"]?.GetValue<int>() ?? 0;

    public static string SpellName(FieldContent content, int spell, string fallback = "") =>
        (content.Data("spells")?["actions"] as JsonObject)?[spell.ToString()]?["name"]?.GetValue<string>() ?? fallback;

    public static List<int> ClassSpells(FieldContent content, int magicClass, IReadOnlyList<int> learnedSpells)
    {
        var list = new List<int>();
        if (content.Data("magic_menu")?["classes"] is not JsonArray classes || magicClass < 0 || magicClass >= classes.Count) return list;
        if (classes[magicClass] is not JsonArray classIds) return list;
        foreach (var node in classIds)
        {
            int id = node?.GetValue<int>() ?? 0;
            if (Contains(learnedSpells, id)) list.Add(id);
        }
        return list;
    }

    private static bool Contains(IReadOnlyList<int> list, int value)
    {
        for (int i = 0; i < list.Count; i++) if (list[i] == value) return true;
        return false;
    }

    public static string ShortcutName(FieldContent content, int command, IReadOnlyList<int> learnedSpells)
    {
        var names = content.Data("battle_text")?["menu"] as JsonArray;
        string MenuName(int row) => names != null && row < names.Count
            ? (names[row] as JsonObject)?["text"]?.GetValue<string>() ?? CommandRows[row].ToUpperInvariant()
            : CommandRows[row].ToUpperInvariant();
        if (command == 0) return MenuName(3);
        if (command == 3) return MenuName(1);
        if (command is 1 or 2)
        {
            if (content.Data("battle_abilities")?["strings"] is not JsonArray strings) return command == 1 ? "DEFENSE" : "CHAIN";
            int at = command == 1 ? 3 : 0;
            return at < strings.Count ? ((strings[at] as JsonObject)?["text"]?.GetValue<string>() ?? "").Split(' ')[0] : "";
        }
        if (content.Data("magic_menu")?["strings"] is not JsonArray classes || ClassSpells(content, ShortcutClasses[command - 4], learnedSpells).Count == 0) return "";
        int name = ShortcutClasses[command - 4] * 3;
        return name < classes.Count ? ((classes[name] as JsonObject)?["text"]?.GetValue<string>() ?? "").Split(' ')[0] : "";
    }

    /// <summary>
    /// The command menu's dimmed rows. The retail lists every command and dims the ones that cannot be used
    /// (the longplay's command menu, s_0248: BREAK ARTS stands dim under the bright MAGIC and BATTLE
    /// ABILITIES); BREAK ARTS is dimmed without a weapon drawn as well, for the arts need one to break with.
    /// </summary>
    public static int CommandKind(int row, bool weaponDrawn, Func<int, bool> usable) =>
        !usable(row) || row == FieldMenuController.Arts && !weaponDrawn ? 1 : 0;

    /// <summary>
    /// The command menu's list. The retail lists every command and dims the ones that cannot be used
    /// (the longplay's command menu, s_0248: BREAK ARTS stands dim under the bright MAGIC and BATTLE
    /// ABILITIES), so the list always holds all ten rows and a command that cannot be used is marked greyed.
    /// </summary>
    public static MenuListPage BuildCommandList(FieldContent content, int selectedRow, bool weaponDrawn, Func<int, bool> usable)
    {
        var names = content.Data("battle_text")?["menu"] as JsonArray;
        var shown = new List<string>();
        var kinds = new List<int>();
        int chosen = 0;
        for (int i = 0; i < CommandRows.Length; i++)
        {
            shown.Add(names != null && i < names.Count
                ? (names[i] as JsonObject)?["text"]?.GetValue<string>() ?? CommandRows[i].ToUpperInvariant()
                : CommandRows[i].ToUpperInvariant());
            kinds.Add(CommandKind(i, weaponDrawn, usable));
            if (i == selectedRow) chosen = i;
        }
        return new MenuListPage(shown, chosen, Kinds: kinds);
    }

    public static MenuListPage BuildMagicPage(
        FieldContent content,
        int magicClass,
        int cursor,
        int scroll,
        bool shortcut,
        int[] flags,
        bool teleportAvailable,
        IReadOnlyList<int> teleportChoices,
        Func<int, bool> canTeleport,
        Func<int, int> teleportCost,
        IReadOnlyList<int> learnedSpells,
        Func<int, bool> spellCastable)
    {
        var page = content.Data("magic_menu")!;
        var strings = page["strings"] as JsonArray;
        var menuNames = content.Data("battle_text")?["menu"] as JsonArray;
        string header = menuNames != null && menuNames.Count > 0 ? (menuNames[0] as JsonObject)?["text"]?.GetValue<string>() ?? "MAGIC" : "MAGIC";

        if (magicClass < 0)
        {
            var names = new List<string>();
            var kinds = new List<int>();
            for (int c = 0; c < 4; c++)
            {
                names.Add(RetailText.Entry(strings, c * 3));
                kinds.Add(ClassSpells(content, c, learnedSpells).Count == 0 ? 1 : 0);
            }
            var teleport = page["teleport_strings"] as JsonArray;
            if (flags[0xB5] != 0)
            {
                names.Add(RetailText.Entry(teleport, 0));
                kinds.Add(teleportAvailable ? 0 : 1);
            }
            string help = cursor == 4
                ? RetailText.Entry(teleport, flags[0xB5] == 2 ? 2 : 1)
                : RetailText.Entry(strings, cursor * 3 + (ClassSpells(content, cursor, learnedSpells).Count == 0 ? 2 : 1));
            return new MenuListPage(names, cursor, header, help, Kinds: kinds, Titled: !shortcut);
        }

        if (magicClass == 4)
        {
            var teleport = page["teleport_strings"] as JsonArray;
            int top = Math.Clamp(scroll, 0, Math.Max(0, teleportChoices.Count - 8));
            int count = Math.Min(8, teleportChoices.Count - top);
            var names = new List<string>(count);
            var kinds = new List<int>(count);
            for (int k = 0; k < count; k++)
            {
                int i = teleportChoices[top + k];
                names.Add(RetailText.Entry(teleport, 3 + i * 2));
                kinds.Add(canTeleport(i) ? 0 : 1);
            }
            int chosen = teleportChoices.Count > 0 ? teleportChoices[cursor] : 0;
            return new MenuListPage(
                names, cursor - top, header,
                RetailText.Entry(teleport, flags[0x156 + chosen] == 2 ? 2 : 4 + chosen * 2),
                Sub: (RetailText.Entry(teleport, 0), -1),
                Kinds: kinds,
                Cost: ("MP", teleportCost(chosen).ToString()),
                Titled: !shortcut,
                MoreAbove: top > 0,
                MoreBelow: top + count < teleportChoices.Count);
        }

        var spells = ClassSpells(content, magicClass, learnedSpells);
        var all = (page["classes"] as JsonArray)?[magicClass] as JsonArray;
        int first = new[] { 12, 30, 36, 54 }[magicClass];
        int sTop = Math.Clamp(scroll, 0, Math.Max(0, spells.Count - 8));
        int sCount = Math.Min(8, spells.Count - sTop);
        var sNames = new List<string>(sCount);
        var sKinds = new List<int>(sCount);
        for (int k = 0; k < sCount; k++)
        {
            int id = spells[sTop + k];
            sNames.Add(SpellName(content, id));
            sKinds.Add(spellCastable(id) ? 0 : 1);
        }
        int sChosen = spells.Count > 0 ? spells[cursor] : 0, index = 0;
        if (all != null) for (int i = 0; i < all.Count; i++) if ((all[i]?.GetValue<int>() ?? 0) == sChosen) index = i;
        return new MenuListPage(
            sNames, cursor - sTop, header,
            spells.Count > 0 ? RetailText.Entry(strings, first + index) : "",
            Sub: (RetailText.Entry(strings, magicClass * 3), -1),
            Kinds: sKinds,
            Cost: spells.Count > 0 ? ("MP", SpellCost(content, sChosen).ToString()) : null,
            Titled: !shortcut,
            MoreAbove: sTop > 0,
            MoreBelow: sTop + sCount < spells.Count);
    }

    public static MenuListPage BuildArtsPage(
        FieldContent content,
        int category,
        bool viewingCategories,
        int cursor,
        bool shortcut,
        bool weaponDrawn,
        int heldCategory,
        ICollection<int> learnedArts,
        int[] artKills,
        Func<int, bool> artUsable)
    {
        var strings = content.Data("break_arts")?["strings"] as JsonArray;
        var menuNames = content.Data("battle_text")?["menu"] as JsonArray;
        string header = menuNames != null && menuNames.Count > 1 ? (menuNames[1] as JsonObject)?["text"]?.GetValue<string>() ?? "BREAK ARTS" : "BREAK ARTS";

        if (viewingCategories)
        {
            var names = new List<string>();
            var kinds = new List<int>();
            var icons = new List<int>();
            int top = Math.Clamp(cursor - 7, 0, 2);
            for (int c = top + 1; c <= Math.Min(10, top + 8); c++)
            {
                names.Add(RetailText.Entry(strings, (c - 1) * 3));
                kinds.Add(BreakArtsMenuState.CategoryArts(c, learnedArts).Count == 0 ? 1 : c == heldCategory ? 3 : 0);
                icons.Add(3 + c);
            }
            bool none = BreakArtsMenuState.CategoryArts(cursor + 1, learnedArts).Count == 0;
            return new MenuListPage(
                names, cursor - top, header,
                RetailText.Entry(strings, cursor * 3 + (none ? 2 : 1)),
                Sub: (RetailText.Entry(strings, 30), -1),
                Kinds: kinds, Icons: icons, HeaderDimmed: !weaponDrawn, Titled: !shortcut);
        }

        var arts = BreakArtsMenuState.CategoryArts(category, learnedArts);
        var aNames = new List<string>(arts.Count + 1);
        var aKinds = new List<int>(arts.Count + 1);
        for (int i = 0; i < arts.Count; i++)
        {
            aNames.Add(SpellName(content, arts[i]));
            aKinds.Add(artUsable(arts[i]) ? 0 : 1);
        }
        aNames.Add(RetailText.Entry(strings, 30));
        aKinds.Add(2);
        bool onArt = cursor < arts.Count;
        string help = onArt ? RetailText.Entry(strings, 32 + arts[cursor] - 184) : RetailText.Entry(strings, 31);
        (string, string)? next = null;
        int row = category % 10, learned = arts.Count;
        if (learned < 4 && (content.Data("spells")?["art_kills"] as JsonArray)?[row] is JsonArray thresholds && learned < thresholds.Count)
            next = ("NEXT", $"{Math.Max(0, (thresholds[learned]?.GetValue<int>() ?? 0) - artKills[row])}PT");
        (string, string)? cost = onArt ? ("HP", SpellCost(content, arts[cursor]).ToString()) : null;
        return new MenuListPage(
            aNames, cursor, header, help, next,
            Sub: (RetailText.Entry(strings, (category - 1) * 3), 3 + category),
            Kinds: aKinds, Cost: cost, HeaderDimmed: !weaponDrawn, Titled: !shortcut);
    }

    public static MenuListPage BuildReclaimPage(FieldContent content, int stage, int kind, int cursor, IReadOnlyList<int> reclaimable)
    {
        var page = content.Data("battle_abilities")!;
        var unlock = page["unlock"] as JsonArray;
        string Line(int i) => unlock != null && i < unlock.Count ? (unlock[i] as JsonObject)?["text"]?.GetValue<string>() ?? "" : "";
        if (stage == 1) return new MenuListPage(new[] { Line(14), Line(15) }, cursor, null, Line(12), Titled: false);
        var strings = page["strings"] as JsonArray;
        var descriptions = page["descriptions"] as JsonArray;
        int first = Math.Clamp(cursor - 3, 0, Math.Max(0, reclaimable.Count - 4));
        int count = Math.Min(4, reclaimable.Count - first);
        var names = new List<string>(count);
        for (int i = 0; i < count; i++) names.Add(AbilityName(content, reclaimable[first + i]));
        int id = reclaimable.Count > 0 ? reclaimable[cursor] : 0;
        int descIdx = descriptions != null && id < descriptions.Count ? descriptions[id]?.GetValue<int>() ?? 0 : 0;
        string help = strings != null && descIdx > 0 && descIdx < strings.Count ? (strings[descIdx] as JsonObject)?["text"]?.GetValue<string>() ?? "" : "";
        return new MenuListPage(names, cursor - first, Line(14 + kind), help, Titled: false);
    }

    public static MenuListPage BuildAbilitiesPage(
        FieldContent content,
        int kind,
        int cursor,
        bool shortcut,
        IReadOnlyList<int> learnedAbilities,
        int[] chainButtons,
        int[] defenseButtons,
        int abilitiesReclaimed,
        int abilityPoints)
    {
        var page = content.Data("battle_abilities")!;
        var strings = page["strings"] as JsonArray;
        var menuNames = content.Data("battle_text")?["menu"] as JsonArray;
        string header = menuNames != null && menuNames.Count > 2 ? (menuNames[2] as JsonObject)?["text"]?.GetValue<string>() ?? "BATTLE ABILITIES" : "BATTLE ABILITIES";

        if (kind >= 0)
        {
            var descriptions = page["descriptions"] as JsonArray;
            var list = AbilitiesMenuState.KindAbilities(kind, learnedAbilities);
            var slots = kind == 0 ? chainButtons : defenseButtons;
            int[] buttonOf = { 2, 0, 1 };
            var names = new List<string>(list.Count);
            var buttons = new List<int>(list.Count);
            for (int i = 0; i < list.Count; i++)
            {
                names.Add(AbilityName(content, list[i]));
                int slot = Array.IndexOf(slots, list[i]);
                buttons.Add(slot >= 0 ? buttonOf[slot] : -1);
            }
            int chosen = list.Count > 0 ? list[Math.Min(cursor, list.Count - 1)] : 0;
            int description = descriptions != null && chosen < descriptions.Count ? descriptions[chosen]?.GetValue<int>() ?? 0 : 0;
            int cost = (content.Data("abilities")?[chosen.ToString()] as JsonObject)?["cost"]?.GetValue<int>() ?? 0;
            return new MenuListPage(
                names, Math.Min(cursor, Math.Max(0, list.Count - 1)), header,
                description > 0 ? RetailText.Entry(strings, description) : "",
                Sub: (RetailText.Entry(strings, kind * 3), -1),
                Cost: ("RISK", cost.ToString()),
                Titled: !shortcut, Buttons: buttons, HeaderDimmed: false);
        }

        bool any = false;
        for (int i = 0; i < learnedAbilities.Count; i++)
            if (cursor == 0 ? learnedAbilities[i] < 40 : learnedAbilities[i] >= 40) { any = true; break; }
        var needed = page["requirements"] as JsonArray;
        int next = needed != null && abilitiesReclaimed < needed.Count ? needed[abilitiesReclaimed]?.GetValue<int>() ?? 0 : 0;
        int points = Math.Max(0, next - abilityPoints);
        string[] kindNames = { RetailText.Entry(strings, 0), RetailText.Entry(strings, 3) };
        string kindHelp = RetailText.Entry(strings, cursor * 3 + (any ? 1 : 2));
        return shortcut
            ? new MenuListPage(kindNames, cursor, null, kindHelp, Titled: false)
            : new MenuListPage(kindNames, cursor, header, kindHelp, ("NEXT", $"{points}PT"));
    }

    public static (string Header, ItemMenuRow[] Rows, string PlayLabel, string PlayTime) BuildDataPage(FieldContent content, long playFrames)
    {
        var card = content.Data("memory_card")!;
        var words = card["strings"] as JsonArray;
        var commands = content.Data("battle_text")?["menu"] as JsonArray;
        long seconds = playFrames / 60;
        string time = $"{Math.Min(99, seconds / 3600):d2}:{seconds / 60 % 60:d2}:{seconds % 60:d2}:{playFrames % 60 * 5 / 3:d2}";
        string header = commands != null && commands.Count > 6 ? (commands[6] as JsonObject)?["text"]?.GetValue<string>() ?? "DATA" : "DATA";
        var rows = new[]
        {
            new ItemMenuRow(RetailText.Entry(words, 0), -1, -1, ""),
            new ItemMenuRow(RetailText.Entry(words, 2), -1, -1, ""),
        };
        return (header, rows, card["play_time"]?.GetValue<string>() ?? "", time);
    }

    public static List<ItemMenuStatusLimb> StatusLimbs(FieldContent content, BattleFighter who)
    {
        var names = content.Data("status_menu")?["limb_names"] as JsonArray;
        var limbs = new List<ItemMenuStatusLimb>();
        for (int i = 0; i < who.Limbs.Count; i++)
        {
            var limb = who.Limbs[i];
            if (limb.MaxHp == 0) continue;
            int name = who.PartNameIndex(i) + 1;
            int condition = BattleHudState.LimbState(limb.Hp, limb.MaxHp);
            limbs.Add(new ItemMenuStatusLimb(names != null && name > 0 && name < names.Count ? names[name]?.GetValue<string>() ?? "" : "", condition, limb.Bone));
        }
        return limbs;
    }

    public static ItemMenuStatus BuildStatusScreen(FieldContent content, BattleFighter who, bool isAshley, StatusScreenState status)
    {
        var menu = content.Data("status_menu")!;
        var strings = menu["strings"] as JsonArray;
        bool known = isAshley || who.Analyzed;
        var limbs = StatusLimbs(content, who);
        var icons = who.StatusIcons();
        var conditions = StringArray(menu["conditions"] as JsonArray);
        var rawColours = menu["condition_colours"] as JsonArray;
        var colours = new Rgba32[rawColours?.Count ?? 0];
        for (int i = 0; i < colours.Length; i++)
        {
            if (rawColours![i] is JsonArray c && c.Count >= 3)
                colours[i] = new Rgba32((byte)(c[0]?.GetValue<int>() ?? 0), (byte)(c[1]?.GetValue<int>() ?? 0), (byte)(c[2]?.GetValue<int>() ?? 0), 255);
        }
        var cells = IntArray(menu["icons"] as JsonArray);
        var labels = content.Data("equip_labels");
        var words = labels?["stats"] as JsonArray;
        string Word(int i) => words != null && i < words.Count ? words[i]?.GetValue<string>() ?? "" : "";
        var stats = new[]
        {
            (Word(0), who.Strength, who.EffectiveStrength),
            (Word(1), who.Intelligence, who.EffectiveIntelligence),
            (Word(2), who.Agility, who.EffectiveAgility),
        };
        status.Clamp(limbs.Count, icons.Count);
        string help = "";
        if (status.Chosen < 6 && status.Chosen < limbs.Count)
        {
            var parts = content.Data("battle_text")?["parts"] as JsonArray;
            int part = who.PartNameIndex(who.IndexOfLimb(status.Chosen));
            string partName = parts != null && part >= 0 && part < parts.Count ? (parts[part] as JsonObject)?["text"]?.GetValue<string>() ?? "" : "";
            help = RetailText.Fill(strings?[12] as JsonObject, new[] { partName, RetailText.Entry(strings, 13 + limbs[status.Chosen].Condition) });
        }
        ItemMenuDefences? defences = null;
        if (status.DefencePage > 0 && status.Chosen < limbs.Count)
        {
            var limb = who.Limbs[who.IndexOfLimb(status.Chosen)];
            var pages = StringArray(labels?["pages"] as JsonArray);
            var rowLabels = StringArray(labels?[status.DefencePage == 1 ? "affinities" : "types"] as JsonArray);
            int[] values = status.DefencePage == 1 ? limb.Affinities[..7] : limb.Types[1..4];
            defences = new ItemMenuDefences(status.DefencePage, pages, new[] { false, true, true }, rowLabels, values, status.DefenceRow);
            help = RetailText.Entry(strings, (status.DefencePage == 1 ? 50 : 57) + status.DefenceRow);
        }
        else if (status.Chosen is >= 6 and <= 11) help = RetailText.Entry(strings, status.Chosen - 6);
        else if (status.Chosen == 13 && icons.Count > 0) help = RetailText.Entry(strings, 18 + icons[status.Icon]);
        return new ItemMenuStatus(
            who.Hp, who.MaxHp, who.Mp, who.MaxMp, who.Risk, limbs, conditions, colours, icons, cells,
            labels?["org_eqp"]?.GetValue<string>() ?? "", stats, status.Chosen, status.Icon, help, defences, who.Name, known);
    }

    public static ItemMenuStats ComputeSlotStats(
        FieldContent content,
        int slot,
        int statPage,
        int baseStrength,
        int baseIntelligence,
        int baseAgility,
        int reach,
        EquipStatPiece accessory,
        EquipStatPiece primary,
        EquipStatPiece? secondary,
        EquipStatPiece wornPrimary,
        EquipStatPiece? wornSecondary)
    {
        var labels = content.Data("equip_labels");
        var pages = StringArray(labels?["pages"] as JsonArray);
        var pageLabels = StringArray(labels?[statPage switch { 0 => "classes", 1 => "affinities", _ => "types" }] as JsonArray);
        string dpWord = labels?["dp"]?.GetValue<string>() ?? "DP";
        string ppWord = labels?["pp"]?.GetValue<string>() ?? "PP";
        string orgEqp = labels?["org_eqp"]?.GetValue<string>() ?? "";

        if (slot == 0)
        {
            var grip = secondary ?? default;
            var heldGrip = wornSecondary ?? default;
            var weaponWords = StringArray(labels?["weapon"] as JsonArray);
            int[] values = statPage switch
            {
                0 => primary.Classes ?? new int[6],
                1 => primary.Affinities ?? new int[7],
                _ => grip.Types ?? new int[3],
            };
            var rows = new (string, int, int, int)[weaponWords.Length];
            for (int i = 0; i < weaponWords.Length; i++)
                rows[i] = i switch
                {
                    0 => (weaponWords[i], primary.Range, primary.Range + reach, wornPrimary.Range + reach),
                    1 => (weaponWords[i], primary.Cost, primary.Cost, primary.Cost),
                    2 => (weaponWords[i], primary.Strength + grip.Strength, baseStrength + accessory.Strength + primary.Strength + grip.Strength, baseStrength + accessory.Strength + wornPrimary.Strength + heldGrip.Strength),
                    3 => (weaponWords[i], primary.Intelligence + grip.Intelligence, baseIntelligence + accessory.Intelligence + primary.Intelligence + grip.Intelligence, baseIntelligence + accessory.Intelligence + wornPrimary.Intelligence + heldGrip.Intelligence),
                    _ => (weaponWords[i], primary.Agility + grip.Agility, baseAgility + accessory.Agility + primary.Agility + grip.Agility, baseAgility + accessory.Agility + wornPrimary.Agility + heldGrip.Agility),
                };
            return new ItemMenuStats(primary.Dp, primary.MaxDp, primary.Pp, primary.MaxPp, dpWord, ppWord, statPage, pages, pageLabels, values, orgEqp, rows, true);
        }

        var armourWords = StringArray(labels?["armour"] as JsonArray);
        int[] own = statPage switch
        {
            0 => primary.Classes ?? new int[6],
            1 => primary.Affinities ?? new int[7],
            _ => primary.Types ?? new int[3],
        };
        int accStr = slot == 7 ? 0 : accessory.Strength;
        int accInt = slot == 7 ? 0 : accessory.Intelligence;
        int accAgl = slot == 7 ? 0 : accessory.Agility;
        var armourRows = new (string, int, int, int)[armourWords.Length];
        if (armourWords.Length > 0) armourRows[0] = (armourWords[0], primary.Strength, baseStrength + primary.Strength + accStr, baseStrength + wornPrimary.Strength + accStr);
        if (armourWords.Length > 1) armourRows[1] = (armourWords[1], primary.Intelligence, baseIntelligence + primary.Intelligence + accInt, baseIntelligence + wornPrimary.Intelligence + accInt);
        if (armourWords.Length > 2) armourRows[2] = (armourWords[2], primary.Agility, baseAgility + primary.Agility + accAgl, baseAgility + wornPrimary.Agility + accAgl);
        return new ItemMenuStats(primary.Dp, primary.MaxDp, primary.Pp, primary.MaxPp, dpWord, ppWord, statPage, pages, pageLabels, own, orgEqp, armourRows, false);
    }

    public static string DescribeConsumableOutcome(string itemName, BattleFighter ashley, int hpBefore, int mpBefore, int riskBefore, uint statusBefore, BattleOutcome? outcome)
    {
        var parts = new List<string>();
        if (outcome != null && outcome.Kind != 4)
        {
            if (outcome.HpMode == 2) parts.Add($"HP +{ashley.Hp - hpBefore}");
            if (outcome.MpMode == 2) parts.Add($"MP +{ashley.Mp - mpBefore}");
            if (outcome.RiskMode == 2) parts.Add($"RISK -{riskBefore - ashley.Risk}");
            if ((statusBefore & ~ashley.Status) != 0) parts.Add("cured");
            if ((ashley.Status & ~statusBefore) != 0) parts.Add("strengthened");
            string[] stats = { "STR", "INT", "AGL", "Max HP", "Max MP" };
            foreach (var (stat, amount, mode) in new[]
            {
                (0, outcome.Strength, outcome.StrengthMode),
                (1, outcome.Intelligence, outcome.IntelligenceMode),
                (2, outcome.Agility, outcome.AgilityMode),
                (3, outcome.MaxHp, outcome.MaxHpMode),
                (4, outcome.MaxMp, outcome.MaxMpMode),
            })
                if (mode != 0) parts.Add($"{stats[stat]} {(mode == 2 ? "+" : "-")}{amount}");
        }
        return $"{itemName}: " + (parts.Count > 0 ? string.Join(", ", parts) : "no effect.");
    }

    public static List<string> BuildScoreLines(int[] flags, int visitedCount, int artsCount)
    {
        int chests = 0;
        for (int i = 0; i < 64; i++) if (flags[0x3C0 + i] != 0) chests++;
        return new List<string>
        {
            "Score",
            $"  Treasure chests opened  {chests * 100 / 52}%",
            $"  Map completion          {visitedCount * 100 / 361}%",
            $"  Break Arts learned      {artsCount}",
        };
    }

    public static string TopicName(string sentence)
    {
        foreach (string opening in new[] { "This section explains ", "This section reviews " })
            if (sentence.StartsWith(opening, StringComparison.Ordinal)) sentence = sentence[opening.Length..];
        sentence = sentence.TrimEnd('.');
        return sentence.Length == 0 ? sentence : char.ToUpperInvariant(sentence[0]) + sentence[1..];
    }

    private static string[] StringArray(JsonArray? arr)
    {
        if (arr == null) return Array.Empty<string>();
        var result = new string[arr.Count];
        for (int i = 0; i < arr.Count; i++) result[i] = arr[i]?.GetValue<string>() ?? "";
        return result;
    }

    private static int[] IntArray(JsonArray? arr)
    {
        if (arr == null) return Array.Empty<int>();
        var result = new int[arr.Count];
        for (int i = 0; i < arr.Count; i++) result[i] = arr[i]?.GetValue<int>() ?? 0;
        return result;
    }
}
