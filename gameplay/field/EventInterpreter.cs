// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wol.Engine.Flow;
using Wol.Engine.World;

namespace Wol.Games.Vagrant.Field;

/// <summary>A field event command bound at load. Typed presentation commands carry their record in <see cref="Field"/>
/// and leave <see cref="Args"/> unset. Other commands retain their authored arguments.</summary>
public readonly record struct EventCommand(string Type, JsonElement Args, bool Awaited)
{
    public FieldCommand? Field { get; init; }
    public CameraGuidePace? Pace { get; init; }
    public bool PlaceActorOnFloor { get; init; }
    public int? SkipSection { get; init; }
}

/// <summary>A script's destination and arrival. Zone zero means the current zone.</summary>
public sealed record RoomTransition(int Zone, int Map, int TileX, int TileZ, int Level, float Facing,
    bool HalfStep, bool ContinueEvent) : FieldCommand;

/// <summary>
/// Executes a room's event flows and owns their script state: the 1024 retail state flags (story commands change them, event conditions
/// test them, the field reads and writes them), opcode 46's switch byte that 47 tests, the loop counters 4a counts
/// down, and the skip a player has asked for. Converted scripts' conditions, effects and waits bind to these through
/// the engine's state schema ("flags"/n, "switch", "loops"/n, "skip").
/// </summary>
public sealed partial class EventInterpreter : FlowStateSchema<EventInterpreter, EventCommand>, IFlowPresentationBindings<EventInterpreter, EventCommand>, IFlowPresentation<EventCommand>
{
    public const int FlagCount = 1024;

    private readonly IFlowPresentation<EventCommand> _host;
    private readonly Dictionary<string, (FlowProgram<EventInterpreter, EventCommand>[] Programs, string[] Ids)> _programs = new(StringComparer.Ordinal);
    private FlowRuntime<EventInterpreter, EventCommand>? _runtime;
    private string? _pendingChain;
    private (RoomTransition Room, PresentationReceipt? Receipt)? _pendingTransition;
    private string[] _flows = [];
    private (long Sequence, int Section)[] _sections = [];
    private readonly List<int> _restarts = new();
    private readonly List<(PresentationReceipt Id, Func<bool> Done)> _waits = new();
    private readonly List<PresentationReceipt> _completions = new();
    private readonly Dictionary<PresentationReceipt, string> _hostWaits = new();

    public bool Loaded => _runtime != null;
    public bool MainActive => Active(0);
    public bool ChainPending => _pendingChain != null;
    public bool TransitionPending => _pendingTransition.HasValue;
    public string MainInstruction => !Loaded ? "" : MainActive ? "i" + _runtime!.Instruction(0) : "complete";
    public bool Skippable { get; private set; }
    public bool SkipRequested { get; private set; }
    public int Skips { get; private set; }
    public string Pending => $"waits [{string.Join(", ", _waits.ConvertAll(w => $"{_flows[w.Id.Slot]}.{w.Id.Command}"))}] host [{string.Join(", ", _hostWaits.Values)}] completions {_completions.Count}";

    /// <summary>The retail state flags, by index.</summary>
    public readonly int[] Flags = new int[FlagCount];

    /// <summary>Opcode 46's switch byte, which 47's case labels compare.</summary>
    private int _switch;

    /// <summary>Opcode 4a's loop counters, by number.</summary>
    private readonly int[] _loops = new int[256];

    /// <summary>The skippable section the player asked to skip, or -1. Each flow's interrupt for it takes it there.</summary>
    private int _skip = -1;

    public EventInterpreter(IFlowPresentation<EventCommand> host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        // TITLE.PRG 0x8007137c clears game data, then 0x80071254 initializes these two flags to one
        // (0x8007130c). Flag 1 selects normal-play room actors, including the first Minotaur.
        Flags[1] = Flags[0x11C] = 1;
        IntegerSequence("flags", _ => FlagCount, (world, index) => world.Flags[index], (world, index, value) => world.Flags[index] = (int)value);
        for (int index = 0; index < FlagCount; index++) IntegerElement($"flags/{index}", "flags", index);
        IntegerSequence("loops", _ => 256, (world, index) => world._loops[index], (world, index, value) => world._loops[index] = (int)value);
        for (int index = 0; index < 256; index++) IntegerElement($"loops/{index}", "loops", index);
        Integer("switch", world => world._switch, (world, value) => world._switch = (int)value);
        ReadOnlyInteger("skip", world => world._skip);
    }

    /// <summary>The MPD loader clears room variables 0x20..0x3f; a disk resume preserves them (0x800be98c).
    /// A continuing event keeps its pending chain across the room load.</summary>
    public void BeginRoom(bool resume, bool continueEvent = false)
    {
        // A room's start puts the frame step back to 2 (BATTLE.PRG 0x800742c4).
        FrameStep = 2;
        if (!continueEvent) _pendingChain = null;
        _dialogueBoxes.Clear();
        _dialogueChoice = null;
        _pendingResults = null;
        Flags[0xA9] = 0;
        if (!resume) Array.Clear(Flags, 0x20, 0x20);
    }

    /// <summary>The ZND loader clears zone variables 0x40..0x7f, except on resume (0x80088ff4, 0x800beb9c).</summary>
    public void BeginZone(bool resume)
    {
        if (!resume) Array.Clear(Flags, 0x40, 0x40);
    }

    /// <summary>Clears a new script's variables 0x10..0x1f and 0xa8 (0x800bf6dc/0x800bf7dc), switch, loops and skip.</summary>
    private void BeginScript()
    {
        Array.Clear(Flags, 0x10, 0x10);
        Flags[0xA8] = 0;
        _switch = 0;
        Array.Clear(_loops);
        _skip = -1;
        Skippable = SkipRequested = false;
        GameplayCameraInEvent = _returnSuppressed = _skipReturn = false;
    }

    public Func<EventInterpreter, EventCommand> BindPresentation(JsonElement command)
    {
        string type = command.GetProperty("type").GetString()!;
        var args = command.GetProperty("args");
        bool awaited = command.TryGetProperty("await", out var wait) && wait.GetBoolean();
        CameraGuidePace? pace = null;
        var field = type.StartsWith("camera.", StringComparison.Ordinal) ? BindCamera(type, args, out pace)
            : type.StartsWith("actor.", StringComparison.Ordinal) || type == "actors.shown" ? BindActor(type, args)
            : type == "field.transition" ? BindRoomTransition(args) : BindScreen(type, args);
        field ??= BindAudio(type, args) ?? BindDialogue(type, args) ?? BindState(type, args) ?? BindWorld(type, args);
        if (field is not null)
            field = field with { Awaited = awaited, FrameRate = args.TryGetProperty("frame_rate", out var rate) ? rate.GetDouble() : 0 };
        // Keep legacy arguments alive after the document is disposed. Typed commands bind all parameters now.
        var bound = new EventCommand(type, field is null ? args.Clone() : default, awaited)
        {
            Field = field,
            Pace = pace,
            PlaceActorOnFloor = (field is ActorGlide or ActorWalkTo) && args.TryGetProperty("ground", out var ground) && ground.GetBoolean(),
            SkipSection = args.TryGetProperty("skip", out var skip) ? skip.GetInt32() : null,
        };
        return _ => bound;
    }

    private static RoomTransition BindRoomTransition(JsonElement args)
    {
        var tile = args.GetProperty("tile");
        int flags = args.TryGetProperty("flags", out var bits) ? bits.GetInt32() : 0;
        return new RoomTransition(args.GetProperty("zone").GetInt32(), args.GetProperty("map").GetInt32(),
            tile[0].GetInt32(), tile[1].GetInt32(),
            args.TryGetProperty("level", out var level) ? level.GetInt32() : 0, args.GetProperty("facing").GetSingle(),
            HalfStep: (flags & 1) != 0, ContinueEvent: (flags & 4) != 0);
    }

    /// <summary>Compiles and selects an event file. The main flow comes first, followed by its worker threads.</summary>
    public string Load(string name, JsonArray events)
    {
        if (!_programs.TryGetValue(name, out var compiled))
        {
            if (events.Count == 0) throw new ArgumentException($"{name}: no main event flow.");
            var programs = new FlowProgram<EventInterpreter, EventCommand>[events.Count];
            var ids = new string[events.Count];
            for (int i = 0; i < events.Count; i++)
            {
                try
                {
                    var flow = events[i] ?? throw new ArgumentException("Missing flow.");
                    ids[i] = (string?)flow["id"] ?? throw new ArgumentException("Missing flow id.");
                    using var document = JsonDocument.Parse(flow.ToJsonString());
                    programs[i] = FlowProgram<EventInterpreter, EventCommand>.Compile(document.RootElement, this);
                }
                catch (Exception error) when (error is ArgumentException or KeyNotFoundException or FormatException or InvalidOperationException)
                {
                    throw new ArgumentException($"{ids[i] ?? name}: {error.Message}", error);
                }
            }
            _programs[name] = compiled = (programs, ids);
        }

        Unload();
        BeginScript();
        _flows = compiled.Ids;
        _sections = new (long, int)[_flows.Length];
        Array.Fill(_sections, (-1L, -1));
        _runtime = new FlowRuntime<EventInterpreter, EventCommand>(this, compiled.Programs, this);
        return _flows[0];
    }

    public void Start()
    {
        var runtime = _runtime ?? throw new InvalidOperationException("Load an event before starting it.");
        runtime.StartAction("start_" + _flows[0]);
        runtime.Drain();
    }

    /// <summary>Releases a chained event name once the main flow ends.</summary>
    public string? TakeChainedEvent()
    {
        if (MainActive || TransitionPending) return null;
        string? chain = _pendingChain;
        _pendingChain = null;
        return chain;
    }

    /// <summary>Hands the host one room load. A continuing event resumes when the host acknowledges its receipt.</summary>
    public (RoomTransition Room, PresentationReceipt? Receipt)? TakeRoomTransition()
    {
        var transition = _pendingTransition;
        _pendingTransition = null;
        return transition is { } pending ? (pending.Room, pending.Room.ContinueEvent ? pending.Receipt : null) : null;
    }

    public void Unload()
    {
        if (_runtime is { } runtime)
            for (int slot = 0; slot < _flows.Length; slot++) runtime.Cancel(slot);
        ResetRoomWaits();
        _restarts.Clear();
        _pendingTransition = null;
        _dialogueChoice = null;
        _pendingResults = null;
        _runtime = null;
    }

    /// <summary>Clears waits tied to the departing room's presentation, including when its script continues.</summary>
    public void ResetRoomWaits()
    {
        _waits.Clear();
        _completions.Clear();
    }

    /// <summary>Polls a host condition on the event clock in the same order as the script's thread joins.</summary>
    public void WaitFor(PresentationReceipt receipt, Func<bool> done) => _waits.Add((receipt, done));

    /// <summary>Queues a host acknowledgement for the next event frame. Retired receipts are ignored.</summary>
    public void Complete(PresentationReceipt receipt) => _completions.Add(receipt);

    /// <summary>Advances the interpreter by one 30 Hz event frame.</summary>
    public void Step()
    {
        var runtime = _runtime ?? throw new InvalidOperationException("Load an event before advancing it.");
        foreach (var (id, done) in _waits.ToArray())
            if (done()) { _waits.Remove((id, done)); Complete(id); }
        foreach (var receipt in _completions)
        {
            if (!runtime.Complete(receipt)) continue;
            // A receipt the host and a polled condition may both finish (an animation wait) is done with either.
            _waits.RemoveAll(wait => wait.Id == receipt);
            _hostWaits.Remove(receipt);
            if (_dialogueChoice == receipt) _dialogueChoice = null;
            if (_pendingResults is { } results && results.Receipt == receipt)
            {
                _pendingResults = null;
                if (results.ClearFlag) SetFlag(0xB6, 0);
            }
        }
        _completions.Clear();
        runtime.AdvanceTick();
        if (_restarts.Count == 0) return;
        var restarts = _restarts.ToArray();
        _restarts.Clear();
        foreach (int slot in restarts) { runtime.Cancel(slot); runtime.Start(slot); }
        runtime.Drain();
    }

    public void Skip()
    {
        if (_runtime is not { } runtime || !Skippable) return;
        Skippable = SkipRequested = false;
        Skips++;
        var sections = new SortedSet<int>();
        for (int slot = 0; slot < _flows.Length; slot++)
            if (_sections[slot].Section >= 0 && Active(slot)) sections.Add(_sections[slot].Section);
        foreach (int section in sections)
        {
            _skip = section;
            try
            {
                for (int slot = 0; slot < _flows.Length; slot++)
                    if (_sections[slot].Section == section && Active(slot)) runtime.Invalidate(slot);
                runtime.Drain();
            }
            finally { _skip = -1; }
        }
    }

    private bool Active(int slot) =>
        _runtime != null && (uint)slot < _flows.Length &&
        _runtime.Status(slot) is not (FlowStatus.Idle or FlowStatus.Complete or FlowStatus.Cancelled or FlowStatus.Faulted);

    void IFlowPresentation<EventCommand>.Present(in PresentationReceipt receipt, in EventCommand command)
    {
        ref var section = ref _sections[receipt.Slot];
        if (section.Sequence != receipt.Sequence) section = (receipt.Sequence, -1);
        if (command.SkipSection is { } skip) section.Section = skip;

        var runtime = _runtime!;
        switch (command.Type)
        {
            case "thread.start":
            {
                int slot = ThreadSlot(command, required: true);
                // A self-restart takes effect after all flows have run for this frame.
                if (slot == receipt.Slot) { runtime.Suspend(slot); _restarts.Add(slot); }
                else { runtime.Cancel(slot); runtime.Start(slot); }
                break;
            }
            case "thread.join":
            {
                int slot = ThreadSlot(command, required: false);
                WaitFor(receipt, () => !Active(slot));
                break;
            }
            case "thread.stop":
            {
                int slot = ThreadSlot(command, required: true);
                _restarts.Remove(slot);
                runtime.Cancel(slot);
                break;
            }
            case "event.section":
                break;
            case "skip.section":
                Skippable = command.Args.GetProperty("open").GetBoolean();
                if (!Skippable) SkipRequested = false;
                break;
            case "skip.request":
                SkipRequested = true;
                break;
            case "event.chain":
                _pendingChain = "event_" + command.Args.GetProperty("event").GetString();
                break;
            case "field.transition":
                var room = (RoomTransition)command.Field!;
                _pendingTransition = (room, receipt.Awaited ? receipt : null);
                break;
            default:
                if (command.Field is CameraGameplay gameplay)
                {
                    GameplayCameraInEvent = gameplay.Enabled;
                    if (GameplayCameraInEvent) _returnSuppressed = _skipReturn = true;
                    break;
                }
                if (command.Field is CameraReturn handoff && !AllowsCameraReturn(handoff)) break;
                switch (command.Field)
                {
                    case DefineDialogueBox box:
                        _dialogueBoxes[box.Box] = box.Layout;
                        return;
                    case DialogueDuration duration:
                        if (_dialogueBoxes.TryGetValue(duration.Box, out var layout))
                            _dialogueBoxes[duration.Box] = layout with { OpenFrames = duration.Frames };
                        break;
                    case DialogueNumber number:
                        ReadDialogueNumber(number);
                        return;
                    case ButtonWait button:
                        ClearButtons();
                        int remaining = button.Ticks;
                        WaitFor(receipt, () => IsButtonPressed(button.Mask) || button.Ticks > 0 && --remaining <= 0);
                        return;
                    case DialogueChoose when receipt.Awaited:
                        _dialogueChoice = receipt;
                        break;
                    case FlagSet flag:
                        SetFlag(flag.Flag, flag.Value);
                        if (receipt.Awaited) Complete(receipt);
                        return;
                    case FlagCombine combine:
                        CombineFlag(combine);
                        if (receipt.Awaited) Complete(receipt);
                        return;
                    case TimerSet timer:
                        SetTimer(timer);
                        if (receipt.Awaited) Complete(receipt);
                        return;
                    case TimerHold hold:
                        HoldTimer(hold.Held);
                        if (receipt.Awaited) Complete(receipt);
                        return;
                    case FrameStepSet step:
                        FrameStep = step.Blanks;
                        if (receipt.Awaited) Complete(receipt);
                        return;
                    case ActorRedraw when Flags[172] == 0:
                        if (receipt.Awaited) Complete(receipt);
                        return;
                }
                var output = command;
                if (command.Field is MusicSlotCommand music)
                {
                    var resolved = ResolveMusicSlot(music);
                    if (resolved == null) break;
                    output = command with { Field = resolved with { Awaited = music.Awaited, FrameRate = music.FrameRate } };
                }
                else if (command.Field is ActorPath path)
                    output = command with { Field = path with { Snap = SkipRequested } };
                else if (command.Field is ShowDialogueText text)
                    output = command with { Field = ResolveDialogue(text) };
                else if (command.Field is DialogueChoose choose)
                    output = command with { Field = choose with { InitialIndex = Flags[17] - 1 } };
                else if (command.Field is ResultsMenuRequest resultsRequest)
                {
                    var resolved = ResolveResults(resultsRequest, receipt);
                    if (!resolved.ShowResults && !resolved.RecordTimeTrial)
                    {
                        if (receipt.Awaited) Complete(receipt);
                        else if (resultsRequest.Op is not (13 or 15)) SetFlag(0xB6, 0);
                        return;
                    }
                    output = command with { Field = resolved };
                }
                else if (command.Field is PictureSet { Blend: ScreenPictureBlend.Wipe } wipe)
                    output = command with { Field = DrawWipe(wipe) };
                if (receipt.Awaited) _hostWaits[receipt] = $"{command.Type}({output.Field?.GetType().Name ?? "none"})";
                _host.Present(receipt, output);
                break;
        }
    }

    private int ThreadSlot(in EventCommand command, bool required)
    {
        string? target = command.Args.GetProperty("event").GetString();
        int slot = Array.IndexOf(_flows, target);
        if (required && slot < 0) throw new InvalidOperationException($"{command.Type} refers to missing event thread {target}.");
        return slot;
    }

    void IFlowPresentation<EventCommand>.Cancel(in PresentationReceipt receipt)
    {
        var id = receipt;
        if (_pendingTransition?.Receipt == id) _pendingTransition = null;
        if (_dialogueChoice == id) _dialogueChoice = null;
        if (_pendingResults?.Receipt == id) _pendingResults = null;
        _waits.RemoveAll(wait => wait.Id == id);
        _completions.Remove(id);
        if (_hostWaits.Remove(id)) _host.Cancel(receipt);
    }
}
