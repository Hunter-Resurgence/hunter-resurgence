# hr_core

`native/hr_core` is a 32-bit Windows DLL, `hr_core.dll`, written in Rust. The game loads it from the launcher's folder while it starts, before the game's own code runs, and it applies the launcher's fixes of the game ([launcher.md](launcher.md#game-bug-fixes)) and the host patch of a direct start ([launcher.md](launcher.md#direct-connection)) in the game's own process. It can also run an optional signed payload the server may hand a launch; hr_core only hosts it. The launcher's side is `src/Launcher/HrCore.cs`.

**Why.** Every fix is one Rust module in `native/hr_core/src/patches/` with its checks, its bytes and its tests, instead of offset tables and routines in the launcher's C#. The launcher only starts the game, hands hr_core what the start asks for and logs the answer. A fork builds the same DLL: it gets every fix, and without a payload key of its own (below) it accepts no payload, so it gets the fixes and nothing else.

## A start

The launcher starts the known exe suspended (`GameProcess.Patch`, `src/Launcher/GameRuns.cs`) and calls `HrCore.Start`:

1. It reads `init`'s offset from the export table of `hr_core.dll` next to its own exe (`HrCore.ExportRva`), the exe's entry point and its import directory from the game's headers in memory, and the exe's import slots of `GetProcAddress` and of `GetModuleHandleW` (else `GetModuleHandleA`). Missing any of them, nothing is written and the game is ended.
2. It writes the payload blob, when the start has one, into a read-write page of its own in the game, then two more pages. The execute-read page holds the entry stub and its four texts (`LoadLibraryW`, `ExitProcess`, `Sleep`, `kernel32.dll`). The read-write page, which cannot run, holds the launch block, the DLL's path and the report buffer. Each write is read back.
3. It writes a jump to the stub over the entry's first 5 bytes and resumes the game. It never writes the stub's page again.
4. The stub saves every register and the flags, gets `kernel32.dll` through the game's own `GetModuleHandle` import, `LoadLibraryW` through its `GetProcAddress` import, loads `hr_core.dll` by its full path and calls `init` with the block's address.
5. `init` applies the fixes the block's flags ask for, in order, writing one report line per fix, runs the payload when there is one, sets `status` to done and waits for `go`.
6. The launcher reads the report, logs each line, and writes `go`.
7. `init` puts the entry's 5 bytes back and returns; the stub restores the registers and the flags and jumps to the entry. The game starts as it would have.

```mermaid
sequenceDiagram
    participant L as Launcher
    participant G as Game (suspended)
    participant S as Entry stub
    participant H as hr_core.dll
    L->>G: CreateProcess, suspended
    L->>G: payload blob (when any), code page: stub and its texts, data page: block, path, report buffer
    L->>G: jump to the stub at the entry
    L->>G: resume
    G->>S: the entry runs
    S->>S: GetModuleHandle, GetProcAddress (the game's imports)
    S->>H: LoadLibraryW(hr_core.dll in the launcher's folder)
    S->>H: init(block)
    H->>H: fixes, then the payload
    H-->>L: report, status done
    L->>H: go
    H->>G: the entry's bytes back
    H-->>S: return
    S->>G: registers back, jump to the entry
```

A game the launcher does not let run is ended, never left suspended; nothing on disk changes. `init` never returns into a game that must not run: it waits for the launcher to end it. When no `go` comes within 120 s (the launcher is gone), the game ends itself.

**The pages.** The execute-read page is 224 bytes: the stub at 0 (143 bytes), `LoadLibraryW` at 144, `ExitProcess` at 160, `Sleep` at 176 and `kernel32.dll` at 192 (in the width of the `GetModuleHandle` import found). The read-write page: the block at 0 (400 bytes), the DLL's path in UTF-16 at 400, and the report at the next multiple of 16 (8192 bytes). The stub holds absolute addresses only. When one of its calls returns 0 it writes the load-failed status, finds `ExitProcess` and `Sleep` through the same two imports, calls `Sleep(120000)` (the launcher ends the game meanwhile, and the sleeping game uses no CPU), then ends the game itself with `ExitProcess(1)`. It spins only where it cannot find `kernel32.dll`, `ExitProcess` or `Sleep`.

## The launch block

`native/hr_core/src/block.rs` (`LaunchBlock`) and `HrCore.Block` write the same layout. Little-endian, 400 bytes, no pointer wider than 32 bits, so the layout is the same in the 32-bit game and in a 64-bit test.

| At | Size | Field | |
|---|---|---|---|
| 0 | 4 | `magic` | `HRLB` |
| 4 | 4 | `abi` | 1; `init` refuses another (load failed) |
| 8 | 4 | `status` | below |
| 12 | 4 | `go` | 0 wait, 1 run; written by the launcher only |
| 16 | 4 | `flags` | below |
| 20 | 4 | `entry` | the address of the exe's entry point |
| 24 | 8 | `entry_bytes` | the entry's bytes before the jump (5 used) |
| 32 | 16 | `seed` | the server's per-launch seed; zeros when it sent none |
| 48 | 4 | `payload` | the address of the payload blob; 0: none |
| 52 | 4 | `payload_len` | its length |
| 56 | 8 | `now` | the server's time in seconds since 1970 (`ServerClock`); 0: not known, the PC's clock is used |
| 64 | 1 + 63 | `launch_id` | the server's launch id, length first, ASCII |
| 128 | 1 + 127 | `canonical` | the host name the game has built in (`game_web_host`), length first, ASCII |
| 256 | 1 + 127 | `host` | the name the server announced, length first, ASCII |
| 384 | 4 | `report` | the report buffer's address |
| 388 | 4 | `report_cap` | its size, 8192 |
| 392 | 4 | `report_len` | the bytes `init` has written |

A seed that is not 16 bytes stays zeros; a text that is not ASCII or longer than its field stays empty (the host patch then refuses the name as a wrong one).

| `status` | Written by | |
|---|---|---|
| 0 pending | the launcher | |
| 1 running | `init` | it started |
| 2 done | `init` | the report is complete; it waits for `go` |
| 3 refused | `init` | the host patch refused: nothing after it was applied |
| 4 load failed | the stub, or `init` | `hr_core.dll`, `init` or a step of the stub failed, or the block's `magic` or `abi` is wrong |
| 5 tampered | `init` | the payload refused the start |

| `flags` | |
|---|---|
| 1 direct | a direct start: the host patch, the key binding patch, the decompression patch (with 4) and the crash reporter's redirect (with 8) |
| 2 frameless | a Borderless start: the frameless start patch |
| 4 compression | the server's switch of the decompression patch |
| 8 reporter off | the start's arguments turn the crash reporter off (`-nosentry`) |
| 16 DLLs clean | the crash reporter's two DLLs are the clean files |
| 32 staging | the launcher's staging profile: the content folder is `hunter-resurgence-staging\content` (the data folder's name of the profile) |
| 64 no content | no content folder is looked at: the content folder fix reports `o` (set by the launcher's tests, whose sandbox must not read the Windows user's folders; the launcher itself never sets it) |
| 128 no antler colour | leaves out the antler colour place of `species_kin` (below): the species built on the reindeer get the generic antler colours (the roe deer's colour places stay: they decide its colour score). Unset by default (the place is written); no launcher setting sets it yet |
| 256 no day end | applies `day_end` (below): the launcher sets it for a start whose server reply has `day_end: false`, a hunt in a seasonal event's evening hours |

## The report

One line per outcome, UTF-8: the id, a tab, `a` (applied), `n` (not applied) or `o` (off), a tab, the reason (empty unless `n`; tabs and line breaks in it become spaces), a newline. A line that does not fit the buffer whole is dropped. The launcher turns each line into the line `launcher.log` has always had for that fix (`HrCore.Tell`; the texts are in [launcher.md](launcher.md#game-bug-fixes)), and warns about an id or outcome it does not know.

The ids, in the order `init` applies them (`patches::apply_all`): `host_patch` (direct start only; not logged on its own: an applied one is in the start's line, a refused one ends the start), `goose_call`, `rabbit_sound`, `coat_table`, `dog_answer`, `joint_guard`, `empty_fetch`, `body_remove`, `shot_weapon_name`, `box_announce`, `item_position`, `help_hint`, `confirm_score`, `predator_self`, `carcass_feeding`, `rack_draw`, `pellet_organs`, `lodge_join`, `lodge_flag`, `lodge_far`, `lodge_floor`, `lodge_visibility`, `lodge_recount`, `remote_kill`, `stuck_death`, `spawn_fuel`, `lost_track`, `migration_spot`, `shot_scale`, `animation_list`, `track_fade`, `trophy_drag`, `arrow_bone`, `mission_call`, `frameless_start` (Borderless only), `day_end` (flag 256 only), `key_bindings`, `decompression` (`o` when the server's switch is off) and `crash_redirect` (direct start with the reporter off), `species_slots`, `species_kin` and `antler_location` (all three `o` when there is no content folder, else applied before it, below), `content_folder` (`o` when there is no content folder: the launch block has no field for it, hr_core asks Windows for the user's local application data folder (not the inherited `LOCALAPPDATA`) and looks in `hunter-resurgence\content` itself, or `hunter-resurgence-staging\content` with flag 32, for an `.arc` with its `.tab`), `guest_clock`, `guest_calls`, `device_lost`, `wide_view`, `host_answer`, `flock_landing`, `log_lock`, then `payload` (only when the start has one). The start's outcome takes two facts from it: whether `lodge_join`, `lodge_flag` and `lodge_far` are all applied (what a join tells the server, [launcher.md](launcher.md#game-bug-fixes)), and whether `crash_redirect` was tried and applied (`crash_redirected` of `runs.json`). The report is read before `go` is written, while the game still waits in the routine: a start with a content folder to mount hands the launcher's `GameLaunch.SpeciesReport` (which says whether the game may run: false ends it before `go`, as for a join the server would refuse) whether `species_slots`, `species_kin`, `antler_location` and `content_folder` are all applied then (what the start tells the server, [launcher.md](launcher.md#species-fixes)).

## The fixes

One module per fix in `native/hr_core/src/patches/`, named as its id. Each holds one record type with public fields (so a test can place it on a synthetic image), a `KNOWN` constant for the known exe and `apply(&self, game, ..) -> Outcome`: `Ok(())` when applied, else the reason, and nothing written unless every check passed. The fixes see the game through the `Game` trait (`game.rs`: read, write, allocate, the image base); in the game it is `InProcGame` (`inproc.rs`), in tests `FakeGame` (`fake.rs`).

The checks were written against the suspended game, before the loader filled the exe's import slots, so `InProcGame` shows every import slot that has a name table as that table's value, and the entry as it was before the jump; a write to them changes what they read, as it did in the suspended game.

**The stuck death** (`stuck_death`, issue #1733). Some animals could stay standing or lying at health 0: a feral goat going down or resting, a bighorn or Dall sheep or an ibex resting, a wolf lying or sitting. While an animal with no health is not yet dead, the game asks its body on every tick to start the death it was killed with, and these poses have no move for that death. The one call of the death function that sends the death is pointed at a routine in a page of the game's memory, which sends the same death first. Only when that is refused, and the death is a fall to the left or right or out of the lying pose, does it ask for the running death, and when that is refused too, for the animal to stand up (the wolf; the next tick's death is then taken). Any other death goes as before. An animal that is already dying takes neither, so nothing starts again. The fix checks the death function, the death update, the function that sends an act and the one that changes the body's state, and the five acts by their names and the code that makes their ids, before it writes anything. It sends nothing to other players: each game runs it for its own copy of an animal. In a hunt with several players the host therefore needs the fix: an animal he kills stays stuck when only a guest has it. Tried in the game: real shots at the five species (the wolf only lying), host and guest with either and both fixed, water buffalo also swimming, and ordinary deaths of five other species. Not tried: a sitting wolf killed by a real shot, and a guest's kill when neither game has the fix.

**The track fade** (`track_fade`, issue #2298). A track lives for one hour, and a drawn one that reaches that age has its ground marks faded out. A mark that was never made (in water, too far from the camera, no free place) leaves an empty entry in the track's list, the fade-out did not test for it and the game closed. The fix rewrites the loop's flag test and set in place, in one write and with no routine: an empty entry goes on to the next one, every other mark fades as before. The whole function is checked first; on any other value nothing is written. Tested in the game.

**The trophy drag guard** (`trophy_drag`, issue #2300). In the trophy camera an animal is dragged by a spring that follows the mouse, and the spring is made only when the drag starts on a loose animal. When the button is pressed on an animal held in a pose and the pose ends before it is let go, the next mouse move moves a spring that is not there and the game closed. The call that moves the spring goes to a routine that does nothing without a spring and else goes on to the game's function; letting go of the button ends the drag as before. Every place is checked first; on any other value nothing is written. Tested in the game.

**The arrow bone guard** (`arrow_bone`, issue #2302). An arrow that hits an animal is stuck into the bone of the body part it hit. For a part that is not one of the animal's the lookup answers "no bone", which the game tests for with bullets but not with arrows, and the game closed. The call that takes the answer goes to a routine that on "no bone" empties the animal the arrow has already stored and leaves this step; the hit and its damage are handled afterwards. The arrow stays where it hit and is not carried by the animal. Every other answer goes on as before. Every place is checked first; on any other value nothing is written. Tested in the game.

**The mission call guard** (`mission_call`, issue #2303). A mission can make its animal call and wait for the call to end; while it waits it looks at its animal at every animal call without testing that the animal still exists, and the game closed. The handlers for mission animals and for mission waterfowl have the same code, and both load the animal through a routine that leaves the handler by its own way out when the animal is gone. With the animal there nothing changes. Every place of both is checked first; on any other value nothing is written. Tested in the game with the animal taken away on purpose.

**The guest clock** (`guest_clock`, issue #1945). In a multiplayer game a guest's game pulls its hour toward the hour the host broadcasts, but only when the broadcast hour is above its own, so the pull is wrong across midnight both ways: a guest at 23:57 never follows a host already at 00:06 (it stays until its own clock wraps), and a guest that wrapped first is pulled back to the evening by the broadcast it still holds (its day was already counted and is not taken back, so each repeat adds a day). The first instruction of the pull is pointed at a routine in a page of the game's memory that takes the difference of the two hours modulo 24 and pulls forward only when it is positive, through the game's own hour setter, which wraps past 24 and counts the day like the guest's own clock. It is applied for every start; a hunt that never reaches midnight sees no change, and the end of day at 19:00 (the hour goes back to 05:00) stays safe because a guest's retire sets both its own hour and the host's hour it holds to 05:00. Checks: the whole pull (up to where the weather's pull follows, with the addresses of its constants), its multiplier 3.0 and the whole hour setter through both its returns; the routine is written first, then the one jump that points the pull at it. Tests: the routine's bytes at four image and page combinations (the page above and below the image), its jumps, the first and last byte of each check, the writes in order, and a failed allocation or write; the overlap test between the fixes covers it too. Known limit: if the host's end-of-day message is lost and sent again, a periodic 05:00 hour message can reach the guest first; the patched guest then runs forward through midnight and counts one extra day (rare, brief). A two-player game test showed it: with the fix the guest crosses midnight within a second of the host and both day counters go up once (without it the guest was pulled back twice and gained three days); a normal two-player day and the 19:00 end of day, for two players and for one, behave as before.

**The guest calls** (`guest_calls`, issue #1267). In a multiplayer game each animal is run by one player's game. When an animal answers a caller, every game is told, and each decides for its own player: within hearing range (220 m) it gives the animal the calling pose, whose animation starts the sound. The game that runs the animal did the same test before it took the pose, so with its own player too far it let the animal walk on, and what it then told the other games about the animal ended the pose there before the sound. The jump that game takes when its own player is too far is pointed at a routine in a page of the game's memory that gives the animal the calling pose through the game's own function, then goes on where the jump went. It does so only for an ordinary call (not a fight or a wolves' howl), with more than one player in the hunt and in the game that runs the animal; the marks of a call that player may be hearing at that moment are put back. The far player still hears nothing and gets no clue, no message is added, and a single player's game never gets past the count of players. It is applied for every start; each player's game carries the fix for the animals it runs, so by its design a patched host helps an unpatched guest, and the other way round. The same code gets the calls an animal makes on its own while a guest's game runs it: the host starts them by the same message, so they are heard too when that guest is far and another player is near: the host, in a two-player hunt (read from the game's code, not tested). Checks: the arrival of a call up to the clue it sets, how an ordinary call is told apart and handled, the end the jump goes to, the pose function's arguments and return, the test of who runs an animal, and the list of players; the routine is written first, then the jump's target. Tests: the routine's bytes, its jumps with the page above and below the image, the first and last byte of each check, the writes in order, and a failed allocation or write; the overlap test between the fixes covers it too. A two-player game test showed it, with moose the host's game ran about 255 m from the host and 130 m from the guest (the test set the animal's answer directly, no caller was used): without the fix 0 of 3 answers were heard by the guest, with it in the host's game 3 of 3, also when the guest's game did not have it, and the host heard none of them; an animal near both was heard by both. With one player left in that hunt (the guest had left), a far animal took no pose and a near one was heard. Not tested: a hunt started as single player, a real caller, an animal a guest's game runs, other species than moose; what is said of them, and of other mixes of patched and unpatched games than the tested ones, follows from the design. Not covered: the calls an animal makes on its own while the host's game runs it and the host is too far to hear them (the game picks another animal then), and an answering greeting call from an animal too far from the player whose game runs it.

**The item lists of a multiplayer hunt** (`box_announce` and `item_position`, issues #2132 and #2136). Every game keeps a copy of the other players' item lists, and players name an item by its position. The ammunition boxes the in-game page copies from the lodge's stack were added to the player's own list only, so everything he got later in that hunt had another position in the other games: placing such an item or firing such a weapon ended their games, and new clothes left him shown as a head without a body.

- `box_announce` points the one call of the function that adds the page's items at a routine that sends the items that were really appended to the other players, with the message the game sends after a purchase, reliably and in order. It does nothing when nothing was appended or no other player stays in the hunt. It works in the game of the player who takes the boxes; the others need no change.
- `item_position` protects a game from a player who has not got that patch. An item position past the end of his list is left out when an item is placed or an item's slot is set (a list of changes, an item moved, a feeder's state), and asking such an item's id (when a baited animal is hit) gives an empty one, so no feeder is found. The shot line's weapon name has the same check in `shot_weapon_name`, which then shows no name.

The guards stop these reads and writes past the end of the list, not the other effects of an unpatched player's shifted list (a wrong item or name, or clothes not shown). Tested in the game with a host and a guest: the host is told of all the guest's new items and sees him fully dressed in new clothes, and both stay in the hunt when the guest places a newly bought decoy or shooting rest or fires a new rifle. Whether the host sees the placed things at the right spot was not checked.

**The lost device** (`device_lost`, issue #1955). Windows can take the graphics device from the game (a screen turned off, plugged in or changed, a graphics driver reset) and then refuse, one or more times, to give it back. A single player's game waits then: it sleeps and does not update. A multiplayer game released its device's resources and updated the whole world all the same, and the first code to lock a picture or buffer without a device (the in-game browser's picture, the clouds) got a refused lock and wrote through its null pointer: the game crashed. The main loop's test for a failed restore is pointed at a routine in a page of the game's memory that sends a multiplayer game down the single player's wait, but only while the resources are released. A device that is only lost (a full-screen game in the background, before Windows offers it back) releases nothing, and the multiplayer update goes on as before, so a host keeps serving its guests; this holds until the first refused reset of that loss. From then on the resources stay released, so the game waits until the device is back, also when Windows says in between that it is lost again. A single player's game is left as it was. While a multiplayer game waits it does what a waiting single player's game does: the web client's ping and nothing else, so a host answers no guest and sends the server no heartbeat until the device is back. A guest's game reacts as to any host that stands still that long: after a few seconds it shows its connection page, and after 20 seconds the two players may not see each other again in that session. The fix checks the main loop's code it changes and returns to, and the restore, release and restore of the resources whose mark it reads, then writes the routine and one jump to it; on another exe or other values nothing is written. There is no setting that turns it off. Known limits: a device that never comes back leaves the picture standing until the player closes the window, as in single player. Tested by refusing the reset in the host's game; not tested: a real display change, a guest's game that loses its device with this patch, and the photo view open during a wait.

**The wide view** (`wide_view`, issue #2293). The game asks its camera whether a point is in the picture before a track, a blood trail or a bed can be picked with the HunterMate, before it draws the small birds and insects or presses down the grass at the beds and feeding places nearby, before it shows another player's name, the range finder's distance or an interface window over a point in the world, and before it plays a location's music. At 32:9 all of these failed, and the fix brings them back. How far the picture reaches to the sides comes from the angle of view: the game takes the tangent of (half the height's angle x width / height), where (the tangent of half the angle) x width / height is right. Up to 21:9 that only makes the test too wide. With the walking view (65 degrees high) the angle passes 90 degrees at a shape of about 2.77 and the tangent is negative up to about 5.5: at 32:9 (3.56) and 48:9 (5.33) no point is in the picture. Past that it is positive again but at first too small (three 21:9 screens side by side, 7.17), so points near the sides are missed. Droppings are tested as boxes, another way, and still work. The game starts with 16:9 as its shape on every screen wider than 3:2 (4:3 on the others) and takes the real one when its graphics device is reset (for example on a switch between full screen and window), so a 32:9 player has the fault only from then on. The call of that tangent is pointed at a routine in a page of the game's memory that hands back the larger of the game's own value and the right one: at 4:3 to 21:9 the game's value is the larger one, so they keep exactly the value they had; wherever the game's value is smaller, not only where it is negative, the right one is used (also in a picture higher than wide, where the game's value is a little too small). The fix checks the whole calculation, the tangent function and the test that reads the value, then writes the routine and the call's target; on another exe or other values nothing is written. There is no setting that turns it off. Not changed: the picture itself (#2220; once the game starts with the real shape, every 32:9 player would have the fault from the start without this fix). Tests: what the routine hands back at 32:9, 48:9 and three 21:9 screens (the real width) and at 4:3 to 21:9 (the game's own value), the call's target with the page above and below the image, the first and last byte of each check, and a failed allocation or write; the overlap test between the fixes covers it too. A game test at 5120x1440 with the Performance renderer, 4x antialiasing and high settings, after a real device reset, tried the same marks without the fix and then with it: blood 0 of 4, then 3 of 4; footprints 0 of 6, then 5 of 6 (at the missed blood mark a footprint nearby was picked instead; why the one footprint missed is not known). Smaller 32:9 windows gave footprints 0 of 14 and 11 of 13. Without the fix 7 of 8 registered at 21:9 and 7 of 7 at 16:9. Not tested in the game: three screens, beds (the same test in the game), and the birds, grass, names, distance, windows and music.

**The host answer** (`host_answer`, issue #2301). The game keeps a list of the questions it has sent to the host; a guest's questions, the host's own and a single player's all go through it. On an answer it ran the action that waited for it and only then removed the question, with the place it had taken before the action ran; an action that asks the host something new can move the list, and the removal then overwrote memory until the game crashed. The same bytes of the game's function are rewritten in place: the question is removed first, then the action runs with the same two values. No action reads the list, so none needs its question there. Both functions involved are checked before anything is written; on any other exe nothing is written. Its unit tests check the new bytes, the order of the two calls and a refusal for every checked byte, and the overlap test between the fixes covers it too. Tested in the game with a host and a guest: a host who sits in his blind, is hurt and chooses to go back to the lodge goes back, and a guest who answers a question while the list of questions grows (brought about on purpose) stays in the hunt. Which question was behind the crashes in players' reports is not known.

**The flock landing** (`flock_landing`, issue #1931). Once a second the host (or a single player) lets a few birds of a flying flock land and takes them out of the flock. When the flock's last bird is out, the game deletes the flock and then reads the deleted flock's bird list once more to see whether birds are left. Usually that reads as empty; when another part of the game has been given the memory in that instant, the game follows its data as a bird and closes. The same is done for birds that land near a player and for birds that move to water or land farther away. The fix points the call that deletes the flock, in both places, at a routine in a page of the game's memory that deletes it as the game does and then makes the number of birds wanted equal to the number already taken, so the loop leaves by the game's own test without reading the flock. While the flock still has birds, nothing changes. Guests do not run this step. The number of the deleted flock in the game's own log line can still be wrong. The fix checks the code around both calls before it writes the routines and the two calls' targets; on another exe or other values nothing is written. Tests: the routines' bytes and calls with the page above and below the image, each checked byte, and a failed allocation or write; the overlap test counts the fix. Tested in the game with a host and a guest, the fault brought about on purpose: the hunt goes on for both when the last bird of a flock lands, near the players or far from them. Landing while somebody shoots was not checked.

**The end of day** (`day_end`, only with flag 256). The game ends the day once the hour is above a limit of 19.0: the session's host (or a single player) gets the retire page, the hour becomes 5.0 and the guests are told the same (a guest's game never tests the hour itself). Two compares read the limit: the host's update and the retire page's own test (also reached from the border timer, a lodge heal and fainting). The fix checks both instructions (the hour's load, the compare, the jump and, in the first, the call of the retire page) and both constants (19.0 and the game's 24.0), then writes the 24.0's address over the limit's in both compares; the limit itself stays for its other reader. The hour wraps below 24.0 at midnight, so the day never ends. A first write that fails leaves both compares as they were; a second that fails leaves the retire page's own test at 19.0 (reported not applied).

**The species fixes and the content folder.** A content folder can bring species the game was not built for (more than its 61, one built on another of the game's). The game ends with an unhandled exception or writes over other data when it loads such content without the fixes, so `apply_all` mounts the folder only after all three applied, and applies them only when there is a folder to mount (else they report `o` and write nothing):

- `species_slots` widens every place the game fixes the number of species at 61 (the fight list, the allocation id and the replica factory, the camouflage arrays, the pose and dog track name tables, the licence vector, and the per-species animation table the game sizes at 65) to 65: the placeholder child 61 and three new species at 62 to 64 (the animation table keeps its 65 entries). The new tables are in a page of their own. The pose menu reads its own copy of the name table, in which each new species has the name of the species it is built on (62 the reindeer, 63 the moose, 64 the roe deer): the game has a trophy pose menu only for its own species, so with its own name a new species had no pose wheel in the trophy shot. Every place and each of the 61 old names is checked first.
- `species_kin` makes the three new species treated as the game's own species each is built on: 62 on the reindeer, 63 on the moose, 64 on the roe deer. At each place that tests for the game's own id the compare is replaced by a jump to a stub that also accepts the new id and goes the own way.
  - The reindeer: seven places. Six compare ids (the antler skeleton's class, the antler colours, the circumference rule, the score estimate, the skull price of a male and the migration of an unspawned animal). The seventh is where the game sets up a population and sends the reindeer's unspawned animals to migrate: it compares the species with the reindeer's name, which the new species does not have, so its unspawned herds stood still.
  - The moose: the skull price of a male, the wariness by trophy score (a call of the game's species test, replaced by a test of the animal's species number against the moose's and the new one's), and the antler colour: the new species' antlers are white, with no fade and no spots (two factors of the mesh darkening are values in the page, 0 for the new species and the shipped ones for every other moose, so that page is writable; the moose's own look is unchanged).
  - The roe deer: seven places (the antler skeleton's class, the coronets, the point count, the minimum size of a male's antlers, the colour table, the colour score, the skull price of a male) and the wariness place. The colour score also writes white tines for the new species. The replace-texture flag of the antler build is also set for the new species with one coat, after the game's own test (the live animal's place and the trophy item's).
  - All three new species also get the three places where the game compares species from data: the caller and scent areas, a greeting call and the dog's list of trackable animals. So the hand callers, scents and greeting calls of the species each is built on reach it too, and the dog tracks it. The electronic caller is not changed: it has no add-on for these three species.
  - The moose's and the roe's new species also get the place where the game files each species' antler features: it takes the species' value from the type file, which these species keep at their base's, so their antlers replaced the base's and their own id had no antler maker. The place takes the species' own id instead (the same value for every game species). The reindeer's new species gets it too, which changes nothing for it.
  It applies only after `species_slots` applied (`the species slots are not applied` otherwise). The reindeer's colour place is left out when the launch block's flag 128 is set.
- `antler_location` (applied only after `species_slots` and `species_kin` applied) raises by one the bound of the loop that loads the reserves' global antler locations, so a location the content folder ships under the next name is loaded on every reserve and in the lodge. The name is free in the game, and a location the game does not find is skipped.
- `content_folder` follows. When any of the three did not apply (or, for `antler_location`, was not tried) it is reported `n` with `the species fixes are not all applied: <the first reason>`, nothing of it is written and the game starts without the content (the fixes that did apply stay: each is safe for the game's own species).

Only the host patch's refusal stops a start of hr_core's own accord. Every other fix that does not apply is reported with its reason and the game starts without it. A start whose game has a content folder to mount is also ended before it runs when the launcher's species report says so: a join of a host that has content whose species fixes did not all apply, or whose report the server did not take (the table below, [launcher.md](launcher.md#species-fixes)).

## The payload

An optional signed payload: code the server may hand a launch, which `init` runs once the fixes are applied, and only when it is signed with the key the DLL was built with (`native/hr_core/src/payload.rs`). hr_core only hosts it; what it does is not part of this repository. The checks, the mapping, the wipe, the call and the report line are `payload::run`; `init` calls it.

**The blob**, little-endian:

| At | Size | |
|---|---|---|
| 0 | 4 | `HRPL` |
| 4 | 2 | format, 1 |
| 6 | 2 | 0 |
| 8 | 4 | the payload's version |
| 12 | 4 | the entry, an offset into the code |
| 16 | 8 | the expiry, seconds since 1970 |
| 24 | 32 | the SHA-256 of the exe it is built for |
| 56 | 4 | the code's length `n` |
| 60 | n | the code |
| 60 + n | 64 | the Ed25519 signature of every byte before it |

**Trust** is built into the DLL (`native/hr_core/build.rs`) from two environment variables of its build: `HR_CORE_PAYLOAD_KEY`, the Ed25519 public key (64 hex digits), and `HR_CORE_MIN_PAYLOAD`, the lowest version accepted (default 0). Unset or empty, the DLL has no key and accepts no payload; a value that does not parse fails the build. The release takes both from repository variables ([deploy.md](deploy.md#the-payload-key)).

**The `payload_keyed` export.** Only a build with a key exports `payload_keyed` (it does nothing; its name is the signal). `HrCore.AcceptsPayload` looks for it in the export table. Without it the launcher never fetches a payload: it starts the game with the seed and launch id only, and logs `The server named a payload, but hr_core.dll accepts none: the game starts without it`.

**The checks**, in this order; the first that fails is the reason logged:

1. a key is built in (`no payload key is built in`);
2. the blob is well formed: the magic, format 1, the reserved bytes 0, the lengths add up exactly and the entry lies inside the code (`not a payload`);
3. the signature verifies, strictly, with the key (`bad signature`);
4. the version is at least the minimum (`version <v> is below the minimum <m>`);
5. `now` is before the expiry (`expired`);
6. the exe's file hashes to the blob's SHA-256 (`for another exe`; `the exe could not be read` when it cannot be hashed).

**Mapping.** The launcher writes the blob into a read-write page that cannot run. The code is copied to a new page, which is then made executable and read-only (`the payload could not be mapped` when Windows refuses). The blob's copy is zeroed whatever the outcome. The entry is called (stdcall) with a `PayloadContext` (below) and answers:

| Return | |
|---|---|
| 0 | started: `The game's payload is started` |
| 1 | the payload refused the start: status tampered, the launcher ends the game |
| other | skipped: `the payload did not start (code <n>)` |

A refused or skipped payload leaves the fixes in place: the game starts without it, and the log says why (`The game's payload is not started, the game starts without it: <why>`). A start without a payload has no `payload` line.

## The heartbeat tag

A few bytes the game's heartbeat may carry to show the server that it runs with the payload (`native/hr_core/src/tag.rs`). hr_core makes no tag itself: only a payload can register a tagger.

`PayloadContext`, valid for the entry's call only, 16 bytes in the 32-bit game:

| At | Size | Field | |
|---|---|---|---|
| 0 | 4 | `abi` | 1 |
| 4 | 4 | `block` | the launch block's address (the seed, the launch id, `now`) |
| 8 | 4 | `image` | where the exe is loaded |
| 12 | 4 | `set_tagger` | stdcall, takes the address of a tagger; 0 removes it |

A tagger is `u32 stdcall (u32 number, const u8 *body_sha256, u8 *out, u32 cap)`: it writes the tag of heartbeat `number`, whose body hashes to the 32 bytes at `body_sha256`, into `out` (room for `cap` bytes) and returns its length, 0 for no tag. The DLL's export `hr_tag` (cdecl, the same arguments) calls the registered tagger, and answers 0 when there is none. Without a payload nothing registers one, so every heartbeat goes without a tag: a server must take a missing tag as the normal case of a build without a payload key.

## When something fails

| Case | What happens | The player sees |
|---|---|---|
| The exe is not the known one | `GameProcess.Start` starts it as it is, without hr_core; a direct start refuses it before ([launcher.md](launcher.md#direct-connection)) | `Launch.UnknownGame` (direct start) |
| `hr_core.dll` is missing, not a 32-bit DLL or has no `init`; the game's headers, imports or entry cannot be read; a write or its read-back fails | nothing is written, the game is ended | `Launch.Unsupported` |
| The stub cannot load the DLL or `init` (status load failed), or no answer within 30 s (`HrCore.AnswerWithin`) | the game is ended (a stub that finds no launcher ends the game itself after 120 s) | `Launch.Unsupported` |
| The host patch refuses | the game is ended, never resumed | `Launch.Unsupported` |
| The game ends before hr_core answers (a crash, or another program ended it) | the refusal is `the game ended while hr_core ran` (one text, so refusals group by it), and `launcher.log` has `The game ended while hr_core ran: exit code <n> (0x<hex>), <ms> ms after the resume` (the exit code is waited for up to 200 ms; the refused run in `runs.json` holds it and the time, and a code that names a cause gets that cause's dialog, [launcher.md](launcher.md#direct-connection)); when the block cannot be read but the game still runs, the refusal is `hr_core's status could not be read, the game still runs` and the game is ended | `Launch.Unsupported` |
| A game with a content folder: the species fixes are not all applied and it joins a host that has content (or a server that does not say) | the game is ended before it runs: the server would refuse it at its connect | `Launch.SpeciesFixes` |
| The same, with the fixes applied but the species report not taken by the server (no answer in 5 s, 200 with false, 401, 404, 409), or any other start with the fixes applied whose report got 409 | the game is ended before it runs | `Launch.SpeciesUnconfirmed` |
| A game with a content folder: the species fixes are not all applied and its species report is answered 409 (any start) | the game is ended before it runs | `Launch.SpeciesFixes` |
| A fix's bytes differ from what it checks | that fix is skipped and logged, the game starts | nothing |
| The server sends no payload | no `payload` line, no tag | nothing |
| The DLL has no payload key (no `payload_keyed` export) and the server names a payload | the payload is not fetched, the game starts with the seed and launch id only, and the launcher logs a warning | nothing |
| The server sends a malformed seed or launch id, or (when the DLL accepts payloads) a malformed payload hash, or the payload cannot be fetched | nothing is started | `Launch.Failed` |
| The payload is refused (format, signature, version, expiry, exe) or does not start | the fixes stay applied, the payload is skipped and logged | nothing |
| The payload refused the start | the game is ended (`runs.json`: `host_patch` `tampered`), no report | `Launch.UnknownGame` |

A refusal is logged as `The direct start was refused, the start fails: <why>` (for example `hr_core.dll is missing or has no init`, `hr_core.dll could not be loaded`, `hr_core did not answer`) and recorded in `runs.json` as `host_patch` `refused: <why>`, with its report (trigger `patch`) sent or offered, as for a refused host patch ([launcher.md](launcher.md#direct-connection)).

## What a server implements

The server sends it only when an [anti-cheat service](server.md#anti-cheat-service) is configured and names one for the start; otherwise the start takes the no-payload path.

The 200 reply of `POST /auth/launch` (`ServerLaunch`, `src/Services/Contracts/ServerCatalogApi.cs`) may carry, besides `url`:

| Field | |
|---|---|
| `seed` | 32 hex digits: the 16 bytes of the block's `seed` |
| `launchId` | 1 to 63 printable ASCII characters: the block's `launch_id` |
| `payload` | `{"version": <n>, "sha256": "<64 lowercase hex digits>"}`: the blob to fetch; the DLL checks the blob's own version, not this one |

All three are optional. A malformed one refuses the start (`Launch.Failed`); the game is never started half-configured. A launcher whose DLL accepts no payload (`AcceptsPayload`) neither checks nor fetches the named payload.

The blob: `GET /auth/payload/<sha256>` with the session cookie answers 200 with its bytes. The launcher (`ServerServersService`) tries 3 times, waiting 1 s and then 2 s; a transport error, a timeout, a status other than 2xx or a body of another SHA-256 fails an attempt. The last blob fetched is kept in memory by its hash, so starting again with the same payload makes no request. When all three fail the start is refused with `Launch.Failed` and the log says `The payload <sha256> could not be fetched (<reason>), the start is refused`.

## Build and test

Rust comes from rustup; `native/rust-toolchain.toml` pins the toolchain and its `i686-pc-windows-msvc` target, and `native/.cargo/config.toml` links the C runtime statically. Both are read from the working folder, so cargo runs in `native/`.

- `cargo test --workspace` in `native/` runs the Rust tests on the PC's own target: each fix module's tests, the block, the payload's checks and the golden vectors. The code that only runs in the game (`init`, `inproc.rs`) builds for the 32-bit target only; the payload's mapping and `payload::run` build on any Windows target and run in the tests on the host's own pages. CI runs `cargo fmt --check`, `cargo clippy` for x64 and for i686, and `cargo test` ([CONTRIBUTING.md](../CONTRIBUTING.md#ci-and-updates)).
- `dotnet build hunter-resurgence.slnx -c Release` builds the 32-bit DLL too: the launcher's csproj (target `BuildHrCore`) runs `cargo build --release --target i686-pc-windows-msvc --workspace` in `native/` and copies `hr_core.dll` next to `resurgence-launcher.exe`, in the build output and in the publish folder, outside the single file. It fails with a message when cargo is not on the PATH. `HR_CORE_PAYLOAD_KEY` and `HR_CORE_MIN_PAYLOAD` reach cargo from the environment; a local build has none.
- `patches::tests` (`native/hr_core/src/patches/mod.rs`) is the overlap test between the fixes: the 44 fixes with a table of checks (for `species_slots` and `species_kin`, the places they read) are applied to an image made of those checks; the 6 without one (`WITHOUT_TABLE`) are applied to their recorded `applied at 4194304` image, and what they read there counts as their checks (the two scans of a whole section left out). It fails when any fix writes where another fix checks or writes.
- `payload::tests::payload_path` runs `payload::run` with a test key: a signed payload at its entry, the payload that finds the game changed (status tampered), the one that does not start, the refused ones that run nothing, and the order of the exe read, the wipe and the report.
- `HrCoreTests` (`tests/Resurgence.Tests/LauncherApp`) checks the launcher's side against a fake suspended game: the block's offsets, the two pages (the routine's execute-read, the block's read-write, the routine written before the resume only), `go` after the answer, the stub with its failure path (`Sleep(120000)`, then `ExitProcess`), `ExportRva` and `AcceptsPayload`, a value too long for its field, every failure ending the game without `go`, and the report logged as each fix logged it, then `hr_core answered after <n> ms`. Its end-to-end test runs the real DLL in a real process: `hr_core_probe` (`native/hr_core_probe`, built with the DLL) imports what the stub needs, as the game does, and exits 0 only when `hr_core.dll` was loaded before its own code ran; a refused direct start must end it before it runs.

**The species cases** (`native/hr_core/tests_data/vectors/species.json`) are recorded cases of `species_slots` and `species_kin`: the checks, and the writes in order and the page's size at four image bases and page addresses (also 70 species, several kin ids per game species, one species alone and without the reindeer's colour place). Both replay them and fail on any difference.

**The walk cases** (`native/hr_core/tests_data/vectors/content_walk.json`) are folders with the result each must give (a mount, nothing or a refusal): `content_folder`'s tests and the launcher's `HrCoreTests` both run them, because the launcher decides from the same rules whether this PC has content (a join says so, [launcher.md](launcher.md#species-fixes)) and hr_core runs inside the 32-bit game. The file's `spellings` hold both sides to the same bytes for a folder path with no 8.3 name: the given code page's, only when they convert back to exactly the same path.

**The golden vectors** (`native/hr_core/tests_data/vectors/<id>.json`, one file per recorded fix, and `full.json`) pin the fixes that came from the C# fixes the launcher had before: 635 cases. A fix added later has its own unit tests instead. Each case is a synthetic image that satisfies the fix's checks, or the same image with one byte changed, no page, fewer writes allowed or writes that do not land; it holds the outcome and the reason, the writes in order and the allocations the C# fix made on it. 30 of the cases put the page above 2 GB. `full.json` holds whole starts on one image with every recorded fix's places, and a refused host patch. `native/hr_core/src/patches/vectors.rs` replays every case on `FakeGame` and fails on any difference. The cases were recorded from the C# fixes at commit `f0b29c4a`, the last with the C# code, where they could be replayed through `LogLockTests.FakeGame`. The recorder itself is not in the repository, so a change to a fix updates that fix's cases by hand, with tests of its own for the new behaviour, and such a case no longer replays against the C# fix. So `shot_weapon_name.json`, and the shot weapon name's writes and allocation in `full.json`, now hold the longer routine with the position check. `box_announce` and `item_position` have no cases here, and the image of `full.json` does not hold their places, so its starts leave them unapplied; each has tests of its own.
