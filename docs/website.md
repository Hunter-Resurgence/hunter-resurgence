# Website

For contributors who want to know what the website is and how it fits together, and for the operator who runs it. Players: see the [player guide](guide.md).

`src/Web/` is the community website: a Blazor Web App with interactive server rendering, so it needs JavaScript. Its pages and theme are in `src/Ui/`, the library the [launcher](launcher.md) uses too; the website adds the host, the language switch and the development switches. Code that talks to the server is in `src/Services/` (mocks in `src/Services/Mocks/`).

## State

The screens follow the original website screen for screen (theme, places, navigation and English texts; French uses the original French).

- With `SERVER_URL` set (the live site), the data is the community server's: sign-in, store, inventory, profiles, leaderboards, wallet, missions, friends, messages, restore, "Delete my data", rewards, donate and news. Pages with no source on the server (bank, invite friends, welcome, community league, help's guide, video and community-site tabs) are not offered. What the live site does not do yet is in [deploy.md](deploy.md#known-limits).
- Without it (development, CI), every page is the **mock**'s: fixed, fictional data, and its actions do nothing real. The mock starts signed in as a fictional hunter (`Hunter01`); sign out to see the public site. Its Steam button signs in at once.
- The pictures are not in the repository: each is a labelled box unless the operator supplies the file ([images.md](images.md)).

The website and the launcher have the same pages except these: the launcher alone has the dashboard, the launch map (where a hunt starts), the games list, hosting and joining (a game runs on the player's PC), tutorials, game settings, the game check and problem reports. The website alone has the download page.

Every page of the website with the main layout shows a "Work in progress" banner.

## Sign-in

With `SERVER_URL` the website signs players in through the server's Steam sign-in. The two share one domain behind a reverse proxy: the server's `web_host` setting must be that domain, the proxy sends the server's own paths to the server ([`deploy/Caddyfile`](../deploy/Caddyfile)), and the website's server calls the server over `SERVER_URL` ([deploy.md](deploy.md#the-community-server)). What is the server's is in [State](#state).

- There is one way in, "Sign in with Steam". **One Steam account is one hunter account**: a second Steam account is a new account.
- A new Steam account picks its hunter name once, on a page the website and the launcher share. With an archive of the original's profiles it can also look up an old hunter name ([Restore and your data](#restore-and-your-data)). Continuing accepts the Terms of use.
- A banned or locked account is told so without a reason (the operator's reason is private); a locked account is told to contact the operator on Discord ([account locks](server.md#account-locks)). Both pages show the operator's Discord invite when one is set.
- The session cookie lasts as long as the player keeps coming back: the server ends a session 30 days after its last use. If the server cannot be reached at sign-out, only that tab is signed out.
- The website does not follow redirects from the server: it sends the session cookie itself, and a redirect could send it to another host.
- The pages of the sign-in change no state: they draw forms that the browser posts to the server, which keeps the cookies and the CSRF check.

## Signed-in players only

A visitor who is not signed in sees what the game is and how to get it: the news, download, help (its support tab), the terms and privacy pages and sign-in. Everything else (store, profiles, hunts, score sheets, leaderboards, competitions, missions, messages and so on) shows a sign-in prompt, and after sign-in the same address shows the page. The server enforces this for the data too ([server.md](server.md#public-reads), [ADR 0010](adr/0010-players-data-for-signed-in-players-only.md)).

Profile and hunt reads are limited per player ([server.md](server.md#read-limits)). After a refusal, every tab of the website, or every page of the launcher, waits for the time the server names.

## Restore and your data

These need the community server. The restore page lets a player either upload the zip the backup tool made, or, if the server keeps an archive of old public profiles, claim an old hunter name. Upload rules and operator review: [server/restore.md](server/restore.md#upload-a-backup-zip).

- **Nothing is restored automatically**: every accepted zip waits for the operator. A backup can be restored once, at most 1 GiB. The restore replaces the items, wallet, statistics, achievements, trophies, lodges, loadouts and missions; hunts played here stay, as do items bought, won or given here and trophies won here. No skill is lowered: each keeps the higher value.
- **Claiming an old profile** replaces items, achievements, trophies, lodges and loadouts; the wallet, the missions, items bought, won or given here and trophies won here stay, and skills keep the higher value. After a restore of your own backup a claim replaces nothing: it only adds what the backup lacked. One claim per account, and 5 name searches a day. The operator checks a big profile, one someone else already claimed, or one where the profile or the account is on hold ([server.md](server.md#archive-claims)). The old profile has no loadouts or missions.
- **Trophy shots** saved on the player's PC can be sent from the restore page; an operator checks each before it shows ([server.md](server.md#local-trophy-shots)).
- **Delete my data** is on the restore page. It closes the account at once and deletes it for good in the minutes after, after a warning; some records can stay ([server/restore.md](server/restore.md#what-a-delete-keeps), [anti-cheat decisions](server.md#anti-cheat-decisions)).

`/your-data` ("Privacy Policy" in the footer, there is no other privacy text) and `/terms` are public. `/your-data` says in general terms what is kept, why, who helps to run the service and for how long; keep it short and true on every server configuration. What it says about appeals against a ban or a locked account is a promise kept by hand or by a tool outside this repository: change the text before keeping more or longer. The [terms](../src/Ui/Pages/TermsOfUse.razor) say the service is free, unofficial and provided as is, set rules of conduct, and let the operator suspend or ban accounts that break them. The footer also links the repository as "Hunter Resurgence © yinyin99": [README](../README.md#disclaimer-and-license) makes keeping it an additional term of the licence (AGPL-3.0 section 7(b)), so copies and modified versions keep it.

## Messages

Messages go between friends only, and the server refuses others, so there is no "only friends" setting. A player can send 30 messages in 10 minutes, block a partner (a message to someone who blocked you looks sent) and report a message to the operator. The server's notices and the conversations a backup restored (whose partner has an account here) are listed too ([server.md](server.md#messages)).

Friends can be searched by name, at most 30 searches an hour ([server.md](server.md#friends)). The messages and friends pages show only the signed-in player's own.

## Profiles and hunts

Profiles, hunt pages, score sheets, leaderboards and the hunting statistics show what the server has ([public reads](server.md#public-reads), [leaderboards](server.md#leaderboards-and-seasons)). Things to know:

- A hunt in progress is shown with what it has made so far. A restored hunt shows its backup's antlers, achievements and collectables per type; a kill of a restored hunt has a score sheet only if the backup held its page.
- A shared gallery picture's link can be opened by anyone who has it, signed out too, and stops working when the photo is deleted. Another player's gallery can be viewed, not downloaded or shared.
- **Download gallery** (your own, as a zip) takes as long as the server needs to make the file: the website and the launcher wait up to 2 minutes for it, then pass it to the browser as it arrives. That has no time limit while bytes keep arriving: a download that gets nothing for a minute, or whose connection is cut, fails and saves no file. The block above the pictures shows meanwhile how long the file has taken or how much of it has arrived, then that it is saved or that it failed, with a button to try again.
- A photo of a harvest with a score sheet links it from its caption, and has a button to it beside the other buttons in the picture viewer.
- A player can taxidermize their own harvest for a limited time after it (72 hours; harvests made before the day taxidermy went live on this server share one window, which ends 72 hours after that day). The dialog points to the trophy lodge in the game, because the website has no lodge editor.
- The player can rename themselves; the first change has no waiting period, later ones do, and the old name stays reserved for a while ([server.md](server.md#a-players-own-rename)). A rename is refused while a hunt is open, while a claim or an uploaded backup waits for the operator, and for a banned account.

<a id="harvest-card"></a>**Harvest card.** The viewer of a trophy shot can draw a card with the kill's facts over the picture; the stored file never changes. A player sets up their card once and it follows the account. They can also turn off posting their shots to Discord ([server.md](server.md#trophy-feed)).

## Hunting statistics

The page `/statistics` shows a signed-in player where hunting pays and what changed it: the reserves and species by gm$ per hour over the last 7 full days, each one's figures over time, the marked changes with the 7 days before and after them (the day of a change made during a day counts on neither side), and when people hunt (the last 28 full days). It is in the menu as "Statistics"; Competitions and Leaderboards share the menu's "Rankings" list. The old address `/leaderboards/hunting` forwards to it.

The figures are the server's ([server.md](server.md#statistics-over-time)). A figure from fewer than 5 hunters is not shown and leaves a gap in the line. The titles of the changes are the operator's, in English. With a server too old for daily figures, the page shows the totals since it opened.

## Missions

The missions are the player's own from the server ([server.md](server.md#missions)), with a daily streak ([streak](server.md#the-streak)). Single-player missions count in solo hunts only.

In a multiplayer hunt the named animal of a mission appears for a guest only if the host has that mission open, because the host's game creates the animals.

The **Mission Items** and **Permitted Ammo** pages rebuild two tools the community made for the original game, with this server's live data ([server.md](server.md#mission-items-and-permitted-ammunition)).

## Discord Linked Roles

A signed-in player who has not linked yet is offered "Link Discord" on the website and in the launcher. The server does the linking and rewards it once; the rules and the operator's setup are in [server.md](server.md#discord-linked-roles) and [deploy.md](deploy.md#discord-linked-roles).

The box with the hunter score on the player's Discord profile is under "Apps" of the full profile and appears only after the player has claimed the linked role once in Discord (server menu, Linked Roles).

## Donate

A player can support the operator by cryptocurrency or Ko-fi. **A donation gives nothing in the game or on the site** and cannot be refunded; the page says so before anything else, and shows no costs. It is offered once the player has played `donate_min_hours` on this server (default 12, `0` hides it for everyone) and at least one way to donate is set ([server.md](server.md#donate)).

## Rewards

The Rewards page shows what a signed-in player can earn outside hunting: daily rewards, a field for a friend's referral code, referral levels and the next recruit.

## Daily rewards

The operator's own links, each opened once a day for a small reward; the next one is at 00:00 UTC. The rules and setup: [server.md](server.md#daily-links). With none set, the section does not show.

## Referral

A player gets a code and an invitation link. A new player can enter a friend's code once, within a limited time, and gets a welcome reward; the recruiter is rewarded as recruits qualify, by hours played and HunterScore gained since the code was entered. Not every qualified recruit counts (a weekly cap, a shared device, a hold). The server owns the rules and rewards ([server.md](server.md#referrals)). Players are asked to share codes with friends, not in other players' games; nothing enforces it. Until the operator sets a reward, the pages say "Reward to be announced".

## Avatars

Players are drawn with their own avatar: one of the game's (some are unlocked by a store item), the picture taken in game, or one restored from a backup, chosen on the settings page. The game draws a player from a 3D head, not from the picture; choosing an own picture keeps the head, and the settings say so ([server.md](server.md#avatars)). The same settings have the player's name, the profile header picture, the player's [signed-in devices](#signed-in-devices), [add-ons](#add-ons) and multiplayer bans.

## Signed-in devices

A player sees the account's sign-ins and can end one, or all of them at once, which also ends every game session, a running game's included ([server/sign-in.md](server/sign-in.md#session-guard)).

## Add-ons

A switch for each add-on animal the server offers. A change counts from the next start of the game, and in multiplayer the host's choice counts.

## The news

The feed shows the operator's posts, published with `admin news add` without a deploy ([server.md](server.md#news)). The Discord widget shows only if the Discord server's owner has turned it on once: Server Settings, Widget, Enable Server Widget. Without it, or without a `link_discord`, there is only the join button or nothing. A planned downtime the operator announces shows as a banner ([server.md](server.md#planned-downtime)).

## Seasonal events

Seasonal events show their banner and window to signed-in players, while hunts start only in the launcher.

## The game check

The launcher checks the game install before a hunt and shows problems with a fix button ([launcher.md](launcher.md#the-install-check)). The website has no such check.

## Starting without Steam

The launcher starts the game with Steam when it can and without it otherwise; Steam achievements are then off for that session ([launcher.md](launcher.md#starting-the-game)).

## Backup tool

The website offered the backup tool until the official servers closed (2026-11-11). Since 2026-11-12 the buttons and banner link are hidden, and the deploy no longer writes a `LINK_BACKUP`.

## Build and run

```
dotnet build hunter-resurgence.slnx -c Release
dotnet run --project src/Web
```

The development profile listens on `http://localhost:5080`. Deploy: [deploy.md](deploy.md).

- Use a current Chrome or Edge; other browsers are not tested. The launcher's WebView2 may be older.
- `settings.json` in `src/Web/` (git-ignored) holds the external links ([keys](launcher.md#settingsjson)). The `LINK_SOURCE`, `LINK_DISCORD` and `SETUP_RELEASE` environment variables win over it.
- `IMAGES_DIR` names the folder of the operator's pictures, one file per slot ([images.md](images.md)).
- The scripts and icons are served under fingerprinted addresses, so a browser never runs a script from an older deploy (Cloudflare caches plain addresses for hours). Keep the import map.
- `robots.txt` is served from `src/Web/wwwroot/`; see [Search engines](#search-engines).

## Error tracking

With `SENTRY_DSN` set (sentry.io or a compatible service such as GlitchTip), the website reports exceptions; unset, nothing changes. `SENTRY_ENVIRONMENT` and `SENTRY_RELEASE` name the environment and release. A wrong DSN stops the start. Events are built from an allowlist, the same as the server's ([server.md](server.md#error-tracking)): no request headers, cookies, addresses, account or exception message. A visitor leaving or losing the connection is not reported, except a stalled upload. Setup: [deploy.md](deploy.md#error-tracking).

## Search engines

Public pages (the news, download, help, your data and terms) are indexed, with one address per language (`hreflang`); English is the bare address, which is what crawlers fetch. Other pages carry `noindex`, and `/sitemap.xml` lists only the public ones. The daily missions help tab, though for signed-in players, is indexable.

`robots.txt` turns away two backlink crawlers that brought no visitors, and keeps the sign-in pages and many of the signed-in ones out; `noindex` covers the rest. It is a request, not access control: Cloudflare's bot rules handle crawlers that ignore it.

## Security headers

Every response carries `Strict-Transport-Security` (one year, this host only), `X-Content-Type-Options: nosniff`, `Referrer-Policy: strict-origin-when-cross-origin` and a `Content-Security-Policy` that forbids framing. The policy is narrow because the page has an inline import map and an offerwall iframe. CI checks them.

## Development switches

Only in the Development environment (the default with `dotnet run`), except `?lang=`, which works everywhere:

- `?mode=launcher` or `?mode=web` shows the launcher or the website view.
- `?mock=<state>` puts a mock service in a state; `?mock=none` clears it. The states are in the code, mostly in the comments of the mock services in [`src/Services/Mocks/`](../src/Services/Mocks/) ([how the launcher takes them](launcher.md#development-switches)).
- `?lang=<code>` picks one of the 19 languages (otherwise the browser's, else English).
- `?alert=<text>`, `?modal=settings` and `?modal=initial` open dialogs.

The resx files are in `src/Ui/` ([languages](launcher.md#languages)); native speakers are welcome to check them. The server's messages under a restore result, and some achievement and challenge texts, are English. Times and units on every page follow the settings the player made in the launcher (else the browser's time zone and metric).

## Tests

Pages, services and the website are tested in `tests/Resurgence.Tests` without a browser: component tests on the service mocks, the real web app in memory, and the server services against a fake server. Run one class with:

```
dotnet test --project tests/Resurgence.Tests -c Release --filter-class Resurgence.Tests.WebTests.WebAppTests
```
