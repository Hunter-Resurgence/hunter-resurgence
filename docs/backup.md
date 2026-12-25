# Profile backup tool

For players who have a zip it made, for anyone who wants to know what it did with their data, and for contributors.

Historical: the official servers closed on 2026-11-11, so the tool can no longer read a profile from them. `tools/backup/` is a Windows desktop app that saved a player's profile from the official servers as raw replies, in a folder and a zip on the player's PC. New releases no longer carry its zip, and the website and the launcher no longer offer it. A zip made by any version of the tool is still accepted ([restore](restore.md), [upload](server/restore.md#upload-a-backup-zip)). The source stays, as the record of the format.

## How it works, in short

The tool asks the official servers for your profile and saves what they answer, unchanged, in a folder on your PC. The one exception to its reading only is the optional Messages group: opening an unread conversation can mark it as read, and nothing can undo that.

It connects only to the official servers listed in `settings.json`, next to `backup.exe`, and, only when you press "Send to the community server" after a backup, to the community server named there. Before its first request, a run stops with a message when a server name from `settings.json` points to your own PC or a private network, as the hosts block of older launchers' player kit does ([removing it](launcher.md#removing-the-old-connection-setup)): the tool never reads the community server that way, and the community server [refuses the tool](server/current-build.md#the-tool-is-refused) as well.

To read your own account the tool uses the session of the running game, which it never writes to a file and sends only to the official server ([how](#how-the-token-is-found)); a public profile needs no sign-in. It needs no installation and no administrator rights. Your backup folder, its zip and `claim.key` stay on your PC unless you press that button ([Privacy](#privacy)).

A backup is a copy of your profile at one moment. Anything you play, earn, buy or change in the game afterwards is not in it: run another backup, which goes into a new folder with the date and time in its name. "Skip files already saved" only continues a run that did not finish.

## Checking the download

The notes of the older releases (the ones that carried the zip) list the SHA-256 of their zip. Compare it with yours, in PowerShell:

```
Get-FileHash backup-win-x64.zip -Algorithm SHA256
```

If the two differ, do not run it.

To check that the zip of an older release was built by this repository's release workflow from its public source, use the [GitHub CLI](https://cli.github.com/):

```
gh attestation verify backup-win-x64.zip --owner yinyin99 --signer-repo yinyin99/hunter-resurgence
```

The command names the old owner on purpose: those zips were built before the repository moved to its organization (2026-12-22), and their attestations stayed under `yinyin99`. With the new owner's name the check of a genuine zip fails.

The `settings.json` in an older release's zip holds the official servers' host names and the website's consumer key in plain text. That was intended: the tool could not reach those servers without them, and the key is the website's public key, not a secret.

## Build and run

```
dotnet build tools/backup -c Release
dotnet test tests/Resurgence.Tests -c Release
tools\backup\publish.cmd <path\to\your\settings.json>
```

`publish.cmd` builds a self-contained `backup.exe` (players install nothing) and writes `backup-win-x64.zip` with it and your `settings.json`.

### settings.json

`settings.json` sits next to the exe and names the game's exe (`client_exe`, a bare exe name; the [launcher](launcher.md#settingsjson) uses the same key for a path) and the hosts the tool talks to. The keys are in [settings.example.json](../tools/backup/settings.example.json). Pictures are fetched only from https addresses on a host listed there.

## Languages

The window has the tool's own six languages (English, French, Spanish, Portuguese (Brazil), German, Russian), separate from the [launcher's](launcher.md#languages). It starts in the Windows display language when that is one of them, otherwise in English. The log and `manifest.json` stay English.

## What is saved

Each reply is one file, exactly as the server sent it. `manifest.json` lists every file with its SHA-256 and the requests that gave no file, so a zip can be checked later: a run that ended whole has `completed_utc`, and a hunt history that may have gaps is marked under `checks`. A backup goes to `Documents\game-backup` unless you choose another folder; the zip lies beside the backup folder.

| Group | Content | Needs the running game |
|---|---|---|
| Profile | statistics, skills, achievements, challenges, personal leaderboards (every season), minigame positions, membership bundles, the item catalogue, avatar picture, antler boards, campaign scores | no |
| Inventory and dogs | owned items and dogs, placed-item positions, loadout | partly |
| Map setups | the equipment placed on each map | partly |
| Trophies and lodges | trophy list, lodges (a public profile has none), harvest record of each own trophy | partly |
| Hunt history | every hunt with its kills, shots and scores | no |
| Kill pages and photos | score sheet page of every scored kill and the picture of every kill that has one. On by default: a restore needs them for the kill photos and score sheets, and they cannot be fetched after the official servers close | no |
| Account | missions, wallet history, bank transactions, competition states, message settings, recruits, backgrounds | yes |
| Friends | friends list, friend requests | partly |
| Photos | gallery pictures at full size. On by default, for the same reason as the kill pages | no |
| Messages (off by default) | every conversation, read and unread, in full; unread ones show as read afterwards | yes |
| Competition history (off by default) | your result in each finished competition the website still lists, optionally older editions | no |

The tool sends each server at most one request a second.

### Map setups

Every placed item (tents, blinds, tree stands, towers, feeders, decoys, climbing gear and the rest) is saved per map with its position, direction, settings and units, as the server sent them. The tool also writes a summary of them, `map-setups.json`, into the zip.

### Messages

The conversation list is saved first and unchanged, so the zip keeps which conversations were unread. Read conversations are opened before unread ones, so a run that stops has touched the unread ones last. The website marks a conversation read when it is opened and has no call to undo it; the tool says how many unread ones it opened.

### Competition history

- The website lists only the newest 250 finished editions, about the last week. A backup made more than a week after a win does not contain it unless the older-editions switch is on.
- The website returns at most the best 100 entrants of an edition. A player ranked lower is not listed, and no rank is guessed. A win cannot be missing.
- The older-editions switch (off by default) follows earlier editions too: thousands of requests, hours.

### Two modes

- **My account** reads the signed-in player's data with the session of the running game. A session is valid for 15 minutes, so the groups that need it run first. When it ends early, start a hunt and run again with "Skip files already saved"; saved requests are not asked again.
- **Public profile**: type a handle or id. Only public data is saved.

## Send to the community server

After a run that made a zip, the result bar offers "Send to the community server" (only when `settings.json` names one). Nothing is sent until you press it and then "Send" in the dialog, which names the file and the server. You sign in with Steam in your browser ([how](server/sign-in.md#the-loopback-sign-in)), and the tool uploads that one zip, as the website's restore page does ([limits and answers](server/restore.md#upload-a-backup-zip)). Since the official servers closed there is no new zip to send this way: upload a zip made earlier on the website.

A received backup is not restored by itself. An operator approves it, and it replaces your profile on the community server (your hunts played there, the items you bought, won or were given there and the trophies you won there stay, and no skill is lowered), once per profile.

## What is not saved

- A picture of the placed equipment (the positions themselves are saved, see [Map setups](#map-setups)).
- In-game settings and controls (graphics settings and key bindings stay on the player's PC) and any client state that was never sent to the server.
- Vehicle position, map markers and drawn lines, and the last position or start point: the server does not store them.
- Other players' data (only the public profile of a typed handle is saved).
- Tokens: a reply that contains one is dropped and logged, and its request is listed in `manifest.json` as failed, the account lookup included, so the run is not finished.
- Not data: a reply is saved only if it is what was asked for. A proxy, login or error page, or a cut-off reply, is not saved; the request is listed as failed and the result bar says so.
- Repeated pages: a list read in pages (trophies, hunts, gallery photos, wallet history) stops when the server answers a page it already gave. The repeat is not added and counts as a failed request, since the list may be cut, so the run is not finished; a trophy list built from repeated pages is not saved.
- Dead on the server: a picture or score sheet whose address answers 404 is gone for good. It is listed in `manifest.json` and shown in the result bar, but not counted as failed, and a resumed run does not ask again.
- Kills and photos off: when "Kill pages and photos" or "Photos" was not ticked, the result bar says so. Messages are off by default for privacy and get no such hint.
- Data only the game itself receives, for which the website has no endpoint: your own minigame score outside the top 30, daily-mission and objective counters, the imperial-units setting and the list of reserve licences. None blocks a restore.
- Gift codes, and anything that changes state.

The tool's "What isn't saved?" dialog shows the short version of this list: what you will not find in a backup, without the entries about how a run behaves.

## Privacy

- The session token: see [How the token is found](#how-the-token-is-found).
- In My account mode the manifest has `steam_id64`: the Steam account signed in on this PC. The tool reads that one value from the registry, read-only; nothing else from Steam, no Steam API, no network. It stays in your backup folder and zip, and leaves the PC only inside the zip if you press "Send to the community server". If nobody is signed in it is left out, and Public profile mode never writes it. A community server can use it as a hint that the backup is yours, not as proof.
- "Send to the community server" is the only time anything leaves your PC for a server other than the official ones: the whole zip (the profile, the Steam id and `claim.key`), to the server named in `settings.json` and nowhere else, once per press. Before that the tool talks to the same server to sign you in; that session stays in memory and is not saved. A rejected zip is deleted. A restored one is kept with your account's data, so that a disputed restore can be done again. "Delete my data" on the website deletes it, except that data needed to handle a breach of the Terms of use may be kept, for the operator only.
- Keep the zip private: it holds the profile, the Steam id and `claim.key`.

## How the token is found

The launcher that started the official game passed the session on the game's command line. The tool reads that command line (same Windows user, no administrator rights, no injection, no memory read) and keeps the access token, valid for 15 minutes; the refresh token beside it is dropped. The token is never written to a file, the log, the manifest or the zip, and is sent only to the official web host. A reply that holds that token, a refresh token or the website's public key is not saved.

## Claim key

On first run the tool writes a random key to `%APPDATA%\game-backup\claim.key`, once per PC. Every backup folder and zip holds a copy, so two zips with the same key came from the same PC. It is a hint, not proof: anyone who has the zip has the key.

On the community server you sign in with Steam and upload your zip. An operator checks every zip by hand before anything is restored, and sees whether the Steam account recorded in it is the one you signed in with. If two people claim the same profile, the operator decides. A server on your own PC restores a zip with [`import backup`](server/restore.md#import-a-backup-zip).
