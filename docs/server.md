# Server

`server/Server` is the game server: the local server a player runs on their own PC, and the code of the community server. It answers the hunt itself from one SQLite database per server ([ADR 0001](adr/0001-sqlite-for-profiles.md)) and serves the rest from the operator's game files, data files and mirror of saved pages.

For contributors and server operators. Tests: `server/Server.Tests` ([Tests](#tests)). The current game build: [current-build.md](server/current-build.md#the-current-build). The VPS: [deploy.md](deploy.md).

- **Running it:** [Run it](#run-it), [changing a setting](#settings-reload), [admin commands](#admin-commands-lock), [staging](#staging), [planned downtime](#planned-downtime), [behind a reverse proxy](#behind-a-reverse-proxy), [admin API](#admin-api), [error tracking](#error-tracking), [Discord alerts](#discord-alerts), [tests](#tests).
- **How it is built:** [requests](#how-a-request-is-answered), [direct host](#the-game-without-the-player-kit), [data files](#data-files), [starting data](#starting-data), [facts file](#the-facts-file), [add-on animals](#add-on-animals), [content packages](#content-packages), [closed part](#closed-part).
- **Accounts and privacy:** [accounts](#accounts), [sign-in](#sign-in-and-tokens), [public reads](#public-reads), [who sees whom](#who-sees-whom), [renames](#a-players-own-rename), [network logs](#network-logs), [backup zips](#upload-a-backup-zip), [archive claims](#archive-claims).
- **Hunting:** [scoring](#scoring-and-paying-a-harvest), [harvest checks](#harvest-checks), [multiplayer](#multiplayer), [hunterscore](#the-hunterscore), [leaderboards](#leaderboards-and-seasons), [statistics](#the-statistics), [achievements](#achievements).
- **Things to do:** [seasonal events](#seasonal-events), [competitions](#competitions), [missions](#missions), [daily missions](#daily-missions), [challenges](#challenges), [mission and item texts](#mission-texts).
- **Social and pictures:** [friends](#friends), [messages](#messages), [gallery](#gallery), [local trophy shots](#local-trophy-shots), [avatars](#avatars), [news](#news).
- **Money and items:** [store](#the-store-catalogue), [sales](#store-sales), [price refunds](#price-refunds), [bonuses](#harvest-gm-bonus), [selling back](#selling-back), [referrals](#referrals), [daily links](#daily-links), [donations](#donate), [Discord roles](#discord-linked-roles), [bug bounty](#bug-bounty).
- **Moderation:** [problem reports](#problem-reports), [crash reports](#crash-reports), [IP bans](#ip-bans), [PC bans](#pc-bans), [operator holds](#operator-holds), [account locks](#account-locks), [anti-cheat service](#anti-cheat-service).

## Run it

```
dotnet run --project server/Server -c Release -- [--settings <file>] serve | admin ... | import backup|pictures ... | review ... | claim ... | coverage [--rules] | backup <folder> [keep] [--offsite] | check-hosts [--allow <name or source>]... | check-facts | check-in <monitor> ok|error
```

`serve` is the default. The settings file is `--settings <file>`, else the environment variable `SERVER_SETTINGS`, else `settings.json` in the current folder. Never commit it. Start from [settings.example.json](../server/Server/settings.example.json); relative paths are relative to the settings file. Every other key is in [Settings.cs](../server/Server/Settings.cs), with its meaning or the name of the file that has it.

To start, a server needs only its game files (`install_dir`) and these settings. It needs no [data file](#data-files).

| Key | What to set |
|---|---|
| `web_host` | Required. The name players open the website by: the Steam return address is built from the browser's `Host` |
| `game_web_host` | Required. The game's own web host, not a domain of yours: with the [player kit](#the-game-without-the-player-kit), the player's hosts file points it at their PC and the request carries the name in the `host_header` header |
| `install_dir` | Required. A folder in the install's layout, read only |
| `listeners` | Required, at least one `{address, port}`. Certificate files that are named must exist |
| `offline_mode` | **`false` on a community server.** The default `true` is a player's own PC: a request without a valid token is the local account's |
| `crash_host` | Recommended. Without it the game's crash reports go to a placeholder name and none is kept |

The other `*_host` keys are optional; one left out is a placeholder no client asks for. Set `map_host` and `static_host` too if you have a mirror: they also name its folders of map tiles and of organ, lodge and award pictures. `nat_host` is the name players reach the punch-through server by (UDP 10000), default `web_host`. If `web_host` is proxied by Cloudflare, set `nat_host` to a DNS-only name that points at the machine: the proxy does not carry UDP, and without this multiplayer joins fail with nothing on the server saying why.

**Game files.** `install_dir` need not be the whole game: the server reads `game/archives/*.tab` with their `*.arc` and two JSON files in `game/`, never models, textures or sounds (about 97 % of the archives' bytes). An archive pair holding only the entries it reads works too.

**Keep these yourself.** `backup` copies only `state.db`, not:

- `state.db.jwtkey`: it is part of every stored photo's file name and seals the stored Discord tokens. Without it the photos' addresses are lost and the tokens cannot be read, and a server whose anti-cheat service is or was on may refuse to start ([deploy](deploy.md#anti-cheat-service)).
- `named_animals.json` (with `spawn_named_animals`, [named animals](#named-animals)): population ids given out again could make a stored harvest count for another animal.
- `evidence/`: what is kept when a held or banned account is deleted.
- `photos/`, the players' pictures;
- the archive of public profiles (`archive_db`, [archive claims](#archive-claims)): keep the copy that counts elsewhere.

### Settings a community server should decide

- **Session guard** ([sign-in](server/sign-in.md#session-guard)): its rules default to `revoke`, which ends the session. Each is stricter than a plain read, so on a new live server set them to `alert` by hand for a week first.
- **`avatar_uploads`**: where players' uploaded avatars are fetched from. The default comes from the game's avatar list and is often the dead website host. The host you set must also be in `picture_link_hosts`, else nothing is fetched.
- **`content_sign_in`** ([content packages](#content-packages)): switch it on only when nearly all players have a launcher that sends the session with content requests. Releases before that send none and get no content.
- **`review_webhook`**: where alerts go, a refused settings file included.
- **`range_session`** ([range session](#range-session)): leave it off until the launcher you give your players offers it.
- **`start_part_message`** (default on): set it to `false` and the launcher shows no message when an optional part of the game's start did not run. Read while the server runs.
- **`sentry_dsn`** ([error tracking](#error-tracking)): sentry.io or any service that takes Sentry's events, such as GlitchTip.
- **Picture storage** (`photo_store`) and **backup storage** (`backup_store`): optional private R2 buckets, one each. Each block takes `endpoint`, `bucket`, `access_key_id` and `secret_access_key`. A bucket made in Cloudflare's EU jurisdiction needs that jurisdiction's endpoint, `https://<account>.eu.r2.cloudflarestorage.com`. The secrets belong in `settings.json` and nowhere else. Switching: [pictures](deploy.md#picture-storage-r2), [backups](deploy.md#backups-in-r2).

<a id="settings-reload"></a>
**Changing a setting.** The server looks at `settings.json` every 5 seconds and checks a changed file as a start does.

- **A good file** is in force within 5 seconds. A hunt in progress keeps the event it started with (until a server restart).
- **A wrong file** changes nothing: the log says `settings: not applied, every setting in force stays: <key>: <why>`, and the same goes to `review_webhook`. **Fix it at once:** the refused file stays on disk, so it stops the next start, the next deploy and also the rollback of that deploy.
- After each edit, wait for its log line (`<key>: ...` or `settings: not applied, ...`). A few keys log none (`client_pages`).
- An item, species, reserve, coat or weapon the catalogue lacks, in `stats_markers`, `referral`, `bug_bounty`, `daily_links` or `competitions`, is refused for that block alone: `<key>: not applied, ...`. At a start, an unknown one in `competitions` stops the server.
- Some keys need a restart and log `<key>: changed, needs a restart`. The list, with the reasons, is in [the settings watcher's source](../server/Server/GmBonusWatch.cs). `attestation_keep_days` needs one too and logs nothing.

<a id="admin-commands-lock"></a>
**Admin commands.** `admin --help` prints every command and opens no database. A command never holds the database's write lock for long, and most repairs write nothing without `--apply`. Three write at once: `gallery-details`, `card-copies`, and `avatars` without `--from-game` (its dry run is `--dry-run`). Read a command's help before you run it. [deploy.md](deploy.md#admin-commands-on-the-vps) lists the dry runs that are safe in the live container, the `--apply` runs that need the server stopped, and when to run `admin migrate` for a database that is behind. Take a `backup` before any `--apply`.

One-off repairs (most take `--account <user id or handle>`):

- <a id="hunt-without-a-heartbeat"></a>`admin empty-hunts [--apply --undo <new file>]`: closed hunts that never had a heartbeat (the game quit or lost the connection while loading) count 0 seconds of hunting time. `--restore <undo file>` takes it back; keep the undo file. Server stopped for `--apply`.
- <a id="backfill-bundle-shares"></a>`admin backfill-bundle-shares [--apply]`: lets items from old bundle purchases be [sold back](#selling-back). What it cannot prove stays unsellable. Follow the [runbook](deploy.md#backfill-bundle-shares-runbook).
- <a id="restore-stats"></a>`admin restore-stats [--apply]`: gives statistics to archive claims made before a restore read them. Server stopped for `--apply`.
- <a id="restore-skills"></a>`admin restore-skills [--apply]`: estimates tracking and spotting for archive claims that stored a new player's skills. A skill is never lowered. Run `restore-stats` first; server stopped for `--apply`.
- `admin restore-repair [--apply --undo <new file>]`: gives back items that a restore lost ([restore](server/restore.md#what-a-restore-keeps)). Server stopped for `--apply`.
- `admin empty-ammo`, `used-up-stacks`, `ammo-fit`: clear empty ammunition boxes and used-up consumables, and move ammunition that does not fit its weapon to the lodge. Server stopped for `--apply`; `empty-ammo --apply` also needs `--undo <new file>`.
- `admin mark-restored --account <who> --from <guid> --to <guid> [--apply]`: items an operator copied into an account by hand can then be sold back.
- `admin backfill-lodges [--apply]` and `admin renumber-lodge [--apply]` ([lodge ids](server/lodges.md#lodge-ids); renumber with the server stopped and nobody in a lodge).

<a id="picture-admin-commands"></a>
**Picture commands.** `admin photos-check` tries the `photo_store` keys. `admin photos-move [--apply] [--verify] [--delete-local] [--pull]` copies the local pictures to the bucket ([runbook](deploy.md#picture-storage-r2)). Switch first and copy after: a copy made before the switch goes stale. `--delete-local` deletes only local files that the bucket holds, the same or newer. To go back to local pictures, `--pull` fetches what the disk lacks but never writes over a local file, so a picture changed since the switch returns to its old version.

<a id="backup-admin-commands"></a>
**Backup commands.** `backup <folder> [keep]` copies `state.db` while the server runs (seven copies kept by default); `--offsite` also uploads it to `backup_store`, which then decides how many stay local. With that block, `admin backups-check`, `backups-list` and `backups-pull <yyyymmdd>` test the bucket, list it and download a copy, never over an existing file. Runbook: [deploy.md](deploy.md#backups-in-r2); a lost machine: [disaster recovery](deploy.md#disaster-recovery-on-a-new-vps-from-r2).

### Staging

A staging server runs a copy of the live data beside production ([setup, reset and wipe](deploy.md#staging)) and must never act on the real world or hold a production secret. With `SERVER_STAGING=1` the settings file must say `"staging": true`, so a copied production file is refused; a staging file needs `offline_mode: false` and may hold no production keys ([Staging.cs](../server/Server/Staging.cs)). `serve` then also needs `<data_dir>/expires-at` (one line, UTC, like `2026-12-21T05:00:00Z`) to be in the future, checked only at the start.

<a id="start-log"></a>

### The start log

`serve` logs `start: <step>: <ms> ms` for each step. A step that fails prints no line: it is the one after the last `start:` line. A long `server lock` or `database: opened, write lock taken` means it waited for another process.

The deletion of what is past its keep time and, on a community server, the lodge backfill run after the ports open, each with a line `start: after listening: <step>: <ms> ms`.

## How a request is answered

What is about a player is answered from the database, everything else from the install's archives, the data files or the mirror. A request nothing answers is a miss: the client never caches it, and the miss log keeps its keys only. The console log never names an address.

<a id="page-size"></a>**The size of the in-game page.** The launcher's [page size setting](launcher.md#page-size) reaches the server as the browser's default fixed-width font size; this private signal is on purpose, as the page's request says nothing about the player. The page then scales itself to 125 % or 150 %. Known limit: the size is worked out once per page load, so a window resized later keeps it until the next load. It is capped so the page is never narrower than 1024 or lower than 710 layout pixels: 150 % is full at 1920x1080, about 108 % at 1366x768, and 100 % at a width of 1024 or a height of 710 and below.

<a id="mirror-pictures"></a>**Pictures of the mirror.** The original site's dropped pictures were saved as HTML pages the game cannot read, so a mirror file named like a picture is served only if it is one. The start logs `mirror: WARNING` for:

- files that are no picture or unreadable: replace each with the real picture, or delete it;
- pictures of another type than the name says (still served): put a picture of the name's type there. Do not rename the file, its name is the address it answers;
- unreadable folders: their files are hidden from the check and from players.

A replaced file counts at once.

## Per-player endpoints

Apart from pages, files and the data-file replies, what the game and the website ask is per player. The database answers it, or a community server sends an empty reply of the right shape; a path neither covers gets a miss (default deny). Another player's data comes only through the [public reads](#public-reads). [The list is in the source](../server/Server/EmptyReplies.cs).

## The game without the player kit

The current launcher starts the game pointed at `game_direct_host`, a name of the project served through Cloudflare and Caddy with a normal certificate ([deploy.md](deploy.md#the-games-direct-host)), so a player needs no hosts file change, local certificate or forwarder. It can only when the server announces the name (`game_direct`). Launchers older than the player kit's removal still use the kit, so the `X-Game-Host` header, `host_header` and the forwarder's routes must stay.

A request to the direct host is answered like one to `game_web_host`, and the replies name the direct host instead. It does not reach the admin API or the website's account routes. The mirrored pages of the original website redirect there to `web_host`, and the host is closed to search engines. A wrong name (the rules are in [Settings.cs](../server/Server/Settings.cs)) stops the start.

The switches:

- `game_direct` (default off) and `game_direct_min_launcher` only decide whether the server **announces** the name to the launcher. A request to the direct host is answered whatever they say, so a game that started directly keeps working after you turn the switch off or raise the minimum.
- A locally built launcher has version `0.0.0-dev`, below any minimum: with a minimum set it is told no direct host and cannot start the game.
- `game_compression: false` is the emergency switch for the launcher's decompression patch: off for everyone without a new release. A running game keeps what it started with.

**Before turning it on**, run `dotnet server.dll check-hosts`. It exits 1 if anything the game may be served names a host that the direct reply's rewrite does not cover.

Checks from outside and in the logs:

```
curl -sI https://play.<domain>/client | grep -i cache-control   # expect no-cache, no-transform
docker compose logs server | grep -c ' via '                    # requests that came to the direct host
```

`no-transform` stops Cloudflare adding its bot-detection script to the game's pages.

## Backpack capacity

`default_inventory_capacity` is what everyone carries, in grams: default 20000 (20 units, 30 with the Increased Capacity upgrade). The original gave 10 and 20; this is a community-server change.

## Data files

The game's catalogue, avatar list and challenge definitions are the publisher's content, so the repository holds none of them. The operator puts them in `data_dir` as plain JSON (`catalogue.json`, `avatars.json`, `challenges.json`), beside the operator's own `mission_rules.json` and `mission_areas.json` (both used only with a catalogue). All are optional and read once at start, so a change needs a restart. The log names each file read or missing; a file of the wrong shape stops the start. Setup: [deploy.md](deploy.md#data-files-of-the-community-server).

## Starting data

The player state is built from the data files, the operator's install and [the facts file](#the-facts-file), so a new server works without any data file (with fewer features: no catalogue means no missions, bundles or achievements). Without the install's sample connect reply the player state is off.

A new account is neutral and the same for everyone: the original game's free start and a few later additions ([guide](guide.md)). The start kit is in the facts file, and holds one inventory loadout with its empty [loadout](#loadouts). When you add items to it, raise `start.version`: older accounts then get what they lack once, at the next start (banned accounts after the ban is lifted), or at a restore of the account before that. To give older accounts one more copy of an item instead, whether or not they own it, also list it under `start.one_more` with the new version.

Promises to players:

- The free ammunition is full again at every start of a hunt: 3 boxes of each kind, or 1 box while unlimited ammunition is on (the default). What a player bought beyond that stays.
- The free water bottle is full again at every hunt; bought bottles come on top.

<a id="equipped-ammunition-must-fit-its-weapon"></a>**Equipped ammunition must fit its weapon.** The game fires whatever sits in the ammunition slot and does not check the fit. So the server moves ammunition that does not fit the weapon beside it (for a combination gun, also the wrong barrel) to the lodge. Nothing is lost. `admin ammo-fit` repairs old accounts.

## Public reads

What a profile page shows of a player, in the game and on the website (community server only):

- Only accounts of this server have a profile page. A banned or locked account is not shown, and a backup that nobody restored onto their own account is never shown.
- Inventory, loadouts, wallet, messages, missions and map setups are for their owner only.
- **Nobody can list the players.** By user id, a player sees only themselves, their friends and whoever a board shows them ([who sees whom](#who-sees-whom); players in the same game also see each other's lodges). By handle, a signed-in player finds anyone. Friends and online state are private.
- On the website, reading another player needs a sign-in.
- <a id="organ-pictures"></a>The kill card's organ pictures (`/hunters/_organs/...`) are the game's, not a player's, and are open to anyone.
- A renamed player shows the new handle everywhere at once.

### Read limits

Per account, counted by the server ([ReadLimit.cs](../server/Server/ReadLimit.cs)):

- 120 profile and hunt reads a minute, 600 pictures of other players a minute, 30 friend searches an hour, 60 name checks and renames an hour. Uploads and writes have their own caps.
- Past a cap the read is refused (429 on the website, "no such player" in the game), and one `Read limit hit` alert goes to the review channel.
- 60 profile and hunt reads in a minute or 600 in a day only alert. `read_refuse_per_day` (off by default) refuses reads past that many in a UTC day.
- A restart forgets the counts, except the day's profile and hunt reads.

## The facts file

[facts.json](../server/facts/facts.json) holds what the install does not carry, such as scoring data and the start kit. `check-facts` compares its items, collectables and ammunition rules with your install and prints each difference.

When editing the facts file, add only what no install file has: it holds names, numbers and positions of the game's world, never a person's id or handle, a saved reply or a host name. The lone Canada geese of Hirschfelden are doubled on purpose (this server's own value), so that flocks keep coming in long hunts.

## Add-on animals

The wolverine and the mandarin duck go beyond the original game's animals. They are scored, paid and judged like any other species, but only a hunt with the add-on has them.

- **Operator:** `addons` in `settings.json` lists the ones on offer (`wolverine`, `mandarin_duck`); none by default, no restart needed. Each needs a minimum content package version (`addons` in the facts file).
- **Player:** each add-on on offer can be switched off; it is on until then. A change counts from the next start of the game.
- **Hunts:** a hunt's first connect decides which add-ons it has, by the reserve, what is on offer and what the game was started with. In multiplayer the host's set counts, and a guest whose content is older than it needs is refused (`content_missing`).

The code is in `server/Server/Addons.cs`.

## Accounts

Every player is an account in `state.db`: the game's user id, an optional Steam id, a unique handle and his settings. Sign-in tokens and website sessions are stored only as hashes. No e-mail or real name is stored; IP addresses are kept for 14 days, longer for a banned, held or locked account ([Network logs](#network-logs)). Bans, holds, locks and deletions are recorded by Steam id and outlive the account ([Delete my data](server/restore.md#upload-a-backup-zip), [Archive claims](#archive-claims)). A database from before accounts is refused: delete it.

On a local server (`offline_mode`) a request without a valid token is the local account's. `admin item`, `em` and `gm` act on the local account unless `--account` names another.

A write lock held for more than 500 ms is logged (`write lock held <ms> ms by ...`); heartbeats wait behind it.

## Scoring and paying a harvest

The server computes the score itself, from the spawn, trophy measurements and hits the game reported: one formula per family of species (`families` in the facts file, `server/Server/Scoring.cs`). The gm$ follow from where the score lies between the species' minimum and maximum (`variants`), raised by a running [harvest gm$ bonus](#harvest-gm-bonus). In multiplayer the harvest is the last shooter's ([Multiplayer](server/multiplayer.md#multiplayer)).

A kill is disqualified (no score, no gm$) only when a hit used an ammunition that is not permitted on the animal (`species_rules`; for a seasonal event's animals see [Seasonal events](#seasonal-events)).

A pheasant, goose, duck or ptarmigan last hit on the ground shows harvest value 0, a rule of the original that the game does not apply itself. Mission objectives still read the value the game sent.

The formulas are tested against 1,233 score sheets recorded from the original (`server/Server.Tests/score-vectors.json`); a change to a formula must keep those tests green. No female sheet exists for the pheasant, wild boar, Dall sheep, water buffalo and roebit, so check those with the bounds report of `admin rescore`.

### What a kill and its hits recorded

Beside the raw events the server stores what it judged each hit and kill by (ammunition, kind of animal, verdict, pay, what it counted). This changes nothing a player sees; older kills have none. `admin kill <account> <kill>` prints it, writes nothing and runs on a copy.

### Coat numbers the game reports wrongly (#1952)

Some rows of the game's coat table are wrong (Dall sheep and wild boar among them), so a stored harvest takes its coat number from the base texture. Sightings and older harvests keep the game's number.

### A picked-up carcass (#2175)

The carcasses lying on a reserve (the wolf-kill elk, the doe of a content package) can be picked up, and the game sends an unreliable species with them. The server recognises them by texture and they **count for nothing**: no score, gm$, hunterscore, statistics, achievement, mission, challenge, competition or community goal, and no taxidermy. A living animal that shares a carcass's number goes first.

`admin carcasses` lists what was stored of elk carcasses before the server knew them, and `admin carcasses --apply` corrects it, including the statistics, achievement counters and hunterscore they gave. A second run changes nothing.

## A heartbeat sent again

The game keeps a heartbeat's events until it is answered. When only the answer was lost, they come again, first and unchanged, before the newer ones. They are stored and counted once, and a repeated harvest or photo request is answered again.

Known limits: it can still count twice when nothing in it names an animal, a shot or a picture (a lone use of an item), when another game of the account sent a heartbeat in between, or when the first request was held up longer than its repeat.

## Harvest checks

Each harvest and pickup is checked before it counts (`server/Server/HarvestChecks.cs`). The operator sets each check in `harvest_checks` to `off`, `flag` or `refuse`; a change needs no restart.

| Check | Fails when | Default |
|---|---|---|
| `range` | weight or score is negative, or outside the operator's `harvest_bounds` (the catalogue's tier scores are no bounds: real scores pass them) | `flag` |
| `distance` | a shot is longer than the ammunition's range plus `distance_margin_m` | `flag` |
| `hits` | a hit came before the hunt, its weapon or ammunition is not owned now, or there are more than `max_hits` | `off`: only today's items are known, so it flags old weapons |
| `timing` | it arrives long after its hunt ended, belongs to none, or passes `harvests_per_hunt` or `harvests_per_hour` | `flag` |
| `duplicates` | the same animal was harvested before in the hunt | `refuse` |
| `pickups` | a collectable the connect reply does not place | `flag` |

A **flagged** harvest stays the player's and is paid, but no board, competition, event campaign or mission counts it until the operator clears it; hunterscore, statistics and challenges do count it. Under `refuse`, an impossible value (negative, outside any hunt, the same animal twice) pays no gm$.

- `admin harvest-flags` lists the flags.
- `--clear <account> <kill id>` lets a kill count again; `--void` keeps it out for good.
- `--dry-run` judges every stored harvest with the checks in force and writes nothing.

The write routes (heartbeat, store, missions, rewards) also have a cap per account per minute and per UTC day (`write_limits`); past it the server answers 429, and it alerts the review channel from half of a cap.

## Seasonal events

The operator switches an event on with `event` in `settings.json`:

```json
{"name": "halloween_2026", "define": "HALLOWEEN_2026", "reserves": [0, 1, 2, 8, 9], "start": "2026-10-22T00:00:00Z", "end": "2026-11-10T18:00:00Z"}
```

- `name` and `define` are the game build's names of the event, and `name` must be its key in the facts file, or the missions of every event are hidden.
- `reserves` are the game's own numbers (the launch map's reserve id minus 1); an empty list means every reserve.
- A time without an offset is UTC. The window opens and closes by itself.

A change needs no restart. The game reads the event once per start of the game, and a running hunt keeps what it started with. Changing the name, start or end of an event with a campaign counts every account's harvests again (about 2 s on live-sized data), so do it outside busy hours. After naming a mission pack in the facts file, read the event lines of the log: a wrong id that exists in the catalogue hides regular missions.

**Start hours** (`start_hours`, optional, e.g. `[18, 19, 20]`): the hours a hunt on the event's reserves may start at, the first being the default. Whether the clock then runs is decided by the event's data in the game: with the game's own Christmas data it stands. Use start hours with the running-clock content package and a [minimum launcher](#the-minimum-launcher) of 0.75.0 or later.

**What an event brings** comes from `events.<name>` in the facts file: creatures, permitted ammunition, presents, missions and a campaign. An event without that entry is only announced to the game. The Halloween clock, weather, lodge decoration and event coats come from the game itself. On the event's own reserves, an event with its own coats or animals is sent only to a game that reported having the content.

**The player** can turn off "Play seasonal events". `"opt_out": false` in `event` locks the event on for everyone without changing what players chose.

**The event's permitted ammunition** is judged per animal. A possessed animal permits only the event's silver ammunition, an event creature its own list, and a normal animal its species' list, without silver. The animal's coat says which it was. A coat that proves nothing (some hare, arctic fox, feral hog and female axis deer coats, every European rabbit) follows the hunt's event.

A hunt's event is decided once, by its first connect, and kept to its end. After a server restart it uses the `event` then set, if the name is the same, so don't remove or rename an event in the same step as a restart while players hunt. In multiplayer it is the host's, whatever a guest's own setting says.

<a id="later-content"></a>**Content of a later package** (#2454). An event animal or coat that a later version of the content package added or changed has that version as `min_content_version` in the facts file. A game with an older package is not sent it. A guest who lacks an animal the hunt can show is refused `content_missing`; a guest who lacks only a coat may join, and his game draws another coat. So don't give an event numbered coats that its own ammunition goes by: such a guest's harvests could then count against him. A game that has the event content but whose launcher reports no version counts as version 14. When publishing, deploy the server with the number first, then publish the package ([deploy.md](deploy.md)).

<a id="hidden-event-missions"></a>**Outside its event a mission is hidden** (#2288). Its missions cannot be seen or activated on a community server, but progress is kept and still judged, so a harvest made before the end and reported after it counts and pays.

**Community missions** are shared goals. The target of the original is divided by `event_community_divisor` (default 20, because this community is far smaller). When it is reached, each contributor is paid once, at his own next heartbeat while the event is still set, so leave the event set for a while.

**The event campaign** counts one kind of animal killed by all hunters in the event's window. The total includes players who opted out, but they are not on the board and get no prize. Banned accounts, disqualified kills and flagged kills not yet cleared do not count. A player with enough kills of his own gets the em$ and the lantern trophy of the **highest** tier the community reached (tiers are also divided by the divisor). What anti-cheat decisions change: [What a decision changes](#what-a-decision-changes).

**Paying the campaign prizes**, once, after the end:

1. Stop the server and run `backup`.
2. Run `admin event-prizes` and read the list.
3. Run `admin event-prizes --apply`.

Keep `opt_out: false` until then, or the players who had opted out drop off the list. Prizes are recorded by event name only: a later event that reuses `christmas` needs a new key, or those rows cleared first. Trophies already given keep their picture's address, so keep the old `christmas_mission.png` beside `christmas_2026_mission.png`; an event key without a year needs a new `mission_trophy_image` every year.

### Presents

An event can put gift boxes on its reserves (Christmas 2026: every reserve). Each pickup pays gm$ by colour, the golden one also em$; colours, counts and amounts are in `events.<name>.presents` of the facts file. There is no daily limit. A hunt that got presents keeps paying until it ends, also after the event's end, and a connect after the end places none.

**Community gifts.** All hunters' pickups (banned accounts aside) count toward shared tiers (60,000, 120,000, 200,000 and 300,000 presents, divided by `event_community_divisor`), for Christmas 2026 a Holiday Sweater (item 383), an Inventory Loadout slot (811), a Tree Stand Winter Camo (521) and a Happy Camper Heated Tent (1200). Everyone with at least 10 collected presents gets the prize of every tier the community has reached, at his next heartbeat, also when he reaches 10 later or after the event has ended. No command is needed. An item he already owns as often as allowed pays 40 % of its gm$ price instead.

## Competitions

The operator defines competitions in `competitions` of `settings.json`. There is no sign-up and no limit of attempts: every kill in the window that fits the rule counts, also one made before the definition was added, in single player and multiplayer (where it is the shooter's). A board never counts a banned account or a kill that is hidden, disqualified or flagged by a harvest check.

```json
"competitions": [
  {"id": 1000001, "name": "Top Reindeer", "from": "2026-12-20T13:00:00Z", "until": "2027-01-10T23:00:00Z", "visible_from": "2d",
   "rule": {"species": 18, "client_species": 62, "reserves": [6], "metric": "score"},
   "prizes": [{"place": 1, "em": 600, "trophy": "christmas_2026_comp_gold"}]}
]
```

| Key | Value |
|---|---|
| `id`, `name` | a unique number from 1,000,000; a unique name of up to 80 characters |
| `from`, `until` | UTC times; a kill counts from `from` to before `until` |
| `visible_from` | optional: hidden until then. `yyyy-MM-ddTHH:mm:ssZ`, or how long before `from` (`2d`, `36h`, `90m`, `0`). Kills are counted all the same |
| `rule.species` | the base species id (required) |
| `rule.client_species`, `rule.coats`, `rule.reserves` | optional: one client-side species id, a list of coat ids, a list of the catalogue's reserve ids (Whiterime Ridge is 10 here, 9 in `event.reserves`) |
| `rule.gender` | optional: `male` or `female` |
| `rule.antlers` | optional, whitetail, mule deer and blacktail only: `typical` or `non_typical` |
| `rule.weapons` | optional: `{"include": [...], "exclude": [...]}` of `bow`, `crossbow`, `rifle`, `shotgun`, `handgun`, `muzzleloader` and weapon item ids, judged on the killing hit |
| `rule.metric` | required: `score`, `weight` (kg) or `distance` (m) |
| `rule.order` | `highest` (default) or `lowest` |
| `rule.pick` | `{"best": 1}` (default) or `{"sum": N}`, N up to 50 |
| `prizes` | optional: `{"place": 1 to 3, "em", "gm", "trophy"}` |

A wrong list stops the start; on a reload, a list of the wrong form refuses the whole settings file, and an unknown species, coat, reserve or weapon refuses only the competitions. Before a competition by weapon category, check that the category takes the weapons you mean: the finishes of a seasonal event are in no category, so name them by item id. Christmas 2026 coat ids: Yule Cat is lynx coat 14 (rare ones 109 to 111), the hat coats of the red fox are 87 to 89 (rare 98 to 108), and the reindeer Clarice is 90.

**Prizes are paid by hand** after the end, so that the kills can be reviewed first:

1. `admin competition-prizes` (a dry run) lists the winners and every kill behind their value.
2. Take a wrong one off with `admin competition-void <competition id> <account> [--kill <kill id>] [reason]`, then repeat the dry run.
3. Stop the server, run `backup`, then `admin competition-prizes --apply`. Each competition is paid once, all winners together: if one has no wallet, nobody of that competition is paid yet.

Equal results share the place and a tie uses one place (1, 1, 2, 2, 3); each hunter of a shared place gets that place's full prize. A competition with any recorded payment counts as paid: the command names each prize place without one and pays nobody more, so what is still owed there is given by hand.

**Pay before removing an ended competition from `settings.json`:** removing it deletes its board, and with it who won. `admin competition-check <db file>` (give it a copy of `state.db`) checks the stored boards against a recount. The game gets a notice for a counted kill, but its own competition list is left empty, because a non-empty one stops vehicles from spawning.

## Dog level rewards

A dog's gm$ level rewards are paid as its experience, reported by the game, crosses a level. Each is paid once: the stored experience only grows, so a restored or bought dog with a high experience pays only for later levels. The ribbon trophy and the skills are not paid; they show from the experience.

## Missions

Missions come from the operator's `catalogue.json` (without it there are none); a local server tracks no progress. The game's missions page and the website's use the same stored state. Unlike in the original, no mission waits for the three beginner Whitetail Deer missions.

<a id="only-this-reserve"></a>**Only this reserve.** The in-game missions page has this box, off by default: ticked, the page opens filtered to the reserve of the current hunt. The website's page has none.

**Progress.** The game keeps no mission state, so the server turns each objective's English title into a rule when it starts (`server/Server/Missions.cs`, `MissionConditions.cs`): harvest, spot, clue, arrive, start or present pickup, plus conditions on the animal, the weapon, the shot, the place and so on. Every condition must hold.

- Harvests, spots and clues count only in the reserves the mission lists (any reserve when it lists none), unless the title names its own.
- One event finishes the first open objective it meets in each active mission (see [`finish_all`](#missions-finish-all)).
- `Then ...` and `After ...` wait for the objectives before them.
- In a [daily mission](#daily-missions) template only, a clue objective whose title adds `or spot one` is met by a clue or by a spot (#2601).
- In multiplayer a harvest objective counts for the player who picked the animal up, not the shooter, and nothing made in a multiplayer game counts for a single-player mission.
- Some titles count several harvests or clues of one hunt, at times within a number of minutes. The time is when the server received the event, with 10 seconds of grace.

A title the server does not understand is never met. Objectives can have test cases written from their wording ([mission-cases.md](mission-cases.md)).

**Pay.** Finishing a mission pays its gm$ and em$ (with a running [mission reward bonus](#mission-reward-bonus)). An event mission also gives its items and trophy, once per account; `admin mission-rewards [--apply]` gives them for missions completed before the server did. Buying "Reset All Missions" in the store resets every mission except the events' own; rewards paid stay, and gm$ and em$ can be earned again.

<a id="objective-counts"></a>**How far an objective is** (#1411). For an open objective that counts to two or more, the website shows how many are done. A count within one hunt is back at 0 after the next launch, and a count within minutes drops when its time is over.

**What the stored events show.** The meaning of the game's event fields, places included (the game names a place when a player enters it), was checked against the community server's stored events. Still approximations: `spooked`, `unspooked`, `idle`, `still`, and the 1000 m for an animal named with coordinates that the server does not place. A shotgun round reports only the organs its first pellet crossed; the launcher's [pellet organ fix](launcher.md) changes only the kill screen.

**Reading the rules.** `coverage` reports how many objectives are understood and lists the others; `coverage --rules` also prints each rule in words, sorted so that a reader change shows as a diff. A pull request quotes only counts and the invented sample's rows, never the real catalogue's ([mission-reader.md](agents/mission-reader.md)).

**Overridden rules.** The operator may state the rule of single objectives in `mission_rules.json` in `data_dir` ([ADR 0012](adr/0012-the-operator-may-state-an-objectives-rule.md)); it is never committed and needs the catalogue file. Keys are `<mission id>/<objective id>`, values a rule in the words `coverage --rules` prints after `=>`, so copy a line and edit it. `//` comments and trailing commas are allowed.

```json
{
  "12/0": "harvest; species: Test Deer; male; weapon: Test Carbine, Test Shotgun; distance: >100 m",
  "12/1": "track; species: Test Deer; clues: footprints x3; reserve: Test Reserve"
}
```

An entry replaces the title's conditions. Without a `reserve` it still counts only in the mission's reserves. Parts are separated by `;`, names by `, ` (the catalogue's English names); the first part is the kind.

| Words | Meaning |
|---|---|
| `harvest`, `spot`, `track` (a clue), `pickup` | the kind |
| `arrive; place: NAME`, `arrive; places: A, B`, `arrive; within 200 m of (x, z)`, `arrive` | an arrival; a bare `arrive` only where the title is one |
| `species: <names>`, `species: any species except <names>`, `male`, `female` | the animal |
| `ordered`, `after objective <n>`, `unordered` (one at most), `together` | order; `together` needs another objective with the same words |
| `weapon: <names>`, `weapon barrels: <weapon> = <ammunition> \| ...` | the killing hit's weapon: a name is its whole [weapon family](#weapon-families), `Name (Finish)` one item. `barrels` ties a two-class weapon to ammunition |
| `ammunition:`, `not ammunition:`, `sight:` + names; `any sight`, `no sight`; `permitted`; `one shot` | ammunition, sight, shots |
| `organs, one of: <mask> \| <mask>`, `organs only: <mask>`, `avoids: <mask>, <mask>` | a mask is `soft organs`, `bones`, or organs joined by `+` (`heart`, `right lung`, `left lung`, `liver`, `brain`, `intestines`, `spine`, `shoulder blade`, `neck bones`, `skull`, `hip bone`) |
| `harvest value:`, `distance: ... m`, `weight: ... kg`, `score:`, `typical points:`, `beard: ... mm`, `spurs: ... mm`, `tusks: ... mm` | one or two bounds: `>=N`, `>N`, `<=N`, `<N` |
| `state: <word>`, `first state: <word>`, `not state: charging, running away` | `airborne`, `standing`, `walking`, `running`, `moving`, `charging`, `fleeing`, `swimming`, `burrow exit`, `idle`, `still`, `spooked`, `unspooked` |
| `pose:`, `stand:` + names | `standing`, `crouching`, `prone`; `no stand`, `hunting tower`, `tree stand`, `ground blind`, `tripod`, `waterfowl blind`, `tripod rifle rest` |
| `reserve: <names>`, `place: NAME` | the hunt's reserve; a place the game names (capitals, digits, `_`) |
| `coat: <names>`, `not coat: <names>` | coat names, or `coat <id>` |
| `clues: <kinds or any> x<count>` | `blood`, `footprints`, `droppings`, `call`, `bedding`, `other` |
| `presents: <colours or any> x<count>` | for `pickup` |
| `in the hunt: <n>`, `... within <m> min`, `<n>, each within <m> min of the one before`, `<n> killed by one shot`, `<n> different animals`, `in the mission: <n> different animals` | several events (`n` from 2) |
| `named animal near (x, z) m[, <n> animals[, <min> to <max> kg]][, otherwise place NAME]`, `named animal, no place` | animals the server places (with `spawn_named_animals`). A group of 2 or more may state a weight range in whole kilograms, as `spawn` does; entries naming one group must state the same range. An older server refuses the words: on a rollback put the old rules file back first |
| `spawn <n> <species> near (x, z) m[, <min> to <max> kg]` | places a group (with `spawn_named_animals`; males unless the rule says `female`) and judges nothing by itself. With a range in whole kilograms, each animal gets a weight from it. In an event that draws the species as its own kind, the group is of that kind. A server from before the range refuses to start with these words: before a rollback, put the old rules file back |
| `footprints of each of <species> within <r> m of (x, z)` | a clue of each species near the point |

A spot can check only the stand, reserve, place, species, coat, a named animal, `spawn` and different animals. A clue rule needs exactly one `clues`; a pickup rule exactly one `presents`. A bad entry stops the start and `coverage` with `mission_rules.json "<key>": <reason>`.

<a id="missions-finish-all"></a>**One event, every objective: `finish_all`** (#2054). For a mission whose objectives overlap, add `"<mission id>": {"finish_all": true}` to `mission_rules.json`: one event then finishes every open objective it meets (an ordered one still waits for a later event). The start's re-check never does this, so for past kills and sightings run `admin missions-backfill` on a copy first (after `admin migrate` on that copy), then `--apply` with the server stopped, after `backup` ([deploy.md](deploy.md)); one `--account` can be applied [beside the running server](deploy.md#one-account-beside-the-running-server). Keep the entry while the mission has progress: the rollback, the audit and `admin mp-harvests` judge by the current setting.

<a id="mission-areas"></a>**Mission areas** (#2122). For some places the game never sends the enter event. `mission_areas.json` in `data_dir` gives their shapes:

```
[
  {"define": "TEST_MARSH", "type": "cube", "p1": {"x": 100, "y": 10, "z": 200}, "p2": {"x": 200, "y": 50, "z": 300}},
  {"define": "TEST_POND", "type": "polygon", "points": [{"x": 0, "z": 0}, {"x": 90, "z": 0}, {"x": 90, "z": 90}]}
]
```

The player's position decides only when the hunt has no enter event of the place before the hit (or the spot or clue). Arrive objectives need the enter event. A bad shape stops the start.

**Installing or changing this file finishes and pays open objectives at the next start.** List them first on a copy of the database with the file in place: `admin migrate`, then `admin missions-recheck`. Removing the file takes nothing away.

**Confirmed later.** When [the start passes](#the-start-passes) run, the server checks the open harvest, clue, arrive and start objectives of active missions against what was stored since each was activated, and finishes and pays those met (`admin missions-recheck` is its dry run). So a player loses nothing by waiting for a version that understands a title. The exception: the start reads no stored sightings, so a spot objective that a new version or rule understands counts from then on. For a [`finish_all`](#missions-finish-all) mission, `admin missions-backfill` counts the earlier sightings too: an animal really spotted since the mission was activated, not one that only came near.

<a id="the-start-passes"></a>**The start passes** (#1308). The hunterscore recount and the mission check above read every account and can take minutes, so `serve` runs them after it listens, and only when something they read has changed. It keeps a stamp of the last complete run in `passes.stamp` of the data folder: the schema, the operator's mission files, the facts and catalogue, how every objective is read, `spawn_named_animals`, `offline_mode` and the server's build. One small pass runs before listening at every start: it adds missing skill rows of the add-on species.

A pass that fails logs `start passes: stopped, they run again at the next start` while the health check stays green, so watch the log for that line.

- **Delete `data_dir/passes.stamp`** before the next start after a database copy is put back by hand ([deploy.md](deploy.md#backups)), or after a server image from before #1308 ran on the data ([deploy.md](deploy.md#rollback)). Such an image never writes the file, so the next start would skip its passes and players would keep results of the old rules.
- **Install a new `mission_rules.json` before the restart of a deploy**, so that start's re-check already judges by it.

**Missions in progress at a deploy.** The start only finishes objectives, never reopens one; it can finish and pay open ones that stored events meet under new rules.

- `admin missions-recheck [--account <id or handle>]`: dry run of that check, safe beside players. Before a deploy that migrates the schema, run it on a migrated copy of the data.
- `admin missions-rollback [--apply] [--account <id or handle>]`: reopens objectives that earlier, laxer rules finished (paid rewards stay). Read the dry run, then `--apply` once after `backup`, with the server stopped.
- `admin missions-audit [--hours N] [--discord]`: suspicious completions; `unmet` should be 0, `rule changed` is not a bug. Nothing runs it for you: run it by hand after a release that changes the judging.
- `admin missions-stuck [--days N] [--discord]`: objectives players try and never complete (written daily on the community server, [deploy.md](deploy.md#missions-audit)).

<a id="named-animals"></a>**Named animals.** With `spawn_named_animals` the server places a mission's named animal, and only it meets the objective. It is off by default because a malformed entry could stop a hunt from starting. Ids are kept in `named_animals.json`: delete a line only with that animal's harvests in mind. Missions that place an animal are single-player.

## Mission texts

Mission titles, descriptions and objectives can be shown in the 18 launcher languages besides English. They are display only: the rules read the English titles (two event objectives are the exception). Each text is the original's translation, else ours, else English.

The files are in `mission_texts_dir` on the data volume ([deploy.md](deploy.md#the-community-server)), not in the repository, because they are game text. The server reads them at start.

`dotnet run --project server/Server -- mission-texts <folder> build <english catalogue.json> <apps folder>`, then `todo` and `check`. Add translations to `<lang>.mt.json`, `check`, upload and restart. `<lang>.fix.json` corrects the original's text. `check` refuses a lost protected name (species, reserves, weapons and so on as the game shows them).

Names the operator writes in settings or facts (competitions, trophies, coats, event toasts) are translated in the same files, with keys such as `k<competition id>.name` ([`MissionTexts.cs`](../server/Server/MissionTexts.cs)).

The game's toast font lacks some letters; a toast that needs one is sent in English.

## Item texts

Item, bundle, place, species and reserve names are display only too. They are in `item_texts_dir`, made with `item-texts <folder> build <english catalogue.json> <apps folder> [install folder]`, `todo`, `check`. Keep brands, calibres, numbers and units when translating.

To correct an English text, add `en.fix.json` there with the same keys as the other files. It changes what players see (a species' or reserve's name not on the boards, statistics or the map), never a rule or a price; `check` reports a key that has no English text and an empty one.

## Page texts

Words of the in-game web pages that the original left in English are filled from our translations, and the operator can correct any of them. A label shows as `<lang>.fix.json` has it, else as the original translated it, else as `<lang>.mt.json` has it, else in English. The game's own files (menus, HUD lines) cannot be changed from the server.

<a id="page-texts-scripts"></a>Fixed English words in the page scripts are replaced too ([`FixedTexts.cs`](../server/Server/FixedTexts.cs)).

<a id="page-texts-files"></a>The files are in `page_texts_dir`, not in the repository. Run `page-texts <folder> build <locale folder> [<english catalogue.json> <apps folder>]`, `todo`, `check`; add to `<lang>.mt.json`, upload and restart.

- `<lang>.fix.json` is written by hand, optional, with the keys of `<lang>.mt.json`. It also wins over the labels the server itself fixes or adds (the lodge page's show button, the Players tab). `check` reports a key without an English text, an empty one, and placeholders or tags that differ from the English text's; the server leaves those entries out (one log line for the placeholders and tags), so the page stays as it was. A file it cannot read is logged and ignored. Trophy shots are still matched by the original's species and reserve names.
- A text the original left identical to English (a name, "OK") stays in `todo` until `<lang>.mt.json` has it.
- A folder made before #1554 can hold a `hun_web_gui_show` translation of the original's double label "Hide/Show Lodge in Multiplayer" (cs, da, nl, ro, tr). It would be served again and `todo` does not list it: put the word for "Show" there, or delete it.
- For a native speaker's review, list key, English and ours from `en.json` and `<lang>.mt.json`; corrections go into `<lang>.mt.json`.

## Daily missions

A community server gives each player one mission a day (facts file, `daily_missions`), shown by the website and the launcher. Players with the same day and difficulty get the same one, except during an event or where their game's content cannot show a coat. Difficulty follows the streak day; the gm$ reward rises 10 % per completed 16-day cycle, up to 10 cycles.

<a id="event-dailies"></a>**Event templates.** While a seasonal event runs (on whole UTC days), its templates replace the year-round ones for every player, also those who switched events off. A template with `needs_content` is offered only to an account that plays events and whose newest launch reported the event's content. Completing enough event days earns the event's daily trophy. A `Christmas Red Fox` is a red fox in any of the event's coats. A mission without a reserve of its own names the reserves of its species; for a coat the event adds, only those where the event places it.

**A changed template** keeps its id: an account that has it open keeps the objectives it finished, as long as the template's steps keep their number and order, and the rest are judged by the new text. A changed text needs its [translations](#mission-texts) uploaded with the server version that judges it.

<a id="the-streak"></a>**The streak** starts by itself at the first read. A day ending without its mission done, or a date skipped, breaks a streak of at least one day, and a new one starts by itself.

<a id="streak-protection"></a>**Streak protection.** One missed date is free when no day was protected in the 14 days before. The protected day pays nothing and counts for no statistic.

<a id="resume-streak"></a>**Resume Streak** (store item 1051) brings a broken streak back for 14 days from the day the new one starts, with the new one's days added; without one to bring back, nothing is used. Of two broken streaks the longer is kept. The daily missions page of the website and launcher says that a streak was broken only until the running one is longer (more days done than the broken one); the card stays.

<a id="special-rewards"></a>**Special rewards** (`daily_missions.special_rewards`) pay items, trophies or em$ for the Hard missions of a streak, once above the best earlier streak.

## Challenges

A community server tracks the one-time goals of `challenges.json`. They give a badge and no pay. The server reads only a subset of the conditions at start; an objective it cannot read never completes. Without the file there are none.

## The hunterscore

The hunterscore is a sum of capped counts, one per row of `ranks` in the facts file: ethical kills per species, ethical kills per weapon, pickups. **Nothing else counts:** missions, competitions, challenges, achievements and trophy scores add nothing.

<a id="the-hunt-ends-with-the-game"></a>A hunt is credited when it closes: at the game's disconnect, the launcher's report that the game ended, the next start, or 120 s without a heartbeat (30 minutes for a hunt that never sent one). Server downtime does not count as silence. The score also follows the hunt in progress, a heartbeat behind; achievements wait for the close.

Boards leave out banned accounts, and, in `enforce`, what the [anti-cheat service](#anti-cheat-service) decided against, except for the player it belongs to.

## Leaderboards and seasons

Species boards rank each hunter's best score and longest shot per season; season 0 is all time, season 1 the restored harvests, later ones this server's. Hidden and disqualified harvests are left out. Whitetail, mule deer and blacktail have typical and non-typical boards. An ended season has a Hall of Fame.

**Start a season** by hand, with the season start call of the [Admin API](#admin-api). The original started one on the first day of March, June, September and December, and nothing here does it by itself.

`dotnet run --project server/Server -- admin boards-check <copy of state.db>` compares the stored board rows with a full recount. It **migrates and writes** the file it is given: never the live one.

## Per-player aggregates

Boards, event campaign counts and competition entries are kept per account in tables of their own. Check them ([`Aggregates.cs`](../server/Server/Aggregates.cs)) with `admin campaign-check` or `admin competition-check <copy of state.db>`.

## Who sees whom

No one can list every player of a community server. A board shows its top 100, and to a signed-in player the 50 places above and below his own. A player sees himself, his friends and whoever a board shows him; another player's lodges only for friends and players of the same multiplayer game. No reply tells how many players a board has: the `total` of 1000 in the in-game board reply is a constant, not a count.

## The statistics

An account's statistics are the restored backup's totals, which play never changes, plus the sum of its hunts here ([ADR 0003](adr/0003-statistics-are-a-base-plus-server-hunts.md)). A later restore replaces only the restored part. A hunt's distance is the game's own, or the server's measure from heartbeat positions when the game sends none. Saved hunts from a backup are listed but not counted again.

## Server playtime and hunting statistics

**Server playtime** counts only this server's hunts since `playtime_since` (default 2026-11-12). Players see no per-player hunting statistics, on their own profile or another's, only the playtime. The operator sees every player's figures through the [Admin API](#admin-api). The public figures are server-wide only and hide a row built from fewer than 5 players. `comparable` figures leave bonuses out.

### Statistics over time

Signed-in players also see the figures per UTC day, the last week against the week before, and a few more views (playtime by hour of the week, species shares, rare trophies, new and returning hunters). The routes are in [HuntingSeries.cs](../server/Server/HuntingSeries.cs).

- **A hunt across midnight** has its hours split between the two days. A harvest counts on the day of its kill.
- **Privacy.** A figure built from fewer than 5 different hunters (under the reserve and species asked for) is not sent: the day shows as hidden. The floor counts the day's hunters, not those of each figure, so a day's harvest figures (harvests, their gm$, gm$ per harvest) can come from fewer of them.
- **A species' hours** of a day are those of the hunters who harvested it that day, on the reserves where they did; its gm$ per hour is over those hours. The page's figures of a species since the server opened add up the same days, so they differ from the server-wide totals since it opened, which count all of those hunters' hours on the reserves where they ever harvested it.
- **Playtime by hour of the week** covers the last 28 full days, so every weekday counts four times.
- **Cache.** A day that is over is computed once and kept in memory; today is computed again at most once an hour. A ban or a removed account counts everything again. gm$ paid later for an old harvest (`admin rescore`) shows after the server restarts.
- **The operator** reads the daily figures without the floor through the admin API, or writes them to a file for a spreadsheet: `admin hunting daily --csv <file>` (`--help` lists the filters).

**Markers** are the changes drawn on the timeline so that their effect can be judged. Every harvest bonus period, event and [store sale](#store-sales) of the settings appears by itself (a [mission reward bonus](#mission-reward-bonus) does not: the figures count no mission reward). A change that nothing records, such as a species' payout or behaviour that ships with a deploy, is an entry in `stats_markers` of `settings.json`, read again while the server runs:

```json
"stats_markers": [
  {"id": 1, "at": "2026-12-01T14:30:00Z", "kind": "payout", "title": "Deer pay more", "species": 1, "issue": 100}
]
```

- **`id`**: a whole number you pick, 1 or more, unique in the list; links to a change use it, so keep it when you edit an entry.
- **`at`**: an ISO time, no zone means UTC; a date alone is 00:00. With a time other than 00:00 the 7 days after the change start on the next day, and the day itself counts on neither side. A marker shows once its time has come.
- **`kind`**: `payout` (a species' reward, the base rewards, a new reward source), `behaviour`, `missions`, `store` or `other`.
- **`title`**: 1 to 200 characters, in English.
- **`titles`** (optional): the title in other languages, by language code: `"titles": {"de": "Hirsche zahlen mehr"}`. A player whose language is missing sees `title`.
- **`species`, `reserve`** (optional): ids of the server's catalogue. A marker for one species or reserve is left out when a player looks at another one.
- **`issue`** (optional): the number of the issue about the change.

## Achievements

The server awards achievements from the statistics, because the game never reports an unlock. It checks them when the hunterscore is recomputed. A stored earn time never changes, so the game does not announce an achievement twice.

## Friends

Two players with accounts here are friends if either one's restored friend list has the other, or one accepted the other's request here. A claimed or restored profile keeps the friendships of its old user id. A player sees only his own friends.

## Messages

The inbox holds the server's notices, restored conversations (those whose partner is here; the rest are hidden) and messages between friends. The game cannot send a private message, so players write on the website or in the launcher and the game's inbox shows them: friends only, up to 1,024 characters, 30 in 10 minutes. A receiver can block or report. Private messages, blocks and reports are not part of a backup zip.

<a id="inbox-texts"></a>**The server's own messages** are written in the receiver's language ([`inbox-texts.json`](../server/Server/inbox-texts.json)). What an operator types (a message, a rejection reason) and the technical detail after "This backup cannot be restored:" go out as typed, so write in a language the player reads.

**Operator commands:**

- `admin message --account <id or handle> "<text>"` or `admin message --all [--yes] "<text>"` sends a notice to one account or all (plain text, up to 2,000 characters). The heartbeat carries no message: a player in a hunt sees it when the game next asks for messages. Do not use it for anything urgent.
- **No client can answer a notice today**, so a message that asks a question must say where the answer goes (the Discord server), and `admin messages` stays empty; `--sent` lists what was sent.
- `review messages` lists messages players reported; `review messages <id> dismiss` deletes one (ban a rule breaker with `admin ban`).

## Planned downtime

A restart cuts hunts, so announce it once, early enough that hunting players can finish:

```
admin maintenance --at <UTC time or HH:mm> [--minutes <1-1440>] [--note "<text>"]
admin maintenance --cancel
admin maintenance
```

A running server picks it up at the next heartbeat. Players in a hunt get an in-game notice 30, 10, 5 and 1 minute before; the website and the launcher show a banner, and the launcher asks before it starts a hunt in the last 5 minutes.

## Gallery

The gallery holds camera photos, trophy shots and restored pictures; other pictures the game sends are stored but never listed. Links cannot be guessed.

<a id="where-the-pictures-are-stored"></a>**Where the pictures are stored.** On the data volume under `photos/`, or in a private R2 bucket with the `photo_store` setting ([Run it](#run-it)); see [picture commands](#picture-admin-commands) and [deploy.md](deploy.md#picture-storage-r2). Limits and promises:

- The server answers every picture itself: no redirect, signed link or public bucket, because a signed link would outlive a ban and a delete.
- On disk the volume must support hard links (a Docker volume does). `admin photos-move` never copies a file whose name the store refuses: find such files first with the check in the deploy steps.
- With the bucket, these still stay on the local disk: the backup zips (`restores/`, `refused/`), `reports/`, `evidence/`, the review queue `shots/`, `images_dir`, `avatar_uploads_dir`, `mirror_dir`, the install and the claims archive.
- No Cloudflare rate rule protects the picture routes (the free plan's one rule covers the site), so keep the account-wide billing alert on.
- **After you ban a player for a picture, purge its URL in Cloudflare's cache.** The server answers 404 at once, but a cached copy can stay reachable for up to 4 hours.

<a id="picture-read-limits"></a>**Picture read limits.** With `photo_store`, a slow or failing bucket must not hold up the rest of the server. Pictures a player waits for get a short wait and few tries, and after several failures in a row the server stops asking the bucket for a while. The player then gets a server error for the picture, never "no such picture", and nothing is deleted or changed. The log has a `picture store:` line when this starts, when it ends, and with the count of refused requests. Uploads, restores, backups and admin commands are not limited this way. The limits are the optional `photo_reads` setting ([`PictureReads.cs`](../server/Server/PictureReads.cs) has the keys and defaults); a change needs a restart.

<a id="photo-upload-limits"></a>**Upload limits.** JPEG up to 7680 x 4320 and 6 MiB, stored once and never replaced; 2,000 uploads or 1 GiB an account a day.

<a id="gallery-share-card"></a>**Share link with the harvest card.** A trophy shot with a kill here has a public link with the owner's card drawn on it (SkiaSharp). `admin card-copies [--account <id or handle>]` drops the cached copies ([deploy.md](deploy.md#rollback)).

<a id="harvest-card"></a>The **harvest card** the viewers draw over a trophy shot is an account setting ([website.md](website.md#harvest-card), `HarvestCard.cs`).

<a id="trophy-feed"></a>**Trophy feed.** With the setting `trophy_feed` (a Discord webhook), notable trophy shots (a rare coat or a top place this season) are posted with the owner's card. Players can turn their posts off; deleting the picture or account deletes its post.

The server cannot delete a post of an **older webhook**; its log lists the channel and message ids. Delete them in Discord by hand (or give them up), then, with the server stopped, clear the rows (`<id>` is the number after `webhooks/` in the current URL):

```
sqlite3 state.db "UPDATE trophy_posts SET state = 'deleted', message_id = NULL WHERE state = 'deleting' AND webhook_id IS NOT '<id of the webhook in force>'"
```

Setting the old webhook again lets the server delete them itself.

## Local trophy shots

Players can upload the trophy shots the game saved on their PC ([website.md](website.md#restore-and-your-data)). Nothing proves a file comes from the game, so **none is shown until an operator approves it**. A kill is proposed only when exactly one fits the file name and has no picture; non-English names are matched through the mirror's locale scripts. Limits: 50 files a day, 100 waiting, 6 MB each.

```
review shots [account <user id or handle>] [--json] | shots <id> save <file> | shots <ids> approve [<kill id> | --gallery] | shots <ids> reject
```

- `--gallery` is for a kill the server does not have, for example after an archive claim, which brings no single hunts. Such a picture counts for nothing.
- A restore that replaces the gallery deletes approved shots of restored kills and imported pictures: the player sends them again and you review them again, so players should keep their files.
- Names the game garbled are repaired for its languages' code pages (`admin shot-names [--apply]` for older rows). An untried one, such as Baltic 1257, can come out wrong and needs an edit by hand (nothing is guessed from the player's language).

## Avatars

A picture is one of the game's avatars, the one from a backup, or one taken in game (look-at-self, on foot; the game saves it only with post effects on). Choosing an own picture never changes the 3D head: to change it, choose a listed avatar, then the own picture again. A change shows in the player's game at his next start (in another player's once the owner has started again) and on the website at the next page load.

The server takes any 242 x 242 JPEG as the in-game picture without looking at it, so a changed client can put anything on boards and profiles. **Moderation:** `admin avatar reset <account id or handle>`, then a ban for repeated abuse. Also `admin avatars [--from-game]` and `admin faces [--apply]`.

When the avatar list gains ids, copy their 256-pixel pictures from a saved copy of the original avatar host into `<images_dir>/avatars/256/` (or add `avatar-<id>.png`, [images.md](images.md)). No restart is needed, and a missing copy is not reported.

## Header pictures

A player picks the profile's top picture among those his achievements or a restore unlocked.

## Wallet history

The game's and website's wallet pages list the restored backup's rows and every balance change made on this server.

## Reward bases and events

A payment under a bonus keeps its amount without it (`base`) and the event that changed it, in `events_log`. Bonuses of `settings.json` are recorded by themselves, and the server corrects a row that no longer matches a period of its settings and has not ended: one not begun is removed, a running one ends at the reload (at a start, with its last payment; with none it is removed), and a running period's row that an older, longer bonus left behind starts with that period; add others with `admin event add <name> <start> <end> [--kind seasonal]` and see `admin event list`. Referral and daily-link rewards are never multiplied.

For payments made before the log existed: with the server stopped, after `backup`, run `admin backfill-rewards --events <file>` (the command's usage text says what the file holds; dry run), check the lines, then add `--apply`.

## Placed items and stacks

The server keeps where a player placed an item and how many units each stack holds. A used-up consumable stack is deleted at the next connect. `admin used-up-stacks` deletes leftover empty stacks from before (dry run without `--apply`); `admin empty-ammo` is run once, with the server stopped, as `--apply --undo <new file>`.

### Bait feeders

A feeder loses 10 bait a day (at most 50), becomes active 4 hours after filling an empty one, and pauses 30 minutes after a shot near it. The state is worked out when it is read.

### Game management

Settings, Game Management on the website and in the launcher changes a player's lodge names and locks and refills placed feeders, also buying the missing bait. Each feeder has a small map of its reserve with its place marked, which opens big.

## Lodges and trophy visibility

[server/lodges.md](server/lodges.md#lodges-and-trophy-visibility): Lodges and trophy visibility. Old anchors: [`#lodges-and-trophy-visibility`](server/lodges.md#lodges-and-trophy-visibility), [`#lodge-ids`](server/lodges.md#lodge-ids).

## Taxidermy

A harvest made here can be taxidermized or its skull mounted once, within 72 hours, in game or from the player's hunt page, for 10 em$ or 2,000 gm$ (facts file). Not for disqualified kills or carcasses that were picked up; skull mounts only for species with a skull. A kill mounted before the ammunition rule reached stored kills keeps its mount because it was paid for; `admin ethics` only flags it `kept`. The operator can list and undo mounts ([Admin API](#admin-api)).

## Loadouts

Loadouts are saved per account (store item 811 adds a slot) and applied at a hunt's start.

<a id="the-minimum-launcher"></a>**The minimum launcher.** The setting `min_launcher` (e.g. `0.52.0`) refuses to start hunts for older launchers (`launcher_too_old`); everything else keeps working. Before you raise it, post a [news](#news) item that names the version and links the Download page: an old launcher shows only a generic failed start, but still shows the news. Keep it at or below the version of the pinned Setup, or a new install cannot hunt ([deploy.md](deploy.md#the-pinned-setup)). A build without a version stamp is refused.

<a id="launcher-version"></a>**The launcher version of a hunt** is kept on the hunt. Starts and failed-at-load starts per version and day:

```sql
SELECT date(start_ts, 'unixepoch') AS day, COALESCE(launcher, 'none') AS launcher, COUNT(*) AS starts, SUM(end_ts IS NOT NULL AND last_seen IS NULL) AS failed_at_load
FROM expeditions GROUP BY day, launcher ORDER BY day DESC, launcher;
```

<a id="connection-of-a-hunt"></a>**The connection of a hunt** (`expeditions.connection`: `direct` or `kit`, and `connection_why`) shows who still uses the old setup; `review diagnostics` prints it.

## The store catalogue

The website and the launcher show signed-in players the store with today's prices and [sales](#store-sales) applied.

**The gm$ rate.** 1 em$ = 17 gm$, the catalogue's own rate, so everything the store sells can be bought with gm$ (the taxidermy services keep their own prices). The game's own store sells bundles for em$ only, because bundles are not in the reply that gives it gm$ prices; the website and the launcher sell them for both.

### An item's page

It shows capacity, contents, what fits, and which ammunition is permitted on which species. The table for event animals does not depend on the player or the hunt: a hunt on a reserve the event does not cover, or one decided before the event began, still permits normal ammunition on those species.

### Mission items and permitted ammunition

The **Mission Items** and **Permitted Ammo** pages of the website and the launcher are worked out from the mission rules, the store and the ammunition rule, the same way kills are judged, so there is no second copy of the game's data.

## Weapon families

A weapon family is one weapon type: its finishes and variants (`WeaponFamilies.cs`). A weapon that joins none has its own shooting skill, so after a catalogue or install change run `admin weapon-families` and read every weapon left alone. Its table holds real names: do not commit it.

<a id="one-shooting-skill-per-weapon-type"></a>**One shooting skill per weapon type.** A family shares one level and XP; achievements and statistics stay per item. `admin weapon-skills` folds rows saved before this rule. Run it with the server stopped, after `backup`, and rehearse on a copy first ([deploy.md](deploy.md#admin-commands-on-the-vps)).

## Weapons of a mission

An objective that names a weapon accepts its whole family (an operator's `Name (Finish)` only that item, [Overridden rules](#missions)); the other conditions still apply to the shot. `admin mission-weapons <folder>` writes the exact lists (real names: do not commit). The website and the launcher show the accepted weapons and where a named animal is placed; the game's own panel cannot, its reply has no place for a list.

## The launch map

The launcher's map shows the reserves, their start places and the player's own placed items, never another player's. A start that is unknown or belongs to another reserve opens at the reserve's first location, because the game crashes on a lodge of another reserve ([#1706](https://github.com/hunter-resurgence/hunter-resurgence/issues/1706)).

### A hunt at a tent

A player's own placed tent is a start like a lodge, and the host's tent is one for a player who joins. The hunt begins a few metres in front of it, because the game pushes a hunter standing on a tent out of its inventory area. No `Start at` objective is met at a tent.

## Range session

With `range_session` on (off by default), a player can start the game beside a lodge's shooting range with every weapon, scope and ammunition the store sells lent, to try them out. Leave it off until the launcher you give your players offers it. The range and the start beside it are the [facts file](#the-facts-file)'s `range`. Offline servers have none.

At the range there are no animals, no event and nobody to join, and **nothing of the visit is kept**: not the lent items, not a shot, a mission, a purchase or a photo. What the server still records is about the computer, not the player: the sign-in tokens, the addresses, the game's language, crash and problem reports.

- The range lasts as long as that run of the game. A hunt, a multiplayer game or a tutorial cannot be started from it; the player closes the game and starts from the launcher.
- A range session is not started while the player's hunt or hosted game is still running.

**Switching it off** takes effect at once for new starts; running range sessions go on until their game closes. `admin range` lists the sessions whose sign-in still works (a closed game's stays listed for up to 7 days), `admin range --end` ends them all and signs those games out.

**Before rolling back** to a server from before this feature, which does not know a range session and would keep what it sends: switch `range_session` off, then run `admin range --end`.

## Multiplayer

See [server/multiplayer.md](server/multiplayer.md#multiplayer).

## Licenses

With `all_licenses` on (the default) every player has every license without end, and the store sells none, nor a bundle that lists one. Animals the game marks unavailable stay so.

## Harvest gm$ bonus

`harvest_gm_bonus` multiplies the gm$ of harvests from `from` until `until`; scores, boards, missions and dog rewards are unchanged. Write running and coming periods in one list, read again without a restart ([Settings reload](#settings-reload)):

```json
"harvest_gm_bonus": [
  {"multiplier": 1.25, "until": "2026-11-27T15:00:00Z"},
  {"multiplier": 2, "from": "2026-11-27T15:00:00Z", "until": "2026-11-30T07:00:00Z", "name": "Harvest gm$ x2 weekend"}
]
```

Overlapping periods refuse the file. Write `from` for every period: one without it starts when the file is read, so a restart moves its start.

## Mission reward bonus

`mission_reward_bonus` takes such periods and multiplies the gm$ and em$ of missions and daily missions. Community missions only with `"community": true`, because one target pays many players at once; `"dailies_only": true` multiplies dailies alone. The 2026 Christmas event, on top of the daily rewards' +10 % per cycle:

```json
"mission_reward_bonus": [
  {"from": "2026-12-20T13:00:00Z", "until": "2027-01-10T23:00:00Z", "multiplier": 2, "name": "Christmas daily missions x2", "dailies_only": true}
]
```

- A mission is paid by the time it was completed, also when confirmed at a later start. Keep ended periods in the settings, or it pays ×1.
- The pages show completed missions and past days at the catalogue's amount, not what was paid; the wallet history has that.
- Write `from`: a moved start also changes what a late confirmation pays.

## Store items

<a id="store-items"></a>

The `store_items` block of `settings.json` sets an item's or a bundle's price and whether the store sells it. It is read again while the server runs, like [`store_sales`](#store-sales); `catalogue.json` is never written.

```json
"store_items": {
  "items":   {"1234": {"buyable": true, "em": 90, "gm": 1530}, "1235": {"buyable": false}},
  "bundles": {"56": {"em": 400}}
}
```

- The keys are ids. `buyable`, `em` and `gm` are each optional; what is left out stays as in the catalogue, and an entry taken out puts the original back. A bundle takes `buyable` and `em`: its gm$ price is 17 × its em$ price.
- `buyable: true` also shows an item the catalogue hides or marks as not for sale; it needs an em$ price of at least 1 (or, for an item without an em$ price, a gm$ one). `buyable: false` takes it out of the store; copies players own stay as they are and can be used (a Resume Streak card too), and the item stays on the permitted ammunition page and in mission needs.
- The highest `em` is 1,000,000, the highest `gm` 17,000,000.
- `em` without `gm`: the gm$ price is 17 × `em` only when the catalogue has no gm$ price either; otherwise the catalogue's stays.
- A block of wrong form (not a JSON object, a negative or fractional price) refuses the whole file, as for other settings. The catalogue refuses the block alone: an unknown item or bundle, a price of 0 for something for sale, no em$ price for something newly for sale, a service or another kind the store cannot deliver, a bundle with an item the catalogue lacks. Then at start the catalogue's own prices apply, and at a reload the last good block stays; the log says the key and the reason.
- `admin store-items [--check <file>]` prints the entries, in force or of a candidate settings file, with name, old and new values; exit 1 on an error. Under a changed item it also names each bundle holding it whose price the block leaves alone, and each reward or present gift of it with the gm$ it then pays.
- The reduction of a bundle's price for items the player owns is worked out by the prices in force and by the catalogue's; the smaller one applies.
- A sale takes its percentage off the new price.
- **The game's own shop** has no store page and sells no bundles: it is the trophy shot pose dialog and the small offers (tent, scent eliminator, face paint and the like), the items of the connect reply's `ingame_store`. Its connect sends the price charged now for an item the block changed (a sale taken off) and leaves out one not for sale; an item that list does not hold gets no offer there, also when the block makes it buyable. A sale on an item the block does not change is not in the list: the shop shows the price without it and the lower one is charged.
- A running game shows what it was sent when it started (one hunt per start); a purchase there is refused when the price rose since, also after a restart of the server. What was sent is kept with the account for its last two starts of the game (`extras`, `ShownStore.json`; no backup zip can bring it in), so each of two running games is judged by its own list; a third start drops the oldest, and that game, like one started under an older server version, is then charged the price in force. The refill of a feeder is not in the list: after a restart of the server a running game pays the refill's price in force.
- **On the website and in the launcher** a purchase is refused when the price rose since the page showed it, or when the item is no longer sold; a sale of a copy is refused when its amount changed.
- A restored copy sells by the catalogue's gm$ price or a lower one in the block, never a raised one. Presents and rewards for something owned already follow the item's new regular price, never a sale price.
- A [random sale](#store-sales) picks from the catalogue as it is: its picks stay when a price changes. An item made buyable here is not picked, and one taken out may be picked and then shows no sale.

## Price refunds

When a **regular** price goes down (`store_items`, or a new `catalogue.json`), the server pays the difference back by itself to whoever bought the item or bundle in the 14 days before, in the currency paid, with an inbox message and a wallet line. A sale refunds nothing, and a later sale back pays by the reduced price.

**Before you save a lower price, look at the dry run** of the copy that holds it. It writes nothing:

```
SERVER_SETTINGS=<the copy> admin price-refund
```

Per item and currency it says how many accounts get how much; `--accounts` adds the account numbers. A bundle's difference is paid by what the pieces still held cost when it was bought; of a bundle bought before this feature, only pieces that can still be told apart count. It also counts older purchases of part of a bundle, which get nothing. An account whose payment fails is named in the log and tried again; the others are paid.

- **A price cut to less than half** (100 to 49, not to 50) is taken for a typing mistake: nothing is paid, and the log and `review_webhook` say so. Correct the price and the refund is gone. If the price is meant, `admin price-refund --apply` pays it, down to the price then in force. The price is charged to buyers from the moment you save it either way.
- **A held-back cut that nobody starts stays unpaid**; you are alerted once. A later smaller cut pays by itself only its own step, from the price just before it; `--apply` pays the rest. No piece gets more than what was paid above the lowest price.
- **A purchase made before a restore that replaced the wallet** is not refunded into the new one.
- **A banned or locked account** gets nothing. After an unban or unlock, `admin price-refund --apply` pays it; a second run pays nothing twice.
- A cut made **before the server first started with this feature** is not paid by itself. `admin price-refund --cut <time> --items <id,id>` shows what the 14 days before that time get, down from the catalogue's price to the one in force; `--apply` pays it once. It refuses an item whose price in force is not below the catalogue's.

## Store sales

`store_sales` puts things on sale ([`store_items`](#store-items) changes the regular price). A sale is fixed (`items`, `bundles`) or a random pick, optionally tied to a seasonal event or harvest bonus:

```json
"store_sales": [
  {"name": "Black Friday", "from": "2026-11-27T15:00:00Z", "until": "2026-11-30T07:00:00Z",
   "percent": 25, "currencies": ["em", "gm"], "items": [123, 456], "bundles": [9]},
  {"name": "Daily deals", "event": "halloween_2026",
   "random": {"count": 8, "percent": [10, 40], "every": "24h", "categories": ["weapons", "ammo"], "min_price_em": 50, "exclude": [791]}}
]
```

`currencies` defaults to em$ only; two sales of an item never add up: the larger discount applies. A mistake refuses the whole list and the old sales stay. `admin sales` previews the picks and prices.

- Do not change a random sale's name or filters, or the catalogue, while its period runs: the items on sale change at once and the recorded history is then wrong.
- A gm$ sale shows on the website and launcher, not in the game's store (em$ discounts only), though a game purchase is charged the sale price.

## Unlimited ammunition

With `unlimited_ammo` on (the default) ammunition never runs out and is not sold. So at each start of a hunt, and when a weapon is bought, the server gives a box of every ammunition that fits an owned weapon. It also fills an equipped weapon's empty ammunition slot, because a shot from an empty slot closes the game.

## Ownership limits

A player owns as many copies of an item as he can use at once: one of each weapon, clothing piece, upgrade or pose; several scopes, placeables and consumables (`own_limits` in [the facts file](#the-facts-file)). Purchases, restores, claims, the start kit and admin grants apply it.

<a id="bundles"></a>A bundle gives each item only up to its limit and drops in price by the share already owned.

### The pass at start

The first start of a database with this rule removes every copy over the limits, once, with no refund. The server takes no backup: copy the database before the deploy that brings it. You put a wrongly removed copy back by hand from `own_limit_removals`; there is no command.

## Unlimited fuel

With `unlimited_fuel` on (the default) fuel is free and not sold. A vehicle owner gets one 100-unit pack in the lodge, because the service refills but does not create fuel.

## Buying from the website

The website and launcher sell at the store's prices, sales and limits, for em$ or gm$.

## Selling back

So that a beginner's mistake is not lost for good, a player can sell an unused copy for 40 % of what it cost (a restored copy: of its gm$ price). No time limit, no undo. Equipped or placed copies, ammunition, consumables, licenses, lodges, the start kit, gifts and anything during a hunt cannot be sold.

Items you put into an account by hand (SQL; no command copies items) need `admin mark-restored`, or the player cannot sell them. Older bundle purchases: `admin backfill-bundle-shares` ([Admin commands](#admin-commands-lock)).

## Sign-in and tokens

See [server/sign-in.md](server/sign-in.md#sign-in-and-tokens).

## Session guard

See [server/sign-in.md](server/sign-in.md#session-guard).

## A player's own rename

Players rename themselves under Settings, once per `rename_cooldown_days` (30; the first is free). The old handle stays reserved for its owner that long, also after `admin rename`, but old profile links stop working. A rename is refused during a hunt, for banned accounts and while a claim or an uploaded backup waits; a [held](#operator-holds) account's waits for you.

## Steam licence

The game is no longer sold on Steam, so the launcher says whether the player's account already has the licence (needs `steam_web_api_key` and `steam_app_id`). Steam answers nothing when game details are private: that is `unknown`, not "does not own it".

## Referrals

A new player enters a friend's code once, within 72 hours of signing up, and gets the welcome reward. A recruit qualifies after 2 hours of play and 10 more hunterscore. The recruiter is paid at tiers of counted recruits, with a separate milestone for those who linked Discord; at most 5 are counted a week, and never one who shared a device with him. A Discord invite is not a referral.

The `referral` block (read without a restart) sets these limits and `recruit_reward`, `tiers`, `discord_milestones`, `extra_recruit_reward` and `extra_discord_reward`. No reward is set by default. An item the player already owns to its limit is paid as its gm$ price.

<a id="refused-block"></a>A block the catalogue refuses is logged: at start no reward is in force, at a reload the old block stays.

- Second accounts are cheap (one per Steam id), and the weekly cap is the only brake on the unlimited `extra_*` payments: pay them in gm$ and em$, not items.
- A reward set or raised later pays only later milestones. For earlier ones run `admin referral pay-qualified`, read the dry run, then `--apply` (`pay-welcome` for welcome rewards).
- A tier added above recruits already paid as extras pays nothing for them: pay a difference by hand.
- A dropped entry (ban, `admin referral revoke`) is skipped by `pay-welcome` for good, also after an unban: pay by hand.
- `admin referral take-back <recruiter> <recruit>... [--keep-rewards] [--keep-step <n>]... [--apply]` is for recruits that were second accounts, paid ones too (run without `--apply` first). Nobody is banned.
  - Their entries stay, cancelled: they enter no other code, their own codes take nobody and pay them nothing.
  - A step comes off his record only when one of them had counted when it was paid and his other recruits do not reach it. It is paid again only when other recruits reach it. Name all of them in one command: split over several, less may go.
  - The dry run marks a step that goes but was paid late: if a real recruit deleted his account or unlinked Discord since, it may be his. `--keep-step <n>` (repeatable) spares the step at n recruits, tier or Discord milestone, for good.
  - Taken back, only as far as the records prove it; the rest is let go, and the dry run names it with the reason, to decide by hand:
    - A reward item only when nothing else can have given him a copy of it (start kit, purchase, other reward or present, restored backup).
    - Steps paid in the same moment (or with his welcome reward) only when all of them go.
    - em$ and gm$ never below the lowest balance he has had since just before the first of those payments.
    - For what is still missing, what he bought after that first payment, newest first, at the price paid and never more than is missing.
  - His inbox names what was taken. `referral_takebacks` keeps the changed items, purchases, lodges and Steam marks as they were and the numbers of the wallet rows, to put them back by hand. `--apply` is refused while he is locked or being deleted, and, unless with `--keep-rewards`, while he is in a hunt.
  - `--keep-rewards` cancels the recruits and takes nothing; his inbox says he keeps what he got: the steps paid by then are his for good and are not paid again. A hunt does not delay it; a locked or deleting account does.
- Deploy a server with `referrals.welcome_ts` before first setting `recruit_reward`, and never roll back past it afterwards, or recruits are paid twice ([deploy.md](deploy.md#rollback)).

## Daily links

The Rewards page shows up to 10 of the operator's links, each paying once per account and UTC day; hidden until `daily_links` is set. The server cannot know what a player does there, so the reward is for opening the link from our page: nothing may ask him to follow, star, like or sign in.

```json
"daily_links": [
  {"key": "website", "url": "https://example.com/", "label": "Example website", "reward": {"gm": 50}}
]
```

Keep `key` stable; claims are recorded under it. The operator pays 50 gm$. Do not reward limited items: once owned, each claim pays their full gm$ price. Only a click claims; a middle click does not, which is accepted.

## Donate

Donations support the operator personally and give nothing in the game. Set `donate_btc`, `donate_eth`, `donate_sol`, `donate_ltc` or `donate_kofi`; the page is offered after `donate_min_hours` (12; 0 is off) of play here.

## Discord Linked Roles

Linking a Discord account pays 5000 gm$ and 250 em$ once ever, per hunter and per Discord account. The link is one to one, and only Delete my data removes it, so a wrong link stays. Set-up: [deploy.md](deploy.md#discord-linked-roles).

- The role-connection metadata is registered once outside the server (`key: "hunterscore"`, `type: 2`): do not rename that key, and do not use that application's bot token.
- Discord shows the Verification URL only because a server role ("Linked") requires the connection; without it the profile box does not show.
- "Verified hunter" and "Veteran" are normal roles given by a second application, the role bot (no gateway intents), because bots cannot give linked roles. Its token is the only bot token the server holds, so it also works the bug forum. A role removed by hand returns within 10 minutes.
- Tokens are sealed with `<db>.jwtkey`, which `backup` does not copy. Keep it with the database, or tokens and the record of paid rewards are lost.

## Bug bounty

A player who reports a bug in the Discord forum #bug-reports is paid when the issue made from it is closed as completed, by its priority label, through a repository webhook. It needs Linked Roles and the role bot.

A payment needs: the issue body starting with `Discord report: <thread link>`; a thread older than the issue; its owner linked, not banned or locked, not in `skip_reporters`; one priority label with a reward and no `no-bounty`; opened and closed by logins in `closers`. One thread and one issue pay once.

- `exploit` (a private report of duplication, cheating or others' data) is paid by command only, with `--no-thread`, under the number of the fixing issue or pull request.
- By hand: `admin bounty pay <issue> <Discord id or handle> <level> (--thread <id> | --no-thread) [--apply]`; `admin bounty list`. For a forum report always give `--thread`, or a later issue on that thread pays again. `--quiet` is for corrections.
- **GitHub does not resend a failed delivery.** The log says so: resend it from Recent Deliveries (3 days), later pay by command.
- If the bot's thank-you post fails, the payment stands: write it by hand.

Set-up, in this order:

1. Create the label `no-bounty`.
2. Give the role bot View Channel, Read Message History, Send Messages in Threads and Manage Threads on the forum (the last even without `rewarded_tag`, or archived posts stay open).
3. Deploy with no `bug_bounty` block.
4. Rehearse on a copy of the live database (a staging server refuses the block). Leave `cloudflare_api_token` and `cloudflare_zone_id` out, or the copy changes the real [IP bans](deploy.md#restore-ip-bans). Use a throw-away forum post, since the real bot writes in it; leave out `rewarded_tag` to skip the tag.
5. Put the block in the live `settings.json`: `levels`, `repository`, `forum`, `closers`, `skip_reporters`, a long random `secret`, optionally `rewarded_tag`.
6. Create the webhook **last**: `https://<site>/hooks/github`, `application/json`, the same secret, only Issues. Its ping answers 200 `ignored`.
7. Close a throw-away issue as completed and read the log.

## Import a backup zip

See [server/restore.md](server/restore.md#import-a-backup-zip).

## Upload a backup zip

See [server/restore.md](server/restore.md#upload-a-backup-zip).

## Problem reports

When the game fails, the launcher sends a zip ([launcher.md](launcher.md)). Triggers: `manual` (the button), `nowindow`, `exitcode` (not 0), `short` (under 60 s with no clean quit), `patch` (the game file could not be patched, so the game was not pointed at the server). Kept 30 days (longer for banned or held accounts), for you only: `review reports`, `review reports <reference> <file>`, `review diagnostics <account>`.

## Crash reports

The server stores the game's errors and abnormal ends for known accounts, without paths, device or user; 200 per account and kind, 30 days (longer for banned or held). Anyone can forge one for any account, directly or through the website host, and push real ones out; only the edge rate limit caps it ([deploy.md](deploy.md#the-games-direct-host)).

## Network logs

Providers in some countries cut connections to the server's Cloudflare host: starts that never connect, black in-game pages. To measure it each hunt records country, network number, IP address and longest heartbeat silence. The addresses an account signs in and plays from are kept as well, for the IP bans.

**Add the Cloudflare rule that sets `X-Client-ASN` before the server reads it** ([deploy.md](deploy.md#the-network-number-header)), for every new zone too, or visitors can write any value.

`admin traffic [--country XX] [--since <time>] [--gap <seconds>]`: a provider problem shows as one country's `failed %` and `heartbeat gaps` against the others'. A hunt silent for 120 s is closed, so gaps mostly show silences the game recovered from; longer cuts show under `no disconnect`.

**Privacy promise.** Addresses are kept 14 days at most (longer for banned, locked or held accounts). Alerts in the review channel hold addresses too (held accounts, session alerts), and stay until you delete them. The privacy page says IP addresses go three months at most after their last use unless kept for security; with bucket backups an address lasts about 22 days. Check that sum before keeping anything longer. A local copy not proven to be in the bucket is never deleted, and `pre-*`/`post-*` copies have no age limit: remove hand-kept ones before 75 days ([deploy.md](deploy.md#old-copies)). Deleting an account does not reach backups.

## IP bans

A banned player can return with another Steam account from the same connection. An address ban keeps it out, in the server and, with `cloudflare_api_token` and `cloudflare_zone_id`, at Cloudflare.

```
admin ban-ip --list <ip|cidr>      # preview, writes nothing
admin ban-ip <ip|cidr> [reason]    admin unban-ip <ip|cidr>    admin ban-ip --list
admin ban <account> [reason] --with-ips
admin ban-ip --sync                # reconcile Cloudflare
```

IPv6 bans the /64. Too wide, private or shared (CGNAT), Cloudflare's and proxy ranges are refused.

- **Preview first.** More accounts than the player's own mean a shared address (mobile or CGNAT looks like a home): then ban the account alone, or a narrower range. A ban cuts everyone's running hunt at the next heartbeat.
- `--with-ips` shows no preview: list addresses with `review diagnostics <account>` and preview each.
- Unbanning does not restore website sessions the ban ended; game tokens work again.
- After adding to `trusted_proxies`, run `ban-ip --list`: a ban holding the new entry is not enforced at all. Ban the other parts separately and lift the old row.

Cloudflare takes single addresses, IPv4 /16 and /24 and IPv6 /32, /48, /64; other ranges are banned in the server only. A Cloudflare failure never lifts the server's ban.

## PC bans

A banned player can return with another account on the same PC. A PC ban refuses the PC by its launcher's [device key](server/sign-in.md#device-key). It is a step of its own: `admin ban` and the other bans never ban a PC.

```
admin ban-device <account> [reason]                                   # preview, writes nothing
admin ban-device <account> [reason] --apply --expect <check code>     # as the preview prints it
admin ban-device <account> [reason] --only-key <key>                  # one of the PCs alone, preview or with --apply
admin ban-device <account> [reason] --with-linked                     # also what is reached through others, preview or with --apply
admin ban-device --list
admin unban-device <key>                                              # 8 characters or more
```

- **Preview first, and read every account.** A PC can be shared (a family's, an internet cafe's): the ban takes every account that used its key. The launcher keeps one key per Windows user, so another Windows user of the same PC is not in the list and stays free. The list is each device key the named account used and every account that used one of them. An account whose ban was lifted before shows the date: `--apply` bans it again. `--only-key` narrows the list to one PC.
- **Reached through others, not included.** The preview shows separately the other keys of those accounts (a friend's own PC) and who used them (`found through account ...`), one step and no further. They are not banned. `--with-linked` takes them in.
- **The check code** is made of the keys and accounts the command would ban with its switches. `--apply` bans the listed accounts as `admin ban` does, with the same reason, and the listed keys, in one step, only while the code still fits: otherwise it changes nothing, and you preview again. A key or an account banned before keeps its time and reason.
- A key is shown by 12 characters and named by 8 or more that fit one key alone.
- A banned key is refused at the launcher's sign-in and at its device proof. With `session_bind: off` only the sign-in refuses it, and sessions that are open go on. An account that is refused only for the PC (a friend signing in) is not banned: it goes on elsewhere, and the operator gets one alert per account, key and ban. Its player reads that the account is locked, but `admin lock --list` doesn't show it: look in `admin ban-device --list`.
- `unban-device` lifts the PC's ban only: its accounts stay banned until `admin unban <Steam id>`, and it lists them. `admin unban` and `POST /admin/unban` lift the account only, and say when a PC of it is still banned (of a deleted account: a PC banned in the same step).
- A banned key stays for as long as its ban, also after its accounts are deleted.

## Archive claims

A signed-in player may claim the profile the operator's archive holds for him, since players can no longer make backups ([ADR 0008](adr/0008-archive-claims.md)). The archive is one SQLite file (`archive_db`, default `<data_dir>/archive.db`), read only and served by no route; no file, no claims; no restart. Format:

```
meta(key, value)                                  -- 'format' = '1'
player(uid, handle, hostname, hunterscore)        -- hostname = the handle in lower case, unique: the lookup key
reply(uid, path, endpoint, params, status, body)  -- the replies a public-mode backup zip of that player would hold, file by file
```

- 5 lookups a day, one claim per account ever (a rejected one counts).
- Below 10,000 hunterscore a claim is restored at once; it waits for you from 10,000, when another claimed the profile, or when it or the account is held.
- An account that has played must confirm the overwrite. A deleted account's Steam id waits 24 hours; a Steam ban survives a delete.
- A claim replaces items, achievements, trophies, lodges and loadouts; what was done or won here stays, and over the account's own restored backup it only fills gaps.

`review list`, `review approve c<id> [--keep-handle]`, `review reject c<id> [reason]`; `claim <account> <archived handle or uid>` restores at once.

### Revoking a restore

The operator prefers an occasional wrong restore that he can undo over blocking honest players. Usual case: someone read an archived name in a video and claimed it, and the real owner can prove it is his.

`admin revoke <account> [--delete] [--force] [--apply] [reason]`

Read the dry run (no `--apply`), then `backup`, then apply. An account that played since the restore, or also restored its own backup, needs `--force`. Without `--delete` it returns to a new account's profile, the archived profile is free again and the reason reaches the player's inbox; with `--delete` no reason is kept, so tell him.

## News

Feed posts live in the server, so they need no release:

```
admin news add --title "…" --body-file post.md [--link URL --link-text "…"] [--picture file.jpg | --picture-slot name] [--at ISO] [--until ISO] [--pin] [--discord]
admin news list | edit <id> … | hide <id> | lang <id> <code> --title "…" --body-file post.md
```

The text is English, `lang` adds translations; the body is simple Markdown, never HTML. Pictures (JPEG, PNG, WebP, 5 MiB) are not resized: use 805×380. `--discord` needs `news_webhook` and no later `--at`. Files must be readable in the container (`/srv`), or pipe the body in:

```
cd ~/web && docker compose exec -T server dotnet server.dll admin news add --title "…" --body-file - --pin < post.md
```

## Content packages

Archive pairs in `<data_dir>/content/` go to the launcher and the game ([launcher.md](launcher.md#content-packages)). The server only serves them: the list is signed offline, so a stolen server cannot make a launcher accept a file. Steps: [deploy.md](deploy.md#the-content-packages).

With `content_sign_in` (default off) only a signed-in player who is not banned or locked gets them ([before you switch it on](#settings-a-community-server-should-decide)). `admin content-counts` shows downloads per day. A harvest of a seasonal or add-on animal records which published list was live (see [Client-side species](server/lodges.md#lodges-and-trophy-visibility)), so keep old `list.json` files.

## Closed part

The launcher's game core can load a closed file of fixes beside it. A launcher may add `closed` (`ran`, `missing` or `failed`) to `POST /auth/species_content`. The server keeps numbers only, per UTC day and launcher version (from the `User-Agent`), for 90 days: no account, player or address. Another value, or a request without a launcher version, is not counted. The launcher normally sends it once a day, so the numbers are about PCs per day; the server cannot check that. `admin closed-counts` prints them, newest day first:

```
{"day":"2027-01-15","launcher":"0.90.0","ran":12,"missing":1,"failed":0}
```

The counts are in the table `closed_days`, made at a start; the database schema number is unchanged, so an older server runs on the same database, and ignores the table and `closed`.

`closed_value_file` of `settings.json` names a file with a value for the closed part: at most 1 MiB, outside `data_dir` and the folders the server serves (a relative path counts from the settings file's folder). Replace it by renaming a new file over it; the running server takes it within 10 seconds. While the setting is set, `POST /auth/launch` gives a form with `closed_value=1` the value as `closed` (base64), and answers a launcher without that field with `launcher_too_old`. While there is no value, a start goes on without one, a join counts as without content, and the server raises one alert. Removing the setting takes all of this back within 5 seconds. `admin closed-value` asks the running server, through its [admin listener](deploy.md#admin-listener), for the size and SHA-256 of the value it holds and the starts without one per day (table `closed_value_days`, kept 90 days; an older server ignores it).

## Operator holds

A hold delays and watches; it never refuses or bans.

```
admin hold-profile <archived name | uid> [reason]        admin unhold-profile <...>
admin hold-account <account | Steam id> [reason]         admin unhold-account <...>
admin hold-note <account> "<text>"    admin hold --list    admin hold --report <account> [--days N]
```

A ban (`admin ban`, `ban-device`, the admin API) also holds the account's archived profiles: the one it restored or claims, the one of its user id and that of a backup zip restored or imported onto it; a profile that only has its name is printed for you, not held. `admin unban` releases those holds and hand-written ones with the reason `banned account <id> <name>`, never another hold. While the ban stands, a waiting claim of such a profile says in `review list` and `review_webhook` whether the banned account restored it or only claimed it, unchecked; the player sees what any held profile shows.

A held profile's claims wait for you. A held account's claims, renames and uploads wait; its addresses and reports are kept; sign-ins, starts, lookups and hunts alert `review_webhook`; as a recruiter it is paid nothing and it is not counted as someone's recruit, but it still gets its own welcome reward; it gets no trophy feed posts. Otherwise it plays as usual and sees nothing special. Those Discord messages hold addresses and stay until you delete them. After `unhold-account`, run `admin referral pay-qualified` (dry run, then `--apply`) for the referral steps it reached meanwhile. A hold follows the Steam id, so it survives a delete. Decide renames with `review approve|reject n<id>`.

Flags on a held hunt are hints, not proof. *Harvests per hour* fires for a hunt of 20 minutes or more, with at least 20 server hunts on the reserve (also 20 minutes or more, last 14 days, no held, banned or locked accounts), above their 95th percentile. The other rules are in `HoldReport.cs`.

## Account locks

A lock freezes an account (dispute, legal request, takeover): no sign-in or play, others find no such player, nothing is deleted. It follows the Steam id.

`admin lock-account <account | Steam id> [reason]`, `admin unlock-account <...>`, `admin lock --list`

`unlock-account` also opens an account that a start reports as `⚠️ Account closed with no delete order` ([Delete my data](server/restore.md#what-a-delete-keeps)).

After an unlock, what was skipped is not paid by itself: `admin referral pay-qualified` and `pay-welcome`, and `admin bounty pay` for bounties the log shows skipped. A locked contributor gets no event prize: unlock before `admin event-prizes`, but never just for the prize of a taken-over account.

## Discord alerts

`review_webhook` gets what needs you (waiting uploads, claims and renames, problem reports, backup and settings failures, suspicious sessions); `signup_webhook` gets new accounts and restored claims. With error tracking on, review alerts are also events there, without their details.

## Error tracking

With `sentry_dsn` set, the running server reports failures to Sentry ([deploy.md](deploy.md#error-tracking)). Events hold no messages of exceptions, headers, cookies, bodies, addresses or Steam ids. Keep retention at most 90 days and IP storage off, as the privacy page says three months. The game's crash reports are never forwarded.

## Behind a reverse proxy

The game routes by host name, so the forwarder puts it in `host_header` (default `X-Game-Host`), believed only from `trusted_proxies`.

## Anti-cheat service

With `attestation` `observe` or `enforce` and an `attestation_service` address, an online server talks to a closed anti-cheat service. It gets keyed hashes, never account or Steam ids or tokens (`admin player-ref --hash` says who one is). Modes and commands: [server/anti-cheat.md](server/anti-cheat.md).

### Anti-cheat decisions

The service decides on hunts, solo-only players and harvests a game brought to others. Decisions are stored in both modes but change what players see only in `enforce`.

#### What a decision changes

| Decision | Others | The player himself |
|---|---|---|
| shadowed hunt | its harvests and figures leave boards, competitions, events, feeds, galleries and profile | sees them as before, keeps his own event prize |
| held hunt | stays on the boards; its trophy post waits and the prize dry run names it | no change |
| left-out brought harvest | off others' boards, galleries and counts | stays on the shooter's views |
| solo-only | nobody can join a game he hosts | joins no game |

Missions, referral rewards, achievements and wallet are unchanged. `admin brought-harvests <ref>` lists a player's brought harvests (`<ref>`: his value in the anti-cheat service's calls), `admin restore-brought <ref>` puts them all back.

## Picture commands and the running server

Commands that write or delete pictures or accounts run inside a running server, which needs a listener marked `"admin": true`; without one they change nothing. With the server stopped they run on their own. The data folder must be a local file system. If the server stops during a restore, check the account afterwards.

A data folder has one server at a time. A second `serve` on it, such as `dotnet server.dll` without a command in a running server's container, ends with one line that says so and lists the commands, and changes nothing. The server holds `one-server.lock` in the folder for this (and `server.lock` for the commands above). Both holds end with the server's process, however it ends: nothing to delete before the next start.

## Admin API

`/admin/*` and Swagger (`/swagger`) are for a person at the server's machine: `localhost`, an `"admin": true` listener, a loopback peer and no proxy headers, else 403. Give it its own listener, not the proxy's, and use an SSH tunnel.

`admin rescore [--account <a>] [--kill <id>] [--apply]` scores stored harvests with today's rules and pays what was never paid; it takes nothing back. Dry run without `--apply`; take a [backup](deploy.md#backups) first.

## The ammunition rule on stored kills

`admin ethics [--account <a>] [--apply]` judges stored kills by today's ammunition rule: newly unethical ones lose score and board places, newly ethical ones are scored and paid; paid gm$, mounts and trophy shots stay. Compare the dry run's `disqualify` and `unscored` lines with a reference list, then apply with the server stopped, after a backup; one `--account` can be applied [beside the running server](deploy.md#one-account-beside-the-running-server). `admin ethics list` shows flagged kills.

## Tests

`dotnet test --project server/Server.Tests -c Release`: no network, temporary folders only. Trait `Category`: `Integration` is several real components together (an in-process HTTP request with real storage, a command on a real temporary database), `E2E` one whole player flow over HTTP against a started server; unit tests have none. Run one with `--filter-trait "Category=E2E"`. Tests that change process-wide state go in the `ProcessState` collection.
