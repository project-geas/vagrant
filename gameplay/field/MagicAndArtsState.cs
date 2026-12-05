// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;

namespace Wol.Games.Vagrant.Field;

public enum MenuSound { None, Change, Select, Leave, Invalid }

public enum MagicAction { Stay, LeavePage, CastSpell, Teleport }

public readonly record struct MagicStepResult(MagicAction Action, MenuSound Sound = MenuSound.None, int TargetId = -1);

/// <summary>
/// Portable MENU0.PRG Magic page state machine: class list (Warlock..Enchanter + optional Teleport),
/// known-spell selection, and teleport destination list.
/// </summary>
public sealed class MagicMenuState
{
    public int MagicClass { get; set; } = -1;
    public int Cursor { get; set; }
    /// <summary>The list's first visible row. The retail's window keeps its place while the cursor walks
    /// inside it (the longplay's teleport list) and follows the cursor only when the cursor leaves it.</summary>
    public int Scroll { get; set; }

    /// <summary>The spell a grimoire teaches: its action, or the next level of a levelled spell (106..133) already known.</summary>
    public static int GrimoireSpell(int action, ICollection<int> knownSpells)
    {
        int level = 0;
        while (action is >= 106 and <= 133 && level < 3 && knownSpells.Contains(action)) { action++; level++; }
        return action;
    }

    public MagicStepResult Step(
        Func<string, bool> pressed,
        int step,
        bool hasTeleportFlag,
        bool teleportAvailable,
        int savePoint,
        IReadOnlyList<int> teleportChoices,
        Func<int, IReadOnlyList<int>> classSpells,
        Func<int, bool> spellCastable)
    {
        if (MagicClass < 0)
        {
            int count = hasTeleportFlag ? 5 : 4;
            var sound = MenuSound.None;
            if (step != 0) { Cursor = (Cursor + step + count) % count; sound = MenuSound.Change; }
            if (pressed("ps_circle"))
            {
                if (Cursor == 4)
                {
                    if (!teleportAvailable) return new(MagicAction.Stay, MenuSound.Invalid);
                    MagicClass = 4;
                    int idx = -1;
                    for (int i = 0; i < teleportChoices.Count; i++) if (teleportChoices[i] == savePoint - 1) { idx = i; break; }
                    Cursor = Math.Max(0, idx);
                    return new(MagicAction.Stay, MenuSound.Select);
                }
                if (classSpells(Cursor).Count == 0) return new(MagicAction.Stay, MenuSound.Invalid);
                MagicClass = Cursor;
                Cursor = 0;
                Scroll = 0;
                return new(MagicAction.Stay, MenuSound.Select);
            }
            if (pressed("ps_triangle") || pressed("ps_cross"))
                return new(MagicAction.LeavePage, MenuSound.Leave);
            return new(MagicAction.Stay, sound);
        }
        if (MagicClass == 4)
        {
            var sound = MenuSound.None;
            if (step != 0 && teleportChoices.Count > 1)
            {
                Cursor = (Cursor + step + teleportChoices.Count) % teleportChoices.Count;
                Scroll = Window(Cursor, Scroll, teleportChoices.Count);
                sound = MenuSound.Change;
            }
            if (pressed("ps_circle") && teleportChoices.Count > 0)
                return new(MagicAction.Teleport, MenuSound.None, teleportChoices[Cursor]);
            if (pressed("ps_triangle") || pressed("ps_cross"))
            {
                MagicClass = -1;
                Cursor = 4;
                return new(MagicAction.Stay, MenuSound.Leave);
            }
            return new(MagicAction.Stay, sound);
        }
        var spells = classSpells(MagicClass);
        var spellSound = MenuSound.None;
        if (step != 0 && spells.Count > 1)
        {
            Cursor = (Cursor + step + spells.Count) % spells.Count;
            Scroll = Window(Cursor, Scroll, spells.Count);
            spellSound = MenuSound.Change;
        }
        if (pressed("ps_circle") && spells.Count > 0)
        {
            if (!spellCastable(spells[Cursor])) return new(MagicAction.Stay, MenuSound.Invalid);
            return new(MagicAction.CastSpell, MenuSound.Select, spells[Cursor]);
        }
        if (pressed("ps_triangle") || pressed("ps_cross"))
        {
            Cursor = MagicClass;
            MagicClass = -1;
            return new(MagicAction.Stay, MenuSound.Leave);
        }
        return new(MagicAction.Stay, spellSound);
    }

    /// <summary>The window's new top: it follows the cursor only when the cursor leaves the eight rows it
    /// shows, and keeps its place while the cursor walks inside them.</summary>
    private static int Window(int cursor, int scroll, int count)
    {
        if (count <= 8) return 0;
        if (cursor < scroll) return cursor;
        if (cursor >= scroll + 8) return cursor - 7;
        return scroll;
    }
}

public enum ArtsAction { Stay, LeavePage, UseArt }

public readonly record struct ArtsStepResult(ArtsAction Action, MenuSound Sound = MenuSound.None, int ArtId = -1);

/// <summary>
/// Portable MENU1.PRG Break Arts page state machine: equipped category's reclaimed arts + View Arts
/// 10-category picker and usability check.
/// </summary>
public sealed class BreakArtsMenuState
{
    public int Category { get; set; }
    public bool ViewingCategories { get; set; }
    public int Cursor { get; set; }

    public static List<int> CategoryArts(int category, ICollection<int> reclaimedArts)
    {
        var list = new List<int>();
        for (int i = 0; i < 4; i++)
        {
            int art = 184 + (category - 1) * 4 + i;
            if (reclaimedArts.Contains(art)) list.Add(art);
        }
        return list;
    }

    public static bool IsUsable(int art, bool drawn, int ashleyCategory, int ashleyHp, int artCost) =>
        drawn && (art - 184) / 4 + 1 == ashleyCategory && ashleyHp > artCost;

    public ArtsStepResult Step(
        Func<string, bool> pressed,
        int step,
        ICollection<int> reclaimedArts,
        Func<int, bool> artUsable)
    {
        if (ViewingCategories)
        {
            var sound = MenuSound.None;
            if (step != 0) { Cursor = (Cursor + step + 10) % 10; sound = MenuSound.Change; }
            if (pressed("ps_circle"))
            {
                Category = Cursor + 1;
                ViewingCategories = false;
                Cursor = CategoryArts(Category, reclaimedArts).Count;
                return new(ArtsAction.Stay, MenuSound.Select);
            }
            if (pressed("ps_triangle") || pressed("ps_cross"))
            {
                ViewingCategories = false;
                Cursor = CategoryArts(Category, reclaimedArts).Count;
                return new(ArtsAction.Stay, MenuSound.Leave);
            }
            return new(ArtsAction.Stay, sound);
        }
        var arts = CategoryArts(Category, reclaimedArts);
        int rows = arts.Count + 1;
        var artSound = MenuSound.None;
        if (step != 0) { Cursor = (Cursor + step + rows) % rows; artSound = MenuSound.Change; }
        if (pressed("ps_circle"))
        {
            if (Cursor == arts.Count)
            {
                ViewingCategories = true;
                Cursor = 0;
                return new(ArtsAction.Stay, MenuSound.Select);
            }
            if (!artUsable(arts[Cursor])) return new(ArtsAction.Stay, MenuSound.Invalid);
            return new(ArtsAction.UseArt, MenuSound.Select, arts[Cursor]);
        }
        if (pressed("ps_triangle") || pressed("ps_cross"))
            return new(ArtsAction.LeavePage, MenuSound.Leave);
        return new(ArtsAction.Stay, artSound);
    }
}

/// <summary>
/// Portable MENU2 Battle Abilities assignment state machine: CHAIN/DEFENSE kind choice and
/// Circle/Triangle/Square slot binding with deduplication.
/// </summary>
public sealed class AbilitiesMenuState
{
    private static readonly string[] SlotButtons = { "ps_circle", "ps_triangle", "ps_square" };

    public int Kind { get; set; } = -1;
    public int Cursor { get; set; }

    public static List<int> KindAbilities(int kind, IEnumerable<int> knownAbilities)
    {
        var list = new List<int>();
        foreach (int id in knownAbilities)
            if (kind == 0 ? id is >= 22 and < 40 : id is >= 40 and <= 53)
                list.Add(id);
        return list;
    }

    public (bool LeavePage, MenuSound Sound) Step(
        Func<string, bool> pressed,
        int step,
        Func<int, IReadOnlyList<int>> kindAbilities,
        int[] chainSlots,
        int[] defenseSlots)
    {
        if (Kind < 0)
        {
            var sound = MenuSound.None;
            if (step != 0) { Cursor = 1 - Cursor; sound = MenuSound.Change; }
            if (pressed("ps_circle"))
            {
                if (kindAbilities(Cursor).Count == 0) return (false, MenuSound.Invalid);
                Kind = Cursor;
                Cursor = 0;
                return (false, MenuSound.Select);
            }
            if (pressed("ps_triangle") || pressed("ps_cross"))
                return (true, MenuSound.Leave);
            return (false, sound);
        }

        var list = kindAbilities(Kind);
        var listSound = MenuSound.None;
        if (list.Count > 1 && step != 0)
        {
            Cursor = (Cursor + step + list.Count) % list.Count;
            listSound = MenuSound.Change;
        }
        var slots = Kind == 0 ? chainSlots : defenseSlots;
        for (int b = 0; b < 3 && list.Count > 0; b++)
        {
            if (!pressed(SlotButtons[b])) continue;
            int id = list[Math.Min(Cursor, list.Count - 1)];
            for (int other = 0; other < 3; other++) if (slots[other] == id) slots[other] = 0;
            slots[b] = id;
            listSound = MenuSound.Select;
            break;
        }
        if (pressed("ps_cross"))
        {
            Cursor = Kind;
            Kind = -1;
            return (false, MenuSound.Leave);
        }
        return (false, listSound);
    }
}
