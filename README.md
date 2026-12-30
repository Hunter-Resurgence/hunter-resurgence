# Hunter Resurgence: play theHunter Classic after the shutdown

**Hunter Resurgence is a free, open-source community server that lets you keep playing theHunter Classic, on all 12 reserves and with your old profile, after its official servers closed on November 11, 2026.**

**[Play now](#how-to-play)** · **[Discord](https://discord.gg/bRHPJ474Ce)** · **[Website](https://hunter-resurgence.com)** · **[Download](https://hunter-resurgence.com/download)** · **[Player guide](docs/guide.md)**

[![ci](https://github.com/hunter-resurgence/hunter-resurgence/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/hunter-resurgence/hunter-resurgence/actions/workflows/ci.yml) [![release](https://img.shields.io/github/v/release/hunter-resurgence/hunter-resurgence)](https://github.com/hunter-resurgence/hunter-resurgence/releases/latest) [![license](https://img.shields.io/github/license/hunter-resurgence/hunter-resurgence)](LICENSE)

Also searched as theHunter (2009), the Hunter Classic, theHunter private server.

## At a glance

- **Online since 2026-11-12, still early.** Hunt alone or with others today, [for free](#is-it-free).
- **What you need:** Windows 10 or 11 (64-bit), Steam, and the game in your Steam library, kept up to date. The game is no longer sold, so Steam only gives it to an account that already has it ([check yours](#do-i-need-to-own-the-game)).
- **Your old profile:** claim it by your old in-game name, or upload a backup zip ([how](#get-your-old-profile-back)).
- **Your game stays as it is:** the launcher never changes the game's files on disk, and it fixes some of the game's own bugs while it runs ([which](#game-bugs-the-launcher-fixes)).
- **Open source, so it can't shut down again:** the server, the launcher and the website are here under the [GNU AGPL-3.0](LICENSE). The server can call a closed [anti-cheat service](docs/server/anti-cheat.md) that is not part of this repository; with it off the server is complete, and anyone can run their own server from this code ([how](docs/server.md#run-it)). If this server ever stops, that is how it goes on, and every copy and fork must stay open source.

![The launcher](docs/img/launcher.png)

*Placeholder pictures and sample data: the repository holds no game pictures.*

## How to play

1. Download the installer from the website's [Download page](https://hunter-resurgence.com/download) and run it. It installs for your Windows user only, with no admin prompt. Windows may still say "Windows protected your PC" for a new version: choose **More info**, then **Run anyway** (the installer is code-signed; see [Is it safe?](#is-it-safe-does-it-change-my-game)).
2. The installer starts the launcher. There is nothing to set up: the launcher connects the game to the community server by itself. It needs Microsoft's WebView2 Runtime, which Windows 11 has; on a PC without it, it shows a message with the download.
3. The launcher offers to take over Steam's **Play** button: accept, and **Play** in Steam opens the launcher from then on. Until you do, **Play** opens the game's own launcher, which cannot connect; start ours from its Start menu shortcut or the website's **Hunt now**. The offer comes back at most once a day, until you accept or tick **Don't ask again**.
4. Sign in with Steam, pick a reserve, a start and the time of day, and press **Start Game**. The first time, choose **Allow** when Windows Firewall asks about the game. Keep the launcher open while you play: closing it closes the game, and it tells you what went wrong when a start fails.

Next time, press **Play** in Steam (or **Hunt now** on the website, or the Start menu shortcut); the launcher keeps you signed in for 30 days and updates itself.

**Something goes wrong?** The [player guide's Problems list](docs/guide.md#problems) covers the common cases. In the launcher, **Settings**, **Report a problem** builds a zip of the logs and sends it to the server at once; quote its reference on Discord (you can also save a copy) ([Help and support](#help-and-support)).

**To uninstall**: close Steam first, then Windows Settings, Apps, Installed apps, Hunter Resurgence, **Uninstall**. Answer **Yes** when it asks to close Steam, for administrator rights or to delete the certificate: that is how it puts Steam's **Play** button back and removes the old connection setup, if it was in place. It also asks whether to delete the launcher's own data (your choice).

## What you can do today

**Hunting**
- All 12 reserves: pick the start on a map and the time of day.
- Every species licensed for every player, for now.
- A free start kit (two weapons, ammunition, binoculars, an inventory loadout); ammunition is unlimited, and the free water bottle is refilled at every hunt start.
- Kills, harvest, score sheets, gold and XP; a tutorial for new players.
- Missions, daily missions and challenges. The server can't judge some mission objectives yet; those can't be finished until it can.
- Seasonal events while the operator runs them, such as Halloween 2026 on its 5 reserves, with its panel, one personal mission and a community campaign all hunters work on together (the operator gives the prizes after it ends). Turn events on or off in Settings or on the hunt start screen.

**Multiplayer (beta)**
- Host a game or join one from the launcher's list: 2 to 8 hunters, friends only or open, an optional password; show only games in your language; ban a hunter from your games.
- The hunters' games connect to each other; the server helps them through a home router. A strict router can still block it: the [guide](docs/guide.md#multiplayer-beta) says what to change.

**Your progress**
- Skills, statistics, achievements, ranks, milestones and personal bests; HunterScore.
- Leaderboards by season (score and range per species, Hall of Fame, personal bests) and the minigame boards.
- Competitions while the operator runs them: every harvest that fits the rules counts, with no sign-up.
- Lodges you can edit, taxidermy and trophies, the gallery, dogs and their level rewards.
- Game Management on the website and in the launcher: rename and lock your lodges, refill your bait sites. Placed items, pick-ups and stack transfers work in the game.
- Loadouts, saved and chosen at launch.

**Store and money**
- Buy with em$ and gm$, in the game and on the website, with a page per item that shows what you already own. Sell an unused item back for 40 % of what you paid.
- Sales, daily deals and bonus periods when the operator runs them: more gm$ per harvest (for example ×1.25 weeks or ×2 weekends), more gm$ and em$ for missions, more gm$ for daily missions.

**Your account and the community**
- One Steam sign-in for the launcher, the website and the game.
- Player profiles with hunt history and score sheets, in the game and on the website (for signed-in players); avatars and profile header pictures you choose.
- Friends and friend requests, messages (read only), wallet history.
- News on the website and in the launcher, the number of hunters and games online, and a warning on every page and in the game before a planned downtime, so you can finish your hunt.
- A Hunting statistics page: where hunting pays now per reserve and species, how it moved day by day and what each change did (no player is named).
- Get your old profile back, change your name (with a cooldown), or delete your data.
- Referral codes with rewards, and a one-time reward for linking your Discord account.
- The launcher and the website in 19 languages. Game settings set the game's language, units and display mode, and how the pages show dates and times.

## Not there yet

Planned, with no dates:

- Antler boards
- The full in-game map
- Offline / LAN play on your own PC

## Get your old profile back

Sign in on [the website](https://hunter-resurgence.com/restore) with the Steam account you play with, then:

- **No backup?** Look up your old in-game name. If your profile is found, claim it: it brings back your items, skills, achievements, trophies, lodges and statistics, but not your wallet. Missions you did here, and items and trophies you won here, stay. Old loadouts and missions only come from your own "My account" backup zip. Players with over 500 HunterScore are the most likely to be found. One claim per account. Very high scores (10,000 or more) are checked by the operator first.
- **Have a backup zip?** Upload it. The operator (the person who runs the server) checks it by hand; a backup made in "My account" mode also brings back your wallet.
- **Kills without their picture?** Send the trophy shot pictures the game saved on your PC from the same page; the launcher can find them for you.

Either way works even if you already hunted on the community server: hunts, kills and photos made here stay. Details: [the player guide](docs/guide.md#3-claim-your-old-profile-or-send-your-backup).

## Game bugs the launcher fixes

When you start the game from the launcher, the launcher fixes these bugs of the game in its memory, at every start; the files on disk stay untouched, so Steam's file check stays clean. The fixes need the current version of the game from Steam; the launcher does not start any other copy on the community server.

- **Crashes:** in hunts, most often with the inventory or the mission list open; when a dog carries a bird that has just been harvested; in multiplayer, when another player faints or dies on your screen, and when you leave a lodge you entered from a far door.
- **Multiplayer:** an animal the host kills also dies for you and can be harvested; a guest's dog retrieves a bird at the first command; joining another player's lodge works, and the players in a lodge see each other; another hunter's goose flag or duck or goose call no longer goes on sounding after they stopped.
- **Animals:** the Snow Goose's call can be identified as a clue, so missions that ask for it can be finished; rabbits no longer honk all the time, and a flying flock's honks cut each other off far less; snowshoe hares no longer get the albino or the Halloween coat at random (a hare taken for an event animal got silver-ammunition kills disqualified); the Halloween polar bear charges; a goat, wild sheep, ibex or wolf killed while it rests or lies down now dies instead of staying as it is; the HunterMate takes the track you look at, and more tracks show a red hint; tracks and blood trails near you no longer vanish for good where many animals fled, two tracks near each other no longer blink in turn, and far more prints are drawn.
- **Trophies:** each trophy keeps one rack (antlers, horns): a new kill looks the same in the hunt and on its wall and full-body mounts, and an older wall mount may change once, then stays. The Confirm kill outline of a shotgun kill colours every organ hit, and the Confirm kill page shows the score instead of waiting on "Calculating score".
- **Hints and keys:** in trophy shot mode, the trophy lodge and the profile photo mode, the help hint names your **Make sound** key instead of H. With the direct connection, keys can be rebound in the game's options page.
- **Freeze at the start:** the game starts from a drive with 4096-byte sectors too, where it froze on the loading page every time.
- **Slow internet:** with the direct connection, the game asks for compressed replies, so its first connection is much faster on a slow line.

More: [docs/launcher.md](docs/launcher.md#game-bug-fixes).

## Help and support

The community server is run by volunteers: there is no official support and no ticket system.

- **Questions and help:** the [Discord](https://discord.gg/bRHPJ474Ce)'s help channel.
- **Bugs and ideas:** the Discord's `#bug-reports` and `#ideas` forums, or a [GitHub issue](https://github.com/hunter-resurgence/hunter-resurgence/issues).
- **The game fails to start or closes:** in the launcher, **Settings**, **Report a problem**; it is sent at once, give the reference you get on Discord.

## Get involved

1. **[Join the Discord](https://discord.gg/bRHPJ474Ce)** and **play** on the community server.
2. **Give feedback**: what works, what breaks, what is missing.
3. **Share it**: tell other hunters, on Reddit, Steam forums, your group.
4. **Translations**: native speakers can check them (launcher and website: [how](docs/launcher.md#languages)) with an issue or a pull request.
5. **Code**: [CONTRIBUTING.md](CONTRIBUTING.md).

## FAQ

### Is theHunter Classic still playable?

Yes. The official servers closed on November 11, 2026, and the game needs a server even for a single-player hunt. Hunter Resurgence is that server: install the launcher and [play](#how-to-play).

### Is it free?

Yes, it's free to play. A donation to the operator (Ko-fi or crypto, offered once you have played some hours here) is optional and gives nothing in the game ([Donate](docs/website.md#donate)).

### Do I need to buy licenses?

No. Every species is licensed for every player for now. Licenses may come back later, bought with in-game money only.

### Do I need to own the game?

Yes, on Steam. The game is no longer sold, so only an account that already has it can download it: look for it in your [Steam licenses](https://store.steampowered.com/account/licenses/). If it is there, install it from your library (or with the launcher's **Install with Steam**). If it is not, Steam can no longer give it to you. This repository contains no game files or game data.

### Is it safe? Does it change my game?

The game's files are never changed. When the launcher starts the game, it changes the game's server name in memory, so the game connects directly to the community server, and it [fixes some of the game's bugs](#game-bugs-the-launcher-fixes) the same way; nothing on disk changes. Older launchers used Windows hosts file entries and a local certificate good only for the game's server names instead; this launcher removes them by itself, once, after a hunt that connected (Windows asks for your permission; Settings, **Remove the old connection setup**, does it later). Everything it writes on your PC: [docs/launcher.md](docs/launcher.md#what-it-promises).

The Setup, the small installer and the launcher's exes are code-signed, so Windows shows the publisher instead of "Unknown publisher". Windows SmartScreen can still warn about a new release until enough people have installed it, and an antivirus program may still flag a new file. The Download page gives out either the Setup of one release (`HunterResurgence-win-Setup.exe`, not always the latest) or a small installer (`HunterResurgence-Installer.exe`) that downloads the latest Setup from GitHub, checks our signature on it and starts it. The file's version is in its Properties, under Details. The notes of that version, on the [releases page](https://github.com/hunter-resurgence/hunter-resurgence/releases), list its SHA-256, to compare with your download, and its VirusTotal results. The source is here for anyone to read, and the releases are built from it on GitHub. A release can also run signed code that the server hands the launcher at the start of the game, and that code is not in this repository: [docs/hr-core.md](docs/hr-core.md#the-payload) says what the launcher checks before it runs it.

### Is my Steam account safe?

You sign in on Steam's own page: the launcher, the website and the server never see your Steam password. Your account holds your Steam id, your in-game name and your game data, and no e-mail address, real name, address or phone number. The server also keeps the backups you upload, the problem reports you send (for 30 days) and, if you link Discord, your Discord id; the [Your data](https://hunter-resurgence.com/your-data) page says what is kept and for how long. To delete your data: on the website, **Restore your backup**, **Delete my data**.

### Can I get my old profile back?

Often, yes: by your old in-game name or from a backup zip. See [Get your old profile back](#get-your-old-profile-back).

### Can I hunt with friends?

Yes. In the launcher, host a game (friends only or open, 2 to 8 hunters, optional password) or join one from the games list. The hunters' games connect to each other with the server's help, but some strict home routers can still block it. Friends, messages and profiles work too.

### What if this server shuts down too?

The server's code is open source: anyone can run their own server from it ([how](docs/server.md#run-it)). The anti-cheat service it can call is not part of it; the server is complete without it.

### Is this official?

No. It is an unofficial fan project, see the [disclaimer](#disclaimer-and-license).

## Backup tool (archived)

> [!WARNING]
> **The backup tool no longer works.** It saved a profile from the official servers, which closed on 2026-11-11. Backup zips it made before then can still be [restored](#get-your-old-profile-back).

It was a small Windows app that saved a player's profile (statistics, inventory, trophies, hunt history and more) as a zip on their PC. It is no longer published: new releases carry no zip, and a copy from an older release only works against the official servers, which are closed. Its source stays here. What it saved, and how to check a download: [docs/backup.md](docs/backup.md).

## For contributors

Build, test, the repository's rules and releases: [CONTRIBUTING.md](CONTRIBUTING.md). The project's words: [GLOSSARY.md](GLOSSARY.md). AI coding agents start at [AGENTS.md](AGENTS.md).

One document per part:

- [docs/architecture.md](docs/architecture.md): the programs, how they work together and where to start reading.
- [docs/guide.md](docs/guide.md): the player guide, from your old profile to playing on the community server.
- [docs/backup.md](docs/backup.md): the backup tool.
- [docs/launcher.md](docs/launcher.md): the launcher.
- [docs/website.md](docs/website.md): the website and the shared UI library.
- [docs/restore.md](docs/restore.md): what restoring a backup does, keeps and drops.
- [docs/server.md](docs/server.md): the server (local and community), an index of the topic pages in `docs/server/` (multiplayer: [docs/server/multiplayer.md](docs/server/multiplayer.md)).
- [docs/mission-cases.md](docs/mission-cases.md): the cases that test how the server reads mission objectives.
- [docs/deploy.md](docs/deploy.md): the community server and the website in containers, the punch-through server, and deploys.
- [docs/images.md](docs/images.md): the picture slots of the website and launcher (the repository holds no game pictures).
- [docs/adr/](docs/adr/): the decisions behind how the server and the website work, one short record each.
- [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md): the third-party fonts, icons, flags and libraries bundled in the website, launcher, backup tool and server, and their licences.

## Disclaimer and license

Unofficial fan project. Not affiliated with, endorsed by or connected to the developer or publisher of theHunter Classic. theHunter Classic is a trademark of its respective owner. This repository contains no game files or game data; you need your own copy of the game.

Copyright (C) 2026 Aurélien FAGIOLI ([yinyin99](https://github.com/yinyin99)) and the Hunter Resurgence project. Licensed under the [GNU AGPL-3.0](LICENSE): copies and modified versions keep this notice.

Additional term under section 7(b) of the AGPL-3.0: copies and modified versions of the website and the launcher must keep the attribution "Hunter Resurgence © yinyin99", linked to https://github.com/hunter-resurgence/hunter-resurgence, in the footer where this project shows it (or, if the footer is removed, as visibly in the program's legal notices).
