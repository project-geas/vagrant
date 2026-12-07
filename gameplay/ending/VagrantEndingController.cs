// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Text.Json.Nodes;
using Wol.Engine.Display;
using Wol.Engine.Host;
using Wol.Engine.PS1;
using Wol.Games.Vagrant.Field;
using Wol.Games.Vagrant.Installation;
using Wol.Games.Vagrant.Runtime;

namespace Wol.Games.Vagrant.Ending;

/// <summary>
/// 100% Godot-free controller for ENDING/ENDING.PRG credits + ENDING/ENDING.XA music + CONGRATULATIONS
/// results screen over <see cref="IGameHost"/>.
/// </summary>
public sealed class VagrantEndingController : IDisposable
{
    private const float VisibleLines = 224f;
    private const float PixelAspect = 2.3125f * 3f / 4f / 1.99f;

    private readonly FieldContent _content;
    private readonly Ps1GpuCanvas _canvas = new();
    private readonly IPs1ScreenHost _screenHost;
    private readonly IScreenOverlay _overlay;
    private readonly EndingSession _session;
    private readonly Action _stopMusic;
    private readonly Func<bool> _musicPlaying;
    private readonly Func<bool> _startEdge;
    private readonly Func<bool>? _anyButtonEdge;
    private readonly Func<ResultsPresenter, long>? _score;
    private readonly int _mapPercent;
    private readonly int _titles;
    private readonly Func<JsonObject?>? _clearSave;
    private readonly Action<int>? _sound;
    private readonly Action<JsonObject?> _onFinished;

    private double _resultsTime;
    private bool _pressed;
    private bool _prevStart;
    private bool _disposed;

    public bool KeepScene;
    public bool Finished { get; private set; }
    public bool MusicPlaying => _musicPlaying();
    public int Frames => _session.Frames;
    public ResultsPresenter? Results { get; private set; }

    public VagrantEndingController(
        IGameHost host,
        FieldContent content,
        Func<ResultsPresenter, long>? score,
        int mapPercent,
        int titles,
        Func<JsonObject?>? clearSave,
        Action<int>? sound,
        Action<JsonObject?> onFinished)
        : this(
            host.CreatePs1Screen("Ending", 25),
            host.CreateScreenOverlay("EndingResults", 26),
            content,
            () => host.PlayPs1XaAudio(new RetailInstallation(host.InstallRoot).EndingMusic(), RetailInstallation.EndingInterleave),
            host.StopPs1XaAudio,
            () => host.Ps1XaPlaying,
            () => host.IsActionPressed("ps_start"),
            CreateAnyButtonEdge(host),
            score, mapPercent, titles, clearSave, sound, onFinished,
            startIsLevel: true)
    { }

    public VagrantEndingController(
        IPs1ScreenHost screenHost,
        IScreenOverlay overlay,
        FieldContent content,
        Action startMusic,
        Action stopMusic,
        Func<bool> musicPlaying,
        Func<bool> startPressed,
        Func<bool>? anyButtonJustPressed,
        Func<ResultsPresenter, long>? score,
        int mapPercent,
        int titles,
        Func<JsonObject?>? clearSave,
        Action<int>? sound,
        Action<JsonObject?> onFinished,
        bool startIsLevel = false)
    {
        _screenHost = screenHost;
        _overlay = overlay;
        _content = content;
        _stopMusic = stopMusic;
        _musicPlaying = musicPlaying;
        _startEdge = startIsLevel
            ? () => { bool s = startPressed(); bool edge = s && !_prevStart; _prevStart = s; return edge; }
            : startPressed;
        _anyButtonEdge = anyButtonJustPressed;
        _score = score;
        _mapPercent = mapPercent;
        _titles = titles;
        _clearSave = clearSave;
        _sound = sound;
        _onFinished = onFinished;

        _session = new EndingSession(_canvas, _screenHost);
        _session.Load(content.Read("ENDING/ENDING.PRG"), content.Read("SLUS_010.40"), n => content.Read($"ENDING/ILLUST{n:d2}.BIN"));
        startMusic();
    }

    private static Func<bool> CreateAnyButtonEdge(IGameHost host)
    {
        bool prev = false;
        return () =>
        {
            bool down = host.IsActionPressed("ps_circle") || host.IsActionPressed("ps_cross")
                || host.IsActionPressed("ps_start") || host.IsActionPressed("ps_square")
                || host.IsActionPressed("ps_triangle");
            bool edge = down && !prev;
            prev = down;
            return edge;
        };
    }

    public void Process(double delta)
    {
        if (Finished || _disposed) return;
        if (Results != null) { StepResults(delta); return; }
        if (_session.Advance(delta, _startEdge())) Conclude();
    }

    public void OnInputAction(string action)
    {
        if (Results != null && action.StartsWith("ps_", StringComparison.Ordinal))
            _pressed = true;
    }

    private void Conclude()
    {
        _stopMusic();
        Results = new ResultsPresenter(_screenHost, _overlay, VisibleLines, PixelAspect) { Sound = _sound };
        Results.Configure(_content.Read("SMALL/END.DIS"), _content.Data("ending")?["results"] as JsonObject, null);
        long score = _score?.Invoke(Results) ?? 0;
        int rank = Results.Rank(score, _titles);
        Results.OpenEnding(_content.Read($"SMALL/ENDSCR{rank:d2}.DIS"), (int)score, _mapPercent, _titles);
        _resultsTime = 0;
    }

    private void StepResults(double delta)
    {
        if (_anyButtonEdge?.Invoke() == true) _pressed = true;
        _resultsTime += delta;
        while (_resultsTime >= EndingPlayer.FrameTime * 2 && !Finished)
        {
            _resultsTime -= EndingPlayer.FrameTime * 2;
            bool pressed = _pressed;
            _pressed = false;
            if (Results!.Step(pressed)) continue;
            Finished = true;
            _onFinished(_clearSave?.Invoke());
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stopMusic();
        _screenHost.Clear();
        _overlay.ClearLayer("results");
    }
}
