<!-- SPDX-License-Identifier: AGPL-3.0-only -->

# Checks

Every check in this project is a contract: it asserts something the game or the
engine must keep doing. This file is the catalogue.

Three kinds of check exist, and they are told apart by what they need:

| Kind | Needs | What it proves |
| --- | --- | --- |
| Portable | nothing | The rules, the state machines and the content adapters are right. No disc, no renderer, no installation. |
| Engine integration | an installation | The game runs in the real host against the player's own verified disc content. |
| Disc | a disc image | The decoders read the retail formats correctly. |

## The portable checks

These need no disc, no installation and no renderer. They run anywhere the .NET
SDK runs, and they are the checks that keep the game library free of the
engine.

~~~sh
dotnet build Vagrant.sln -c Debug
dotnet run --project tests/gameplay/GameplayContracts.csproj -c Release
~~~

The portable checks live in `tests/gameplay/` and cover the installation
catalogue, the content adapters, the character and animation decoders, the
event interpreter, the camera, the player, the room's geometry, the crates, the
traps, the battle's resolver, targeting, navigation grid and planner, the
enemy's mind, the battle HUD, the field session, the results, the memory card,
the save store, the map screen, the weather, the palette, the workshop rules,
the weapon-naming keyboard, the title flow and the screen contracts.

Some of them take an optional `--disc=` or `--installation=` argument to run
against real verified content, cold and warm caches, typed late clips and
backend cache isolation. It never supplies fallback content to the game.

The release preflight and the source archive's provenance are checked
separately, without exporting:

~~~sh
python -m unittest discover -s tests/release -v
~~~

## The engine integration checks

These need the player's own installation, which is created once from their own
US disc:

~~~sh
godot-dotnet --headless --path . -- --install-disc=/path/to/disc.cue
~~~

The installation lives at `user://vagrant-story` by default; `--install-root=DIR`
selects another directory. The checks below all take
`--install-root=/path/to/installation`.

Run checks that share an installation **one at a time**: each build replaces
that installation's decoded cache. Keep captures and logs outside the
repository.

## The disc checks

These need a disc image. They never write to it and never copy from it into
the repository.

## The catalogue

The synthetic attached-rig projection check needs no disc or installation and runs on all three
native CI platforms: `python tools/release.py linux-x64 --verify-projection` (select the native target).

~~~
# Only a genuine retail disc installs; a rejected install keeps the previous one.
godot-dotnet --headless --path . res://tests/install_contracts.tscn -- --disc=/path/disc.cue --scratch=/tmp/vs-scratch --install-root=/tmp/vs-scratch/root
# Every event script on the disc translates and the flow runtime accepts it (seconds; no installation needed).
godot-dotnet --headless --path . res://tests/event_contracts.tscn -- --disc=/path/disc.cue
# The prologue played through, battle, doors and rooms; --room=ZONE,MAP plays one room's event alone.
godot-dotnet --headless --path . res://tests/field_contracts.tscn -- --install-root=/path/to/installation
# In-time chain abilities update the saved maximum-chain score.
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/field_contracts.tscn -- --install-root=/path/to/installation --room=9,1 --fight
# Movement timing and distance, followed separately by the final boss's swoop and event handoff.
godot-dotnet --headless --audio-driver Dummy --path . res://tests/field_contracts.tscn -- --install-root=/path/to/installation --room=13,1 --movement
godot-dotnet --headless --audio-driver Dummy --path . res://tests/field_contracts.tscn -- --install-root=/path/to/installation --room=27,1 --fight --swoop
# Disk resume and room/zone loads: gear, stats, inventory, progression and native variable lifetimes.
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/save_resume_contracts.tscn -- --install-root=/path/to/installation
# Native cleared-game record: story reset, clear cap, titles, best time/map and carried state.
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/clear_record_contracts.tscn -- --install-root=/path/to/installation
# Audio stall regression: use a real backend routed to a silent virtual sink, never speakers.
# Example on Linux: create a PulseAudio null sink named vagrant_hit_audit, then:
PULSE_SINK=vagrant_hit_audit godot-dotnet --display-driver headless --audio-driver PulseAudio --path . res://tests/hit_audio_contracts.tscn -- --install-root=/path/to/installation
# Owned-disc ending XA installation/decode and corruption rejection (use disposable scratch).
godot-dotnet --headless --path . res://tests/ending_audio_contracts.tscn -- --install-root=/path/to/installation --disc=/path/disc.cue --scratch=/tmp/vs-ending-audio
# Cancelling the post-credits SAVE preserves the existing card (isolated fixture using an earned record).
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/title_clear_save_contracts.tscn -- --install-root=/path/to/installation --source=/path/to/earned-save.json
# Gadget bag GET/ALL: capacity, partial collection, key possession flags and sigil consumption.
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/bag_capacity_contracts.tscn -- --install-root=/path/to/installation
# Teleportation: discovery/paling flags, MP, menu cancellation and arrival at the native circle (isolated fixture).
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/teleport_contracts.tscn -- --install-root=/path/to/installation
# Container selections: identical pieces, multiple transfers, discard, cancellation and item stacks.
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/container_contracts.tscn -- --install-root=/path/to/installation
# Awaited system messages preserve a single display-frame button edge on either event-clock phase.
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/system_message_contracts.tscn -- --install-root=/path/to/installation
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/system_message_contracts.tscn -- --install-root=/path/to/installation --other-phase
# Native body collision bounds, vertical separation, contact, escape and exclusions (isolated fixture).
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/body_collision_contracts.tscn -- --install-root=/path/to/installation
# Pit height threshold: crossing above a pit and falling without changing tiles.
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/pit_contracts.tscn -- --install-root=/path/to/installation
# Ashley's jump arc (30 a frame up, 3 a frame of gravity, 19 frames aloft at 30 Hz), landing over no floor, low ceilings,
# platforms overhead and climbs; rendered under gamescope with --capture=DIR it saves the jump's frames.
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/jump_contracts.tscn -- --install-root=/path/to/installation
# Cloudstone height limit and a running ledge grab across Revelation Shaft.
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/platform_contracts.tscn -- --install-root=/path/to/installation
# Isolated earthquake scene: enemy-only actor flags must leave Ashley's animation running.
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/field_contracts.tscn -- --install-root=/path/to/installation --room=50,20 --flag=1:1 --flag=130:34 --flag=187:13 --flag=200:20 --play=event_z050_m20_l0
# SETUP's Repair: YES/NO, Cross cancellation, all carried equipment, PP cost, accessories and storage.
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/field_contracts.tscn -- --install-root=/path/to/installation --room=42,0 --workshop-repair
# COMBINE's preview/cancellation/confirmation and equipped/nested parts, shields and armour transactions.
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/field_contracts.tscn -- --install-root=/path/to/installation --room=42,0 --workshop-combine
# Assembly component ownership, cancellation and naming; controller keyboard editing and confirmation.
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/field_contracts.tscn -- --install-root=/path/to/installation --room=42,0 --workshop-assembly
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/field_contracts.tscn -- --install-root=/path/to/installation --room=42,0 --workshop-name
# The pad driver cycles past Sydney using the native AI relation (isolated Grissom fixture).
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/field_contracts.tscn -- --install-root=/path/to/installation --room=40,24 --flag=1:1 --flag=130:43 --flag=187:21 --battle-sides
# Guaranteed boss drops survive the reward cutaway and are collected through the gadget bag (isolated defeat fixture).
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/field_contracts.tscn -- --install-root=/path/to/installation --room=40,22 --flag=1:1 --flag=130:42 --flag=187:20 --boss-drops
# A field button held as a reward bag opens must not discard its guaranteed loot (isolated defeat fixture).
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/field_contracts.tscn -- --install-root=/path/to/installation --room=49,1 --drop-input
# Forest-entry cutscene workers stop before control returns (isolated event fixture).
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/field_contracts.tscn -- --install-root=/path/to/installation --room=40,21 --flag=1:1 --flag=130:39 --flag=187:19
# Continuous New Game exploration using pad controls and earned state; this driver is still being extended.
# An optional --campaign-checkpoint=ZONE,MAP guides the route and stops at that checkpoint, not a full-campaign verdict.
# --campaign-story=N additionally requires story flag 130 to reach N, so a boss checkpoint can wait for its scene.
# --campaign-flag=FLAG:MIN similarly waits for a local gate or encounter flag without changing it.
# --campaign-save=/tmp/checkpoint.json exports the earned state there; --campaign-load=PATH resumes it.
# This diagnostic save uses the real serializer; it does not test the save-point menu.
# --campaign-route=ZONE,MAP/ZONE,MAP/... supplies ordered doors, including timed corridors.
# --campaign-use=ID,ID,... consumes those already-owned items through ITEMS before continuing.
# --campaign-store uses the workshop container for spare weapons/armour; --campaign-rest waits for native HP/MP recovery.
# --campaign-retrieve=BLADE removes an owned weapon from storage; --campaign-equip=BLADE equips it through ITEMS.
# --campaign-use-at=ZONE,MAP delays the requested owned consumables until that room.
# --campaign-teleport=N uses MAGIC from a checkpoint standing on a circle; N is its native one-based destination.
# --campaign-repair uses SETUP's Repair at a workshop; --campaign-save-ui uses DATA's SAVE at a magic circle.
# --campaign-loot=ZONE,MAP approaches its chest, using an owned Unlock if needed; --campaign-loot-item=ID stops after that item.
# --campaign-item=ID makes the checkpoint require that owned item and allows surviving enemies there.
godot-dotnet --headless --fixed-fps 60 --audio-driver Dummy --path . res://tests/field_contracts.tscn -- --install-root=/path/to/installation --campaign
# Every visual effect's records, programs, frame tables and vibration envelopes.
godot-dotnet --headless --path . res://tests/effect_contracts.tscn -- --disc=/path/disc.cue --scratch=/tmp/vs-effects
# The title flow, timings, menu wheel and both option pickers, driven with pad input.
godot-dotnet --headless --fixed-fps 60 --path . res://tests/title_sequence_contracts.tscn -- --install-root=/path/to/installation
# GPU blend rules over a known background, checked through both LDR and HDR compositing.
gamescope --backend headless -w 640 -h 448 -W 640 -H 448 -- godot-dotnet --fixed-fps 60 --audio-driver Dummy --path . res://tests/retail_screen_contracts.tscn
# The same run on an isolated display, saving frames.
gamescope --backend headless -w 1280 -h 960 -W 1280 -H 960 -- godot-dotnet --fixed-fps 60 --path . res://tests/title_sequence_contracts.tscn -- --install-root=/path/to/installation --capture=/tmp/vs-captures
~~~
