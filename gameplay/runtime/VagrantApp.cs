// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Wol.Engine.Host;
using Wol.Engine.Imaging;
using Wol.Engine.Install;
using Wol.Engine.Models;
using Wol.Games.Vagrant.Installation;

namespace Wol.Games.Vagrant.Runtime;

/// <summary>
/// Godot-free application entry point for Project Vagrant (Vagrant Story, US SLUS-01040).
/// Discovered by any backend implementing <see cref="IGameHost"/> via <see cref="WolGameAppAttribute"/>.
/// </summary>
public sealed class VagrantApp : IGameApp
{
    public const string TitleScene = "res://scenes/startup/startup.tscn";
    public const string FieldScene = "res://scenes/field/field.tscn";

    /// <summary>Optional save-root override used by isolated contract tests.</summary>
    public static string? SavesRootOverride;
    /// <summary>Pending cleared save handed back from the ending to the title's clear-save prompt.</summary>
    public static JsonObject? PendingClearSave;
    /// <summary>Pending loaded save handed from the title to the field.</summary>
    public static JsonObject? PendingSave;
    /// <summary>Optional hook for launching an idle title demo field (used by host/tests).</summary>
    public Action<int, int>? OnStartDemo;

    private IGameHost? _host;
    private FieldContent? _content;
    private Title.VagrantTitleController? _title;
    private Field.VagrantFieldController? _field;
    private Ending.VagrantEndingController? _ending;

    public Title.VagrantTitleController? Title => _title;
    public Field.VagrantFieldController? Field => _field;
    public Ending.VagrantEndingController? Ending => _ending;

    private static HashSet<string> BuildRetailExtensions()
    {
        var formats = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".xa", ".cue", ".iso", ".chd", ".img" };
        foreach (string name in RetailDisc.Catalog.FileDigests.Keys) formats.Add(Path.GetExtension(name));
        foreach (string name in RetailDisc.Catalog.StreamDigests.Keys) formats.Add(Path.GetExtension(name));
        return formats;
    }

    /// <summary>
    /// The host's picture target. The console's screen is 320 columns by 224 lines (BATTLE.PRG 0x800761A8
    /// shows lines 0 to 223, with the projection's centre 112 lines down at 0x8007A60C), and the host renders the
    /// field into a target of this shape and stretches it over the 4:3 frame: the room then keeps all 320 columns and
    /// the screen's own layers (the HUD, the menus, the mini-map, the battle HUD) land on the picture's console lines.
    /// The target is four times the console's grid, so the picture keeps its detail; its shape is the console's (10:7).
    /// </summary>
    public static readonly GameAppDescriptor AppDescriptor = new(
        Title: "Project Vagrant — unofficial Vagrant Story runtime",
        LegacyAppDataName: "Vagrant",
        DefaultInstallSubdir: "vagrant-story",
        InstallPrompt: "This game runs only from your own copy of Vagrant Story (US, SLUS-01040).\n"
            + "Choose your disc image (BIN or CUE). Its files are checked against the retail disc, "
            + "and copied to this computer as the disc holds them. Nothing from the disc is included with this game.",
        FileFilter: "*.cue, *.bin ; Disc image",
        FileDialogTitle: "Choose your Vagrant Story disc",
        SettingsOriginalFrameRate: 60,
        SettingsFooterNote: "Fullscreen uses the display's native resolution. The game keeps the console's 4:3 screen; a wider window leaves black sides.",
        ControlActions: new[] { "ps_up", "ps_down", "ps_left", "ps_right", "ps_circle", "ps_cross", "ps_triangle", "ps_square", "ps_l1", "ps_r1", "ps_l2", "ps_r2", "ps_start", "ps_select" },
        ControlLabels: new[] { "Up", "Down", "Left", "Right", "○ Circle", "× Cross", "△ Triangle", "□ Square", "L1", "R1", "L2", "R2", "Start", "Select" },
        RequiredNativeClass: "NativePs1AudioSandbox",
        VirtualWidth: 1280,
        VirtualHeight: 896,
        ExtraNativeClasses: new[] { "VideoStreamSTR", "AudioStreamXA" },
        DisallowedExtensions: BuildRetailExtensions(),
        DisallowedDigests: new HashSet<string>(RetailDisc.Catalog.FileDigests.Values, StringComparer.OrdinalIgnoreCase));

    public GameAppDescriptor Descriptor => AppDescriptor;

    public bool IsInstalled(string installRoot, string cliDiscPath, out string failure)
    {
        var install = new RetailInstallation(installRoot);
        if (!File.Exists(install.RecordPath) || !Directory.Exists(install.DiscPath))
        {
            failure = "Vagrant Story has not been installed from your disc yet.";
            return false;
        }
        try
        {
            var record = JsonNode.Parse(File.ReadAllText(install.RecordPath)) as JsonObject;
            if (record?["volume"]?.GetValue<string>() != RetailDisc.VolumeIdentifier || record["sectors"] is not JsonObject)
            {
                failure = "The installation record is incomplete. Install again from your US disc.";
                return false;
            }
            if (!File.Exists(Path.Combine(install.DiscPath, "SLUS_010.40")))
            {
                failure = "The installed disc files are incomplete. Install again from your US disc.";
                return false;
            }
            failure = "";
            return true;
        }
        catch (Exception error)
        {
            failure = error.Message;
            return false;
        }
    }

    public string InstallFromDisc(string installRoot, string discPath, IInstallHost host, Action<string> progress)
    {
        try
        {
            var installation = new RetailInstallation(installRoot);
            installation.Install(discPath, progress);
            progress("Installation complete.");
            return "";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return error.Message;
        }
    }

    private string? _capturePath;
    private int _captureFramesLeft;

    public void Start(IGameHost host, string installRoot, string cliDiscPath)
    {
        _host = host;
        _content = new FieldContent(installRoot, host.AssetBackend);
        int? startZone = null;
        int startMap = 0;
        foreach (string arg in host.CommandLineArgs)
        {
            if (arg.StartsWith("--zone=", StringComparison.Ordinal) && int.TryParse(arg["--zone=".Length..], out int z)) startZone = z;
            else if (arg.StartsWith("--map=", StringComparison.Ordinal) && int.TryParse(arg["--map=".Length..], out int m)) startMap = m;
            else if (arg.StartsWith("--capture=", StringComparison.Ordinal)) { _capturePath = arg["--capture=".Length..]; if (_captureFramesLeft <= 0) _captureFramesLeft = 90; }
            else if (arg.StartsWith("--capture-frames=", StringComparison.Ordinal) && int.TryParse(arg["--capture-frames=".Length..], out int f)) _captureFramesLeft = f;
        }
        if (startZone is { } zone) LaunchField(zone, startMap, null, false);
        else StartTitle();
    }

    public void StartTitle()
    {
        if (_host == null || _content == null) return;
        _field?.Dispose();
        _field = null;
        _ending?.Dispose();
        _ending = null;
        _title?.Dispose();
        var clearSave = PendingClearSave;
        PendingClearSave = null;
        _title = new Title.VagrantTitleController(_host, _content, clearSave, LaunchField);
    }

    public void StartEnding(Func<Field.ResultsPresenter, long>? score, int mapPercent, int titles, Func<JsonObject?>? clearSave, Action<int>? sound)
    {
        if (_host == null || _content == null) return;
        _title?.Dispose();
        _title = null;
        _field?.Dispose();
        _field = null;
        _ending?.Dispose();
        _ending = new Ending.VagrantEndingController(_host, _content, score, mapPercent, titles, clearSave, sound, cleared =>
        {
            PendingClearSave = cleared;
            StartTitle();
        });
    }

    private void LaunchField(int zone, int map, JsonObject? save, bool demo)
    {
        if (demo && OnStartDemo != null) { OnStartDemo.Invoke(zone, map); return; }
        if (_host == null || _content == null) return;
        _title?.Dispose();
        _title = null;
        _ending?.Dispose();
        _ending = null;
        _field?.Dispose();
        _field = new Field.VagrantFieldController(_host, _content, zone, map, save, StartEnding, StartTitle);
    }

    public void Process(double delta)
    {
        _title?.Process(delta);
        _field?.Process(delta);
        _ending?.Process(delta);
        if (_capturePath != null && --_captureFramesLeft <= 0 && _host != null)
        {
            string outPath = _capturePath;
            _capturePath = null;
            if (_host.CaptureViewport() is { } img)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(outPath) ?? ".");
                File.WriteAllBytes(outPath, _host.AssetBackend.EncodeImage(img));
                _host.Log($"CAPTURE_OK: {outPath} ({img.Width}x{img.Height})");
            }
            else _host.LogError("CAPTURE_FAILED: viewport returned null");
            _host.Quit(0);
        }
    }

    public void PhysicsProcess(double delta)
    {
        _title?.PhysicsProcess(delta);
        _field?.PhysicsProcess(delta);
    }

    public bool HandleInputAction(string action)
    {
        _ending?.OnInputAction(action);
        return false;
    }

    public bool HandleRawKey(int key) => false;

    public void Dispose()
    {
        _title?.Dispose();
        _title = null;
        _field?.Dispose();
        _field = null;
        _ending?.Dispose();
        _ending = null;
    }
}
