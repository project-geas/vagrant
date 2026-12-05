# The engine boundary

This document says who owns what between Project Vagrant and wol-engine, what
has already been separated, and what still has to be moved.

It is the rule the project is built by. The interface a host implements is
specified in [ENGINE_INTERFACE.md](ENGINE_INTERFACE.md); this document is about
the ownership decision that produced it.

## The rule

**The game owns the game's rules. The engine owns the engine.**

In practice that means:

- Vagrant owns Vagrant Story's rules, formats, game information and
  authoritative state.
- wol-engine owns the game engine and Godot: resource construction, rendering,
  audio devices, input and platform integration.

The intended destination is game code that consumes plain .NET contracts and
contains no Godot code.

The test for a change is simple and is applied in review:

> If the change would be needed whatever engine ran the game, it belongs to the
> game. If it is about pixels, samples, windows or devices, it belongs to the
> engine.

A second rule follows from the first, and it is the one that is hardest to
keep:

> **Every behaviour is implemented exactly once.** One decoder per disc format,
> one handler per script opcode, one owner for each piece of logic.

When a behaviour moves, it moves. The old copy is deleted in the same change.
A second implementation is not a "fallback"; it is a bug.

## Where the code lives

| Place | What it is | Godot? |
| --- | --- | --- |
| `gameplay/` | `Vagrant.Gameplay.csproj` — the portable game library: rules, formats, content adapters, state machines. | No |
| `gameplay/installation/` | The disc decoders: one per file format the retail disc holds. | No |
| `gameplay/field/` | The field runtime: the 30 Hz control loop, events, battle, menus, inventory, camera, effects. | No |
| `gameplay/title/` | The title: its clock, the menu wheel, the options, the card decisions. | No |
| `gameplay/ending/` | The ending: the credits bytecode interpreter and its scheduler. | No |
| `gameplay/battle/` | Combat: the data model, the resolver, the targeting, the enemy planner. | No |
| `gameplay/runtime/VagrantApp.cs` | The composition root: the game as a whole, over `IGameHost`. | No |
| `scenes/` | The Godot scenes that host the game: `startup.tscn` and `field.tscn`. | Yes |
| `tests/harness/` | Legacy Godot-hosted test harnesses, excluded from release builds. | Yes |
| `tests/gameplay/` | The portable checks: plain .NET, no disc, no renderer. | No |

In a `Release` or `ExportRelease` build, `Vagrant.csproj` compiles only
`EngineBootstrap.cs` (21 lines) and `Vagrant.Gameplay.csproj`. Everything the
player sees comes out of the portable library through the engine's interfaces.

## What has been separated

### The console surfaces

PlayStation 1 hardware lives in its own portable assembly, `WolEngine.PS1`,
mirroring `WolEngine.PS2` so a PS1 game never references PS2 surfaces and vice
versa:

| Type | What it does |
| --- | --- |
| `Wol.Engine.PS1.IPS1Disc` / `PlayStationDisc` | Raw 2352-byte MODE2 disc reading and SHA-256 verification. |
| `Wol.Engine.PS1.Ps1GpuCanvas` | A software 1024x512 16-bit VRAM, a TIM loader, a reverse ordering table and a 32-level transfer LUT rasterizer. |
| `Wol.Engine.PS1.Ps1GteProjection` | PS1 GTE perspective clamping and GPU triangle-span culling. |
| `Wol.Engine.PS1.Ps1Color`, `Ps1Tim`, `Ps1Exe` | 15-bit RGB555A1 colour conversion, the TIM image parser, and the PS-X EXE header and address mapper. |
| `Wol.Engine.PS1.Ps1Vram`, `Ps1Mdec`, `Ps1StrStream` | VRAM, MDEC and STR decoding. |

### The host contract

The shared engine host contracts live in `WolEngine.Core` and are implemented
by `WolEngine` (Godot 4.7.2):

| Contract | The reference implementation |
| --- | --- |
| `Wol.Engine.Host.IGameHost` / `IGameApp` / `WolGameAppAttribute` | `GodotGameHost`, `EngineRuntime.Initialize()` |
| `Wol.Engine.Display.IScreenOverlay` | `GodotScreenOverlay` — layered 2D commands with widescreen pinning and arbitrary textured quads |
| `Wol.Engine.Display.IModelPreviewStage` | `GodotModelPreviewStage` |
| `Wol.Engine.Display.IPs1ScreenHost` | `GodotPs1Screen` — PS1 32-level transfer-buffer upload and 15-bit semi-transparency compositing |
| `Wol.Engine.World.IPortableFieldPresentation` | `GodotPortableFieldPresentation` |
| `Wol.Engine.Audio.IAudioHost` | `GodotAudioHost` |
| `Wol.Engine.Audio.IPcmAudioOutput` | `PcmStreamOutput` |
| `Wol.Engine.Audio.IPs1AudioSandbox` | `GodotPs1AudioSandbox` |
| `Wol.Engine.UI.IUIOverlay` | `GodotUIOverlay` |
| `Wol.Engine.Models.IAssetBackend` | `GodotAssetBackend` |

These are the engine's shared runtime owners, loaded straight from
`addons/wol_engine`: zero autoload wrapper files, zero duplicated settings
user interfaces, zero inline Godot shaders and zero `ImmediateMesh` usage.

### The content and its decoding

`gameplay/installation/` holds one decoder per retail file format:
`RetailDisc` (the catalogue and its digests), `RetailInstallation` (the
installation record), and the conversions for areas, characters, dialogue,
effects, endings, events, the HUD, the inventory, the manual, maps, memory
cards, overlays, results and the title.

`gameplay/installation/CharacterConversion.cs` decodes SHP and WEP models and
SEQ animations and returns the shared `Wol.Engine.Models.RiggedModel` contract.
Retail bone lengths, texture decoding, pass selection, mounts, limb metadata,
animation scripts, root movement and clip timing stay in the game, because
they are Vagrant Story's information and not an engine capability.

The retail digest catalogue is an embedded .NET resource
(`installation/retail_digests.json`), so the verification data is part of the
game assembly rather than of the installation.

### The content's presentation

`gameplay/FieldContent.cs` owns verified-disc lookups, the game tables, the
model and texture decoding, the animation selection and the cache preparation.
It receives the plain .NET `IAssetBackend` and nothing else. Another engine can
implement that interface without referencing Godot: compile a `RiggedModel`,
encode and decode a `RasterImage`, and supply a stable artifact compatibility
identity.

Cached model and image bytes are opaque to Vagrant. Backend identities have
separate cache directories, so switching engines neither reads incompatible
bytes nor deletes compatible caches.

`GodotAssetBackend` owns the Godot model artifacts, the template lifetime and
the actor instances; `RiggedModel3D` constructs the resources and binds late
animation clips. Vagrant's host selects the character or weapon and the
requested animation set; it no longer imports glTF or repairs backend material
and animation resources. The retail vertex-colour gain is explicit
`RigSurface.ColourMultiplier` data from the game's decoder, not a hidden
engine convention.

### The title

`gameplay/title/TitleFlow.cs` owns the title's 60 Hz clock, the accumulated
pad edges, the logo, movie and menu timing, the options, the idle demo
selection, the card-result decisions and the field handoffs.
`TitleMenuState` owns the retail wheel, the brightness, the warmth, the glow
and the palette arithmetic.

`ITitleHost` is a Vagrant-owned presentation port that any engine can
implement. It uses typed buttons, card results and simple playback, user
interface and lifecycle operations; no Godot node, resource, dictionary or
save payload crosses it. It is intentionally specific to Vagrant's title:
reusable renderer and device capabilities belong in wol-engine, while title
timing, menu choices and demo locations remain game information.

The renderer-free title checks cover these decisions without a disc or a
renderer. The installed `title_sequence_contracts.tscn` still checks the real
Godot host, including both retail demonstrations, interruption and the New
Game handoff.

### The field

The field's rules are separated file by file. The list is long, so it is given
by area rather than by file:

| Area | Owner |
| --- | --- |
| The control loop | `gameplay/field/FieldSession.cs` over `IFieldHost` |
| The event interpreter | `gameplay/field/EventInterpreter*.cs` over `FlowRuntime` and `IFlowPresentation` |
| The camera | `gameplay/field/GameplayCamera.cs` |
| The player | `gameplay/field/FieldPlayer.cs` over `IFieldActorBody` |
| The room's geometry | `gameplay/field/RoomCollision.cs`, `RoomMechanics.cs`, `RoomCrates.cs`, `RoomTraps.cs` |
| The room's conditions | `gameplay/field/RoomConditions.cs` over `IRoomConditionContext` |
| Combat | `gameplay/battle/BattleModels.cs`, `BattleResolver.cs`, `BattleTargeting.cs`, `BattleSession.cs`, `BattleNavGrid.cs`, `EnemyMind.cs`, `BattlePlanner.cs` |
| The menus | `gameplay/field/FieldMenuController.cs` and the state machines it owns |
| The effects | `gameplay/field/EffectSimulation.cs`, `EffectRuntime.cs`, `EffectController.cs` |
| The results | `gameplay/field/ResultsState.cs` |
| The inventory | `gameplay/field/FieldInventory.cs` |
| The saves | `gameplay/field/SaveCardStore.cs`, `MemoryCardState.cs` |
| The weather and the palette | `gameplay/field/WeatherState.cs`, `PaletteTransforms.cs` |

The interpreter binds authored commands to typed records at load time, so
`FieldView` no longer parses `JsonElement` or `GDictionary` event arguments.
Flag arithmetic, the puzzle timers, the frame step, the results-menu flag gates
and the `actor.redraw`/`actor.path` script conditions run inside the
interpreter.

### The audio

`gameplay/audio/VagrantSoundDriver.cs` runs in the portable library against
`WolEngine.Core`'s `IPs1AudioSandbox` and `IPcmAudioOutput`. The engine's
`GodotPs1AudioSandbox` and `PcmStreamOutput` own the Godot extension and the
streamed PCM device. The game therefore runs the console's own sound driver
and hears the console's own instruments.

## What is still in the host

These are known and accepted, and each is called out rather than hidden:

- **The Godot scenes.** `scenes/startup/startup.tscn` and
  `scenes/field/field.tscn` attach the controllers to the engine's host. They
  own no rules.
- **The legacy test harnesses** under `tests/harness/`. They are excluded from
  release builds and are being migrated onto `VagrantApp` and
  `VagrantFieldController`.
- **The installation's own disc handling.** `gameplay/installation/RetailDisc.cs`
  and `RetailInstallation.cs` own the retail catalogue, the digest
  verification and the installation record. The engine's `PlayStationDisc`
  owns the raw reading and the verification primitive; the game's own
  catalogue decides what is verified against what.
- **The picture's pitch.** The engine's field scene sets the dialogue pitch and
  the picture pitch together. Splitting them needs an engine change, and the
  change is tracked rather than worked around.

## Changing the boundary

When a behaviour moves:

1. Move it. Do not copy it.
2. Delete the old owner in the same change.
3. If the behaviour is now engine behaviour, qualify and publish the engine
   change first, then vendor its SDKs with the release tool, then merge the
   consumer.
4. Do not relabel old SDK binaries or edit their provenance manifests.
5. Update [ENGINE_INTERFACE.md](ENGINE_INTERFACE.md) and this document in the
   same change, because both describe a contract that has moved.

During development, set `WolEngineSdkRoot` to a local SDK directory; its
`portable/` subdirectory supplies the matching core assembly:

~~~sh
dotnet build -m:1 -p:WolEngineSdkRoot=/path/to/sdk
dotnet run --project tests/gameplay/GameplayContracts.csproj -p:WolEngineSdkRoot=/path/to/sdk
~~~

The vendored SDK is pinned by `addons/wol_engine/VENDOR.json`, which records
the upstream commit, the release URL and the checksum of every file in it. The
vendored build in this repository is the engine commit
`97864a266c0857cccdbc4296ea3bdb240682887e` (`runtime-97864a266c0857cccdbc4296ea3bdb240682887e`),
which carries the portable flow runtime, the field, camera, screen, dialogue,
audio and imaging contracts, `IAssetBackend`, `RiggedModel`,
`GodotAssetBackend` and `RiggedModel3D` on all three desktop targets.

## Other consumers

The same rule is applied to the other games that use the engine, and the same
interfaces serve them all. They do not need a universal game class, and
title-specific code does not belong in wol-engine.

| Consumer | Boundary | Work still to do |
| --- | --- | --- |
| Wildside | `gameplay/Wild2.Gameplay.csproj` separates installation, formats and sound decoding from the backend. | `runtime/field/FieldRoomView.cs`, `FieldCameraRig.cs`, the sound output and the title and menu presentation still use Godot. |
| Xeno | Typed game state and shared flow execution are established; offline disc translation remains game-owned. | `Xeno.csproj` still compiles engine sources into the host; the scene bindings and the presentation expose Godot. |
| Saga | Its pinned portable core is already a separate assembly. | `installation/TitleConversion.cs`, `SystemSounds.cs`, `runtime/RetailContent.cs` and the title presentation still mix content with Godot construction. |

## See also

- [ENGINE_INTERFACE.md](ENGINE_INTERFACE.md) — the interface a host implements.
- [CHECKS.md](CHECKS.md) — the checks that prove the separation still holds.
- [FIELD.md](FIELD.md) — what the field does, measured against the retail game.
