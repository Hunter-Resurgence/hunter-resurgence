# Backup zips

Part of the [server](../server.md) docs. This page is for the operator of a community server: how a player's [backup zip](../backup.md) gets into the database, how to undo a restore, and what stays after an account is deleted. What the server reads out of a zip and how it stores it is in [restore.md](../restore.md#storing-the-model).

The `admin`, `import` and `review` commands below take `[--settings <file>]` after `--`. On the VPS they run inside the container ([deploy.md](../deploy.md#admin-commands-on-the-vps)).

## Import a backup zip

```
dotnet run --project server/Server -c Release -- import backup <zip> [--account <id>]
```

Restores the zip and prints the report: what was restored, what was dropped and why, and the warnings. It accepts any zip the reader can read, also one that was restored before. Beside a running server it runs inside that server.

- The account is the zip's user id (created if missing). `--account <id>` names an existing one instead. A server with `offline_mode` on restores into the local account.
- It replaces the account's profile. Hunt history stays. The friends of the zip are added to the account's friends.
- For an account that exists, the database is first copied to `state.db.bak-<UTC time>`. The zip is kept as `restores/<account id>/<SHA-256>.zip`.
- The account takes the zip's name if the name is allowed and free. Otherwise it keeps its own (a new one is named `user-<user id>`) and the report warns. A new account whose zip names another account's handle is refused.
- A zip with a wallet replaces the account's wallet. One without a wallet (a public zip) leaves it. An account that no zip has restored before keeps up to 1,000 em$ of its own if the zip holds less. Missing start kit items are added.
- Exit code 1: a refused or unreadable zip, a `--account` that does not exist, or the handle refusal above. It is also 1 when the account is restored but not all its pictures were stored: the message says so. Then run `import pictures`, not the import again.

```
dotnet run --project server/Server -c Release -- import pictures <zip> --account <id>
```

Adds only the pictures of a zip to an existing account and sets its avatar. No picture is removed or added twice. With a zip that was restored on this account it also fills the gallery entries a failed restore left without a picture, and removes the ones left over ([Pictures](../restore.md#pictures)). Nothing else changes. Run it with the kept zip after a restore that said not all pictures were stored, or for an account restored before the server stored pictures that has played since.

```
dotnet run --project server/Server -c Release -- admin gallery-details [--account <id or handle>]
```

For accounts restored before the server read these: it sets the species, score and kill id of the restored gallery pictures from the kept zips, and brings back a lost profile background and ribbon. Safe to run again.

## <a id="what-a-restore-keeps"></a>What a restore keeps

A restore (an import, an approved upload or an [archive claim](../server.md#archive-claims)) replaces the account's items. These are kept:

- **A backup made here** (its hunt list names a hunt the account played here) does not add again a copy it holds (the same copy number and item): the account's copy stays, with its units and data, where the backup has it. So it doubles nothing, and one from before a purchase, grant or reward keeps what came since. Any other zip, also a backup made before the first hunt here, proves nothing: what was bought or got here is put beside its copies.
- **Saved loadouts.** The zip's replace the account's. For each loadout item that comes back beside the zip's, one of the account's loadouts the zip lacks comes back too, filled ones before empty ones, then the newest.
- **What was bought here** (launcher, website or game) is put back next to the restored items, under its number where no restored item has it. Stacks keep their own units. A copy that would break the item's [ownership limit](../server.md#ownership-limits) is dropped. It is refunded only when the restore keeps the account's wallet: a zip that brings its own wallet replaces the money too. Ammunition, licenses and fuel have no limit here.
- **Lodges.** The restored lodges and their trophies always win. Each restored lodge of a type stands in for one of yours of that type, so yours is dropped then, or when the item's limit is full. Trophies of a lodge that is dropped stay in the trophy list.
- <a id="got-here"></a>**Items got here without a purchase** (event rewards, presents, referrals, bug bounty, daily links, admin grants) are put back too, with no refund for one over a limit. Ammunition, licenses, fuel and other used-up items come back only as far as records say they were given. The start kit's copies are taken off once, so a second restore doubles nothing.
- **Skills** end with the higher of the account's and the restored experience (the zip's is capped at the game's top level).
- **Trophies won here** (event missions, daily events, competitions, community prizes) are put back, and the records of rewards and prizes stay, so nothing is paid twice. A gift paid as gm$ is paid again only when the zip's wallet replaced the account's.

The report says what was kept, dropped or refunded. [Selling back](../server.md#selling-back) covers what a restored copy is worth.

## <a id="restore-repair"></a>Restore repair

Older servers dropped bought and earned items on a restore. `admin restore-repair` gives them back. It refunds no money and takes none back.

```
admin restore-repair [--account <id or handle>]                        the list (read-only)
admin restore-repair [--account <id or handle>] --apply --undo <new file>
admin restore-repair --restore <undo file> [--apply]                   take it back
```

Order:

1. Deploy, and let the new server start once: the repair covers only restores made before that first start. Do it soon: a later restore can hide one owed item without a line in the list.
2. Run the list and read it. It can list an item that you already gave back or took back by hand. A line's `restored` count shows copies marked as a restore's; one may be an item you gave back by hand and marked with `admin mark-restored`.
3. Stop the server, run [`backup`](../deploy.md#backups), then run with `--apply --undo <new file>` (an existing file is refused). Stop the server for `--restore <undo file> --apply` too.
4. Keep the undo file. `--restore` is the only way back, and the items the repair could not decide (`undecided`) are recorded only there. It takes back only what is still as the repair wrote it. A loadout item it takes back after a later restore leaves its loadout.

Not given back, only counted: a copy over the limit, a lodge of a type the account has, consumables, paid services and bundles. Not recoverable at all: skills and trophies (skills from a [backup](../deploy.md#backups) by hand, or estimated with [`admin restore-skills`](../server.md#restore-skills)), an item with no record, and rewards an older own-backup restore removed with their records.

## Upload a backup zip

A signed-in player uploads a zip on the website or in the launcher. **Nothing is restored automatically**: every readable zip waits for the operator.

- A user id is restored once, until that restore is revoked or the account is deleted. A zip with a restored id, or with an id another account holds, is refused and nothing is kept.
- A zip that arrived whole but cannot be read as a backup is kept as a refused zip. The player sees why.
- A zip may be at most 1 GiB. One upload runs at a time per account, four on the whole server.
- An account may have 3 stored zips (waiting plus refused) and 1 GB of them. The server takes at most 5 GB and none with less than 10 GB of free disk (settings `upload_account_files`, `upload_account_bytes`, `upload_total_bytes`, `upload_min_free_bytes`). A player cannot remove a stored zip. Only `review reject` or "Delete my data" frees the room, so **reject zips you will not restore**. Nothing deletes a refused zip by time.
- A zip refused for a quota, `busy` or `paused` keeps nothing. The console line `upload of account <id>: <status>: <message>` is its only record ([logs](../deploy.md#logs)).
- With `review_webhook` set, a kept or refused zip sends an [alert](../server.md#discord-alerts).

## Review

```
dotnet run --project server/Server -c Release -- review list | approve <id> [--keep-handle] [--take-back-seen] [--account <account id>] | reject <id> [--account <account id>] [reason]
```

Beside a running server the command runs inside it. `list` shows the kept zips, the refused zips (`r<account id>-<8 hex>`), and the other things waiting ([archive claims](../server.md#archive-claims), renames, holds, locks, banned sign-ins). `--account` makes the command change nothing if the zip is another account's.

- **Whether the Steam id matches is information, not proof**: anyone holding a zip can edit it. Only our backup tool writes a Steam id, so a zip of another tool always shows "does not match".
- **Approve** replaces the profile as an import does. There is no database copy: the kept zip in `restores/<account id>/` is the way back, so do not delete it. An account that has not played takes the zip's user id; one that has played keeps its own ([ADR 0009](../adr/0009-restore-a-zip-onto-an-account-that-has-played.md)). The account takes the zip's name if it may; `--keep-handle` keeps its own. A refused approve leaves the zip with the reason as its note.
- A `take-back:` note under a row means referral rewards were [taken back](../server.md#referrals) from that account; it lists what was taken and what this zip holds of it, and `approve` (also `import backup`) is refused until you add `--take-back-seen`. Only a backup made between the first of those payments and the take-back can bring rewards back: refuse such a one and ask the player for a newer one. A backup from before that (every backup from the official servers) cannot, and is approved as usual. Known limit: the take-back record goes with the account, so a zip restored into a new account shows no note.
- A public save that belongs to the account's own archive claim is merged instead: approving it only adds what the claim lacked.
- **Reject** deletes the zip (a refused one too). For a waiting zip or claim, the reason you type is shown to the player as typed, untranslated: write it for them. For a refused zip or a rename it is not used.

## Undo a restore

```
admin revoke <account> [--delete] [--force] [--apply] [reason]
```

Without `--apply` it only lists what would go. It takes back every restore and claim of the account: the account is back to the starting profile (items, trophies, lodges, achievements, missions, loadouts, challenges, restored gallery, imported trophy shots without a kill, friends, avatar, skills, and the wallet if a zip was restored), the copies the restore had kept go too, a name the restore gave becomes `user-<id>`, and the restored user id is free again. Hunts, kills and photos taken here stay, and so do the kept zips, so you can import the right one afterwards. The player gets the reason in the inbox.

Nothing undoes a revoke: read the dry run, run [`backup`](../deploy.md#backups), then add `--apply`.

- It refuses an account that has played since the restore, or that restored its own backup on top of a claim, unless `--force`.
- If the zip gave the account its user id (usual for an account that had not played), only `--delete` works, and everything done on the account is lost. The reason reaches nobody, so tell the player yourself.
  1. Copy all of `restores/<id>/` to a folder outside it (on the VPS, on the data volume): the delete removes it.
  2. Run `admin revoke <account> --delete` and read it, then `backup`, then add `--apply` (with `--force` if it is refused because the account has played).
  3. The player signs in again and gets a new account. Its number is in the sign-up [alert](../server.md#discord-alerts) (`signup_webhook`), else in the `accounts` table of `state.db`.
  4. If a `<name>.pictures.zip` lies beside the right zip, copy it to `restores/<new id>/` (create the folder if it is missing, writable for the server's user). Then run `import backup <right zip> --account <new id>`. When the result is right, delete the copy from step 1: it is the player's data.
- In every other case do not delete the account: a revoke without `--delete` keeps the zips.
- A claim is revoked the same way ([Revoking a restore](../server.md#revoking-a-restore)).

## <a id="what-a-delete-keeps"></a>Delete my data

The player's button, and `admin revoke --delete`, remove the account and everything of it: rows, sessions and tokens, pictures, kept zips and reports. Signing in again later makes a new account.

The button answers at once: it stores an order (table `account_deletions`) and closes the account (`accounts.banned = 3`: sessions and tokens end, no sign-in, restore or claim, off the boards and every page of others). The server deletes it no sooner than 2 minutes later (longer for a large gallery) and tries again with growing pauses until it went through; a locked account waits for its unlock. It can't be taken back: `unban` doesn't open it. Each failed try is a log line, and the fifth also sends `⚠️ Account delete keeps failing` to `review_webhook`.

A start also reports an account that is closed with no order (`⚠️ Account closed with no delete order`): `admin revoke <account> --delete --apply` deletes it, `admin unlock-account <account>` opens it.

If a picture cannot be deleted first (the picture store is down), the account stays, though some pictures may be gone already: a player's order is tried again, and after `admin revoke --delete` you run it again.

**By hand after a failure.** An alert or warning that pictures remained means: remove the objects under `photos/<id>/` and `photos/-<id>/` once the store is back. A log line that a folder remains means: remove that folder. A player's order tries both again by itself; after `admin revoke --delete` nothing does. Likewise, if moving pictures to an adopted user id fails part way, the rest stay under the old id until you move them.

**What stays:**

| Kept | What it is, and for how long |
|---|---|
| Steam id and time of the delete | 24 hours, so a new account cannot claim at once |
| Ban record | Steam id, time, reason and lift time, also after the lift, so a delete does not undo a ban |
| A banned account's addresses | while the ban lasts, under a number that is no account |
| A banned PC's device key ([PC bans](../server.md#pc-bans)) | while the ban lasts, without the accounts that used it |
| Hold and lock records | Steam id, time, reason and notes, until you lift them |
| Referral record | the Steam id and time of everyone who entered an invitation code, for good |
| Competition prizes paid | old account number, kill, value and prize, so nothing is paid twice |
| Discord link reward, bug bounty | keyed hashes only, so nothing is paid twice |
| Anti-cheat, if the service is or was on | a keyed hash on harvests the player's game brought to others, at most 180 days (`attestation_keep_days`); a solo-only limit until it ends if later, and one that arrives after the delete goes by its own 90 days |

A trophy shot the player took of another member's kill is that member's photo and stays; only the name of who took it is cleared. The daily database backups still hold the account until they age out ([deploy.md](../deploy.md#backups)).

**Evidence archive.** Deleting a **held** or **banned** account (not one that is only locked) first writes `<data_dir>/evidence/<account id>-<UTC time>.zip`: its database rows, pictures, reports, kept and refused zips and waiting trophy shots. It includes the Discord id, but no login secrets. A player's delete has one archive: a picture, trophy shot or backup zip that arrives later has it written again, keeping all it held (the first `db.json` as `db-first.json`, the first version of a changed file under `first/`). If the archive cannot be written, nothing is deleted, and a player's delete stays ordered and is tried again. You get an alert (none from a command run while the server is stopped). The archive holds personal data, nothing but you deletes it, and the daily backup does not copy it: the volume holds the only copy.

```
admin evidence list
admin evidence delete <file>     the bare file name only
```
