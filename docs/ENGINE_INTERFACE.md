<!-- SPDX-License-Identifier: AGPL-3.0-only -->

# The wol-engine interface

This document specifies the interface between a **portable game library** and the
**host engine** that presents it. It is written for people who want to implement
a host: a new renderer, a new platform, or a different engine entirely, that can
run Project Vagrant without the game being rewritten.

Everything here is a contract that already exists in code. The type names,
member names and signatures are the real ones; the prose explains what a host
must do to satisfy them. Where the contract is silent, this document says so
rather than inventing a rule.

- The ownership rule that decides who owns what: [ENGINE_CONTRACT.md](ENGINE_CONTRACT.md).
- The game that consumes these contracts: [..](../README.md).
- The game-side ports (the interfaces the game defines and a host must feed):
  [Game-side ports](#game-side-ports).

## Contents

- [How the pieces fit](#how-the-pieces-fit)
- [The assemblies](#the-assemblies)
- [What a host must provide](#what-a-host-must-provide)
- [IGameHost](#igamehost)
- [IGameApp and the descriptor](#igameapp-and-the-descriptor)
- [IAssetBackend](#iassetbackend)
- [IPortableFieldPresentation](#portablefieldpresentation)
- [IScreenOverlay and OverlayLayer](#iscreenoverlay-and-overlaylayer)
- [IModelPreviewStage](#imodelpreviewstage)
- [IPs1ScreenHost](#ips1screenhost)
- [IAudioHost, IPcmAudioOutput, IPs1AudioSandbox](#iaudiohost-ipcmaudiooutput-ips1audiosandbox)
- [IUIOverlay](#iuioverlay)
- [IInstallHost](#iinstallhost)
- [Movies](#movies)
- [The flow runtime](#the-flow-runtime)
- [Portable data types](#portable-data-types)
- [Command records](#command-records)
- [Game-side ports](#game-side-ports)
- [Clocks and determinism](#clocks-and-determinism)
- [A minimal host](#a-minimal-host)
- [Conformance checklist](#conformance-checklist)
- [Versioning](#versioning)

## How the pieces fit

A portable game is an ordinary .NET library that knows nothing about any
renderer. It owns the game's rules, its data formats and its authoritative
state. It talks to the engine only through plain .NET interfaces, and it uses
only `System.Numerics` vectors, `RasterImage` pixels and plain records.

The host is the other half: it owns windows, renderers, audio devices, input,
storage and the platform. It implements the interfaces below and calls the game
back.

~~~text
                 your host engine (Unreal, SDL, a custom renderer, ...)
                                 |
        IGameHost   IAssetBackend   IPortableFieldPresentation
        IScreenOverlay   IAudioHost   IUIOverlay   IPs1ScreenHost
        IInstallHost   IPs1AudioSandbox   IPcmAudioOutput
                                 |
                    WolEngine.Core / WolEngine.PS1
                    (plain .NET, no renderer)
                                 |
                    Vagrant.Gameplay  (the game's rules)
                                 |
                    Wol.Engine.Models.RiggedModel, RasterImage, records
~~~

Three properties make the split work and are worth stating plainly:

1. **The game never names a device.** No texture, no mesh handle, no audio
   stream, no window. If a type from your engine would have to appear in the
   game library, the design is wrong; put it behind one of these interfaces.
2. **The game owns the bytes.** The game hands the engine a `RasterImage` or a
   `RiggedModel` and keeps ownership. The engine reads them synchronously and
   makes whatever device resources it wants. The engine does not mutate them.
3. **Everything crossing the boundary is a value.** Records and structs, so
   there is no shared mutable state to reason about, except where a contract
   explicitly says otherwise (the two mutable-state ports: the title's menu
   state and the field's inventory are game-side, not engine-side).

## The assemblies

| Assembly | Target | Contains |
| --- | --- | --- |
| `WolEngine.Core` | net10.0, no renderer | The interfaces on this page, the flow runtime, the portable data types and the command records. |
| `WolEngine.PS1` | net10.0, no renderer | PlayStation 1 surfaces a game may need: `IPS1Disc`, `Ps1GpuCanvas`, `Ps1Tim`, `Ps1GteProjection`, `Ps1Exe`, `Ps1Color`, `PlayStationDisc`. |
| `WolEngine.PS2` | net10.0, no renderer | The PlayStation 2 counterparts (`IPS2Disc`, `PS2Movie`, `PS2Vag`, `PS2Elf`, `PS2Gs`, `PS2ProgramStream`). |
| `WolEngine` | Godot 4.7.2 | The reference implementation of every interface above. |

A portable game references `WolEngine.Core` (and `WolEngine.PS1` for a PS1
game) and nothing else. `Vagrant.Gameplay.csproj` is the worked example: it
imports `WolEngine.Core.props` and `WolEngine.PS1.props` and has no Godot
reference at all.

`WolEngine.Core` carries a few libraries that are convenient rather than
contractual (`Combat`, `Party`): they are the engine's own helpers for other
games. A host does not implement them.

## What a host must provide

A host that wants to run a portable game must implement:

| Interface | Required | What it is |
| --- | --- | --- |
| `IGameHost` | yes | The application's window, settings dialog, video, input and audio routing. |
| `IAssetBackend` | yes | Compiles decoded models and images into the host's own artifact format. |
| `IPortableFieldPresentation` | for 3D | The realtime scene: actors, cameras, lights, fog, screen effects. |
| `IScreenOverlay` | for 2D | Layered 2D drawing in virtual console coordinates. |
| `IAudioHost` | yes | Sound playback. |
| `IPcmAudioOutput` | for streaming | A device the game can push PCM into. |
| `IPs1AudioSandbox` | for PS1 audio | Runs a game's verified sound driver and renders its samples. |
| `IUIOverlay` | optional | Declarative modal panels. |
| `IModelPreviewStage` | optional | An offscreen 3D model view for status screens. |
| `IPs1ScreenHost` | for PS1 2D | Presents a software-rendered PlayStation 1 transfer buffer. |
| `IInstallHost` | optional | Image encoding and PS2 helpers for disc installers. |

Every interface on this page has a **default implementation** for its optional
members. The default body is a no-op, returns a neutral value, or returns
`false`. A host that does not implement an optional capability returns the
default and the game carries on without it. The defaults are deliberate: a
partial host is useful, and the game knows how to run without any of them.

## IGameHost

`Wol.Engine.Host.IGameHost` is the application's boundary. The game never sees
anything else.

~~~csharp
public interface IGameHost
{
    string InstallRoot { get; }
    string UserDataRoot { get; }
    IInstallHost InstallHost { get; }
    IAssetBackend AssetBackend { get; }
    IAudioHost Audio { get; }
    IScreenOverlay SubtitleOverlay { get; }
    // ...
}
~~~

### Paths

- `InstallRoot` — where the game's installed content lives. The game reads
  verified disc files from here; it never writes to it.
- `UserDataRoot` — the game's writable directory: saves, settings, caches.
  The host owns the platform's conventions for this (on Windows
  `%APPDATA%`, on macOS `~/Library/Application Support`, on Linux `XDG`). A
  host that gets this wrong loses the player's saves.

### Services

- `InstallHost` — see [IInstallHost](#iinstallhost).
- `AssetBackend` — see [IAssetBackend](#iassetbackend).
- `Audio` — see [IAudioHost](#iaudiohost-ipcmaudiooutput-ips1audiosandbox).
- `SubtitleOverlay` — an `IScreenOverlay` the host has already mounted for
  subtitles or notices. A host that has none can still return a working
  overlay; the game will draw into it and nothing else will read it.

### Factories

These create host objects. The host decides their lifetime and their
composition; the game holds them only while it needs them.

~~~csharp
IScreenOverlay CreateScreenOverlay(string name, int layer, OverlayBlend blend = OverlayBlend.Normal);
IModelPreviewStage CreateModelPreviewStage(string name, int layer, int width, int height,
    float fovDegrees, float near, float far, IScreenOverlay targetOverlay, string atlasId);
IPs1ScreenHost CreatePs1Screen(string name, int layer);
IPs1AudioSandbox CreatePs1AudioSandbox();
IPcmAudioOutput CreatePcmAudioOutput(int sampleRate, float bufferSeconds = 0.08f);
IUIOverlay CreateUIOverlay(string name, int layer);
~~~

The `name` is a stable identifier for the object (used for debugging and for
host-side bookkeeping); `layer` is the draw order within the host's own
compositor. The game does not assume a particular layer number is free; it asks
for what it needs and the host resolves the conflict.

### Settings

~~~csharp
bool SettingsOpen { get; }
void OpenSettings();
void OpenSettings(IReadOnlyList<PortableToggleOption>? toggles);
~~~

`OpenSettings()` opens the host's own options dialog. The overload with
toggles opens the same dialog with the game's own toggles added to it:
`PortableToggleOption` carries a name, a description, separate on and off
labels and descriptions, the current value and a change callback.

The host owns the dialog's presentation and persistence. The game supplies the
game's own options and reads their values back through the callback it passed.
A host may ignore the toggles and open its plain dialog, but then the game's
toggles are unreachable and the game should be told so by the host refusing to
call the callback.

### Notice, pause and layout

~~~csharp
void SetNoticeText(string text);
void SetPauseVisible(bool visible);
void SetPauseImage(RasterImage image);
void SetStageLayout(bool showVideo, bool show2DScreen, bool showNotice, bool showFrame, bool showField, bool showScenePicture);
~~~

The host lays out its own picture. `SetStageLayout` tells it which parts of
that picture are live at a given moment:

| Flag | The picture shows |
| --- | --- |
| `showVideo` | The movie or the title video. |
| `show2DScreen` | The PlayStation 1 2D screen (the console's own frame buffer). |
| `showNotice` | The notice text. |
| `showFrame` | The frame drawn around the 2D screen. |
| `showField` | The 3D field. |
| `showScenePicture` | A still picture belonging to a scene. |

The host is free to lay these out as it likes, as long as a flag that is true
means that part is visible and a flag that is false means it is not.

### Video

~~~csharp
void PlayVideoFile(string filePath);
void PlayPs1StrVideo(string rawSectorPath);
void StopVideo();
bool VideoPlaying { get; }
double VideoPosition { get; }
event Action? VideoFinished;
~~~

`PlayPs1StrVideo` plays a raw PlayStation 1 STR stream (MDEC pictures with
interleaved XA audio) that has already been copied out of the disc as raw
sectors. The host must play the pictures and the sound together, and raise
`VideoFinished` when the stream ends.

The position is in seconds and is used to keep the game's music and the movie
in step; a host whose position does not advance while the video plays will
desynchronise the title.

### PlayStation 1 XA audio

~~~csharp
void PlayPs1XaAudio(string rawSectorPath, int interleave);
void StopPs1XaAudio();
bool Ps1XaPlaying { get; }
~~~

`interleave` is how many sectors hold one audio packet (four for the retail
disc). The host plays the interleaved stereo packets as one stream.

### Input

~~~csharp
bool AudioMono { get; set; }
bool IsActionPressed(string action);
bool IsActionJustPressed(string action);
float GetAxis(string negativeAction, string positiveAction);
Vector2 ViewportSize { get; }
void SetJoyVibration(float weak, float strong, float seconds);
~~~

Actions are named strings. The names are the game's, and they are declared in
the game's `GameAppDescriptor` (`ControlActions` and `ControlLabels`), so the
host can build its own configuration screen from them. The reference host
binds them to a PlayStation pad and to a keyboard.

- `IsActionPressed` is the level; `IsActionJustPressed` is the edge, true
  for exactly one frame per press.
- `GetAxis` returns a value in `[-1, 1]`: negative for the negative action,
  positive for the positive action.
- `SetJoyVibration` takes a linear weak and strong amplitude and a duration in
  seconds.

The edge semantics matter: the game counts edges, and a host that reports a
pressed button on two consecutive frames will double-count every input.

### The picture

~~~csharp
void ShowMovieFrame(MoviePicture frame);
void ClearMoviePicture();
void Set2DFrame(IReadOnlyList<Sprite2DCommand> commands, float fadeAlpha);
RasterImage DecodePng(byte[] pngBytes);
void ChangeScene(string scenePath, RasterImage? loadingImage = null, bool showLoading = false);
~~~

`Set2DFrame` draws a list of textured quads in virtual canvas coordinates.
`Sprite2DCommand` carries the texture id, the image, the destination position
and size, an optional source rectangle, alpha and an additive flag.

`DecodePng` is a convenience for hosts that cannot decode PNG themselves: it
returns a `RasterImage` from PNG bytes. A host with its own image loader can
ignore it.

`ChangeScene` asks the host to load another scene. The `scenePath` is the
host's own scene path format; the game does not parse it.

### Stage mounts

~~~csharp
PortableStageMount CreateStageMount(string name, bool inSubViewport);
~~~

A `PortableStageMount` pairs an `IPortableFieldPresentation` (the 3D scene)
with an `IScreenOverlay` (the screen effects drawn over it) and a visibility
toggle. The host decides whether the stage lives in a sub-viewport or in the
main picture. The game disposes the mount when the field ends.

### Everything else

~~~csharp
string[] CommandLineArgs => Array.Empty<string>();
bool IsHeadless => false;
void Log(string message) { }
void LogError(string message) { }
void ShowFatalDialog(string title, string message, string okLabel, Action onClosed) => onClosed();
void Quit(int exitCode = 0) { }
RasterImage? CaptureViewport() => null;
void SetViewportClip(int x, int y, int width, int height) { }
void ClearViewportClip() { }
~~~

These have defaults, and the defaults are the behaviour a headless checker
wants: no arguments, not headless, no logging, no dialog (the callback runs
immediately), no quit. A host that overrides them must keep the same
semantics — in particular `ShowFatalDialog` must run `onClosed` exactly once,
or the game will never return from an error.

## IGameApp and the descriptor

The game implements `IGameApp`; the host finds the type through the assembly
attribute and calls it.

~~~csharp
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class WolGameAppAttribute : Attribute
{
    public WolGameAppAttribute(Type appType) => AppType = appType;
    public Type AppType { get; }
}
~~~

Project Vagrant registers itself like this (`EngineBootstrap.cs`):

~~~csharp
[assembly: WolGameApp(typeof(Wol.Games.Vagrant.Runtime.VagrantApp))]
~~~

The host's lifecycle with the game:

~~~csharp
public interface IGameApp : IDisposable
{
    GameAppDescriptor Descriptor { get; }
    bool IsInstalled(string installRoot, string cliDiscPath, out string failure);
    string InstallFromDisc(string installRoot, string discPath, IInstallHost host, Action<string> progress);
    string InstallFromDiscs(string installRoot, IReadOnlyList<string> discPaths, IInstallHost host, Action<string> progress);
    void Start(IGameHost host, string installRoot, string cliDiscPath);
    void Process(double delta);
    void PhysicsProcess(double delta);
    bool HandleInputAction(string action);
    bool HandleRawKey(int key);
}
~~~

- `IsInstalled` reports whether the game is ready to run. On failure it sets
  `failure` to a message the host shows the player, and returns `false`. The
  game must not start without its content.
- `InstallFromDisc` installs and returns an empty string on success, or a
  message the host shows on failure. It calls `progress` as it works.
- `Start` hands over the host and the install root. The game reads its
  content from there and never asks the host for anything else.
- `Process` is called once per rendered frame; `PhysicsProcess` once per
  fixed simulation step. The game uses `PhysicsProcess` for its own 30 Hz
  clock and does not use `delta` for game timing.
- `HandleInputAction` returns `true` when the game consumed the action.
- `HandleRawKey` returns `true` when the game consumed the key.

### The descriptor

`GameAppDescriptor` is declarative metadata the host uses to build its own
installer, settings and help screens without game-specific code.

~~~csharp
public sealed record GameAppDescriptor(
    string Title,
    string LegacyAppDataName,
    string DefaultInstallSubdir,
    string InstallPrompt,
    string FileFilter,
    string FileDialogTitle,
    int SettingsOriginalFrameRate,
    string SettingsFooterNote,
    string[] ControlActions,
    string[] ControlLabels,
    string RequiredNativeClass,
    int VirtualWidth = 512,
    int VirtualHeight = 448,
    int DiscCount = 1,
    string[]? DiscLabels = null,
    string[]? ExtraNativeClasses = null,
    IReadOnlySet<string>? DisallowedExtensions = null,
    IReadOnlySet<string>? DisallowedDigests = null,
    bool StageSquarePixels = false);
~~~

| Member | Meaning |
| --- | --- |
| `Title` | The window and application title. |
| `LegacyAppDataName` | The user-data directory name, so that saves survive an engine change. |
| `DefaultInstallSubdir` | The subdirectory of `UserDataRoot` the game installs into. |
| `InstallPrompt`, `FileFilter`, `FileDialogTitle` | What the host's file chooser says. |
| `SettingsOriginalFrameRate` | The frame rate the console ran at, shown in the settings. |
| `SettingsFooterNote` | A note shown at the foot of the settings. |
| `ControlActions`, `ControlLabels` | The action names and their labels, in the same order. |
| `RequiredNativeClass` | The engine's native class the game needs (Project Vagrant needs `NativePs1AudioSandbox`). |
| `VirtualWidth`, `VirtualHeight` | The virtual frame the game draws in. |
| `DiscCount`, `DiscLabels` | How many discs, and their names. |
| `ExtraNativeClasses` | Further native classes the game needs. |
| `DisallowedExtensions`, `DisallowedDigests` | Files the host must not pick (so a player cannot install the wrong file). |
| `StageSquarePixels` | Whether a mounted stage draws with square pixels in the 4:3 screen's shape. |

## IAssetBackend

The game decodes a model or a picture into portable data and asks the backend
to turn it into an artifact the host can load quickly. The bytes are opaque to
the game.

~~~csharp
public interface IAssetBackend
{
    string CacheIdentity { get; }
    byte[] CompileModel(RiggedModel model);
    byte[] EncodeImage(RasterImage image);
    RasterImage DecodeImage(byte[] encoded);
}
~~~

- `CacheIdentity` identifies the backend and the version of its artifact
  format. **Change it whenever cached artifacts become incompatible.** The game
  stores it in the cache path, so two backends never read each other's caches.
  A backend that changes its format without changing its identity corrupts
  the player's cache; that is the one mistake this interface cannot catch.
- `CompileModel` turns decoded model data into the host's model artifact.
- `EncodeImage` and `DecodeImage` round-trip a picture through the host's
  format, so the game can keep a decoded picture in a cache and get it back.

The game keeps ownership of the model and image data it passes in. The backend
reads it, does not mutate it, and does not retain it beyond the call unless it
copies what it needs.

## IPortableFieldPresentation

This is the big one: the realtime 3D scene. It is a single wide interface
because the scene is one thing, but the members group cleanly.

It has 167 members. The groups below cover the ones a host has to get
right; the rest are the optional members, the retro presentation controls and
the read-back queries, and they are listed in the source, which is the
authority. Every optional member has a default body, so a host that
skips one keeps its behaviour.

### Scene and actors

~~~csharp
int LoadedModels { get; }
int WalkmeshLayerCount { get; }
string PlayerId { get; set; }
int PlayerTriangle { get; }
bool ControlEnabled { get; set; }
bool CameraScriptMode { get; set; }
bool MirrorView { get => false; set { } }

bool HasActor(string actorId);
Vector3 ActorPosition(string actorId);
bool ActorVisible(string actorId);
Matrix4x4 ActorWorldMatrix(string actorId);

bool LoadField(PortableFieldDocument document, IReadOnlyDictionary<string, RasterImage> textures);
bool LoadModels(IReadOnlyList<PortableModel> models, IReadOnlyDictionary<string, RasterImage> textures);
void PrepareEnvironment();

bool AddActor(string actorId, int model, Vector3 position, Matrix4x4? basis = null);
bool SetActorTransform(string actorId, Vector3 position, Vector3 rotationDegrees, Vector3 scale);
bool SetActorBasisTransform(string actorId, Vector3 position, Matrix4x4 basis);
bool SetActorVisible(string actorId, bool visible);
bool SetActorSurfaceVisible(string actorId, int surface, bool visible);
bool AttachPlayer(string id, int layerIndex = -1, bool requireSurface = true);
PortableSurfaceHit SurfacePosition(Vector3 point, int startTriangle = -1, int layerIndex = -1);
~~~

`LoadField` takes the whole room: its models, its walkmeshes, its lights, its
background layers. `AddActor` instantiates one of the room's models.
`AttachPlayer` makes an actor the camera's subject. `SurfacePosition` answers
"what is under this point", which the game uses to put an actor on the floor.

### Camera

~~~csharp
Vector3 CameraEye { get; set; }
Vector3 CameraTarget { get; set; }
Vector3 CameraGlobalPosition { get; }

bool FollowCamera(string actor, float ticks = 0);
bool SetCameraGeometry(float distance, float verticalFov, float azimuth, float pitchDegrees, float spriteNear = 0);
bool SetCameraLimits(Vector2 minimum, Vector2 maximum);
bool SetCameraFocusHeight(float? height) => false;
bool SetCameraPerspective(float fovDegrees, float near, float far);
bool SetCameraLensShift(Vector2 shift) => false;
void SetCameraTransform(Vector3 eye, Vector3 target, Vector3 up);
bool SetCameraView(Vector3 eye, Vector3 target) => false;
bool SetCameraOrbitControl(bool enabled, float step = MathF.PI / 4f, int ticks = 8) => false;
bool SnapCamera(CameraPart component, Vector3 destination) => false;
Vector2 ProjectToScreen(Vector3 worldPosition) => default;
bool IsBehindCamera(Vector3 worldPosition) => false;
PortableCameraView? GetCameraView() => null;
~~~

The camera has two framings that a host must keep apart:

- **Gameplay framing** (`SetCameraGeometry`, `FollowCamera`, limits, focus
  height) is the console's third-person camera: a distance, a vertical field
  of view, an azimuth and a pitch, turning in eighths of a circle.
- **Scripted framing** (`SetCameraTransform`, `SetCameraView`) is the event
  script's camera, given as an eye and a target.

`SetCameraLensShift` moves the projection's centre without turning the camera,
as a console that centres its projection off the middle of the picture does.

`GetCameraView` returns the camera's basis so the game can reason about
world-to-screen without asking the host for every point.

### Light and fog

~~~csharp
bool SetAmbientLight(Rgba32 color, bool linearColor = false);
void PrepareDirectionalLight(string id);
bool SetDirectionalLight(string id, Rgba32? color = null, Vector3? direction = null, bool linearColor = false);
bool SetDepthFog(Rgba32 color, float near, float far, float minimumSpan = 0, bool affectBackground = true, float strength = 1, float curve = 1);
bool SetDisplayFog(Rgba32 color, float near, float far, float nearDensity, float farDensity) => false;
void SetPointLight(int index, Vector3 position, Vector3 color, float range = 40f, float attenuation = 1f);
void ClearPointLights();
~~~

Two fogs exist and they are not interchangeable:

- **Depth fog** is the ordinary distance fog: colour, near and far plane.
- **Display fog** is mixed in the values the screen shows, as the PS2's GS
  mixes it, over the surfaces that take fog: each vertex keeps a + b/z of
  its colour, through `nearDensity` of the fog at `near` and `farDensity` at
  `far`. Densities of 0 clear it.

### Rigs and animation

~~~csharp
bool BindActorRig(string actorId, IReadOnlyList<PortableBoneRest> bones);
bool SetActorRigPose(string actorId, ReadOnlySpan<PortableBonePose> poses);
bool SetActorAnimation(string actorId, string animation, bool defaultForIdle = false) => false;
bool SetActorAnimationSpeed(string actorId, float speedScale) { }
string ActorCurrentAnimation(string actorId) => "";
double ActorAnimationPosition(string actorId) => 0.0;
double ActorAnimationLength(string actorId, string? clip = null) => 0.0;
bool HasActorAnimation(string actorId, string clip) => false;
Matrix4x4? ActorBoneGlobalTransform(string actorId, string boneName) => null;
~~~

The game owns the animation data (`RigClip`) and the rest poses
(`PortableBoneRest`); the host owns the skinning and the playback. The
animation's own cumulative movement is applied by the host to the actor.

### Models and artifacts

~~~csharp
bool SpawnCompiledModel(string actorId, string cacheKey, byte[] artifact, int headBone = -1) => false;
bool AddCompiledAnimationClips(string actorId, IReadOnlyList<(string Clip, RigClip Animation)> clips) => false;
bool AttachCompiledEquipment(string actorId, int boneIndex, string cacheKey, byte[] artifact, bool shield, Matrix4x4 localTransform, bool visible = true) => false;
void SetActorEquipmentVisible(string actorId, bool weaponVisible, bool shieldVisible) { }
void ClearActorEquipment(string actorId) { }
~~~

These are the `IAssetBackend` path: the game compiled the model through the
backend, cached the bytes under `cacheKey`, and hands the bytes to the host.
The `gltf` variants (`SpawnGltfActor`, `AddActorAnimationSet`,
`AttachActorEquipment`) are the older path where the host loads a file by
path; a host that implements only the compiled path is fine.

### Screen effects

The screen effects are the console's own: fades, colour washes, distortions,
the encounter swirl, prompts and dialogue boxes.

~~~csharp
bool SetScreenBackground(Rgba32 color) => false;
void FadeScreen(bool fadeIn, int ticks) { }
void SetScreenFade(ScreenFadeMode mode, float level, float ratePerTick) { }
bool SetScreenColorEffect(Rgba32 color, int ticks, PortableScreenBlend blend = PortableScreenBlend.Mix, bool actorClock = false, float gain = 1f, bool releaseWhenZero = false) => false;
bool SetScreenDistortion(PortableScreenDistortion distortion) => false;
bool SetScreenTwist(Vector2 frame, float turn, float gain, bool held, float trail = 0f) => false;
void StopScreenTwist() { }
bool StopScreenDistortion(int ticks = 0, bool release = false) => false;
bool SetScreenPrompt(string text, bool visible = true) => false;
float ScreenFadeLevel => 0f;
~~~

`SetScreenTwist` is the encounter swirl: the picture is drawn through a 64 by
64 grid on a square as wide as `frame`, pinched toward the centre, each ring
of the grid turned clockwise about the centre by `turn` radians times its ring
over eight frames, its colour multiplied by `gain`. Held, it twists a copy of
the display taken when it was first held; otherwise the frame as it is drawn.
With a `trail`, it twists the display as last shown outside the square
instead, so the twist trails its earlier frames there.

### Dialogue and quads

~~~csharp
void OpenDialogue(string actorId, string text, PortableDialogueStyle style) { }
void AdvanceDialogue() { }
void SetDialogueBox(string channelId, PortableDialogueBox box);
void CloseDialogue(string actorId, bool removed = false);
bool ShowScreenQuads(string key, IReadOnlyList<PortableScreenQuad> quads, IReadOnlyDictionary<string, RasterImage>? textures = null, Vector2? screenPosition = null, string actorId = "") => false;
bool ShowScreenPolygons(string key, IReadOnlyList<PortableScreenPolygon> polygons, IReadOnlyDictionary<string, RasterImage>? textures = null) => false;
void HideScreenQuads(string key) { }
void HideScreenPolygons(string key) { }
~~~

`PortableDialogueBox` carries the text, the box's place and size, the fill and
edge colours, whether the fill is blended in display values (as a console's
frame buffer blends), the alternate line colour an interlaced window uses, the
text's padding, its size and line height, and the continue marker.

### Lines, triangles and effects

~~~csharp
void DrawLines(string key, ReadOnlySpan<PortableLine> lines, bool additive = true, uint layerMask = 1) { }
void DrawTriangles(string key, ReadOnlySpan<PortableTriangle> triangles, uint layerMask = 1, float emissionBoost = 0f) { }
void RemoveTriangles(string key) { }
void SetEffectLight(string key, Vector3 position, Vector3 color, int sprites, float range) { }
void RemoveEffectLight(string key) { }
float EffectEmissionBoost => 0f;
~~~

The keys name a group of lines or triangles so the game can replace or remove
it as one.

### Retro presentation

The members marked *retro* exist because the game reproduces a PlayStation's
look, not because the interface requires it.

~~~csharp
bool SetAffineTextures(int gridX, int gridY) => false;
bool SetColourDepth(int bits) => false;
bool SetOrderingTable(PortableOrderingTable? table) => false;
bool SetModelDepthCue(PortableModelDepthCue? cue) => false;
bool SetVertexLight(PortableVertexLight? light, string set = "") => false;
bool SetModelVertexColours(string actorId, IReadOnlyList<Vector4[]?>? colours, bool unshaded = false) => false;
bool SetGeometryTint(int weight, int ticks) => false;
bool SetOrderingTable(float unitScale, float nearBias, float farBias, float actorBias, int subdivisions, float nearClip, float lastEntry) => false;
~~~

A host that does not implement these renders the game correctly but without
the console's texture warping, 15-bit colour and depth sorting.

### The presentation clock

~~~csharp
float PresentationHz { get => 60f; set { } }
bool PhysicsProcessing { get => true; set { } }
void AdvancePresentation() { }
void CommitPresentationFrame() { }
~~~

The game drives the scene from its own 30 Hz clock. A host that renders at a
different rate should keep the scene's interpolation between the 30 Hz steps:
`AdvancePresentation` advances the scene's own state, `CommitPresentationFrame`
publishes what is drawn.

## IScreenOverlay and OverlayLayer

The 2D screen. Everything is drawn in **virtual console coordinates** — for
Project Vagrant, a 320 by 224 console screen scaled into a 1280 by 896
picture — and the host places it.

Two styles exist:

### The command list

`OverlayLayer` is a named, z-ordered layer. The game fills `Commands` and
submits the layer:

~~~csharp
public sealed class OverlayLayer
{
    public float VirtualWidth { get; set; } = 320f;
    public float VirtualHeight { get; set; } = 224f;
    public float PixelAspect { get; set; } = 1f;
    public int Order { get; set; }
    public List<OverlayCommand> Commands { get; } = new();
}
~~~

The commands are:

| Command | Draws |
| --- | --- |
| `OverlayPinCommand` | How the virtual frame is placed in a wider picture: stretch, left, centre, right. |
| `OverlayRectCommand` | A filled rectangle. |
| `OverlayGradientCommand` | A filled rectangle with a gradient. |
| `OverlaySpriteCommand` | A textured quad from a registered atlas. |
| `OverlayPolylineCommand` | A line with a colour per vertex. |
| `OverlayPolygonCommand` | A filled polygon. |
| `OverlayQuadCommand` | A textured quad with arbitrary corners, uvs and colours. |
| `OverlayTextCommand` | Text from a named font. |

Blend modes are `Normal`, `Add` and `Subtract`.

The host draws the commands in order. Later commands draw over earlier ones.

### The immediate surface

For things the game draws every frame without building a command list:

~~~csharp
void SetDefocusQuads(float virtualWidth, float virtualHeight, IReadOnlyList<OverlayQuad> quads);
void ClearDefocusQuads();
void SetBitmapGlyphs(string atlasId, RasterImage? atlas, float virtualWidth, float virtualHeight, IReadOnlyList<OverlayGlyph> glyphs, Rgba32? outlineColour = null);
void ClearBitmapGlyphs();
void SetFade(Rgba32 color, float alpha);
void ClearFade();
void SetCircles(IReadOnlyList<OverlayCircle> circles);
void ClearCircles();
void RegisterAtlas(string atlasId, RasterImage image) { }
void UnregisterAtlas(string atlasId) { }
void SetLayer(string layerId, OverlayLayer layer) { }
void ClearLayer(string layerId) { }
~~~

`RegisterAtlas` publishes an image under a name that the sprite and text
commands refer to. The host keeps it until it is unregistered or the overlay
is cleared.

## IModelPreviewStage

An offscreen 3D view for the status screen's model.

~~~csharp
public interface IModelPreviewStage
{
    bool HasSubject { get; }
    void Clear();
    void ShowActorCopy(IPortableFieldPresentation? field, string actorId, string clipName);
    void SetCameraPose(Vector3 eye, Vector3 lookAt);
    Vector2? ProjectBone(string boneName, float virtualWidth, float virtualHeight, float yOffset = 0f);
}
~~~

`ShowActorCopy` draws a copy of an actor from a field's presentation into this
stage, so the status screen can show a rotating model of the character without
disturbing the field. `ProjectBone` maps a bone into the stage's virtual
screen, which the game uses to draw a marker on the model.

## IPs1ScreenHost

The console's own 2D screen, rendered in software by the game and handed to the
host as a transfer buffer.

~~~csharp
public interface IPs1ScreenHost
{
    bool Visible { get; set; }
    void Present(int width, int height, int levels, ReadOnlySpan<byte> pixels);
    void Clear();
}
~~~

`levels` is the number of 5-bit background levels (the PS1 has 32);
`pixels` is the frame's bytes in the console's own format. The host uploads
and displays it. `WolEngine.PS1`'s `Ps1GpuCanvas` is the software rasterizer
that produces these buffers.

## IAudioHost, IPcmAudioOutput, IPs1AudioSandbox

### IAudioHost

~~~csharp
public interface IAudioHost
{
    void PlayWav(string id, byte[] wavBytes, float volumeDb = 0f);
    void PlayOgg(string id, string path, float volumeDb = 0f);
    void PlayPcm(string id, byte[] pcm16Stereo, int sampleRate, float volumeDb = 0f);
    void PlayPcm(string id, byte[] pcm16, int sampleRate, bool stereo, float volumeDb = 0f);
    bool IsPlaying(string id);
    void SetPaused(string id, bool paused);
    void Stop(string id);
    void StopAll();
    void SetVolumeDb(string id, float volumeDb) { }
    void SetMasterVolume(float linear) { }
    void SetStereo(bool stereo) { }
}
~~~

The id names the sound. Playback is one-shot; the game stops and restarts
sounds by id.

### IPcmAudioOutput

A streaming device the game pushes samples into.

~~~csharp
public interface IPcmAudioOutput : IDisposable
{
    bool HasDevice { get; }
    int FramesAvailable => 0;
    bool CanPushFrames(int count);
    bool PushFrames(ReadOnlySpan<byte> samples);
    void SetVolumeDb(float volumeDb) { }
}
~~~

The samples are interleaved little-endian stereo PCM16. `CanPushFrames` is
called from the producer thread and must not block: it reports whether there is
room, and the game waits a frame if there is not. `HasDevice` is false when
there is no audio device at all, and the game then runs silently.

### IPs1AudioSandbox

The PlayStation's audio CPU and SPU, as a machine the game's own sound driver
runs on.

~~~csharp
public interface IPs1AudioSandbox : IDisposable
{
    bool LoadExecutable(byte[] executable);
    void AddReturn(long address, int value);
    void AddFailure(long address) { }
    void AddSpuTransfer(long setAddress, long writeSpu, int value);
    int Call(long address, int[] arguments, long budget);
    string GetLastError();
    void WriteMemory(long address, byte[] data);
    byte[] ReadMemory(long address, int length) => Array.Empty<byte>();
    long ReadWord(long address);
    void SpuWrite(int register, int value);
    byte[] Render(int frames);
}
~~~

This is a faithful machine, not a sound library: the game loads the retail
sound driver's executable and calls into it, and the sandbox executes it. The
game's `VagrantSoundDriver` does exactly this, and the game therefore hears
the console's own instruments.

- `Call` runs the driver at `address` with the given arguments, bounded by
  `budget` (an instruction limit). It returns the driver's return value.
- `Render` produces `frames` interleaved stereo PCM16 frames.
- `AddReturn`, `AddFailure` and `AddSpuTransfer` register the driver's
  callbacks: where to return a value, where to report a failure, and where to
  receive an SPU transfer.

A host that does not implement this can still run the game; its sounds come
from the fallback path instead of the retail driver.

## IUIOverlay

A declarative modal panel.

~~~csharp
public sealed record UIPanelDocument(
    string Title,
    string Body,
    string Status,
    IReadOnlyList<UIPanelButton> Buttons,
    Rgba32 BackdropTint,
    float MinWidth = 540f);

public interface IUIOverlay
{
    bool Visible { get; set; }
    event Action<string>? ActionPressed;
    void Present(UIPanelDocument document);
    void Hide();
}
~~~

The game presents a document; the host draws it and raises `ActionPressed`
with the chosen button's id. The host owns the appearance.

## IInstallHost

For disc installers that need the host's image encoding.

~~~csharp
public interface IInstallHost
{
    IPs2GraphicsLayout Graphics { get; }
    IPs2IopAudioSandbox CreateAudioSandbox();
    bool ConvertJpegToPng(byte[] jpegBytes, int expectedWidth, int expectedHeight, string pngPath);
    void SavePng(RasterImage image, string pngPath);
}
~~~

The PlayStation 2 members exist for PS2 games. A PS1 game can implement them
with `NotSupportedException` — Project Vagrant's own installer does not use
`IInstallHost` at all, because a PS1 disc's files are copied byte for byte
and need no conversion.

## Movies

~~~csharp
public interface IMovie : IDisposable
{
    double FrameRate { get; }
    IMovieSound Sound { get; }
    bool TryReadPicture(out MoviePicture? picture);
}

public interface IMovieSound
{
    int SampleRate { get; }
    int Channels { get; }
    byte[] Pcm { get; }
    double Seconds { get; }
}

public readonly record struct MoviePicture(int Width, int Height, byte[] Rgb);
~~~

A movie's sound is read whole before the first picture, so that the two begin
together; the pictures are then read in the order they are shown. The picture's
bytes belong to the movie and are replaced by the next one, so they must be
read before the next call.

## The flow runtime

The flow runtime is the engine's script machine, shared by every portable game.
It runs a program of instructions over a world object and hands presentation
commands to a host.

~~~csharp
public interface IFlowPresentation<TPresentation> where TPresentation : struct
{
    void Present(in PresentationReceipt receipt, in TPresentation command);
    void Cancel(in PresentationReceipt receipt);
}

public interface IFlowControl<TWorld> : IFlowControl where TWorld : class
{
    bool Complete(in PresentationReceipt receipt);
    bool Complete<TResult>(in PresentationReceipt receipt, in TResult result, FlowResultEffect<TWorld, TResult> apply) where TResult : struct;
}
~~~

`PresentationReceipt` identifies one command: `Runtime` (which runtime issued
it), `Slot` (which program), `Sequence` (which command in that program) and
`Command` (the command's index, or `-1` for a receipt that is not awaited).
The game keeps the receipt and hands it back to `Complete` when the command
has been carried out. A receipt from an old run is rejected.

The operations are `Effect`, `Branch`, `Jump`, `Delay`, `Signal`, `Present`,
`PresentBatch`, `End` and `Meter`. The runtime has a per-tick instruction
budget so that one runaway program cannot stall the frame.

A host that implements `IFlowPresentation` is presenting *the game's* commands;
it does not need to know what they mean.

## Portable data types

### RasterImage

`Wol.Engine.Imaging.RasterImage` is a decoded pixel plane: `Rgba8` (four bytes
per pixel) or `Luminance8` (one byte per pixel, which also carries a palette
index). `Rgba32` is a colour defined by bytes, independent of any renderer's
colour space.

The owner mutates its one buffer; a host creates its own graphics resource from
it. `CopyFrom` copies the intersection of a source rectangle and the
destination without resampling. `Region` returns a copy with zero-filled
pixels outside the source.

### RiggedModel

Decoded model data in model-local units. Bones are addressed by index, parents
precede children, rest rotations are identity, and each vertex is rigidly
weighted to one bone.

| Type | Holds |
| --- | --- |
| `RiggedModel` | The root rotation and scale, the bones, the surfaces and the animation sets. |
| `RigBone` | A parent index and a rest position. |
| `RigSurface` | A blend mode, two-sidedness, vertex-colour use, a colour multiplier, an optional texture and the vertices. |
| `RigVertex` | A position, a uv, a colour and a bone index. |
| `RigClip` | A length, a loop flag, the bone tracks and an optional per-frame movement. |
| `RigBoneTrack` | Local position, rotation and scale tracks, ordered by time. |

A clip's movement is the game's own cumulative movement per simulation frame;
the host applies it to the actor.

### The field document

`PortableFieldDocument` is a whole room: its models, its objects, its
entrances, its walkmeshes, its lighting, its shadow, its compass and its
background layers, plus the initial camera and the presentation rate.

`PortableModel` and `PortableSurface` describe geometry and material in a form
close to the console's own: blend modes, culling, texture wrapping, mipmaps,
fog, light sets, depth cue, per-vertex colours and bones.

`PortableWalkLayer` and `PortableWalkTriangle` describe the walkable floor:
neighbouring triangles, walkability, material indexes and the movement classes
that are blocked.

## Command records

The field's scripted commands are records, not method calls, so that the
interpreter can bind them at load time and hand them to any host.

`FieldCommand` is the base:

~~~csharp
public abstract record FieldCommand
{
    public bool Awaited { get; init; }
    public double FrameRate { get; init; }
}
~~~

The families are:

| Family | Records |
| --- | --- |
| Screen | `ScreenFade`, `ScreenBlank`, `ScreenFadeWait`, `ScreenEchoCommand`, `ScreenWarp`, `ScreenScanlines`, `ScreenGlowTo`, `ScreenFiltersOff`, `PictureSet`, `PictureEase`, `PictureWait`, `PictureClear`. |
| Camera | `CameraStage`, `CameraSnap`, `CameraGuide`, `CameraStillWait`, `CameraRollTo`, `CameraProjectionTo`, `CameraShake`, `CameraAnchorTo`, `CameraMomentumOf`, `CameraStop`, `CameraCurveSet`. |
| Actor | `ActorPlace`, `ActorFace`, `ActorTurn`, `ActorGlide`, `ActorWalkTo`, `ActorClip`, `ActorRouteTo`, `ActorReshape`, `ActorSway`, `ActorRimCommand`, `ActorWait`. |

`Awaited` marks a command the interpreter waits for before the script
continues. `FrameRate` is the rate a timed command counts in.

## Game-side ports

These are the interfaces **the game defines** and a host must feed. They are
part of the contract for running Project Vagrant, but they belong to the game,
not to the engine; another game defines its own.

| Port | Defined in | What the host gives the game |
| --- | --- | --- |
| `ITitleHost` | `gameplay/title/ITitleHost.cs` | The title's sound, vibration, settings and card screens, and the demo handoff. |
| `IFieldHost` | `gameplay/field/FieldSession.cs` | The field's control state: input, menus, events, battle, tiles, doors and pits. |
| `IFieldMenuHost` | `gameplay/field/FieldMenuController.cs` | The menus: the player's state, the card screens, the system box, the workshop, the chest and the equipment. |
| `IFieldEventHost` | `gameplay/field/FieldEventPresenter.cs` | The event script's world, actors, audio and results. |
| `IBattleHost` | `gameplay/battle/BattleSession.cs` | Combat's presentation and state. |
| `IFieldBattleHost<TActor>` | `gameplay/battle/IFieldBattleHost.cs` | The room's geometry and objects for combat. |
| `IEnemyBattleHost` | `gameplay/battle/EnemyController.cs` | The enemy's own body and animation. |
| `IFieldActorBody`, `IEnemyActorBody` | `gameplay/field/FieldPlayer.cs` | An actor's place, facing and animation. |
| `IRoomConditionContext` | `gameplay/field/RoomConditions.cs` | What the room's event conditions can ask about. |
| `IEffectScriptHost` | `gameplay/field/EffectRuntime.cs` | The effect script's own machine. |
| `IEffectActor` | `gameplay/field/EffectController.cs` | An actor taking part in an effect. |
| `IBattleRules`, `IBattlePlannerRules` | `gameplay/battle/BattleModels.cs`, `BattlePlanner.cs` | The retail combat tables, for the resolver and the enemy planner. |

Two rules hold across all of them:

1. **They carry no engine types.** No Godot node, no resource, no dictionary of
   engine objects, no save payload. They carry plain values and typed
   records.
2. **They are implemented by the game's own controller**, which in turn talks
   to the engine's interfaces. The reference implementation is
   `VagrantFieldController`, `VagrantTitleController` and `VagrantEndingController`.

## Clocks and determinism

The game's timing is fixed, and a host must not change it.

| Clock | Rate | Owner |
| --- | --- | --- |
| Title | 60 Hz | `TitleFlow` counts display frames as the retail title counts vertical blanks. |
| Field | 30 Hz | The field's simulation steps on every other physics frame. |
| Event scripts | 30 Hz | The interpreter is stepped once per event frame. |
| Ending | 60 Hz | The credits bytecode interpreter. |

The host's own frame rate does not change the game's clock: the game's
`PhysicsProcess` is the clock, and it counts frames rather than seconds. A
host that runs at 120 Hz calls `PhysicsProcess` twice as often, and the game
takes twice as many steps — so the host must call it at the rate the game's
descriptor states (`SettingsOriginalFrameRate`) and scale the picture
independently.

Two more rules:

- **Input edges are counted.** `IsActionJustPressed` must be true for exactly
  one call per press. A host that reports a held button as "just pressed" on
  every frame will make the game's menus run away.
- **Nothing is read back from the renderer.** The game never asks the host for
  a pixel. Comparisons are made against captured frames, not against the
  running picture.

## A minimal host

A host that wants to run a portable game needs four things: a window, a
renderer, an audio device and an input mapper. In outline:

~~~csharp
public sealed class MyHost : IGameHost
{
    private readonly MyRenderer _renderer;
    private readonly MyAudio _audio;
    private readonly MyInput _input;

    public string InstallRoot { get; private set; } = "";
    public string UserDataRoot { get; private set; } = "";
    public IInstallHost InstallHost => throw new NotSupportedException();
    public IAssetBackend AssetBackend => new MyAssetBackend();
    public IAudioHost Audio => _audio;
    public IScreenOverlay SubtitleOverlay => _renderer.Overlay("subtitles", 100);

    public IScreenOverlay CreateScreenOverlay(string name, int layer, OverlayBlend blend = OverlayBlend.Normal)
        => _renderer.Overlay(name, layer, blend);
    public IModelPreviewStage CreateModelPreviewStage(string name, int layer, int width, int height,
        float fovDegrees, float near, float far, IScreenOverlay targetOverlay, string atlasId)
        => _renderer.Preview(name, layer, width, height, fovDegrees, near, far, targetOverlay, atlasId);
    public IPs1ScreenHost CreatePs1Screen(string name, int layer) => _renderer.Ps1Screen(name, layer);
    public IPs1AudioSandbox CreatePs1AudioSandbox() => new MyPs1Sandbox();
    public IPcmAudioOutput CreatePcmAudioOutput(int sampleRate, float bufferSeconds = 0.08f)
        => _audio.OpenPcm(sampleRate, bufferSeconds);
    public IUIOverlay CreateUIOverlay(string name, int layer) => _renderer.Panel(name, layer);

    public bool SettingsOpen => _settings.Open;
    public void OpenSettings() => _settings.Open = true;
    public void OpenSettings(IReadOnlyList<PortableToggleOption>? toggles) => _settings.OpenWith(toggles);

    public bool IsActionPressed(string action) => _input.Held(action);
    public bool IsActionJustPressed(string action) => _input.Edge(action);
    public float GetAxis(string negativeAction, string positiveAction) => _input.Axis(negativeAction, positiveAction);
    public Vector2 ViewportSize => _renderer.Size;
    public void SetJoyVibration(float weak, float strong, float seconds) => _input.Vibrate(weak, strong, seconds);

    public void Process(double delta) { /* render, pump audio */ }
}
~~~

Then the host finds the game and drives it:

~~~csharp
var appType = typeof(MyHost).Assembly
    .GetCustomAttributes(typeof(WolGameAppAttribute), false)
    .Cast<WolGameAppAttribute>()
    .Single()
    .AppType;

var game = (IGameApp)Activator.CreateInstance(appType)!;
game.Start(this, installRoot, cliDiscPath);
~~~

The reference implementation of all of this is the Godot host in the engine,
`GodotGameHost`. It is the worked example to copy when a new host is written.

## Conformance checklist

A host that wants to claim that it runs Project Vagrant answers yes to all of
these.

- [ ] `IGameHost` is implemented in full, including `CreateScreenOverlay`,
      `CreatePs1Screen`, `CreatePs1AudioSandbox`, `CreatePcmAudioOutput` and
      `CreateUIOverlay`.
- [ ] `UserDataRoot` follows the platform's convention, so the player's saves
      are found again after an update.
- [ ] `IsActionJustPressed` is true for exactly one call per press.
- [ ] `GetAxis` returns a value in `[-1, 1]`.
- [ ] `SetJoyVibration` reaches the pad.
- [ ] `VideoFinished` is raised when a video ends, and `VideoPosition` advances
      while it plays.
- [ ] `SetStageLayout` shows and hides each part of the picture as asked.
- [ ] `IAssetBackend.CacheIdentity` changes whenever the artifact format
      changes, and differs from the reference backend's.
- [ ] `CompileModel` produces an artifact that `SpawnCompiledModel` can load.
- [ ] `EncodeImage` and `DecodeImage` round-trip a `RasterImage`.
- [ ] `IPortableFieldPresentation` draws the actors, the camera's framing and
      the screen effects it is asked for.
- [ ] The overlay's layers are drawn in order, in virtual coordinates, with the
      right blend modes.
- [ ] The audio host plays, stops and pauses by id, and reports `IsPlaying`.
- [ ] `IPcmAudioOutput.CanPushFrames` does not block and reports the room left.
- [ ] `IPs1AudioSandbox.Call` honours the instruction budget and returns the
      driver's value.
- [ ] The game is stepped at the rate the descriptor states, and the picture
      is interpolated independently of it.

## Versioning

The engine's contracts change when the engine needs them to. The rules that
keep a game and an engine matched:

- **The vendored SDK is pinned.** `addons/wol_engine/VENDOR.json` records the
  upstream commit and the checksum of every file in the SDK. The game builds
  against exactly that SDK.
- **A contract change is published first.** Qualify and publish the engine
  change, then vendor its SDKs with the release tool, then merge the consumer.
  Do not relabel old binaries or edit their provenance manifests.
- **`CacheIdentity` is part of the contract.** An engine that changes its
  artifact format changes its identity, so the game's caches separate rather
  than collide.
- **`GameAppDescriptor` is the game's own.** Changing it changes the host's
  installer and settings screens; the host reads it at run time, so the change
  is visible without a host change.
- **Optional members have defaults.** A host that does not implement an
  optional capability keeps the default. A new optional member therefore never
  breaks an existing host.

## See also

- [ENGINE_CONTRACT.md](ENGINE_CONTRACT.md) — who owns what, and why.
- [..](../README.md) — the game itself, and how to build it.
- [CHECKS.md](CHECKS.md) — the checks that prove the contracts still hold.
