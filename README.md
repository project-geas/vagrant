# Project Vagrant

Project Vagrant is a clean-room reimplementation of Vagrant Story's gameplay,
with independently written code and content read from the player's own verified
disc. Its purpose is to preserve the game while making the technology used to
run and present it replaceable.

Version 1.0 is the first release of the runtime. It plays the game from the
title through to the ending credits on Linux, Windows, macOS, Android and iOS,
from the player's own disc.

## Why this project exists

The game being preserved is its rules, combat, progression, events and
behavior. Rendering, audio, input and platform integration are responsibilities
of the underlying engine. The aim is for anyone to be able to implement a host
engine around the independently written gameplay, so that the game can outlive
any particular engine or generation of rendering technology.

A Godot implementation, an Unreal Engine 5 implementation, or a future custom
engine should be able to supply those engine capabilities without requiring
another independent reconstruction of Vagrant Story's gameplay. Better lighting,
higher-resolution rendering, new hardware and future graphics techniques should
be improvements to the engine hosting the game, with the game's behavior
preserved across those changes.

The intention is to keep that option open a year from now or a decade from now.
Project Vagrant is part of a broader effort to take the same approach to favorite
PS1 and PS2 games: preserve what makes each game itself, and let its engine
evolve.

That option is not aspirational: the gameplay already lives in a plain .NET
library with no engine types in it, and the interface a new host has to
implement is written down in
[docs/ENGINE_INTERFACE.md](docs/ENGINE_INTERFACE.md).

## Independent implementation and original content

The clean-room approach means writing new implementations of the game's behavior
and data formats. The project does not redistribute the original game executable,
decompiled game code or retail assets. Original content remains separate from
the implementation and comes from the player's own copy.

**You need your own US copy of Vagrant Story (SLUS-01040).** On first run the game
asks for your disc image (BIN/CUE), checks every file against the retail US disc,
and copies the files and the ending's unlisted XA sectors byte for byte. The game
decodes that content as it plays. Without a verified disc it does not start.
Modified, patched or other-region discs are rejected. Closing the window while it
installs finishes the install first, then closes.

Nothing from the disc is committed to this repository, downloaded by the build,
or bundled into a release archive.

## Requirements

| | |
| --- | --- |
| The game | Your own US Vagrant Story disc (SLUS-01040), as a BIN or CUE image. |
| To build | Python 3.12 or later and the .NET SDK **10.0.403** (see `global.json`). |
| To play a built package | Nothing but the package itself: the engine, Godot and the .NET runtime are inside it. |

The .NET SDK pin is exact. Release builds use `global.json`'s SDK resolver; an
earlier .NET 10 feature band such as 10.0.301 does not satisfy it. The build
script reports an incompatible SDK before it downloads Godot or creates player
output.

## Quick start

Build a player on its native host:

~~~sh
python tools/release.py linux-x64 --version development
# Use windows-x64 on Windows or macos-universal on macOS.
~~~

The archive it writes to `dist/` contains the compiled game, the vendored
engine, a self-contained Godot/.NET runtime and the third-party notices. Extract
the whole archive and keep its files together.

To run from source, install headlessly from your own disc image:

~~~sh
godot-dotnet --headless --path . -- --install-disc=/path/to/disc.cue
~~~

`--install-root=DIR` selects another installation directory (the default is
`user://vagrant-story`). The game then runs from that installation with no disc
image present.

## Build

The wol-engine binaries are already checked into this repository, pinned by
`addons/wol_engine/VENDOR.json`. No private engine access, submodule
initialization, SCons or C++ compiler is needed.

Git clones and GitHub **Download ZIP** source archives are supported. ZIP builds
need no Git installation; `BUILD.json` records their revision and dirty state as
unknown. A Git checkout requires Git on PATH to record its actual provenance.
Missing prerequisites are listed together before export.

For development, `dotnet build` references the vendored assemblies automatically:

~~~sh
dotnet build Vagrant.sln -c Debug
~~~

`python tools/release.py linux-x64 --prepare` downloads the public Godot editor
and templates, installs the vendored matching API, and prints the qualified
editor path. The `godot-dotnet` commands below refer to that prepared editor.

See [docs/DISTRIBUTION.md](docs/DISTRIBUTION.md) for the packaging, the
provenance rules and the release process.

## Checks

The portable checks need no disc, no installation and no renderer:

~~~sh
dotnet build Vagrant.sln -c Debug
dotnet run --project tests/gameplay/GameplayContracts.csproj -c Release
~~~

The engine integration checks need an installation made from your own disc, and
the rendering checks need an isolated display (`gamescope --backend headless`,
never the desktop). The full catalogue, with what each check proves, is in
[docs/CHECKS.md](docs/CHECKS.md).

The synthetic attached-rig projection check needs no disc or installation and
runs on all three native CI platforms:

~~~sh
python tools/release.py linux-x64 --verify-projection
~~~

## What is in the release

The title presents the publisher and developer logos, the opening movie, the
title screen and the menu wheel. New Game enters the prologue and then field
play; Continue loads a memory-card save. The retail Sound and Vibration options
and the added Settings panel control audio, controller vibration, display and
graphics settings.

The field runtime decodes the player's disc at runtime: rooms, characters, event
scripts, dialogue, music, sound effects, battle effects, menus, results and
ending credits. Combat and enemy planning share one action resolver. Enemy
movement includes steering, jumping, flight, moving platforms and scripted
walks.

The earned normal New Game checkpoint lineage completes the main campaign, both
final bosses, epilogue and credits. The post-credits SAVE writes Game Clear
Data, and Continue starts New Game+ with carried state. See
[docs/COMPLETION.md](docs/COMPLETION.md) for the checked routes and the limits
of retail comparison.

Older file-only installations need reinstalling from the owned US disc to
include the ending music. No disc image is needed during play once installed.

## Engine independence

The playable implementation uses C#/.NET on Godot 4.7.2 through the shared
wol-engine. Its compiled engine SDK binaries and runtime resources are vendored
at `addons/wol_engine`.

The game's rules live in `gameplay/Vagrant.Gameplay.csproj`, an ordinary .NET
library with no Godot and no backend references. The engine's host contract is
`IGameHost` and its friends; a different host implements those interfaces and
runs the same game. An Unreal Engine 5 backend is not currently supplied: the
interface it would implement is specified, not written.

- [docs/ENGINE_INTERFACE.md](docs/ENGINE_INTERFACE.md) — the interface a host
  implements, member by member, with a conformance checklist and a worked
  skeleton.
- [docs/ENGINE_CONTRACT.md](docs/ENGINE_CONTRACT.md) — who owns what, what has
  been separated, and what is still in the host.

## Documentation

| Document | What it covers |
| --- | --- |
| [docs/ENGINE_INTERFACE.md](docs/ENGINE_INTERFACE.md) | The wol-engine interface, specified for implementors. |
| [docs/ENGINE_CONTRACT.md](docs/ENGINE_CONTRACT.md) | The ownership boundary between the game and the engine. |
| [docs/FIELD.md](docs/FIELD.md) | The field runtime, measured against the retail game. |
| [docs/TITLE.md](docs/TITLE.md) | The title sequence, the menu wheel and the idle demonstrations. |
| [docs/DISTRIBUTION.md](docs/DISTRIBUTION.md) | Packaging, provenance, the CI matrix and the release process. |
| [docs/COMPLETION.md](docs/COMPLETION.md) | What is finished, what was verified, and what is still open. |
| [docs/CHECKS.md](docs/CHECKS.md) | Every check, what it needs and what it proves. |

## Player downloads and desktop packages

Players receive a compiled archive containing Project Vagrant, wol-engine and
Godot/.NET; no engine source checkout or build tools are required. The release
targets are Linux x86-64, Windows x86-64 and macOS Universal (Intel + Apple
Silicon), plus an Android arm64 package and an iOS arm64 archive.

The disc's movie and music play natively from the installed disc files; no media
tools are bundled or needed.

## Acknowledgements

Thanks to [ser-pounce/rood-reverse](https://github.com/ser-pounce/rood-reverse) and
its contributors for documenting Vagrant Story's data structures and file formats.
Their work provides a reference for Project Vagrant's independent implementations.
No code, data, tooling or text from that project is copied here.

## License

AGPL-3.0-only. See [LICENSE](LICENSE).

Project Vagrant is independent and unofficial, and is not affiliated with or
endorsed by Square Enix. Vagrant Story and its original content and branding
belong to their respective rights holders. This project's code licence grants
no rights to the original game or its assets.
