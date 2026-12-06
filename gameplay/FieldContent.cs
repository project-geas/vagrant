// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Wol.Engine.Imaging;
using Wol.Engine.Models;
using Wol.Games.Vagrant.Installation;

namespace Wol.Games.Vagrant.Runtime;

/// <summary>
/// The field's content, decoded from the player's verified disc files as the game needs it, as the retail game
/// decodes them when it loads a room: rooms (MAP/ZONEnnn.ZND and its MPDs), their events and the event files they
/// chain to, characters with their animation sets, weapons, visual effects, overlays, the menus' data, and which
/// bank each sound and music piece plays from. Everything is decoded once per session and kept.
/// </summary>
public sealed class FieldContent : Wol.Games.Vagrant.Battle.IBattlePlannerRules
{
    /// <summary>The model-alias byte table in BATTLE.PRG (loaded at 0x80068800), one entry per model id.</summary>
    private const long ModelAliases = 0x800E8960;
    /// <summary>BATTLE.PRG's byte table of which of a weapon's seven palettes each material is drawn with.</summary>
    private const long MaterialPalettes = 0x800E8FC8;
    // Sound driver tables in the verified US executable (SLUS_010.40, loaded at 0x80010000 after a 2048-byte header).
    private const long MusicSectors = 0x8004A6C0, SoundFileMap = 0x8004B1B0, SoundSectors = 0x8004A530, EffectSectors = 0x8004A9E0;
    private const int ScriptLengthsAt = 0x80A98, SwingSounds = 0x80ADC;    // BATTLE.PRG 0x800E9298 and 0x800E92DC
    private const int TrailColours = 0x83AE8;    // BATTLE.PRG 0x800EC2E8
    private const int CrateCollapse = 0x80A38;   // BATTLE.PRG 0x800E9238
    private const int CrateRepulsion = 0x809AC; // BATTLE.PRG 0x800E91AC
    private const int StatusWeights = 0x13D0;    // BATTLE.PRG 0x80069BD0
    private const int StatusRules = 0x3F6CC;     // SLUS_010.40 0x8004EECC
    private const int SineTable = 0x30A10;       // SLUS_010.40 0x80040210
    private const int ArctangentTable = 0x31214; // SLUS_010.40 0x80040A14
    private const int RootTable = 0x31418;       // SLUS_010.40 0x80040C18
    private const int InverseRootTable = 0x31598; // SLUS_010.40 0x80040D98
    private const int Relations = 0x140C;        // BATTLE.PRG 0x80069C0C
    private const int SightRanges = 0x141C;      // BATTLE.PRG 0x80069C1C
    private const int ViewCones = 0x88FB8;       // BATTLE.PRG 0x800F17B8
    private const int TurnRates = 0x88FD8;       // BATTLE.PRG 0x800F17D8
    private const int WanderTimes = 0x143C;      // BATTLE.PRG 0x80069C3C
    private const int PatrolOdds = 0x1408;       // BATTLE.PRG 0x80069C08
    private const int PlanHorizons = 0x13F0;     // BATTLE.PRG 0x80069BF0 and the kept counts at 0x80069BFC
    private const int SwoopSteps = 0x88FDC;      // BATTLE.PRG 0x800F17DC
    private const int StatusGroups = 0x13BC;     // BATTLE.PRG 0x80069BBC
    private const int PhantomShares = 0x7FAF4;   // BATTLE.PRG 0x800E82F4
    private const int CrippledBits = 0x7FA00;    // BATTLE.PRG 0x800E8200
    private const int TargetKinds = 0x7F994;     // BATTLE.PRG 0x800E8194, then 0x800E81B4, 0x800E81C4 and 0x800E81D4
    private const int NoticePieces = 0x944, NoticeValues = 0x97C, NoticeColours = 0xB94;   // BATTLE.PRG 0x80069144, 0x8006917C, 0x80069394

    /// <summary>Every file the installation keeps from the disc, by path, with the sector it starts at.</summary>
    private readonly Dictionary<string, long> _sectors = new(StringComparer.Ordinal);
    private readonly Dictionary<long, string> _paths = new();
    private readonly IAssetBackend _backend;
    private readonly string _disc;
    private readonly byte[] _battle, _executable;
    private readonly Dictionary<string, JsonObject?> _data = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RasterImage> _images = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (JsonObject Definition, byte[] Model)?> _characters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _weapons = new(StringComparer.Ordinal);
    /// <summary>The zone unit file (ZUD) that carries a room character's model and animations, by model id.</summary>
    private readonly Dictionary<int, string> _units = new();
    /// <summary>The battle animation set a character fights with: OBJ/&lt;model&gt;_BTn.SEQ for its weapon's category n.</summary>
    private readonly Dictionary<int, string> _battleSets = new();
    /// <summary>Each room's own sound bank, by "zzzmm".</summary>
    private readonly Dictionary<string, byte[]> _roomBanks = new(StringComparer.Ordinal);
    /// <summary>The event sound banks an event file starts with: those of the room or event that first leads to it.</summary>
    private readonly Dictionary<string, (int[] Slots, int Selected, int[] Animations, int AnimationSelected)> _parentBanks = new(StringComparer.Ordinal);

    /// <summary>
    /// Where what is decoded slowly (rooms, rigs) is kept between sessions, under this build's identity so that a new
    /// build decodes afresh; older builds' folders are removed. Null when it cannot be written.
    /// </summary>
    private readonly string? _cache;

    /// <summary>The enabled content packs, whose game files the game reads in place of the installed ones; null for none.</summary>
    private readonly Wol.Engine.Install.ContentPackSet? _packs;

    /// <summary>The installation at <paramref name="root"/> (see <see cref="RetailInstallation"/>), read through the
    /// enabled <paramref name="packs"/>.</summary>
    public FieldContent(string root, IAssetBackend backend, Wol.Engine.Install.ContentPackSet? packs = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _packs = packs;
        var installation = new RetailInstallation(root);
        if (!File.Exists(installation.RecordPath)) throw new FileNotFoundException("Vagrant Story has not been installed from your disc yet.");
        var record = JsonNode.Parse(File.ReadAllText(installation.RecordPath)) as JsonObject;
        if ((string?)record?["volume"] != RetailDisc.VolumeIdentifier || record["sectors"] is not JsonObject sectors)
            throw new InvalidDataException("The installation is incomplete. Install from your disc again.");
        foreach (var (path, sector) in sectors)
        {
            _sectors[path] = (long)sector!;
            _paths[(long)sector!] = path;
        }
        _disc = installation.DiscPath;
        _cache = Cache(installation.CachePath, packs?.Fingerprint ?? "");
        _battle = Read("BATTLE/BATTLE.PRG");
        _executable = Read("SLUS_010.40");
        // Ashley fights with her weapon's battle set (she has every category's, below).
        _battleSets[0] = BattleSet(0, Data("player")!["weapon"]!);
    }

    /// <summary>
    /// Under each build and backend's folder, one folder per enabled pack set (<c>disc</c> with none): what is decoded from a pack's
    /// files is kept apart from what is decoded from the disc's, so enabling or disabling a pack never serves the other.
    /// </summary>
    private string? Cache(string root, string packs)
    {
        try
        {
            string build = typeof(FieldContent).Assembly.ManifestModule.ModuleVersionId.ToString("N")
                + typeof(RasterImage).Assembly.ManifestModule.ModuleVersionId.ToString("N");
            Directory.CreateDirectory(Path.Combine(root, build));
            // Older builds' folders (named by their build identity, all hex) go; other folders here (a pack's intro movie) stay.
            foreach (string old in Directory.GetDirectories(root))
                if (Path.GetFileName(old) is var other && other != build && other.All(Uri.IsHexDigit)) Directory.Delete(old, true);
            string backend = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(_backend.CacheIdentity)));
            string folder = Path.Combine(root, build, backend, packs.Length == 0 ? "disc" : "packs-" + packs);
            Directory.CreateDirectory(folder);
            return folder;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>The disc files already checked against the retail digest, as they stood when checked.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, DateTime Written)> Checked = new(StringComparer.Ordinal);

    /// <summary>
    /// A disc file as the game reads it: an enabled pack's file for that path, or the installation's, rejected unless it
    /// is still the retail file: a Form 1 file by its digest, a streamed one (its raw sectors) by the digest of each
    /// sector past its address header.
    /// </summary>
    public string DiscFile(string path)
    {
        // An enabled pack's game file stands in for the installed one (the set verified it when it scanned the pack).
        if (_packs?.Replacement("disc/" + path) is { } replacement)
            return _sectors.ContainsKey(path) ? replacement.Path : throw new InvalidDataException($"The installation is missing {path}. Install from your disc again.");
        string file = Path.Combine(_disc, path);
        var info = new FileInfo(file);
        if (!_sectors.ContainsKey(path) || !info.Exists) throw new InvalidDataException($"The installation is missing {path}. Install from your disc again.");
        if (Checked.TryGetValue(file, out var seen) && seen == (info.Length, info.LastWriteTimeUtc)) return file;
        string digest;
        if (RetailDisc.Catalog.StreamDigests.TryGetValue(path, out var stream))
        {
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            byte[] raw = System.IO.File.ReadAllBytes(file);
            int size = Wol.Engine.PS1.PlayStationDisc.RawSectorSize;
            for (int at = 0; at + size <= raw.Length; at += size) hash.AppendData(raw, at + 16, size - 16);
            digest = raw.Length % size == 0 && Convert.ToHexStringLower(hash.GetHashAndReset()) == stream ? stream : "";
        }
        else digest = RetailDisc.Catalog.FileDigests.GetValueOrDefault(path, "-") is var expected && Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.IO.File.ReadAllBytes(file))) == expected ? expected : "";
        if (digest.Length == 0) throw new InvalidDataException($"The installed {path} is damaged. Install from your disc again.");
        Checked[file] = (info.Length, info.LastWriteTimeUtc);
        return file;
    }

    /// <summary>A verified disc file's bytes.</summary>
    public byte[] Read(string path) => System.IO.File.ReadAllBytes(DiscFile(path));

    private bool Exists(string path) => _sectors.ContainsKey(path);

    private string PathAt(long sector) => _paths.TryGetValue(sector, out var path) ? path : throw new InvalidDataException($"No file on the disc starts at sector {sector}.");

    private long Word(long address) => BitConverter.ToUInt32(_executable, (int)(2048 + address - 0x80010000));
    private int Byte(long address) => _executable[(int)(2048 + address - 0x80010000)];

    /// <summary>A fighter's battle set: by its weapon's category in hex, or A, bare-handed, with no weapon.</summary>
    private static string BattleSet(int model, JsonNode weapon)
    {
        int category = (int)weapon["model"]! == 0 ? 10 : (int)weapon["category"]!;
        return $"OBJ/{model:X2}_BT{category:X}.SEQ";
    }

    /// <summary>Names a fighter's weapon model in its material's palette; empty without one.</summary>
    private string WeaponAsset(JsonNode weapon)
    {
        int model = (int)weapon["model"]!, palette = _battle[(int)(MaterialPalettes - 0x80068800) + (int)weapon["material"]!];
        if (model <= 0 || !Exists($"OBJ/{model:X2}.WEP")) return "";
        return $"weapon_{model:X2}_{palette}";
    }

    /// <summary>
    /// A document by its installed name: a room ("field_…"), an event ("event_…"), an effect ("effect_nnn"), or
    /// the menus' and inventory's data. Null when the disc has no such thing.
    /// </summary>
    public JsonObject? Data(string name)
    {
        if (_data.TryGetValue(name, out var known)) return known;
        JsonObject? document = name switch
        {
            _ when name.StartsWith("field_", StringComparison.Ordinal) => Room(name["field_".Length..]),
            _ when name.StartsWith("event_", StringComparison.Ordinal) => Event(name["event_".Length..]),
            _ when name.StartsWith("effect_", StringComparison.Ordinal) && int.TryParse(name["effect_".Length..], out int id) => Effect(id),
            _ when name.StartsWith("area_", StringComparison.Ordinal) && name != "area_names" && int.TryParse(name["area_".Length..], out int scene) =>
                Exists($"SMALL/SCEN{scene:d3}.ARM") ? AreaMapConversion.Export(Read($"SMALL/SCEN{scene:d3}.ARM")) : null,
            "area_names" => new JsonObject { ["list"] = AreaMapConversion.Names(Read("MENU/MENU5.PRG")) },
            "title_layout" => new TitleConversion(Read("TITLE/TITLE.PRG")).Export(_images),
            "dialogue_font" => new DialogueConversion(Read("BATTLE/SYSTEM.DAT"), _battle).Export(_images),
            "system_font" => new DialogueConversion(Read("BATTLE/SYSTEM.DAT"), _battle).ExportPlain(_images),
            "dialogue_balloons" => new DialogueConversion(Read("BATTLE/SYSTEM.DAT"), _battle).Balloons(_images),
            "battle_text" => new DialogueConversion(Read("BATTLE/SYSTEM.DAT"), _battle).ExportBattleText(_executable),
            "hud" => new HudConversion(Read("BATTLE/SYSTEM.DAT"), _battle).Export(_images),
            "map_menu" => MapMenu(),
            "inventory" => Inventory(),
            "player" => Player(),
            "item_names" => new JsonObject { ["list"] = InventoryConversion.Names(Read("MENU/ITEMNAME.BIN")) },
            "item_help" => new JsonObject { ["list"] = InventoryConversion.Help(Read("MENU/ITEMHELP.BIN")) },
            // SETUP's pages (MENU/MENU12.BIN, laid out as ITEMHELP.BIN is): their words, help and refusals.
            "setup_menu" => new JsonObject { ["list"] = InventoryConversion.Help(Read("MENU/MENU12.BIN")) },
            // MENU8's weapon naming commands, confirmation and 14 by 9 keyboard (0x80105db4).
            "name_menu" => new JsonObject { ["strings"] = InventoryConversion.MenuStrings(Read("MENU/MENU8.PRG"), 0x35B4) },
            "gadget_bag" => InventoryConversion.GadgetBag(Read("MENU/MENUB.PRG")),
            // OPTIONS' words (MENU/MENU8.PRG, loaded at 0x80102800; its string table at 0x80105558, file offset 0x2D58): each setting's name
            // and help, then each setting's choices with their help (WEAPON STATUS 4 and 5 with ON and OFF at 30 to 33,
            // ARMOR STATUS 6 and 7 with 34 to 37; 0x80102c0c and 0x80102dbc).
            "options_menu" => new JsonObject { ["strings"] = InventoryConversion.MenuStrings(Read("MENU/MENU8.PRG"), 0x2D58) },
            "item_menu" => ItemMenu(),
            "equip_labels" => InventoryConversion.EquipLabels(Read("MENU/MAINMENU.PRG")),
            "container_menu" => InventoryConversion.ContainerMenu(Read("MENU/MENUD.PRG")),
            "memory_card" => MemoryCard(),
            "results" => Results(),
            "consumables" => InventoryConversion.Consumables(Read("MENU/MAINMENU.PRG"), _executable),
            "abilities" => InventoryConversion.Abilities(_executable),
            "spells" => InventoryConversion.Spells(_executable),
            "trap_actions" => InventoryConversion.TrapActions(_executable),
            "battle_abilities" => InventoryConversion.BattleAbilitiesMenu(Read("MENU/MENU2.PRG"), _executable),
            "break_arts" => InventoryConversion.BreakArtsMenu(Read("MENU/MENU1.PRG")),
            "status_menu" => InventoryConversion.StatusMenu(Read("MENU/MENU4.PRG"), _battle),
            "magic_menu" => InventoryConversion.MagicMenu(Read("MENU/MENU0.PRG"), _battle),
            "combining" => Combining(),
            "manual" => Manual(),
            "ending" => Ending(),
            _ => null,
        };
        if (document != null) document = JsonNode.Parse(document.ToJsonString())?.AsObject();
        _data[name] = document;
        return document;
    }

    /// <summary>An image a document names (room textures, effect atlases, manual pictures, illustrations, overlay layers).</summary>
    public RasterImage? Image(string name)
    {
        if (_images.TryGetValue(name, out var image)) return image;
        // Images come with the document that names them.
        // A room's are "field_zzzz_mmm.key", "field_zzzz_mmm.sky" and "field_zzzz_mmm_key_framesn".
        if (name.StartsWith("field_", StringComparison.Ordinal) && Cached(name + ".image") is { } encoded && System.IO.File.Exists(encoded))
        {
            return _images[name] = _backend.DecodeImage(System.IO.File.ReadAllBytes(encoded));
        }
        if (name.StartsWith("field_", StringComparison.Ordinal) && name.Length >= 14) Data(name[..14]);
        else if (name.StartsWith("effect_", StringComparison.Ordinal)) Data(name[..10]);
        else if (name.StartsWith("manual_", StringComparison.Ordinal)) Data("manual");
        else if (name.StartsWith("hud_page_", StringComparison.Ordinal) && int.TryParse(name["hud_page_".Length..], out int clut))
            _images[name] = new HudConversion(Read("BATTLE/SYSTEM.DAT"), _battle).Page(clut);
        else if (name.StartsWith("hud_second_", StringComparison.Ordinal) && name["hud_second_".Length..].Split('_') is [var px, var py] && int.TryParse(px, out int secondX) && int.TryParse(py, out int secondY))
            _images[name] = new HudConversion(Read("BATTLE/SYSTEM.DAT"), _battle).SecondPage(secondX, secondY);
        else if (name.StartsWith("hud_", StringComparison.Ordinal)) Data("hud");
        else if (name is "publisher" or "developer" || name.StartsWith("title_", StringComparison.Ordinal)) Data("title_layout");
        else if (name == "loading") _images[name] = TitleConversion.Loading(_executable);
        else if (name == "dialogue_font_image") Data("dialogue_font");
        else if (name == "system_font_image") Data("system_font");
        else if (name == "dialogue_paper") Data("dialogue_balloons");
        else if (name == "item_menu_backdrop") Data("item_menu");
        else if (name == "map_backdrop") Data("map_menu");
        else if (name == "memory_card_pictures") Data("memory_card");
        else if (name.StartsWith("overlay_", StringComparison.Ordinal) && int.TryParse(name[8..11], out int overlay)) Overlay(overlay);
        return _images.GetValueOrDefault(name);
    }

    /// <summary>
    /// The item menu (MENU3.PRG): its strings (the table at 0x6BB8: the categories WEAPONS to OPTIONS, EQUIP and SETUP
    /// with their help, the equip headers, NONE, "Nothing equipped." and the refusals) and the crystal backdrop it
    /// stands on (MENU/MENUBG.BIN, <see cref="InventoryConversion.Backdrop"/>).
    /// </summary>
    /// <summary>The map screen (MENU5.PRG) and its backdrop (MENU/MAPBG.BIN, <see cref="AreaMapConversion.Backdrop"/>).</summary>
    private JsonObject MapMenu()
    {
        _images["map_backdrop"] = AreaMapConversion.Backdrop(Read("MENU/MAPBG.BIN"));
        return AreaMapConversion.Menu(Read("MENU/MENU5.PRG"));
    }

    private JsonObject ItemMenu()
    {
        _images["item_menu_backdrop"] = InventoryConversion.Backdrop(Read("MENU/MENUBG.BIN"));
        return new JsonObject { ["strings"] = InventoryConversion.MenuStrings(Read("MENU/MENU3.PRG"), 0x6BB8), ["backdrop"] = "item_menu_backdrop" };
    }

    /// <summary>The memory card screens' text, tables and save pictures (<see cref="MemoryCardConversion"/>).</summary>
    private JsonObject MemoryCard()
    {
        _images["memory_card_pictures"] = MemoryCardConversion.Pictures(Read("MENU/SPMCIMG.BIN"), Read("MENU/MCDATA.BIN"));
        return MemoryCardConversion.Export(Read("MENU/MCMAN.BIN"), _executable, _battle, Read("MENU/MENU7.PRG"));
    }

    /// <summary>The CONGRATULATIONS screen's tables (<see cref="ResultsConversion"/>); its lettering is SMALL/RANK.DIS as the disc holds it.</summary>
    private JsonObject Results()
    {
        return ResultsConversion.Export(Read("MENU/MENUF.PRG"));
    }

    private JsonObject Inventory()
    {
        // New Game gives her the inventory in TITLE.PRG; her equipped weapon's blade carries its material.
        var inventory = new InventoryConversion(Read("TITLE/TITLE.PRG")).Export();
        foreach (var blade in inventory["blades"]!.AsArray()) blade!["asset"] = WeaponAsset(blade);
        foreach (var piece in inventory["armour"]!.AsArray())
            if ((int)piece!["id"]! is >= 127 and <= 142) piece["asset"] = WeaponAsset(piece);
        return inventory;
    }

    private JsonObject Player()
    {
        // Ashley, the player, is model 0 in every room; no event creates her. Her starting record is in INITBTL.PRG.
        var player = MapConversion.CharacterRecord(Read("BATTLE/INITBTL.PRG"), MapConversion.AshleyRecord);
        var inventory = Data("inventory")!;
        foreach (var weapon in inventory["weapons"]!.AsArray())
        {
            if (!(bool)weapon!["equipped"]!) continue;
            foreach (var blade in inventory["blades"]!.AsArray())
                if ((int)blade!["slot"]! == (int)weapon["blade"]!) player["weapon"]!["material"] = (int)blade["material"]!;
        }
        player["weapon"]!["asset"] = WeaponAsset(player["weapon"]!);
        return player;
    }

    private JsonObject Combining()
    {
        // Combining makes blades of any kind in any metal; the field names their models by the material's palette.
        var combining = InventoryConversion.Combining(Read("MENU/BLADE.SYD"), Read("MENU/MENUC.PRG"), _executable, Read("MENU/SHIELD.SYD"), Read("MENU/ARMOR.SYD"));
        var palettes = new JsonArray();
        for (int material = 0; material < 8; material++) palettes.Add((int)_battle[(int)(MaterialPalettes - 0x80068800) + material]);
        combining["palettes"] = palettes;
        return combining;
    }

    private JsonObject Manual()
    {
        // The Quick Manual's topics (SMALL/HELP01.HF0 to HELP14.HF0).
        var topics = new JsonArray();
        for (int topic = 1; topic <= ManualConversion.Topics; topic++)
            topics.Add(ManualConversion.Export(Read($"SMALL/HELP{topic:d2}.HF0"), Read($"SMALL/HELP{topic:d2}.HF1"), $"manual_{topic:d2}", _images));
        return new JsonObject { ["topics"] = topics };
    }

    private JsonObject Ending()
    {
        // The ending runs ENDING.PRG itself (see Scenes.Ending.Ending), with the illustrations it unpacks; its closing
        // CONGRATULATIONS screen is ENDING.PRG's copy of MENUF's.
        for (int n = EndingConversion.FirstIllustration; n <= EndingConversion.LastIllustration; n++) Read($"ENDING/ILLUST{n:d2}.BIN");
        return new JsonObject { ["program"] = "ENDING/ENDING.PRG", ["results"] = ResultsConversion.Export(Read("ENDING/ENDING.PRG"), true) };
    }

    /// <summary>Every room the disc has, by name ("z001_m00"): each zone's maps, in its list's order.</summary>
    public List<string> RoomNames()
    {
        var names = new List<string>();
        for (int zone = 0; zone < 1000; zone++)
            for (int map = 0; HasRoom(zone, map); map++) names.Add($"z{zone:d3}_m{map:d2}");
        return names;
    }

    /// <summary>
    /// Decodes a room into the cache, then lets go of it again, so that preparing every room does not hold them all.
    /// </summary>
    public void CacheRoom(string name)
    {
        Data("field_" + name);
        foreach (var key in new List<string>(_images.Keys))
            if (key.StartsWith("field_" + name, StringComparison.Ordinal)) _images.Remove(key);
        _data.Remove("field_" + name);
        _rooms.Remove(name);
    }

    /// <summary>A file in the cache by name (rooms and their pictures under rooms/); null without a cache.</summary>
    private string? Cached(string name) => _cache == null ? null : Path.Combine(_cache, name.StartsWith("field_", StringComparison.Ordinal) ? "rooms" : "", name);

    /// <summary>Writes a cache file whole or not at all, so that a session stopped while writing leaves nothing half made.</summary>
    private static void Keep(string file, Action<string> write)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string partial = file + "." + Guid.NewGuid().ToString("N") + ".partial";
        write(partial);
        System.IO.File.Move(partial, file, true);
    }

    /// <summary>Whether a room loads quickly: it, and the rig of each of its characters, already in the cache.</summary>
    public bool IsCached(int zone, int map)
    {
        string room = $"field_z{zone:d3}_m{map:d2}";
        if (Cached(room + ".json") is not { } file || !System.IO.File.Exists(file) || _cache == null) return false;
        var document = JsonNode.Parse(System.IO.File.ReadAllBytes(file));
        foreach (int character in new[] { 0 }.Concat(System.Linq.Enumerable.Select(System.Linq.Enumerable.Where(document?["room_actors"]?.AsArray() ?? new JsonArray(), actor => !(bool)(actor?["virtual"] ?? false)), actor => (int)actor!["character"]!)))
            if (Directory.GetFiles(_cache, $"character_{character:X2}_*.model").Length == 0) return false;
        return true;
    }

    /// <summary>Whether the disc has a room: its zone, and a map of that index in the zone's list with a file.</summary>
    public bool HasRoom(int zone, int map)
    {
        if (!Exists($"MAP/ZONE{zone:d3}.ZND")) return false;
        byte[] znd = Read($"MAP/ZONE{zone:d3}.ZND");
        // A slot of the zone's room list with no sector is empty (ZONE000 lists such a room).
        return map >= 0 && map < BitConverter.ToInt32(znd, 4) / 8 && BitConverter.ToUInt32(znd, BitConverter.ToInt32(znd, 0) + map * 8) != 0;
    }

    private readonly Dictionary<string, MapConversion> _rooms = new(StringComparer.Ordinal);

    /// <summary>A room ("zzz_mmm" as "z001_m00") as the field's document; its textures go to the images.</summary>
    private JsonObject? Room(string name)
    {
        if (name.Length != 8 || !int.TryParse(name[1..4], out int zone) || !int.TryParse(name[6..8], out int map) || !HasRoom(zone, map)) return null;
        byte[] znd = Read($"MAP/ZONE{zone:d3}.ZND");
        int mpdList = BitConverter.ToInt32(znd, 0);
        string mpdPath = PathAt(BitConverter.ToUInt32(znd, mpdList + map * 8));
        byte[] mpd = Read(mpdPath);
        var room = new MapConversion("field_" + name, znd, mpd);
        // A room in the cache is read as it was made; what its decoding leaves behind (the room for its local events
        // and sound bank, its characters' unit files and battle sets) is made again from it.
        if (Cached($"field_{name}.json") is { } cachedRoom && System.IO.File.Exists(cachedRoom) && JsonNode.Parse(System.IO.File.ReadAllBytes(cachedRoom)) is JsonObject kept)
        {
            _rooms[name] = room;
            _roomBanks[$"{zone:d3}{map:d2}"] = room.SoundBank;
            foreach (var actor in kept["room_actors"]!.AsArray())
            {
                if ((bool)(actor!["virtual"] ?? false)) continue;
                int character = (int)actor!["character"]!;
                _units.TryAdd(character, PathAt((uint)(long)actor["unit_sector"]!));
                _battleSets.TryAdd(character, BattleSet(character, actor["stats"]!["weapon"]!));
            }
            return kept;
        }
        room.AddObjects(_battle);
        // A room's sky is BG/<map number>OP01A, where the disc has one.
        string sky = $"BG/{Path.GetFileNameWithoutExtension(mpdPath)[3..]}OP01A";
        if (Exists(sky + ".TIM")) room.AddSky(Read(sky + ".TIM"), Read(sky + ".FAR"));
        var document = room.Export(_images);
        _rooms[name] = room;
        _roomBanks[$"{zone:d3}{map:d2}"] = room.SoundBank;
        foreach (var actor in document["room_actors"]!.AsArray())
        {
            if ((bool)(actor!["virtual"] ?? false)) continue;
            int character = (int)actor!["character"]!;
            _units.TryAdd(character, PathAt((uint)(long)actor["unit_sector"]!));
            _battleSets.TryAdd(character, BattleSet(character, actor["stats"]!["weapon"]!));
            actor["stats"]!["weapon"]!["asset"] = WeaponAsset(actor["stats"]!["weapon"]!);
            if (actor["stats"]!["shield"] is { } carried && (int)carried["id"]! != 0) carried["asset"] = WeaponAsset(carried);
            // What it drops can be taken up, in its material.
            if (actor["stats"]!["drops"]?["weapon"]?["blade"] is { } dropped) dropped["asset"] = WeaponAsset(dropped);
            if (actor["stats"]!["drops"]?["shield"]?["record"] is { } droppedShield) droppedShield["asset"] = WeaponAsset(droppedShield);
        }
        // Every blade a chest holds can be taken up, in its material.
        foreach (var chest in document["chests"]!.AsArray())
        {
            var loot = chest!["loot"]!;
            if (loot["weapon"]?["blade"] is { } assembled) assembled["asset"] = WeaponAsset(assembled);
            if (loot["blade"] is { } blade) blade["asset"] = WeaponAsset(blade);
            // Shields are weapon models too (OBJ/60.WEP to 6F.WEP), held on the shield mount.
            if (loot["shield"] is { } shield) shield["asset"] = WeaponAsset(shield);
        }
        // The zone loads its music (ZND byte 24) into music slot 3 before the room's event starts.
        int music = znd[24];
        if (music != 0) document["music"] = new JsonObject { ["3"] = $"music_{music:d3}" };
        if (Cached($"field_{name}.json") is { } cache)
        {
            foreach (var (key, image) in _images)
                if (key.StartsWith("field_" + name, StringComparison.Ordinal)) Keep(Cached(key + ".image")!, partial => System.IO.File.WriteAllBytes(partial, _backend.EncodeImage(image)));
            Keep(cache, partial => System.IO.File.WriteAllText(partial, document.ToJsonString()));
        }
        return document;
    }

    /// <summary>
    /// An event: a room's own script section ("z001_m00"), one of its local events ("z001_m00_l0") or an event
    /// file ("evt0001"). Event files, local events and rooms an event changes to start with the sound banks and
    /// animation sets of the room or event that first leads to them.
    /// </summary>
    private JsonObject? Event(string name)
    {
        byte[] data;
        int offset;
        (int[] Slots, int Selected, int[] Animations, int AnimationSelected)? banks = _parentBanks.TryGetValue(name, out var inherited) ? inherited : null;
        if (name.StartsWith("evt", StringComparison.Ordinal))
        {
            string path = $"EVENT/{name[3..]}.EVT";
            if (!Exists(path)) return null;
            (data, offset) = (Read(path), 0);
        }
        else
        {
            string roomName = name[..8];
            if (Data("field_" + roomName) is not { } document) return null;
            var room = _rooms[roomName];
            byte[] znd = Read($"MAP/ZONE{int.Parse(roomName[1..4]):d3}.ZND");
            data = Read(PathAt(BitConverter.ToUInt32(znd, BitConverter.ToInt32(znd, 0) + int.Parse(roomName[6..8]) * 8)));
            if (name.Length > 8)
            {
                // A local event plays with the banks the room's script left.
                if (!_parentBanks.TryGetValue(name, out var roomBanks)) Data("event_" + roomName);
                banks = _parentBanks.TryGetValue(name, out roomBanks) ? roomBanks : null;
                offset = room.LocalEvent(int.Parse(name[10..]));
            }
            // The script section (offset and length at 16 and 20); a room without one has an empty event.
            else offset = BitConverter.ToUInt32(data, 20) < 0x12 ? -1 : (int)BitConverter.ToUInt32(data, 16);
        }
        var conversion = new EventConversion(name, data, offset, _battle, banks);
        var converted = conversion.Export();
        // Weapon models events hand to characters are in material 0, as retail loads them.
        void WeaponModels(JsonNode? node)
        {
            if (node is JsonArray array) foreach (var item in array) WeaponModels(item);
            if (node is not JsonObject entry) return;
            if (entry["type"] is JsonValue type && type.TryGetValue(out string? command) && command == "actor.weapon_model" && entry["args"]?["model"] is { } model)
                entry["args"]!["asset"] = WeaponAsset(new JsonObject { ["model"] = (int)model, ["material"] = 0 });
            foreach (var (_, child) in entry) WeaponModels(child);
        }
        WeaponModels(converted["events"]);
        // The events it leads to start with its banks: its chains, and for a room, the events its conditions start.
        foreach (var value in converted["chains"]!.AsArray()) _parentBanks.TryAdd($"evt{(int)value!:d4}", conversion.SoundBanks);
        // A room an event changes to starts its own script with the banks and animation sets the event left: retail
        // keeps them across the change (map017's local event loads E016.ESQ for Ashley's rise in map022). A room
        // script already converted without them is converted again.
        foreach (var value in converted["transitions"]!.AsArray())
        {
            int zone = (int)value!["zone"]!;
            if (zone == 0 && !name.StartsWith('z')) continue;
            string room = $"z{(zone == 0 ? int.Parse(name[1..4]) : zone):d3}_m{(int)value["map"]!:d2}";
            if (_parentBanks.TryAdd(room, conversion.SoundBanks)) _data.Remove("event_" + room);
        }
        if (name.Length == 8 && Data("field_" + name) is { } roomDocument)
            foreach (var condition in roomDocument["conditions"]!.AsArray())
            {
                int id = (int)condition!["event"]!;
                _parentBanks.TryAdd((bool)condition["local"]! ? $"{name}_l{id}" : $"evt{id:d4}", conversion.SoundBanks);
            }
        return converted;
    }

    /// <summary>A visual effect (EFFECT/Ennn.P with its textures and palettes): its blocks, with its atlas among the images.</summary>
    private JsonObject? Effect(int id) =>
        id is < 0 or >= 320 ? null : EffectConversion.Export(id, path => Exists(path) ? Read(path) : null, $"effect_{id:d3}", _images);

    /// <summary>A full-screen overlay's layers, their images among the images.</summary>
    public JsonObject Overlay(int id)
    {
        string name = $"overlay_{id:d3}";
        if (_data.TryGetValue(name, out var known)) return known!;
        var overlay = new OverlayConversion(name, Read(OverlayConversion.PathFor(PathAt, _battle, id))).Export(_images);
        _data[name] = overlay;
        return overlay;
    }

    /// <summary>The weapons' swing sounds, by category (BATTLE.PRG 0x800E92DC; 0 also for a sheathed weapon).</summary>
    public int[] SwingSoundIds()
    {
        var swings = new int[16];
        for (int category = 0; category < 16; category++) swings[category] = _battle[SwingSounds + category];
        return swings;
    }

    /// <summary>
    /// A broken crate's collapse (BATTLE.PRG motion 247, 0x800b1308): for each of its 15 steps, how far it moves down
    /// (y down; 0x800E9238) and its x, y and z scale, 64 a whole (0x800E9248, 0x800E9258, 0x800E9268), signed bytes.
    /// </summary>
    public (int Down, int X, int Y, int Z)[] CrateCollapseSteps()
    {
        var steps = new (int, int, int, int)[15];
        for (int i = 0; i < 15; i++)
            steps[i] = ((sbyte)_battle[CrateCollapse + i], (sbyte)_battle[CrateCollapse + 16 + i], (sbyte)_battle[CrateCollapse + 32 + i], (sbyte)_battle[CrateCollapse + 48 + i]);
        return steps;
    }

    /// <summary>Magnetic repulsion, motion 253 (0x800b101c): steps 1 through 14 of the signed Y and
    /// three rotation increments at 0x800E91AC..0x800E91DC. Rotation uses 4096 units per turn.</summary>
    public (int Down, int X, int Y, int Z)[] CrateRepulsionSteps()
    {
        var steps = new (int, int, int, int)[14];
        for (int i = 0; i < steps.Length; i++)
            steps[i] = ((sbyte)_battle[CrateRepulsion + i + 1], (sbyte)_battle[CrateRepulsion + 17 + i],
                (sbyte)_battle[CrateRepulsion + 33 + i], (sbyte)_battle[CrateRepulsion + 49 + i]);
        return steps;
    }

    /// <summary>
    /// A status bit's standing in an enemy's reckoning of a fighter's well-being (BATTLE.PRG 0x80069BD0, a signed byte a
    /// bit; 0x800dcc94), and its rules (SLUS_010.40 0x8004EECC, 16 bytes a bit; 0x80081020): the statuses it clears as
    /// it lands and those that keep it off.
    /// </summary>
    /// <remarks>Its period (the rule's halfword at 6) is how many seconds poison and regeneration take a turn in, as an
    /// enemy reckons them ahead (0x800de228).</remarks>
    /// <remarks>Its own mask (the rule's word at 0) is what the target's immunities (its data's +0x944) are tested
    /// against (0x8007f4b0), and its duration (the halfword at 4) is how many status ticks its group's timer is loaded
    /// with (0x80086fa8).</remarks>
    public (int Weight, uint Clears, uint BlockedBy, int Period, uint Own, int Duration) Status(int bit) =>
        ((sbyte)_battle[StatusWeights + bit], BitConverter.ToUInt32(_executable, StatusRules + bit * 16 + 8), BitConverter.ToUInt32(_executable, StatusRules + bit * 16 + 12),
            BitConverter.ToUInt16(_executable, StatusRules + bit * 16 + 6), BitConverter.ToUInt32(_executable, StatusRules + bit * 16),
            BitConverter.ToUInt16(_executable, StatusRules + bit * 16 + 4));

    /// <summary>
    /// A gear-change notice's sprites on the HUD page (BATTLE.PRG 0x8009695c, 8 bytes each: u, v, width and height):
    /// the piece (<paramref name="value"/> false; 0 weapon, 1 shield, 2 right arm, 3 left arm, 4 head, 5 body, 6 legs,
    /// the table at 0x80069144) or the class or affinity (classes 0 to 5, then affinities 6 to 12; 0x8006917C).
    /// </summary>
    public (int U, int V, int Width, int Height) NoticeSprite(bool value, int index)
    {
        int at = (value ? NoticeValues : NoticePieces) + Math.Clamp(index, 0, value ? 12 : 6) * 8;
        return (_battle[at], _battle[at + 2], BitConverter.ToInt16(_battle, at + 4), BitConverter.ToInt16(_battle, at + 6));
    }

    /// <summary>A gear-change notice's colour (BATTLE.PRG 0x80069394: red, green and blue for a fall, then for a rise; 128 leaves a texel as it is).</summary>
    public (int Red, int Green, int Blue) NoticeColour(bool raised)
    {
        int at = NoticeColours + (raised ? 4 : 0);
        return (_battle[at], _battle[at + 1], _battle[at + 2]);
    }

    /// <summary>
    /// The statuses that share one of a fighter's five status timers (BATTLE.PRG 0x80069BBC, a word a timer; its data's
    /// +0x94c to +0x950): set by 0x80086fa8, counted down by the status tick 0x80087ef4 and read ahead by 0x800de030.
    /// </summary>
    public uint StatusGroup(int timer) => BitConverter.ToUInt32(_battle, StatusGroups + timer * 4);

    /// <summary>
    /// How much of a weapon's phantom points count in its blow, by its category (BATTLE.PRG 0x800E82F4, a halfword a
    /// category, read by the physical damage 0x80081148): its PP times this over its most.
    /// </summary>
    public int PhantomShare(int category) => category is >= 0 and < 12 ? BitConverter.ToInt16(_battle, PhantomShares + category * 2) : 0;

    /// <summary>
    /// The status bit that marks one of Ashley's first four limbs crippled (BATTLE.PRG 0x800E8200, a byte a limb; set and
    /// cleared by 0x80085008 and the status tick 0x80088244).
    /// </summary>
    public int CrippledBit(int limb) => limb is >= 0 and < 4 ? _battle[CrippledBits + limb] : -1;

    /// <summary>
    /// How an action's target kind (its record's byte 2, high four bits) takes its targets (BATTLE.PRG's four 16-byte
    /// tables): whether it strikes an area round a point (0x800E8194), may be used on its user (0x800E81B4), takes each
    /// limb inside its shape rather than the fighter (0x800E81C4), and the side bits a fighter must have to be taken
    /// (0x800E81D4: 7 for fighters, 0x20 traps, 0x80 map objects).
    /// </summary>
    public (bool Area, bool Self, bool Limbs, int Sides) TargetKind(int kind) =>
        (_battle[TargetKinds + kind] != 0, _battle[TargetKinds + 0x20 + kind] != 0, _battle[TargetKinds + 0x30 + kind] != 0, _battle[TargetKinds + 0x40 + kind]);

    /// <summary>
    /// The executable's sine and cosine table (SLUS_010.40 0x80040210, read by its sine 0x80040f28): for each angle
    /// 0 to 512 (4096 a turn) its sine and cosine, 4096 a whole.
    /// </summary>
    public int Sine(int angle, bool cosine) => BitConverter.ToUInt16(_executable, SineTable + angle * 4 + (cosine ? 2 : 0));

    /// <summary>
    /// The executable's sine of an angle, 4096 a turn and 4096 a whole (SLUS_010.40 0x80040f28): the angle reflected
    /// into the table's first eighth by its bits (a quarter turn exactly is 4096; past it the angle is taken from a half
    /// turn; its second eighth reads the cosine column), negative when the angle's bit 0x800 is set.
    /// </summary>
    public int Sin(int angle)
    {
        if ((angle & 0x400) != 0)
        {
            if ((angle & 0x3FF) == 0) return (angle & 0x800) != 0 ? -4096 : 4096;
            angle = 2048 - angle;
        }
        int t = angle & 0x1FF, v = (angle & 0x200) != 0 ? Sine(512 - t, cosine: true) : Sine(t, cosine: false);
        return (angle & 0x800) != 0 ? -v : v;
    }

    /// <summary>The executable's cosine (SLUS_010.40 0x80040f24): the sine a quarter turn on.</summary>
    public int Cos(int angle) => Sin(angle + 1024);

    /// <summary>The executable's arctangent table (SLUS_010.40 0x80040A14, read by its ratan2 0x8004137c): for a ratio 0 to 512 (512 a whole), its angle, 512 an eighth of a turn.</summary>
    public int Arctangent(int ratio) => _executable[ArctangentTable + ratio];

    /// <summary>
    /// The executable's square root table (SLUS_010.40 0x80040C18, read by its square root 0x80041b94): entry
    /// <paramref name="index"/> is 4096 times the root of (index + 64) / 64. Read as the executable reads it, so an
    /// index out of the table reads what lies beside it.
    /// </summary>
    public int SquareRoot(int index) => BitConverter.ToInt16(_executable, RootTable + index * 2);

    /// <summary>The executable's inverse square root table (SLUS_010.40 0x80040D98, read by its normaliser 0x80041af4): entry <paramref name="index"/> is 4096 over the root of (index + 64) / 64, read as <see cref="SquareRoot"/> is.</summary>
    public int InverseSquareRoot(int index) => BitConverter.ToInt16(_executable, InverseRootTable + index * 2);

    /// <summary>SLUS_010.40 0x80041b94: integer square root using the executable's root table; 0 for 0.</summary>
    public int Root(long value)
    {
        int n = (int)value;
        int zeros = n < 0 ? System.Numerics.BitOperations.LeadingZeroCount((uint)~n) : System.Numerics.BitOperations.LeadingZeroCount((uint)n);
        if (zeros == 32) return 0;
        int even = zeros & 0x1E, mantissa = even >= 24 ? n << (even - 24) : n >> (24 - even);
        return (int)((uint)(SquareRoot(mantissa - 64) << ((31 - even) >> 1)) >> 12);
    }

    /// <summary>SLUS_010.40 ratan2 (0x8004137c): 0 along +z, 1024 along +x, in [-2048, 2048].</summary>
    public int Angle(int dx, int dz)
    {
        if (dz == 0 && dx == 0) return 0;
        int ax = Math.Abs(dz), ay = Math.Abs(dx);
        int table = ax < ay ? 512 - Arctangent((ax << 9) / ay) : Arctangent((ay << 9) / ax);
        if (dz < 0) table = 1024 - table;
        table <<= 1;
        return dx < 0 ? -table : table;
    }

    /// <summary>SLUS_010.40 0x80041abc: normalises a 16-bit vector to length 4096 using the inverse-root table.</summary>
    public (int X, int Y, int Z) Normalise(int dx, int dy, int dz)
    {
        dx = (short)dx;
        dy = (short)dy;
        dz = (short)dz;
        int length = dx * dx + dy * dy + dz * dz;
        int zeros = length < 0 ? System.Numerics.BitOperations.LeadingZeroCount((uint)~length) : System.Numerics.BitOperations.LeadingZeroCount((uint)length);
        int even = zeros & ~1, mantissa = even >= 24 ? length << (even - 24) : length >> (24 - even);
        int inverse = InverseSquareRoot(mantissa - 64), shift = ((31 - even) >> 1) & 31;
        return (dx * inverse >> shift, dy * inverse >> shift, dz * inverse >> shift);
    }

    /// <summary>
    /// How one fighter stands to another as a battle begins (BATTLE.PRG 0x80069C0C, read by 0x800e7370): by its
    /// faction (its AI word's bits 21 and 22), a byte for the player and one for others of factions 0 to 2. 3 is a foe,
    /// 2 an ally and 1 neither.
    /// </summary>
    public int Relation(int faction, bool toPlayer) => _battle[Relations + faction * 2 + (toPlayer ? 0 : 1)];

    /// <summary>
    /// An enemy's senses by its AI word (BATTLE.PRG 0x800e5a9c): how far it sees, squared (bits 18 to 20 into the words
    /// at 0x80069C1C), how wide its view is in degrees (bits 16 and 17 into the words at 0x800F17B8), and its turning
    /// rate in sixteenths (bits 2 and 3 into the bytes at 0x800F17D8).
    /// </summary>
    public (uint SightSquared, int ConeDegrees, int TurnRate) Senses(uint ai) =>
        (BitConverter.ToUInt32(_battle, SightRanges + (int)(ai >> 18 & 7) * 4), BitConverter.ToInt32(_battle, ViewCones + (int)(ai >> 16 & 3) * 4),
            _battle[TurnRates + (int)(ai >> 2 & 3)]);

    /// <summary>
    /// An enemy's wandering pace by its AI word's bits 4 to 6 (BATTLE.PRG's 6-byte rows at 0x80069C3C, 0x800e5cfc): the
    /// frames it moves, the frames it idles after, and the power of two its odds of a new heading are one in. Rows 6
    /// and 7 run on into the data after the table, as BATTLE.PRG reads them.
    /// </summary>
    public (int Move, int Idle, int Chance) WanderPace(uint ai)
    {
        int row = WanderTimes + (int)(ai >> 4 & 7) * 6;
        return (BitConverter.ToUInt16(_battle, row), BitConverter.ToUInt16(_battle, row + 2), _battle[row + 4]);
    }

    /// <summary>
    /// A patroller's odds of turning back on its route each frame between points, one in two to the power of this
    /// (BATTLE.PRG's bytes at 0x80069C08, by its room record's +0x14 bit 14, 0x800e5dd4; 9 and 7).
    /// </summary>
    public int PatrolTurns(int bit) => _battle[PatrolOdds + (bit & 1)];

    /// <summary>
    /// Guildenstern's final form's swoop (BATTLE.PRG's s16 pairs at 0x800F17DC, read by 0x800e7698): a step a frame,
    /// how far along its heading it moves and how far down (y grows downward), to the (0, 0) that ends the path.
    /// </summary>
    public (int Ahead, int Down)[] SwoopPath()
    {
        var steps = new List<(int, int)>();
        for (int at = SwoopSteps; ; at += 4)
        {
            int ahead = BitConverter.ToInt16(_battle, at), down = BitConverter.ToInt16(_battle, at + 2);
            if (ahead == 0 && down == 0) return steps.ToArray();
            steps.Add((ahead, down));
        }
    }

    /// <summary>
    /// The enemy planner's three passes (BATTLE.PRG 0x80069BF0 and 0x80069BFC, read by 0x800de3e4): how far ahead
    /// each looks, in frames, and how many of its best moves it keeps.
    /// </summary>
    public (int Horizon, int Keep)[] PlanPasses()
    {
        var passes = new (int, int)[3];
        for (int i = 0; i < 3; i++) passes[i] = (BitConverter.ToInt32(_battle, PlanHorizons + i * 4), BitConverter.ToInt32(_battle, PlanHorizons + 12 + i * 4));
        return passes;
    }

    /// <summary>
    /// An action's record as an enemy plans with it (SLUS_010.40's action table, 52 bytes an action):
    /// <list type="bullet">
    /// <item>its target kind (byte 2's high four bits; BATTLE.PRG 0x800e5710 sorts them into one target, a target's
    /// limbs or an area);</item>
    /// <item>its cost's kind (byte 2 bits 1 to 3: 1 MP, 3 HP above half, 4 the weapon's DP, 6 the weapon's PP;
    /// 0x800e4df8, 0x800dc888) and the cost (byte 3);</item>
    /// <item>its range (bytes 4 to 7: x, y and z radii and an angle and shape; 255 first is the weapon's; 0x800e5698);</item>
    /// <item>its recovery (byte 12; 255 is the user's own; 0x800859b4);</item>
    /// <item>its planning flags (the halfword at 14: 0x10 weighed without reckoning by some, 0x20 passed over nine times
    /// in ten, 0x40 a last resort, 0x4000 help, 0x8000 harm, bits 9 to 11 the troubles a help is for, 0x100 any;
    /// 0x800dcc94, 0x800e4cf4).</item>
    /// <item>its area (bytes 8 to 11, the same four for the shape round the chosen point; 0x80072734);</item>
    /// <item>whether it flies to its target (byte 13 bit 6, the word at 12's 0x4000; 0x80085f44);</item>
    /// <item>its two effects (the words at 0x14 and 0x18, <see cref="ActionEffect"/>).</item>
    /// </list>
    /// </summary>
    public ActionRecord Action(int id)
    {
        int record = InventoryConversion.Actions + id * 52;
        return new ActionRecord(id, _executable[record + 2] >> 4, _executable[record + 2] >> 1 & 7, _executable[record + 3],
            new[] { (int)_executable[record + 4], _executable[record + 5], _executable[record + 6], _executable[record + 7] },
            new[] { (int)_executable[record + 8], _executable[record + 9], _executable[record + 10], _executable[record + 11] },
            _executable[record + 12], BitConverter.ToUInt16(_executable, record + 14), (_executable[record + 13] & 0x40) != 0,
            new[] { new ActionEffect(BitConverter.ToUInt32(_executable, record + 0x14)), new ActionEffect(BitConverter.ToUInt32(_executable, record + 0x18)) });
    }

    /// <summary>
    /// An action's near range (bytes 8 to 11 of its record, laid out as its range): with its planning flag 0x80, an enemy
    /// keeps out of it before it makes the action (BATTLE.PRG 0x800e5600); with 0x2000 the second byte, 32 units a point,
    /// is that margin by itself.
    /// </summary>
    public int[] NearRange(int id)
    {
        int record = InventoryConversion.Actions + id * 52;
        return new[] { (int)_executable[record + 8], _executable[record + 9], _executable[record + 10], _executable[record + 11] };
    }

    /// <summary>
    /// Whether an enemy pays an action on it no heed (BATTLE.PRG 0x800dd000): the effect class (bits 7 to 12) of its
    /// record's word at 0x14 or at 0x18 is 3.
    /// </summary>
    public bool Unheeded(int id)
    {
        int record = InventoryConversion.Actions + id * 52;
        return (BitConverter.ToUInt32(_executable, record + 0x14) >> 7 & 0x3F) == 3 || (BitConverter.ToUInt32(_executable, record + 0x18) >> 7 & 0x3F) == 3;
    }

    /// <summary>
    /// A weapon trail's colour (BATTLE.PRG 0x800EC2E8, red, green and blue a word): the last digit of the style an effect
    /// starts the trail with (0x800d6448), 0 for the event scripts' trails.
    /// </summary>
    public (int Red, int Green, int Blue) TrailColour(int colour)
    {
        int at = TrailColours + colour % 10 * 4;
        return (_battle[at], _battle[at + 1], _battle[at + 2]);
    }

    /// <summary>Whether the disc has a character model or weapon ("character_XX", "weapon_XX_p").</summary>
    public bool HasModel(string name) =>
        name.StartsWith("weapon_", StringComparison.Ordinal) ? name.Length > 9 && Exists($"OBJ/{name[7..9]}.WEP")
        : Character(name) != null;

    /// <summary>A weapon's model as an opaque backend artifact: OBJ/&lt;id&gt;.WEP in one of its palettes ("weapon_XX_p").</summary>
    public byte[] Weapon(string name)
    {
        if (_weapons.TryGetValue(name, out var model)) return model;
        string[] parts = name.Split('_');
        var weapon = CharacterConversion.Weapon(name, Read($"OBJ/{parts[1]}.WEP"), int.Parse(parts[2]));
        weapon.Export();
        return _weapons[name] = _backend.CompileModel(weapon.Model);
    }

    /// <summary>
    /// A character ("character_XX"): its definition (bones, mounts, limbs and clip events) and its rig as an opaque
    /// backend artifact, with every animation set that names it. Null when the disc has no model for it.
    /// </summary>
    public (JsonObject Definition, byte[] Model)? Character(string name)
    {
        if (_characters.TryGetValue(name, out var known)) return known;
        int character = System.Convert.ToInt32(name["character_".Length..], 16);
        var result = Model(character) is { } shape ? Build(name, character, shape) : ((JsonObject, byte[])?)null;
        _characters[name] = result;
        return result;
    }

    /// <summary>
    /// The unit file that carries a character: that of a decoded room which names it, else, for a model the disc has
    /// no OBJ/XX.SHP for (event characters like Hardin and Sydney), the first zone unit file (MAP/ZnnnUnn.ZUD, in
    /// disc order) whose first byte, its model id, is the character's.
    /// </summary>
    private string? Unit(int character)
    {
        if (_units.TryGetValue(character, out var known)) return known;
        if (Exists($"OBJ/{character:X2}.SHP")) return null;
        if (_unitIndex == null)
        {
            _unitIndex = new Dictionary<int, string>();
            var paths = new List<string>(System.Linq.Enumerable.Where(_sectors.Keys, path => path.StartsWith("MAP/", StringComparison.Ordinal) && path.EndsWith(".ZUD", StringComparison.Ordinal)));
            paths.Sort(StringComparer.Ordinal);
            foreach (string path in paths) _unitIndex.TryAdd(Read(path)[0], path);
        }
        if (!_unitIndex.TryGetValue(character, out var found)) return null;
        _units[character] = found;
        return found;
    }

    private Dictionary<int, string>? _unitIndex;

    /// <summary>A character's model (SHP): from its unit file, else OBJ/XX.SHP.</summary>
    private byte[]? Model(int character)
    {
        if (Unit(character) is { } unitPath)
        {
            // A unit file is two id words, then offset and size pairs: the model (SHP), weapon (WEP), shield,
            // an extra animation set, and the character's own animation set, common and battle moves together.
            byte[] unit = Read(unitPath);
            int modelAt = BitConverter.ToInt32(unit, 8), modelSize = BitConverter.ToInt32(unit, 12);
            if (modelAt + modelSize > unit.Length) throw new InvalidDataException($"{unitPath} is malformed.");
            return unit[modelAt..(modelAt + modelSize)];
        }
        string model = $"OBJ/{character:X2}.SHP";
        return Exists(model) ? Read(model) : null;
    }

    /// <summary>A rig definition's clips that move their actor, made when an older definition has none.</summary>
    private static JsonObject Movement(JsonObject definition)
    {
        if (definition["movement"] is JsonObject movement) return movement;
        definition["movement"] = movement = new JsonObject();
        return movement;
    }

    private (JsonObject, byte[]) Build(string name, int character, byte[] shape)
    {
        var animations = new List<(string, byte[], int)>();
        string baseSet = $"OBJ/{character:X2}_COM.SEQ";
        bool own = false;
        if (Unit(character) is { } unitPath)
        {
            byte[] unit = Read(unitPath);
            int seqAt = BitConverter.ToInt32(unit, 40), seqSize = BitConverter.ToInt32(unit, 44);
            int extraAt = BitConverter.ToInt32(unit, 32), extraSize = BitConverter.ToInt32(unit, 36);
            if (seqAt + seqSize > unit.Length || extraAt + extraSize > unit.Length) throw new InvalidDataException($"{unitPath} is malformed.");
            // The unit's second set fills slots its own set leaves empty (0xFF): MAP001's knight (Z001U00) stands in
            // slot 2 of it, which the opening asks for (BATTLE.PRG 0x800AD494 looks an animation up by its slot).
            if (extraSize > 0) animations.Add(("base", unit, extraAt));
            if (seqSize > 0) { animations.Add(("base", unit, seqAt)); own = true; }
        }
        if (!own && Exists(baseSet)) { animations.Add(("base", Read(baseSet), 0)); own = true; }
        if (!own && FamilySet(character) is { } family) animations.Add(("base", family.Unit, family.At));
        if (_battleSets.TryGetValue(character, out var battleSet) && Exists(battleSet)) animations.Add(("battle", Read(battleSet), 0));
        // Event animation sets are not part of the rig: an event's set is added when the event first plays from it.
        var conversion = new CharacterConversion(name, shape, animations) { ScriptLengths = _battle[ScriptLengthsAt..(ScriptLengthsAt + 70)] };
        // A rig built before, from the same unit file and battle set, is kept in the cache: its definition and model
        // as they were made, and only its skeleton rebuilt, for the event sets added to it later.
        string? cached = _cache == null ? null : Path.Combine(_cache, $"{name}_{(Unit(character) ?? "obj").Replace('/', '_')}_{(_battleSets.GetValueOrDefault(character) ?? "none").Replace('/', '_')}");
        if (cached != null && File.Exists(cached + ".json") && File.Exists(cached + ".model") && JsonNode.Parse(File.ReadAllText(cached + ".json")) is JsonObject kept)
        {
            conversion.Prepare();
            _conversions[character] = (conversion, kept);
            return (kept, File.ReadAllBytes(cached + ".model"));
        }
        // A new definition is read back from its text, as a kept one is, so that it reads the same: decoded numbers
        // are integers, which convert to float only once parsed (a fresh rig's bone lengths threw where the cached
        // rig's did not, which stopped the prologue's event at its first weapon trail on a first play).
        string text = conversion.Export().ToJsonString();
        var definition = JsonNode.Parse(text)!.AsObject();
        byte[] model = _backend.CompileModel(conversion.Model);
        if (cached != null)
        {
            Keep(cached + ".model", partial => System.IO.File.WriteAllBytes(partial, model));
            Keep(cached + ".json", partial => System.IO.File.WriteAllText(partial, text));
        }
        _conversions[character] = (conversion, definition);
        return (definition, model);
    }

    private readonly Dictionary<int, (CharacterConversion Conversion, JsonObject Definition)> _conversions = new();

    /// <summary>
    /// A base set for a model that has none of its own (no set in its unit file and no OBJ/XX_COM.SEQ): that of a
    /// model BATTLE.PRG's alias table puts in its family (0x85 to 0x8A answer to 0x81), from the first zone unit file
    /// (MAP/ZnnnUnn.ZUD, whose first byte is its model id) that carries one. Sets for another skeleton are left off.
    /// </summary>
    private (byte[] Unit, int At)? FamilySet(int character)
    {
        int alias = _battle[(int)(ModelAliases - 0x80068800) + character];
        var family = new HashSet<int>();
        for (int model = 0; model < 256; model++)
            if (model != character && (_battle[(int)(ModelAliases - 0x80068800) + model] == character || model == alias)) family.Add(model);
        if (family.Count == 0) return null;
        var paths = new List<string>();
        foreach (var path in _sectors.Keys) if (path.StartsWith("MAP/", StringComparison.Ordinal) && path.EndsWith(".ZUD", StringComparison.Ordinal)) paths.Add(path);
        paths.Sort(StringComparer.Ordinal);
        foreach (string path in paths)
        {
            byte[] unit = Read(path);
            int seqAt = BitConverter.ToInt32(unit, 40), seqSize = BitConverter.ToInt32(unit, 44);
            if (family.Contains(unit[0]) && seqSize > 0 && seqAt + seqSize <= unit.Length) return (unit, seqAt);
        }
        return null;
    }
    private readonly Dictionary<(int, string), List<(string, RigClip)>> _setClips = new();

    /// <summary>How many sets have been loaded whose clips may have joined a character's definition: what was read from a definition before it moved may be out of date.</summary>
    public int DefinitionChanges { get; private set; }

    /// <summary>
    /// An animation set's clips for a character, loaded as the game loads it rather than with the rig. Ashley can
    /// take up any weapon: each category's battle set is OBJ/00_BTn.SEQ ("btn") and its Break Arts OBJ/00BTnB0a.SEQ
    /// for art a ("artna"; each slot a pitch: low, level, high). An event set ("esqnnn") is OBJ/Ennn.ESQ (nnn in
    /// hex on the disc): the character's own entry, or that of the model it answers to (BATTLE.PRG's alias table).
    /// The ESQ is a count, the character ids, a flag each, then offsets from 0x28 to one SEQ per character. The
    /// clips' animation scripts join the character's definition.
    /// </summary>
    public List<(string Clip, RigClip Animation)> AnimationSet(int character, string set)
    {
        if (_setClips.TryGetValue((character, set), out var known)) return known;
        var clips = new List<(string, RigClip)>();
        _setClips[(character, set)] = clips;
        DefinitionChanges++;
        if (Character($"character_{character:X2}") == null) return clips;
        if (character == 0 && set.Length == 3 && set.StartsWith("bt", StringComparison.Ordinal) || character == 0 && set.Length == 5 && set.StartsWith("art", StringComparison.Ordinal))
        {
            string file = set[0] == 'b' ? $"OBJ/00_BT{set[2]}.SEQ" : $"OBJ/00BT{set[3]}B0{set[4]}.SEQ";
            var (conversion, definition) = _conversions[character];
            if (Exists(file)) clips.AddRange(conversion.Clips(set, Read(file), 0, definition["events"]!.AsObject(), Movement(definition)));
            return clips;
        }
        if (!set.StartsWith("esq", StringComparison.Ordinal) || !int.TryParse(set[3..], out int id)) return clips;
        string path = $"OBJ/E{id:X3}.ESQ";
        if (!Exists(path)) return clips;
        byte[] esq = Read(path);
        int entries = BitConverter.ToInt32(esq, 0), start = 4 + entries * 12;
        int alias = _battle[(int)(ModelAliases - 0x80068800) + character];
        foreach (int owner in new[] { character, alias })
        {
            for (int entry = 0; entry < entries && clips.Count == 0; entry++)
                if (BitConverter.ToInt32(esq, 4 + entry * 4) == owner)
                {
                    var (conversion, definition) = _conversions[character];
                    clips.AddRange(conversion.Clips(set, esq, start + BitConverter.ToInt32(esq, 4 + entries * 8 + entry * 4), definition["events"]!.AsObject(), Movement(definition)));
                }
            if (clips.Count > 0) break;
        }
        return clips;
    }

    /// <summary>A music id's sequence and instrument bank, as the executable's tables name them.</summary>
    public (byte[] Sequence, byte[] Bank)? Music(string name)
    {
        if (!name.StartsWith("music_", StringComparison.Ordinal) || !int.TryParse(name[6..], out int music)) return null;
        return (Read(PathAt(Word(MusicSectors + music * 4))), Read(PathAt(Word(SoundSectors + Byte(SoundFileMap + music) * 4))));
    }

    /// <summary>
    /// The bank a sound plays from and how: "se&lt;file&gt;_&lt;id&gt;_p&lt;pan&gt;" from an event bank (SE/EFFECTnn by the
    /// executable's table), "resident_…" and "effect_…" from the resident sounds, "room&lt;zzzmm&gt;_…" from a room's
    /// bank, "fx&lt;nnn&gt;_…" from an effect's and "c&lt;XX&gt;_…" from a character's model. Null when its bank lacks it.
    /// </summary>
    /// <summary>An effect's sound sequence (its block 13), empty when it has none.</summary>
    public byte[] EffectSequence(int effect) => Exists($"EFFECT/E{effect:d3}.P") ? EffectConversion.SoundSequence(Read($"EFFECT/E{effect:d3}.P")) : Array.Empty<byte>();

    /// <summary>Whether a sound bank (a count, then offsets to AKAO sound programs) holds sound <paramref name="id"/>.</summary>
    public static bool HasSound(byte[] bank, int id)
    {
        if (bank.Length < 4) return false;
        int count = BitConverter.ToInt32(bank, 0);
        if (id < 0 || id >= count || 8 + id * 4 > bank.Length) return false;
        int offset = BitConverter.ToInt32(bank, 4 + id * 4);
        return offset > 0 && offset + 4 <= bank.Length;
    }

    public (string BankName, byte[]? Bank, int Id, int Pan, int Group)? Sound(string key)
    {
        string[] parts = key.Split('_');
        if (parts.Length < 3 || !int.TryParse(parts[1], out int id) || !int.TryParse(parts[^1].TrimStart('p'), out int pan)) return null;
        string kind = parts[0];
        if (kind is "resident" or "effect") return ("", null, id, pan, kind == "resident" ? 2 : 1);
        byte[]? bank = null;
        int group = 3;
        if (kind.StartsWith("room", StringComparison.Ordinal))
        {
            group = 2;
            if (!_roomBanks.ContainsKey(kind[4..])) Data($"field_z{kind[4..7]}_m{kind[7..]}");
            bank = _roomBanks.GetValueOrDefault(kind[4..]);
        }
        // An effect's own sounds play on the voices 20 to 23 (mask 0xf00000, the driver's group 4).
        else if (kind.StartsWith("fx", StringComparison.Ordinal) && Exists($"EFFECT/E{kind[2..]}.P")) { bank = EffectConversion.SoundBank(Read($"EFFECT/E{kind[2..]}.P")); group = 4; }
        else if (kind.StartsWith("se", StringComparison.Ordinal) && int.TryParse(kind[2..], out int file)) bank = Read(PathAt(Word(EffectSectors + file * 4)));
        else if (kind.StartsWith("c", StringComparison.Ordinal) && kind.Length == 3)
        {
            // A character's own sounds sit in its model's sound section (offset 0x128, from 0xF8), laid out as an
            // event bank: a count, then offsets from the section's start.
            group = 0;
            if (Model(Convert.ToInt32(kind[1..], 16)) is { Length: >= 0x12C } model)
            {
                int section = BitConverter.ToInt32(model, 0x128) + 0xF8;
                if (section > 0xF8 && section < model.Length) bank = model[section..];
            }
        }
        if (bank == null || !HasSound(bank, id)) return null;
        return ("bank_" + kind, bank, id, pan, group);
    }
}

/// <summary>An action's record as an enemy plans with it: see <see cref="FieldContent.Action"/>.</summary>
public readonly record struct ActionRecord(int Id, int TargetKind, int CostKind, int Cost, int[] Range, int[] Area, int Recovery, int Flags, bool Projectile, ActionEffect[] Effects);
