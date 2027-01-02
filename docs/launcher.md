# Launcher

For players who want to know what the launcher does on their PC, and for contributors and operators. For how to use it, see the [player guide](guide.md).

The launcher is a Windows program (C#, .NET 10, a Blazor window in Microsoft's WebView2) that signs you in, connects the game to the community server and starts it. Its screens follow the old launcher and website screen for screen; where the original had a defect or an unusable text, the screen does the sensible thing. Without a server address every screen shows mock data. Pictures are not part of the repository ([images.md](images.md)).

It needs the WebView2 Runtime. Windows 11 comes with it; on a PC without it the launcher shows a message with the download when it starts.

## What it promises

- **The game's own files are never changed.** The fixes and the server's name go into the memory of the running game.
- **It writes into the game folder only this:** two files for the [Performance renderer](#vulkan-renderer-dxvk) while it is on; the game's network logs, moved into a `logs` folder beside the game's exe (the newest 50 are kept, older ones deleted); when you ask, mod files it [moves out](#files-moved-out-of-the-game-folder) and back; and, when you choose **Delete** under **Older setup found**, stray game logs, which it removes.
- **Outside the game folder** it keeps its own files, changes the game's graphics settings, a Windows compatibility setting and the screen's gamma for the display mode, removes what an older launcher set up and, with your OK, changes Steam's launch option or runs the installers of components the game needs. [Files on the PC](#files-on-the-pc) lists it.
- **It closes only a game it started itself**, and a helper process left behind by a game that has quit. A copy started by Steam, by hand or by another launcher only makes the launcher refuse a start until you close it.
- **It reads pictures from your Windows Pictures folder** only when you press **Find them on this PC** on the restore page.

## Build and run

You need Windows, the .NET 10 SDK, and Rust through rustup with the Visual Studio C++ build tools. Run `rustup toolchain install` once in `native/`.

```sh
dotnet build hunter-resurgence.slnx -c Release
dotnet run --project src/Launcher -c Release
dotnet test tests/Resurgence.Tests -c Release
```

The build also makes `hr_core.dll` and `hr_dump.exe`, the launcher's native parts ([hr-core.md](hr-core.md)). The screens are in `src/Ui/` (shared with the [website](website.md)), the services and their mocks in `src/Services/`, and the Windows side in `src/Launcher/`.

### Icon

`src/Launcher/wwwroot/favicon.ico` is the program's and the window's icon. To make it again, take the paw group of `src/Web/wwwroot/favicon.svg` in the colour `#1f1a17`, move it by (8, 9) and scale it to 0.75 on a 64x64 tile of colour `#f2ebe3` with a corner radius of 12. Render it at 16, 20, 24, 32, 40, 48, 64, 128 and 256 px and pack the PNG pictures into the one `.ico` file.

### Development switches

- `--mock=<state>` shows one state of the mock services, for example `--mock=settings:first`. The comments of the mock services in `src/Services/Mocks/` list the states; the website takes the same ones as `?mock=`.
- `--route=<page>` opens that page first, for example `--route=/store`.

## settings.json

The launcher reads `settings.json` beside its exe. [settings.example.json](../src/Launcher/settings.example.json) lists the keys.

- Every value is a text in quotes, also the Steam app id. One number, `true` or `false` makes the whole file unreadable, and the launcher starts as if nothing were configured.
- A key that is left out, or still holds its `<placeholder>`, counts as not set.
- Paths are relative and may not contain `..`. `server_url` must be `https` (`http` only for this PC).
- `game_web_host` is the host name built into the game, never the community server's `web_host`. The release takes it from the repository secret `WEB_HOST`.

## Content packages

The operator can add content to the game (new animals, event items, menu texts) as packages the launcher downloads. The operator signs the list of packages; the launcher takes only what the list names and checks every file ([deploy.md](deploy.md#the-content-packages), [server.md](server.md#content-packages)). The files go into `%LOCALAPPDATA%\hunter-resurgence\content`, not into the game folder.

- Before a hunt the launcher downloads what is new. You can play without it, or play now and download later. When an update fails, the old content stays and the game starts.
- Where the operator publishes block lists, only the changed parts of a large file are downloaded.
- <a id="content-background"></a>While the launcher is open it looks for new content every 10 minutes and downloads it in the background, at no more than about 2 MB per second, after a random wait of up to an hour, and never while a game runs. On a connection Windows calls metered it downloads only at a hunt's start, where you can play without it.
- A folder named `content.kept-<8 letters or digits>` or `content.flocks.kept-<8 letters or digits>` beside the content folder is something another program put there while the launcher updated. The launcher never reads or deletes it; take what is yours out of it and delete it.

## What is real and what is mock

With `server_url` set, what the screens show comes from the community server: your profile, the store, missions, news, the games list, events and competitions. Parts the server has no source for are hidden. Without it, the screens show fixed mock data. The launcher's own update is real only for an installed launcher.

<a id="multiplayer"></a>**Multiplayer.** The launcher lists the open games, hosts and joins them; the players' games then connect to each other. The server's side: [server/multiplayer.md](server/multiplayer.md).

<a id="page-size"></a>**In-game page size** (Game settings, Display and graphics) makes the game's own pages 125 % or 150 % as big from the next start. The launcher passes the size as a switch of the game's browser, which the server's pages read ([server.md](server.md#page-size)).

## Starting the game

Press **Start Game** on the launch map or a tutorial, host or join a multiplayer game, or go to the [shooting range](#shooting-range). Before the start the launcher checks the [install](#the-install-check), the [content](#content-packages), mod files in the game folder, free memory and disk space, and the PC's clock.

- The game starts through Steam. When Steam does not answer, or with **Start without Steam**, it starts without it: that session has no Steam achievements, no Steam overlay and no play time counted in Steam.
- A running game cannot change its reserve. Quit it, then pick another one on the launch map.
- While the game runs the launcher minimizes itself (Game settings can turn this off). Closing the launcher asks first and closes the game.
- One launcher runs at a time: a second start brings the open window forward.

<a id="shooting-range"></a>**Shooting range.** While the server offers it ([server.md](server.md#range-session)), the dashboard has a **Go to the shooting range** button. It starts the game beside a shooting range with the store's weapons, sights and ammunition lent, to try them before you buy: step onto a shooting mat and take them in the inventory. Nothing of the visit counts or is used up. Close the game to leave. It does not start while a hunt or a hosted game of yours is still running.

**Display mode.** Borderless (the default) is a window over the whole monitor. Windowed and Borderless starts mark the game's exe as DPI-aware in Windows, so that Windows does not stretch the window.

<a id="gamma"></a>**Gamma.** Windows ignores the game's gamma slider in a window, so in Borderless and Windowed the launcher applies it to the game's display while the game is in front, and puts the display back as soon as you leave it. If the launcher is killed meanwhile, the screen can stay tinted: start the launcher again, restart Windows or calibrate the display again.

## Game bug fixes

At every start of the supported game exe the launcher fixes these faults in the game's memory ([hr-core.md](hr-core.md)). Another exe gets none of them, and a start on the community server refuses it. Some of these fixes are in the launcher's [closed part](hr-core.md#the-closed-part): a build without that file starts the game without them. A part that crashed or hung the game stays off for 24 hours, then it is tried once more; if it fails again, it stays off until the next launcher version.

- **Crashes** in hunts (most often with the inventory or the mission list open), with a dog carrying a bird, when another player faints or dies, with the last bird of a flock landing, with a shot from an empty ammunition slot, with tracks fading, many animals nearby, an arrow hit, a mission's animal gone, the trophy camera, a lodge entered from a far door, and when the screen or graphics driver changes in multiplayer.
- **A freeze at every start** on the loading page, when the game or the content folder is on a drive with 4096-byte sectors.
- **Multiplayer:** animals the host kills die for guests too; a guest's dog retrieves; players see and hear each other's animal calls; lodges can be joined and their players see each other; a short connection stall no longer leaves a player lost or removed; other hunters and ammunition from the lodge no longer break the others' games.
- **Animals and tracks:** the Snow Goose call counts as a clue; rabbits and flocks no longer honk without end; hares get the right coats; the Halloween polar bear charges; wolves feed on carcasses; a resting animal can die; tracks and blood trails stay, also on very wide screens, and those of the animals you hunt are the last to go in a long hunt (in a shared hunt the host's launcher decides; guests should update too); two tracks near each other no longer blink in turn (each player needs the new launcher); the HunterMate takes the track you look at, and more tracks show a red hint; geese and ducks glide down on every day of a hunt (each player needs the new launcher); reindeer herds walk on every day of a hunt (in a shared hunt the host's launcher decides); on Hirschfelden, Canada goose flocks come more often and start larger (late in a long hunt where many are shot there can be fewer).
- **Trophies and hits:** each trophy keeps one rack; the Confirm kill page shows the score, all organs hit and the body part.
- **Things and pictures:** the dog and a bird work in a blind; a tracking dog comes back when the tracking ends, unless you told it to stay (in a shared hunt the launcher of the dog's owner decides); cars placed far from a lodge have fuel; after a fast travel from a tent to another one or to the same one, the lodge inventory opens there and a heated tent warms you; picking up a stand keeps your hands working; a tree stand's outline goes away when you choose "Inventory" on a tent's wheel; slow aiming to the side while walking no longer stands still or jumps; the Cupid arrow and built-in sights aim right; screenshots are not black; the picture has the screen's shape; dead animals lie limp (up to 23 of a kind and size; 47 wild ducks, geese or ptarmigan), in a shared hunt if the host has the fix; an animal no longer sinks into the ground as it dies in a shared hunt (each player needs the new launcher); a hunt in an event's evening does not end at 19:00; on hot reserves the hunter takes twice as long to overheat.
- **Hints, keys and sound:** the help hint names your **Make sound** key; keys can be rebound; the sound follows the Windows default device, when a headset disappears and when you choose another default.
- **Slow lines:** the game asks for compressed replies.

Some limits:

- The fix for dead animals costs upload in multiplayer for each lying animal and each nearby player: about 2.2 kB/s for a duck, about 5 kB/s for the biggest animals. Harvest them.
- In Fullscreen, a 16:10 or 5:4 resolution on a 16:9 monitor comes out too wide: choose Borderless or a 16:9 resolution, or set black bars in the graphics driver.
- <a id="own-texts-patch"></a>A content package can bring its own menu and hint texts, which the game reads before its own.
- <a id="spawn-fuel-patch"></a>A car placed away from a lodge starts with the fuel a lodge would give it.

### skip_patches

A support tool for finding out whether a fix causes a problem. Close the game, add for example `"skip_patches": ["log lock"]` to `%APPDATA%\hunter-resurgence\launcher.json`, start again, and remove the line after the test. A name is the one `launcher.log` uses for the fix (`log lock`) or its id (`log_lock`); the log and the problem report show what was left out. The track fixes belong together: without `lost_track`, a track that `track_pictures` leaves out for a moment (more than 15 kinds of prints near you) is deleted for good.

- Every fix can be left out, crash fixes too. The patch that points the game at the community server cannot.
- Leaving out a species fix also leaves out the species fixes after it, the content folder and the content's own texts.
- Without any one of the fixes `lodge_join`, `lodge_flag` and `lodge_far`, other players' lodges are not shown.

## Direct connection

The launcher starts the game paused, writes the community server's public name (`play.<site>`, which the server announces) over the host name built into the game, in memory, and lets it run. Nothing is set up on the PC, and nothing on disk changes. The operator turns this on in the server's settings ([deploy.md](deploy.md#the-games-direct-host)).

A start happens only when the server announces the name, `game_web_host` is set and the game's exe is the supported one. Otherwise nothing starts and the launcher says why:

- The server is not ready for this launcher: the operator has not turned direct starts on.
- <a id="account-locked"></a>"This account is locked. Contact us on Discord.": the operator locked the account ([account locks](server.md#account-locks)).
- The game's copy is not supported: verify its files in Steam.
- The launcher could not connect this copy to the server: often a security program. The problem report says more.

### The minimum launcher

An operator can require a newest launcher with the server's `min_launcher` ([server.md](server.md#the-minimum-launcher)). An older one says "Your launcher is too old: download the new one." with a link to the website's Download page. Launchers up to 0.67.0 do not know this answer and show a general failure.

### When the game does not connect

After a start whose game never reached the server, the launcher reads the game's network log and says whether the server answers the launcher. When a network cuts large replies or the game's connection times out, or a hunt ends because the network stopped, it advises a full-tunnel VPN or Cloudflare WARP.

### What the game still contacts

The game talks to the community server (through Cloudflare) and, for multiplayer, to the server's punch-through host and the other players. The game's crash reports, which hold your player id, go to the community server instead of the original third-party service and are kept for 30 days, longer while the account is banned or held ([server.md](server.md#crash-reports)). When that cannot be set up, the crash reporter stays off. What else remains:

- The game's built-in browser (Chromium) still contacts Google hosts (`www.google.com`, `safebrowsing.googleapis.com`, `update.googleapis.com`, `clients2.google.com`, `content-autofill.googleapis.com`, `android.clients.google.com`, `accounts.google.com`, `mtalk.google.com` on port 5228, and `dns.google` when the PC's DNS is Google's). The launcher asks it not to run background services; that they stop has not been shown ([#1132](https://github.com/hunter-resurgence/hunter-resurgence/issues/1132)).
- The pages link the original publisher's forum, support, news and sign-up sites; they are contacted only when you click.
- Some challenge pictures load from the original photo host.
- Windows contacts Microsoft's error reporting after a known crash of the game's browser helper at start and exit.

## Vulkan renderer (DXVK)

The **Performance renderer (beta)** box in Game settings runs the game on Vulkan with [DXVK](https://github.com/doitsujin/dxvk). It is off by default. The game is a 32-bit program, and its own renderer keeps a copy of every texture in its small memory; with DXVK it runs out of memory less often and draws more frames, at the cost of more video memory.

- While on, the launcher puts `d3d9.dll` (the official DXVK release, checked by its hash) and `dxvk.conf` beside the game's exe, and removes them when it is off. A `d3d9.dll` of yours is never replaced: the game then starts as usual. A `dxvk.conf` of yours stays and is used.
- It needs a graphics card and a 32-bit driver with Vulkan 1.4. It is beta and was tried mainly on NVIDIA cards.
- A game that closes while starting with it turns it off for this PC, and the launcher says so.
- It stops at 4x anti-aliasing: a stored 8x becomes 4x at the next start and is not put back when you turn the renderer off. Choose it again in Game settings.
- DXVK's log and shader cache are in the launcher's data folder.
- For OBS Game Capture, use Borderless or Windowed: in exclusive Fullscreen it can record a very small picture.

### A lost graphics card

With the renderer on, the graphics card can stop answering, and the game then freezes for good. The launcher closes the game only when both are true: DXVK's log of this start says the card is lost, and the game's window has not responded for 30 seconds. A slow or loading game stays open. Under Wine the launcher never closes it. The launcher then says why it closed the game, with a tip to use Borderless when the game ran in full screen. A player who ends the frozen game himself gets no message then. In both cases, before the next start it asks once whether to turn the Performance renderer off; nothing changes unless you say so.

## Removing the old connection setup

Older launchers reached the server through lines in the Windows hosts file, a local certificate authority and its certificate. The launcher removes them by itself, once, after a hunt that connected and ran over five minutes; Windows asks for your permission. While any part is left, Settings has **Remove the old connection setup**. The hosts lines are between `# >>> hunter-resurgence play` and `# <<< hunter-resurgence play` if you want to remove them by hand.

## When the launcher's page fails

The window is a web page. When one of its browser processes fails, the launcher builds the page again, at most twice in a row. A page left black after that is built once more when you minimize the launcher and show it again. From a black window you can still send a report: Alt+Space (or a click on the title bar's icon), **Report a problem**.

If the page cannot start or has not loaded after 20 seconds, a plain Windows message offers a restart without hardware acceleration. The choice is kept: to undo it, close the launcher, set `disable_gpu` to `false` in `launcher.json` (or delete the line) and start again.

A crash of `resurgence-launcher.exe` inside Windows' `CoreMessaging.dll`, usually with the message that the page did not load, has been seen with an old graphics driver that cannot draw: update the driver.

## Seasonal events

Settings, **Seasonal events**: "Play seasonal events" is on by default; off, you play without the event from the next start of the game. Below it each add-on animal the server offers has its own switch. While an event runs, the launcher shows its pictures, its name and reserves on the launch map and the tutorials page, and an event window with its missions, competitions and presents. What an event holds is the operator's ([server.md](server.md#seasonal-events)).

## Competitions

The competition pages are the website's ([website.md](website.md)) and show the running, upcoming and ended competitions with your place. What counts is in [server.md](server.md#competitions).

## Server not reachable

The launcher keeps your last sign-in, says that it is retrying, offers **Try again** and tries again every 10 seconds. If it lasts, look on the community's Discord.

## Start again

When the optional piece the server hands a start did not run ([hr-core.md](hr-core.md#the-payload)), the launcher asks before the game goes on, in its window, with **Start again** and **Play anyway** (Escape is Play anyway). Start again ends the waiting game and starts the same hunt, tutorial, range visit or multiplayer game with the same choices. Without an answer the game goes on after 60 seconds; while the problem report opened from the question is on screen the 60 seconds stand still, and after 100 seconds the game goes on in any case, with the report form kept. A minimized launcher comes back, and one behind other windows flashes in the taskbar; neither takes the focus. Closing the launcher instead ends the waiting game and its hunt. While a start is under way no other one begins.

From the second start in a row without the piece the message also says what usually helps and offers a problem report. With the PC's clock more than 5 minutes off it says that first. The server switches the message off with `start_part_message: false` in its answer to a start.

When the piece cannot be downloaded the start is refused with its own text. A launcher whose check of the server at its start got no answer measures the PC's clock by the answer to the start instead.

## Tried again

Windows' app control can hold back a file of the game for a while (exit code 3236495362) and allow it a little later. When that ends a start, while the launcher is still preparing the game or in the seconds right after, the launcher tries again by itself: up to 5 tries in all, with pauses of 3, 6, 12 and 20 seconds, and none started later than a minute after the first block. The panel says "Windows is still checking the game. The launcher tries again." and has **Cancel**, which works in the pauses. Each try is a start of its own, and the hunt of a blocked one is ended. Only this code is tried again; any other failure shows at once. After the last try the message says what to do.

## Report a problem

Settings, **Report a problem** builds one zip and sends it to the community server at once, so opening it is the choice to send. You get a reference to quote, and can save a copy. After a failed start (no window, a quit within a minute, a refused start) or a game that ended with an error code, also in the middle of a hunt, the launcher offers a report; or it sends it by itself, if you agreed when asked once after your first sign-in. You can send at most ten by hand and ten automatic ones a day.

**What the zip holds** (at most 5 MB):

- the launcher's log and records of recent starts;
- facts about the PC: Windows, graphics card and driver, antivirus and overlay programs, copies of the game that run, the install check's results, the renderer, the sector size of the game's and the content folder's drive, the clock's difference, the DLLs in the game folder that are not the game's, moved mod files and the launcher's settings;
- Windows' crash and hang events of the game, the launcher and WebView2 from the last 7 days;
- the game's debug, console and browser logs, its last crash note, up to five newest network logs (the last 2 MB of each), DXVK's logs, and the game's graphics and options files;
- **the newest crash dump Windows kept of your last run of the game**, when there is one. It is a copy of the game's memory, is **not cleaned**, and may hold your sign-in;
- [the hang record's dump](#the-hang-record), if the game froze.

The sign-in token file, the Steam sign-in, the hosts file and the launcher's session are never read.

**How it is cleaned:** in every text file, a line that looks like it holds a credential (a token, cookie, password, secret or a long key) is replaced as a whole, and your Windows user name is replaced by `<user>`. Everything else stays as written, so a log can still hold your hunter name, computer names, paths or addresses. The crash dump is not cleaned.

**How long it is kept:** on the server 30 days, longer while the account is banned or held, and it is deleted with the account. Only the operator reads it; he is told of each new report with your account and name. On your PC the zips stay in `%TEMP%\hunter-resurgence` until a later report removes old ones, and a copy you saved stays where you put it.

### The hang record

When the game's window has not responded for 30 seconds, the launcher (on Windows, not under Wine) writes once per start a few lines in `launcher.log` and a small memory dump of the game. The record ends nothing. The launcher ends a hung game in one case only, a [lost graphics card](#a-lost-graphics-card). On a PC with little memory left to commit (less than 2.5 times the game's private memory plus 1 GB) it writes the lines but no dump. The dump holds the threads' stacks and the list of loaded program files, with words that are not return addresses zeroed: no other memory of the game, command line, environment, thread names or time zone. A rare four-byte piece that looks like a return address could remain, such as two Chinese characters. When Windows refused the game a file, the lines also hold the game's own note about it: the error number, the file's name without its folder, and the place in it.

The dump stays in `%APPDATA%\hunter-resurgence` until the launcher next starts the game, so a player who stops playing keeps it. A report you send by hand includes it (from the window menu it asks first); an automatic one only when you agreed to automatic reports and did not choose to send them without it; a report of a refused start never.

To read one: a hung thread in a busy loop keeps using processor time after the window stopped responding, a waiting one (lock, network, driver) does not. The saved frame pointers are zero, so without symbols read the return addresses from stack memory.

### The game's own exit codes

The launcher and the report name these codes when the game ends.

| Code | Meaning |
|---|---|
| 0 | the game closed by itself (the launcher mentions a clock that is more than 5 minutes off) |
| 1 | the game was ended, for example in Task Manager |
| 3489660927 | Windows ended a window that did not respond |
| 16001 | the server did not accept the session |
| 16002 | the game could not connect |
| 16004 | it was not started by the launcher, or the server's name was not in place |
| 16007 | another copy of the game runs |
| 16008 | the graphics settings file has the wrong version |
| 16009, 16011 | the graphics device could not be used: update the driver, check the main display |
| 16010 | it needs Steam |
| 3236495362 | Windows' app control blocked it |
| 3221225506 | Windows refused the game a file |
| 3221225781, 3221225595, 3221225775 | a DLL is missing, of the wrong kind or broken: install the game's components |
| 3221225785 | a DLL lacks a function, often a replaced file: verify the game's files |
| 3221226505 | within a minute, with mod files in the folder: the mods ([move them](#files-moved-out-of-the-game-folder)) |

A game started without Steam that shows no window within 60 seconds is ended. Any other code is a crash.

### The launcher's log

`launcher.log` in `%APPDATA%\hunter-resurgence` (times in UTC; at 1 MB it becomes `launcher.1.log`) says what the launcher did at each start. It is cleaned like the report's files. It is a good first thing to read; the game logs "file on disk but not in archive" and "invalid handle" on every PC, so neither means a fault.

## The install check

Under the menu on the Hunt now pages one line says whether the game is ready, with a button that fixes what it can. It checks the game's version against the one the server supports, its files and exe, the folder's path, Steam, Windows, free disk space, the screen mode, a running copy, DLLs that are not the game's, the runtime the game needs and the content packages. It also warns when the game's exe has "Run this program as an administrator" or a Windows compatibility mode switched on, which can stop a start, and says how to untick them; the launcher only reads that setting. It changes nothing in the game folder; its fixes write the graphics settings file or, when you ask, run the installers of the components the game needs.

When Windows has blocked a file of the game in the last 7 days, the line warns about it. The warning goes away once a run from the launcher that showed the game's window has ended after the newest block. A block by Smart App Control (Windows 11) has its own text, to install Windows updates, restart the PC and try again first: it has no list of exceptions. A block by Defender or another app control rule says to allow the file in Windows Security.

A start also is refused when less than 512 MB of memory is free (the game would close at once), and warns below 1 GB of free space on the system drive or when the PC's clock is more than 5 minutes off.

The line also says when a part of the launcher is missing or blocked, or is left out because it crashed or hung a game. You can still play, but some fixes are missing; allow the launcher's folder in your antivirus, or install the launcher again. The launcher first tries to put the part back from the version it has installed; once it has written the file, or was refused the writing, it does so again the next day at the earliest.

## Install with Steam

When the game is not found, the launcher says which case it is and looks again by itself every few seconds (**Check again** looks at once):

- **Steam is still downloading the game:** a button shows Steam's downloads. It shows no progress, as Steam's files don't keep it current.
- **Your Steam account has the game:** **Install with Steam** opens Steam's install dialog.
- **You need the game in your Steam account:** if you don't have it there yet, Steam can no longer give it to you. Said only when this PC's Steam files and the server's check both say so. The files are about the account signed in to Steam now, the server's answer about the account you use in the launcher.
- **The launcher can't tell:** the files say no and the server says you have it, or they can't tell (Steam closed or nobody signed in, a file that can't be read) and the server does not say you have it.

To tell, the launcher reads Steam's install records, and the licence list and package list of the account signed in to Steam. It only reads them, and nothing from them leaves your PC.

## Sign-in

**Sign in with Steam** opens your browser; the answer comes back to the launcher over this PC only. The session is stored in `session.dat`, protected by Windows for your user, and Sign out deletes it. The server ends a session 30 days after its last use.

## Signed-in devices

Settings, **Signed-in devices** lists the account's sessions with **Sign out** for each and **Sign out everywhere**, which also signs out this launcher and the game.

## Device key

The launcher ties its session to a key of your PC, so that a copied session file is noticed on the server ([sign-in](server/sign-in.md#device-key)). The key is made once per Windows user, cannot be exported, and lies in the PC's TPM when there is one, else in Windows' software key store. Signing out keeps it; uninstalling deletes it only if you also delete the launcher's data. Without a usable key the launcher works without it.

## Settings: folders and caches

- **Game Folder**, **Logfiles** and **Screenshots** open those folders.
- **Clear launcher cache** drops the launcher's browser cache; you stay signed in.
- **Clear game cache** deletes the browser caches of the game under `%APPDATA%`, never its settings; close the game first.

## Files moved out of the game folder

Mods and graphics tools put DLL and `.asi` files beside the game, which can stop it or break its pages. Before a start, and after such a crash, the launcher offers **Move them**: they are copied to `%APPDATA%\hunter-resurgence\moved-files\`, the copies checked, then the originals deleted; nothing is overwritten. A changed DLL of the game itself is never moved: verify the game's files in Steam. **Put them back** (Settings, **Put back moved files**) restores the newest set.

Before uninstalling with "delete the data", put them back first: they are in that folder.

## Files on the PC

| Where | What |
|---|---|
| Launcher data, `%APPDATA%\hunter-resurgence` | settings and choices (`launcher.json`), the session, `launcher.log`, recent starts, DXVK's log and cache, moved mod files, a hang dump |
| Downloaded content, `%LOCALAPPDATA%\hunter-resurgence` | the content packages |
| The installed launcher, `%LocalAppData%\HunterResurgence` | the program and its updates |
| The launcher's browser data, `%LOCALAPPDATA%\resurgence-launcher.WebView2` | cache and cookies of the window |
| `%TEMP%\hunter-resurgence` and Downloads | problem report zips |
| Windows | the Visual C++ and DirectX components the game needs, only when you ask for them; an uninstall leaves them |
| Windows key store | the [device key](#device-key) |
| Registry | the `hunter-resurgence://` link; a high DPI mark on the game's exe |
| Steam's `localconfig.vdf` | the game's launch option, with your OK; a `.launcher-backup` of the file as it was |
| The game's graphics settings | changed by Game settings and at a start for the display mode; a `.resurgence-backup` of the file as it was, or `.old` for one of an unknown format |
| The game folder | `d3d9.dll` and `dxvk.conf` (Performance renderer), network logs moved into `logs` |

**What an uninstall removes:** the installed launcher, the link, its Steam launch option (it asks to close Steam; if you say no, the option stays), the renderer's two files, and the old connection setup (Windows asks for administrator rights; if refused, the hosts lines stay). It asks whether to delete the launcher data and, only then, the device key.

**What stays:** the launcher data if you keep it, downloaded content, the launcher's browser data, report zips and saved copies, the graphics settings and their backups, Steam's backup file, the game's logs, and the DPI mark (clear it in the exe's Properties, Compatibility, "Override high DPI scaling behaviour").

## Start it from Steam

The official servers are closed, and the game's own launcher, which Steam opens on **Play**, cannot reach a server by itself. With your OK the launcher sets this one game's launch option so that **Play** opens it instead, and changes nothing else. Steam must be closed for that; the launcher asks, never kills Steam, and starts it again. The offer comes back at most once a day until you accept or tick **Don't ask again**; **Copy the line instead** gives you the line to set by hand. Uninstalling puts the old option back.

The first time the game starts, Windows Firewall asks about it: choose **Allow**, or it cannot hunt.

## The staging profile

A tester can run a second, **staging** launcher beside the real one, against the operator's [staging server](deploy.md#staging). It keeps its own data, content, device key and browser folders (with a `-staging` ending), so both can be open at once. It writes no graphics file.

To build one, write a `settings.json` with the keys of the release's "Write settings.json" step, `server_url` of the staging server, `"profile": "staging"` and no `graphics_file`, then run `src\Launcher\publish.cmd <that settings.json> <the real version>` and start `resurgence-launcher.exe` from the publish folder it prints. Never install it: an unpacked copy leaves the real link, updates and Steam option alone.

## Install, update and the link

### Install and uninstall

The installer from the website's [Download page](https://hunter-resurgence.com/download) installs for your Windows user only, with no administrator prompt, and registers the link `hunter-resurgence://open`. Releases are code-signed, but Windows may still warn about a new version.

On the first start, the launcher looks in fixed places for what an older setup left (old launcher copies and folders, stray game logs) and lists it under **Older setup found**; nothing is deleted before you choose **Delete**. Uninstall in Windows' Installed apps ([what it removes](#files-on-the-pc)).

The installed launcher checks this repository's releases at start, downloads a newer one in the background and applies it when you press OK or at the launcher's next start, never during a game. A copy that the Setup did not install never updates itself. The release pipeline and the signing are in [deploy.md](deploy.md#code-signing).

## Languages

The screens exist in 19 languages, listed in `src/Ui/Languages.cs`. The launcher takes your saved choice, else the Windows display language, else English. Choosing one also sets the game's language when the game has it.

The texts are .NET resource files in `src/Ui/`: `Strings.resx` (English) and one `Strings.<code>.resx` each. The French texts are the old screens' own French; only a few new ones are ours. To translate:

- A text is a whole sentence. `{0}` and `{1}` stand for a link, a bold part or a value and may move. A text holds no markup, except the lodge descriptions, which have `<br/>` and `<b>` in every language.
- Animal names, collectables, lodge descriptions and a few labels (the `Term.` keys) are taken over from the game's vocabulary, not translated freely.
- Some counts have plural forms (keys ending in One, Two, Few, Many, Other): fill each one your language uses.

To add a language: add its `Strings.<code>.resx`, list it in `src/Ui/Languages.cs`, add its flag to `src/Ui/wwwroot/flags/`, and add it to the server's own lists and texts (`server/Server/Multiplayer.cs`, `Auth.cs`, `inbox-texts.json`, `Maintenance.cs`). A test counts the 19 languages (`tests/Resurgence.Tests/WebTests/LanguagesTests.cs`).
