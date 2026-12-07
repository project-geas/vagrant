<!-- SPDX-License-Identifier: AGPL-3.0-only -->

# Distribution

This document covers what Project Vagrant ships, where every byte of it came
from, how it is built and verified, and how a version is released.

## What ships

Project Vagrant includes the compiled wol-engine dependency in Git at
`addons/wol_engine`. This is an ordinary vendored directory, not a submodule.
A fresh clone contains the managed DLLs, native libraries, matching Godot API
DLLs and runtime resources for every target: the three desktop targets and the
two phone targets. CI does not download anything from wol-engine-release and
needs no engine access token.

`WolEngine.dll` contains managed .NET code. Native GDExtensions are `.so` on
Linux, `.dll` on Windows, and a universal Intel/Apple Silicon `.dylib` on
macOS. The phone targets add an arm64 `.so` for Android and an arm64 `.dylib`
for iOS, which the exporter carries as the application's own native code. The
managed and API assemblies in `platforms/<target>` retain the upstream platform
builds. Shared resources and native libraries keep stable Godot addon paths.
C# resource files are empty stubs; C# and C++ implementation sources are absent.
Managed assemblies remain inspectable and decompilable.

## Provenance and updates

`addons/wol_engine/VENDOR.json` records the upstream release URL, the engine
commit, the original SDK asset names and checksums, and the hash of every
vendored file. Each platform also retains its original `RUNTIME.json` from the
SDK. Managed and native binary bytes are copied unchanged. Vendored text file
line endings are normalized to LF, and C# resource stubs contain one newline.

The current SDK is the public `RakuenSoftware/wol-engine-release` release
`runtime-19ace5f03d68a05f96dcd37c91bd6d0ed7fd5795`, built from the engine
commit of the same name. Native Linux, Windows and universal macOS CI compiled
and qualified each SDK from that exact engine tag. A separate job independently
audited every SDK before publication. Each archive and every member file has a
verified SHA-256 record. The game vendors the downloaded release assets; its CI
never fetches or builds engine source.

This SDK plays PlayStation media natively from installed raw 2352-byte sectors:
`VideoStreamSTR` plays an STR movie's picture and XA sound in a
`VideoStreamPlayer`, and `AudioStreamXA` plays an XA ADPCM stream in an
`AudioStreamPlayer`, so the game no longer converts or bundles anything with
FFmpeg. It retains the engine staying up when the window closes until the
retired scenes are freed: a scene still finishing its own work (the disc
install) can hold its deletion, and a room waits for its background "Rounded
shapes" passes, superseded ones included, before it is deleted, so quitting no
longer crashes mid-pass. It retains the installed content-pack set
(`ContentPackSet`: packs are re-verified on every scan, replace nothing until
enabled, and a later enabled pack wins) and whole-file pack assets
(`ContentFormat.File`), which the game reads in place of installed disc files
while a pack is enabled. It also bounds the screen echo, sends ordered
materials and instance uniforms only when they change, and rounds shapes edge
by edge: "Rounded shapes" divides only the edges whose new point changes the
shape (1.6 times the original triangles over all rooms rather than 7.5). It
retains the portable disc and content-pack owners; the game does not use the
engine's `IMediaTools` boundary. Type forwarders preserve the previous SDK's
disc and content-pack identities. It retains the host-neutral pixel contracts
and the image and PNG codec API used by the portable content decoders. Its
portable DLLs are retained byte for byte from their respective platform
archives. It retains controller motor output, the reused-dialogue sizing fix
and the four painted shader programs in their existing compiled C# owners.
It retains the display settings’s support for every standard and native monitor
refresh rate.
There are no loose shader implementations or owned debug symbols in the
dependency update. Earlier versions distributed those four shader files;
removing them here does not revoke existing downloads. Compiled assemblies,
including their shader strings, remain inspectable. Shared WoL artwork provides
the startup splash, the window icon and the native Windows and macOS export
icons. The build-time editor, source checkouts, SDK source caches and engine
build tools are omitted from the vendored game.

The updater accepts exact `runtime-<commit>` release URLs from the public
release repository, retaining the original engine's exact runtime and resource
release URLs for older SDK provenance.

Only a maintainer updating the dependency downloads the SDKs. Download every SDK
ZIP and its adjacent `.zip.sha256` file from one published release. Preserve the
old addon outside the checkout, then run:

~~~sh
python tools/release.py --vendor-runtime /path/to/linux-sdk.zip   /path/to/windows-sdk.zip /path/to/macos-sdk.zip   /path/to/android-sdk.zip /path/to/ios-sdk.zip
~~~

The updater checks archive and file hashes, matching commits and targets,
compares shared resources, rejects implementation source, and writes a new
vendored tree. Dependency updates reject loose shader programs as
implementation source. It refuses to overwrite an existing addon. Review and
commit that directory and `VENDOR.json` together. CI never runs this maintainer
operation.

## The engine-independent gameplay

`gameplay/Vagrant.Gameplay.csproj` is an ordinary .NET 10 library. It
references only .NET and the host-neutral `WolEngine.Core` and
`WolEngine.PS1` contracts. It does not reference Godot or the `WolEngine`
backend assembly. The application composes these rules and decoded pixel planes
with the host at its presentation boundary.

Vagrant owns the controller's two-channel envelopes and timing, and the retail
content decoders under `gameplay/installation`: title and loading art, fonts,
HUD, manuals, overlays, effects, map geometry, textures and skies, inventory,
save pictures, results, event-script translation, disc installation and ending
decompression. The retail digest catalogue is embedded in the gameplay assembly
from `gameplay/installation/retail_digests.json`; it does not use Godot
resource loading. Images are decoded into byte-defined raster planes. wol-engine
owns hardware controller output, native image creation and PNG cache encoding
and decoding. Its portable core also owns generic disc reading, digest
verification and data-only content-pack installation. The game supplies its
retail catalogue. The opening movie and the ending's XA music play natively
from their installed raw sectors through the engine's `VideoStreamSTR` and
`AudioStreamXA`; no external media tool is bundled or run. There is one decoder
per format and one owned image buffer; no parallel Godot decoder or second image
cache remains.

Run the deliberate-input contracts with the .NET SDK and vendored portable
assemblies:

~~~sh
dotnet run --project tests/gameplay/GameplayContracts.csproj -c Release
~~~

CI runs these checks on Linux, Windows and macOS in sparse checkouts containing
only this library, its tests, the pinned .NET version, the target-selection
props and each SDK's `portable` binaries. Godot, the backend SDK, the native
libraries and a disc installation are absent. The checks reject backend
dependencies both in the gameplay library and transitively in the portable core,
and exercise palette keys, transparency passes, indexed and direct art,
save-picture palette columns, glyph metrics, controller envelopes, install
rejection preserving previous files and cache, XA integrity, renderer-free
content backends, and title timing and menu choices through typed host
operations.

Native player builds wait for these checks and retain the published core DLL
byte for byte. Vendoring preserves each target's portable core bytes, alongside
its other managed and API assemblies. `Directory.Build.props` selects the
native target for both the host and the plain gameplay project. The core has no
Godot dependency; the platform SDKs may differ in .NET generator build
metadata.

The full catalogue of checks is in [CHECKS.md](CHECKS.md), and the boundary
itself is described in [ENGINE_CONTRACT.md](ENGINE_CONTRACT.md).

## Mobile distribution

The phone targets publish the game as one package each: `ProjectVagrant.apk`
for Android and `Project Vagrant.ipa` for iOS. The player's engine library
travels as the application's own native code. Android takes the arm64 `.so` in
the application's `lib/arm64-v8a` directory, where the runtime loads it by its
file name; iOS takes the arm64 `.dylib` as a framework that the exporter builds
and embeds in the application bundle's `Frameworks` directory, where the
runtime loads it by the name the descriptor gives. The descriptor names each
platform's library, and the exporter reads that name to place the library where
the target platform loads it from; a player's package therefore carries one
library, the one its own platform takes.

A phone has no pad, so `runtime/TouchPad` draws the console's buttons on the
screen and gives each one the action a controller's button gives. The pad
appears when the screen is touched and gives way when a controller is used, so a
player with both sees only the one they are using. A Bluetooth or USB
controller keeps working unchanged.

Signing material stays outside the checkout. Android takes a keystore with
`--keystore`, `--keystore-user` and `--keystore-password`. iOS takes the
Apple team with `--team-id` and the signing identity with
`--signing-identity`, and the certificate itself lives in the build machine's
keychain. `--project-only` stops the iOS export at the Xcode project, which
still builds the player's code and carries the engine's library without an
Apple identity. The iOS player is built by Xcode, so it is built on macOS, and
its code is compiled ahead of time into the application's own framework; that
package therefore carries no managed assembly, and the audit checks the
application's own data and the engine's library where the desktop players check
their pinned DLLs.

## Build and CI

Use Python 3.12 or later and the pinned .NET SDK 10.0.403 (`global.json` uses
`latestPatch`; earlier 10.0 feature bands do not qualify). No engine
credentials, SCons, C compiler or media toolchain are needed.

The preflight asks the .NET resolver to select the SDK in the project directory
before downloading Godot, creating player output or exporting. It reports all
missing prerequisites together.

Both Git checkouts and GitHub source ZIPs are supported. Checkout provenance is
read before the expensive work; missing Git or unreadable checkout metadata
fails early. Archive builds use `game_source: "archive"`, `game_commit: null`
and `game_worktree_dirty: null` rather than claiming a known revision or
failing at the end. Git builds use `game_source: "git"`, their actual commit
and a boolean dirty state. Source archives are not treated as their parent
directory's checkout.

On the native host:

~~~sh
python tools/release.py linux-x64 --version development
# Windows host: windows-x64; macOS host: macos-universal.
~~~

On a host with the Android SDK and a Java toolchain, and on a macOS host with
Xcode:

~~~sh
python tools/release.py android-arm64 --version development   --keystore /path/to/release.keystore --keystore-user vagrant --keystore-password secret
python tools/release.py ios-arm64 --version development   --team-id ABCDE12345 --signing-identity "Apple Distribution"
~~~

The release owner verifies vendored file hashes, downloads the matching official
Godot 4.7.2 .NET editor and export templates with SHA-512 verification, and
replaces the editor's API with the vendored API DLLs. macOS preserves the public
editor's own entitlements and ad-hoc signs the modified app. Engine source is
never compiled or fetched. `--prepare` performs this setup without exporting.
A direct `dotnet build` selects the vendored assemblies for the host OS.

Exports use an isolated temporary project containing only the game source and
the selected binary engine dependencies. The output defaults to
`dist/<target>`; `--output` must name an empty directory. Debug and
ExportRelease compiler warnings are errors; the solution's Release maps to
ExportRelease.

`.github/workflows/players.yml` builds and tests on native hosted Linux,
Windows and macOS runners for pull requests into main, pushes to main, manual
runs and `v*` tags. Checkout is an ordinary non-recursive clone using its
repository token. Pull request and manual runs upload game archives and
checksums as CI artifacts.

### How a release is published

There are two kinds of publication, and they are deliberately different.

**A merge to main publishes a preview.** Every merge to main publishes
`v0.1.0-preview.main.<run id>` with its release tag pointing to the exact
merged commit. The number is the workflow run's identifier, which advances with
every run in the repository and never repeats: a per-workflow counter would
restart whenever the workflow file is renamed and would publish a version below
the previous one. These previews are marked as prereleases.

**A `v*` tag publishes a version.** Pushing a tag named `v1.0` builds the same
five targets at that tag and publishes a **full release** named `v1.0`, with
the tag verified against the commit it points at (`--verify-tag`) and the
release notes in `distribution/RELEASE-NOTES.txt`. A version is not a prerelease:
it is the thing a player installs and keeps.

Publication requires all five platform jobs and the downloaded checksum checks
to pass. A failed platform prevents publication. A failed build reports what
went wrong as an error annotation, so the reason for a failure is readable
without the log. Pull request checks do not publish releases. Releases inherit
the repository's visibility; this workflow does not make a private repository
public. Automatic reviews remain enabled.

To publish a version:

~~~sh
git tag v1.0 <the merged commit>
git push origin v1.0
~~~

The tag must name the commit that is on main, and it must be pushed: the
workflow builds the tag, not the branch.

## Player contents and verification

Players receive the game, the compiled managed and native engine, the
self-contained Godot and .NET runtime, resources and notices. They need no
.NET installation, SDK, Godot editor or engine checkout. The editor, unused
platform dependencies, tests, source, symbols and developer caches are excluded
from the player.

The audit verifies the exact vendored Release `WolEngine.dll` and the matching
GodotSharp API. It rejects retail formats derived from the installer catalogue,
known retail file hashes, PS-X executable headers and raw CD-sector signatures,
including files renamed to innocuous extensions. The exported-player check
applies corresponding checks inside the PCK; Godot's generated UID index is
allowed as metadata. These checks do not establish legal clearance or detect
every possible modified or decoded asset. Each native CI job runs the actual
exported executable's `--verify-package` check with an empty installation,
verifies the separate compiled engine and native audio, and rejects test types
and implementation source in the PCK.

Archives contain `BUILD.json` with source provenance, game and engine
revisions, the upstream SDK checksum, native hashes and the game's dirty state,
plus a SHA-256 sidecar. Archive builds explicitly mark an unknown game
revision and dirty state with null values. These are provenance checks, not a
bit-for-bit reproducibility claim.

No retail assets, disc images, BIOS, installed files or decoded caches are
bundled. A verified owned US disc is required.

Project Vagrant remains AGPL-3.0-only. The licence requires that the
corresponding source be offered to everyone who receives the binary; the game's
source is published under that licence in this repository, and the release
notes repeat the obligation. macOS packages are ad-hoc signed and need
Developer ID signing and notarization for friction-free public downloads.
Credentials stay outside Git. Linux CI builds on Ubuntu 22.04 for host-library
compatibility.

The display name is Project Vagrant. Archives use
`ProjectVagrant-<version>-<target>.zip`; the Linux and Windows launchers are
`ProjectVagrant.x86_64` and `ProjectVagrant.exe`, the macOS application is
`Project Vagrant.app`, and the phone packages are `ProjectVagrant.apk` and
`Project Vagrant.ipa`. The original user-data directory and the macOS bundle
identifier are retained so existing installations, saves and preferences remain
available after upgrading. Internal C# assembly names remain stable.

## See also

- [CHECKS.md](CHECKS.md) — the checks that run before and during a build.
- [ENGINE_CONTRACT.md](ENGINE_CONTRACT.md) — what belongs to the game and what
  belongs to the engine.
