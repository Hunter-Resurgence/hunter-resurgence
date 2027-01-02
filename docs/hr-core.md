# hr_core

For contributors: what the launcher's native code is for, what it may do, and how to build it and add to it. How it works is in the code's comments. What the fixes do for a player: [launcher.md](launcher.md#game-bug-fixes).

## Purpose

`native/` holds the parts of the launcher written in Rust, all 32-bit, like the game:

| Part | What it is |
|---|---|
| `hr_core.dll` | loaded by the game before the game's own code runs; applies the fixes and writes the community server's name into the game's memory |
| `hr_dump.exe` | writes the small memory dump of a game whose window stopped responding ([the hang record](launcher.md#the-hang-record)) |
| `hr_core_probe.exe` | a stand-in for the game, used only by tests |
| `hr_closed.dll` | [not built from this repository](#the-closed-part); a release may carry it |

The launcher starts the supported game exe paused, sets it up to load `hr_core.dll` first, reads the report of what was applied, and only then lets the game run. Each fix is a small Rust module with its own checks and tests; a fork can build the whole launcher from source.

## What it may and must never do

`hr_core.dll`:

- changes only the memory of the running game; it writes nothing to disk;
- reads the game's exe (to check a payload) and the content folder, and asks Windows for the sector size of the drives that the game's files and the content folder are on;
- is used only with the game exe the launcher knows; another exe is never patched;
- applies a fix only after every byte the fix relies on is as expected; a fix that does not match is skipped and logged, and the game starts without it;
- never lets a failure travel into the game's own code (a panic ends the process);
- never lets a game run that the launcher did not approve: the launcher ends the game when the start fails (the DLL is missing or does not answer, the server's name cannot be written, a payload refuses the start, or content needs species fixes that did not apply), and a game whose launcher disappears ends itself. A game ended this way can already hold earlier changes in memory; nothing of it stays on the PC.

`hr_dump.exe` reads the one game process it is given and writes only the threads' stacks and the list of loaded files, with anything that is not a return address zeroed: no heap, command line, environment or thread names. When Windows refused the game a file, it also prints the game's own note about it: the error number, the file's name without its folder, and the place in it. It never ends the game.

## The fixes

Each module in `native/hr_core/src/patches/` is one fix, named by its id. A player can leave fixes out with [`skip_patches`](launcher.md#skip_patches), except the one that points the game at the community server. Two fixes must never write where the other checks or writes; a test holds that for the fixes in this folder. The build of [the closed part](#the-closed-part) holds it between them and its own.

## The payload

The server may hand a launch a small piece of code. It is not part of this repository. `hr_core.dll` runs it only when all of these hold: the DLL was built with a public key; the code is signed with its private key; its version is at least the DLL's minimum; it has not expired; and it was built for exactly this game exe. A DLL built without a key (a fork, CI, a local build) accepts none, and the launcher then does not even fetch one. The release takes the key and the minimum version from repository variables ([deploy.md](deploy.md#the-payload-key)). The payload may add a short tag to the game's heartbeat, by which the server sees that it runs; hr_core makes none itself. The server sends a payload only when an [anti-cheat service](server.md#anti-cheat-service) is configured. After every start on the community server the launcher tells the server once, without holding the start, whether the piece ran: the field `part` of `POST /auth/species_content`, `started`, the return code as `launcher.log` names it, or `signature`, `expired`, `other_exe` or `no_memory`; no field when none was handed over or for any other reason. The server keeps it with that start for 30 days.

## The closed part

A released launcher may carry a second DLL, `hr_closed.dll`, for fixes whose source is not published: their ids are the list `AWAKE` in `native/hr_core/src/closed.rs`. No fix in this folder needs it: a build of this repository without the file starts the game without them and says so in `launcher.log`. Visits to other players' lodges from a joined hunt are among what such a build lacks: they need `lodge_join` and `lodge_flag` of the closed part besides `lodge_far` of this folder. The host of a hunt is offered them either way. Without the file the content folder is also not mounted where there is one, so a content package's new species and texts are not in the game (`species_slots`, `species_kin`, `antler_location`, `content_folder`, `own_texts`), and only wolves eat at a carcass as the game shipped (`carcass_feeding`). The launcher then tells the server that the content is not there, so joining a hunt that has it ends the start, as when a species fix does not apply.

Some of the closed part's fixes act in the game that runs the hunt, so without the file a host's guests feel the loss too: the old tracks of followed and wounded animals are replaced by age like any others (`keep_tracks`), dead animals past the game's number of bodies stay stiff (`dead_bodies`), a lodge can stay shut after someone left it (`lodge_recount`), and goose flocks and reindeer herds are as the game has them (`goose_flocks`, `reindeer_herds`).

- A release that carries one names its version and hash in `native/hr_closed.lock.json`, and `hr_core.dll` accepts no other version.
- A signed launcher loads it only when it carries the launcher's own signature.
- `hr_core.dll` loads it after its own fixes, before the game's own code runs. It is then code in the game's process like any other: the promises above are about `hr_core.dll`.
- A file that is missing, not accepted or does not load leaves the game starting without it. One that crashes, or has not returned after ten seconds, ends that game, and the launcher starts it once more without the part.
- A release's launcher loads only the file it was built with. Finding it missing or changed, it takes it again from the installed version's package; after writing it, or being refused the writing, not again that day.
- A file that crashes or hangs a game stays off for 24 hours, then it is tried once more; if it crashes or hangs again, it stays off until the next launcher version. A start in which it runs forgets the failure. One that is not signed, is signed by someone else or does not load is left out until the next day, or until the file changes. A signature Windows cannot check yet (a certificate it does not have, a file it cannot read) leaves the file out for that start only.
- `launcher.log` and the problem report say how it went (after a crash or hang also the last fix it had reported, if the launcher could still read that), and the server counts, normally once a day, whether it ran, was missing or failed.

## Limits

- Windows and the one supported exe only; 32-bit only.
- A game update changes the exe: every fix then needs its checks again, and the launcher refuses to start the unknown exe on the community server.

## Build and test

Rust comes from rustup; `native/rust-toolchain.toml` pins the toolchain and its 32-bit target. Run cargo in `native/`:

```sh
cargo test --workspace
cargo test --workspace --target i686-pc-windows-msvc
cargo fmt --check
cargo clippy
```

Building the launcher (`dotnet build hunter-resurgence.slnx -c Release`) builds the 32-bit DLL and `hr_dump.exe` too and puts them beside the launcher. Code that only runs inside the game is built for the 32-bit target only, so run the second test line too. The launcher's side is tested with a stand-in game in `tests/Resurgence.Tests`.

## Adding a fix

1. Add `native/hr_core/src/patches/<id>.rs`: the record of addresses and bytes for the supported exe, an `apply` that checks everything before the first write, and tests on a made-up image.
2. Register it in `patches/mod.rs`: the module, its line in the list of applied fixes and its checked places in the overlap test.
3. Give it a name in `src/Launcher/HrCore.cs`, which `launcher.log` and `skip_patches` use.
4. Say in player words what it fixes in [launcher.md](launcher.md#game-bug-fixes) and, when a player would notice, in the README.
