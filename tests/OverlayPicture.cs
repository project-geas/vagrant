// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Text.Json.Nodes;
using Godot;
using Wol.Engine.Flow;
using Wol.Engine.Imaging;
using Wol.Engine.World;
using Wol.Games.Vagrant.Field;
using Wol.Games.Vagrant.Installation;
using Wol.Engine.Host;
using Wol.Games.Vagrant.Runtime;
using Vector2 = System.Numerics.Vector2;

namespace Wol.Games.Vagrant.Tests;

/// <summary>
/// Draws one of the disc's overlays (a story card, a narration page, a location card) straight into the field's
/// screen pictures, so the picture can be compared with retail footage without waiting for a room script:
/// <c>--overlay=16</c> (the overlay id), <c>--layer=0</c> (the picture layer), <c>--position=x,y</c>,
/// <c>--frames=count</c> (how long to settle before the picture is drawn), <c>--ease=1</c> (the fade the
/// room scripts use) and <c>--capture-to=path</c>.
/// </summary>
public partial class OverlayPicture : Node
{
    private GodotGameHost _host = null!;
    private VagrantApp _app = null!;
    private string _capture = "";
    private int _overlay = 16;
    private int _layer;
    private Vector2 _position = Vector2.Zero;
    private int _frames = 120;
    private bool _ease;
    private int _frame;
    private int _stage;

    public override void _Ready()
    {
        foreach (string arg in OS.GetCmdlineUserArgs())
        {
            if (arg.StartsWith("--capture-to=", StringComparison.Ordinal)) _capture = arg["--capture-to=".Length..];
            else if (arg.StartsWith("--overlay=", StringComparison.Ordinal)) _overlay = int.Parse(arg["--overlay=".Length..]);
            else if (arg.StartsWith("--layer=", StringComparison.Ordinal)) _layer = int.Parse(arg["--layer=".Length..]);
            else if (arg.StartsWith("--position=", StringComparison.Ordinal) && arg["--position=".Length..].Split(',') is [var x, var y])
                _position = new Vector2(float.Parse(x), float.Parse(y));
            else if (arg.StartsWith("--frames=", StringComparison.Ordinal)) _frames = int.Parse(arg["--frames=".Length..]);
            else if (arg.StartsWith("--ease=", StringComparison.Ordinal)) _ease = arg["--ease=".Length..] == "1";
        }
        string saves = Path.Combine(Path.GetTempPath(), "vagrant-overlay-picture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(saves);
        VagrantApp.SavesRootOverride = saves;
        _host = new GodotGameHost { Name = "Host" };
        AddChild(_host);
        _app = (VagrantApp)_host.App;
        GD.Print($"OVERLAY_PICTURE_STARTED: overlay={_overlay} layer={_layer}");
    }

    private VagrantFieldController? GetField() =>
        typeof(VagrantApp).GetField("_field", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(_app) as VagrantFieldController;

    private static object? Private(object owner, string name) =>
        owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(owner);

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
                    if (_frame > 40 && _frame % 15 == 0) { Input.ActionPress("ps_circle"); CallDeferred(nameof(Release), "ps_circle"); }
                    if (_frame > 2400) throw new InvalidOperationException("the title never handed over to the field");
                    return;
                }
                if (field == null) throw new InvalidOperationException("the field went away");
                if (field.RoomDocument == null) return;
                _stage = 1;
                _stageFrame = _frame;
                return;
            }
            if (_stage == 1)
            {
                if (_frame - _stageFrame < _frames) return;
                Draw();
                _stage = 2;
                _stageFrame = _frame;
                return;
            }
            if (_stage == 2)
            {
                if (_frame - _stageFrame < 20) return;
                if (_host.CaptureViewport() is { } image)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_capture))!);
                    File.WriteAllBytes(_capture, _host.AssetBackend.EncodeImage(image));
                    GD.Print($"OVERLAY_PICTURE_OK: {_capture} ({image.Width}x{image.Height}) overlay={_overlay}");
                }
                else GD.PrintErr("OVERLAY_PICTURE_FAILED: the viewport could not be captured");
                GetTree().Quit();
            }
        }
        catch (Exception error)
        {
            GD.PrintErr("OVERLAY_PICTURE_FAILED: " + (error.InnerException ?? error).Message);
            GetTree().Quit(1);
        }
    }

    private int _stageFrame;

    private void Release(string action) => Input.ActionRelease(action);

    private void Draw()
    {
        var field = GetField() ?? throw new InvalidOperationException("the field went away");
        var content = (FieldContent)Private(field, "_content")!;
        var presentation = (IPortableFieldPresentation)Private(field, "_field")!;
        var layers = new List<(Wol.Engine.Imaging.RasterImage Image, Wol.Engine.Imaging.Rgba32? Fill)>();
        // The document is read as text, the way the field reads it: its numbers come back as numbers.
        var document = JsonNode.Parse(content.Overlay(_overlay).ToJsonString())!;
        foreach (var node in document["layers"]!.AsArray())
        {
            string name = node!["image"]!.GetValue<string>();
            var image = content.Image(name) ?? throw new InvalidOperationException($"{name} is missing");
            int fill = node["fill"]?.GetValue<int>() ?? 0;
            layers.Add((image, fill == 0 ? null : TitleConversion.ToColor((ushort)fill, false)));
        }
        presentation.LoadScreenPictures(layers);
        // The room scripts fade a picture in: a set at almost no brightness, then an ease to full over a frame.
        presentation.PresentCommand(new PresentationReceipt(1, 0, 1, -1),
            new PictureSet(_layer, ScreenPictureBlend.Over, _position, 1f, _ease ? 0.0078125f : 1f, false, []), _ => { });
        if (_ease) presentation.PresentCommand(new PresentationReceipt(1, 0, 2, -1),
            new PictureEase(_layer, _position, 1f, 0.9921875f, 0, 1f) { FrameRate = 30 }, _ => { });
        GD.Print($"OVERLAY_PICTURE_DRAWN: overlay={_overlay} layers={layers.Count} layer={_layer} position={_position}");
    }
}
