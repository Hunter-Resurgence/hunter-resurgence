# Restoring a backup

For the operator of a community server, for players who want to know what a restore does with their backup, and for contributors. A restore reads a backup zip from the [backup tool](backup.md), or from some other community tools ([below](#backups-of-other-tools)), and writes the profile into one account of the server ([SQLite](adr/0001-sqlite-for-profiles.md)). Reading is [src/Restore](../src/Restore), which has no database; storing is [Restorer.cs](../server/Server/Restorer.cs).

## Run it

On a community server a player uploads the zip ([Upload a backup zip](server/restore.md#upload-a-backup-zip)). Nothing is restored until the operator approves it:

```
dotnet run --project server/Server -c Release -- [--settings <file>] review list | approve <id> [--keep-handle] [--account <account id>] | reject <id> [--account <account id>] [reason]
```

On your own server, or to restore a zip by hand ([Import a backup zip](server/restore.md#import-a-backup-zip)):

```
dotnet run --project server/Server -c Release -- [--settings <file>] import backup <zip> [--account <id>]
dotnet run --project server/Server -c Release -- [--settings <file>] import pictures <zip> --account <id>
```

The command prints a report: what was restored, what was missing or not understood, what was dropped and why, and any warnings. The items and avatars it knows come from the server's own data, never from the zip. A zip it refuses prints `refused:` with the reason, and a file it cannot read prints `cannot read:`.

## What is refused, what is rejected

A **whole zip is refused** when it is too large or unpacks suspiciously far ([the caps](../src/Restore/BackupReader.cs)), has unsafe file names, is no known kind of backup, comes from a newer backup format than the server knows, or does not say consistently whose it is (a missing or wrong claim key, ids that disagree). Our own zip may hold its files at the root or one folder down; a zip inside a zip is refused, and the player is told to choose the zip the backup tool made, as it is.

A **single file is rejected**, and named in the report, when it does not match its checksum, is not listed in the manifest or is not valid. A reply the backup tool could not fetch is missing data, not a fault of the zip.

## Backups of other tools

The server picks the reader from the files in the zip itself. Three other layouts are read:

- a folder with `index.json` and one JSON file per section of the original website;
- a folder of the same section files without the index, a public profile saved under the player's handle;
- an account export with a manifest of SHA-256 sums (`ARCHIVE_MANIFEST.json`). Its launcher files, settings and logs are private and are never read.

**The kind of zip decides only how it is read, never how far it is trusted.** Another tool's zip has no Steam id and no claim key, so an upload of it always waits for the operator. A public save on an account that already claimed the same profile from the archive only adds what the claim lacked ([how](server/restore.md#upload-a-backup-zip)). What these layouts hold that the server does not use is kept with the account, so nothing is lost.

## Field rules

- A position is kept in millimetres. One beyond 2,000,000 metres, or not a number, means no position; a placed item without a position is kept aside and not placed.
- Item settings (`metadata`) are kept exactly as the original server sent them.
- A weapon or ammunition that cannot sit together in the equipped slots goes to the lodge, and the report says so (`admin ammo-fit` does the same for accounts restored earlier, [server.md](server.md)).
- A lodge trophy slot the game cannot read is left empty, because the game would crash on it.
- Copies over an item's [ownership limit](server.md#ownership-limits) are not restored.

## Storing the model

A restore **replaces** the account's profile with the zip's; it does not merge. That covers items, wallet, skills, profile, statistics, achievements, trophies, lodges, loadouts, missions, challenges and the other saved replies. Before it replaces an existing account, `import backup` copies the whole database to `<database>.bak-<UTC time>` (an approved upload does not). Every imported zip is kept in the data folder under `restores/<account id>/`, so a disputed account can be reset and imported again, and the same zip always gives the same result.

It **keeps**:

- the hunts played on this server, which add to the restored statistics;
- the items bought or got here, the trophies won here, and every skill that is higher than the zip's ([what a restore keeps](server/restore.md#what-a-restore-keeps));
- the wallet, when the zip holds none (a public save, an archive claim). The other money rules, the start items and the start wallet are under [Wallet and start kit](server/restore.md#import-a-backup-zip).

A zip without skills but with statistics gets tracking and spotting estimated from them (formulas and accuracy: [Skills.cs](../server/Server/Skills.cs)): right on average, but too high or too low for a single player. Weapon skills stay a new player's. Without a statistics reply of its own, the public profile's totals are used. The avatar is the one of the server's avatar list (`avatars.json`) that matches the profile's picture, or the player's own uploaded one ([Pictures](#pictures)), else the default.

It **drops** the e-mail, Facebook id and other login-only fields, and any real name, address or phone number found in a saved reply. The zip's Steam id and claim hash are not stored: the operator sees a matching Steam id as information, not as proof of ownership.

The account is the zip's user id, created when it does not exist; `--account <id>` names an existing one instead, and a local server (`offline_mode` true) restores into the local account. Which name it takes, and what a player gets on approval, is in [Import a backup zip](server/restore.md#import-a-backup-zip) and [Upload a backup zip](server/restore.md#upload-a-backup-zip). A player can also [claim a public profile](server.md#archive-claims) from the operator's archive. The claim never changes the account's user id, keeps the missions done here, and on an account that restored its own backup only fills what that backup left empty.

A restored account is answered from its own data. The hunts in the backup are shown in the hunt history, and are not counted again: the restored statistics already hold them.

## Pictures

Gallery pictures, kill photos, score sheets, the avatar and the profile background are stored in the account's photo folder. A new restore replaces the pictures the last one brought (approved [trophy shots](server.md#local-trophy-shots) among them, which the player then sends again); photos taken on the server stay. `import pictures` adds no picture twice. When the picture store failed during a restore, the gallery has entries with no picture: `import pictures` with the zip of one of the account's restores fills each with the zip's picture of the same type and details and, once all the zip's pictures of those are in the gallery, removes the entries of them still without one (of another save too). Entries the zip has no picture for stay. With any other zip it only adds, and its report names the save's user id and name. It removes nothing else. Delete my data removes the pictures with the account.

**Pictures from links.** A save may hold only links to the original photo host. The server downloads them when the zip is uploaded, keeps them beside the zip, and every later restore or `import pictures` fetches what is still missing. Because the links come from a player's file, they are fetched only over https, only from the hosts in `picture_link_hosts` (none by default, so nothing is fetched), only from public addresses and only as JPEG pictures within size and time limits ([the fetch rules](../server/Server/PictureLinks.cs)). A link that fails is skipped and counted in the report.

**Uploaded avatars.** A save may name an avatar the player uploaded without holding the picture. The server then takes it from the operator's saved copy (`avatar_uploads_dir`) or fetches it from the avatar host, which must be in `picture_link_hosts`. A failure keeps the default avatar. An avatar from the server's own list is never fetched. `admin avatars` does the same for accounts restored earlier ([server.md](server.md#avatars)).
