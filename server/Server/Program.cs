// Entry point: serve (default), admin, import, review, claim, coverage, backup, check-in, mission-texts. Every command but mission-texts, item-texts and page-texts reads settings.json: --settings <file>, else the
// SERVER_SETTINGS environment variable, else settings.json in the current folder (docs/server.md).
using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Resurgence.Restore;
using Microsoft.Data.Sqlite;
using Resurgence.Server;

const string AdminUsage = """
    Server-side admin: give the player items or currency (state.db in the data folder).

    Usage (repo root): dotnet run --project server/Server -- admin item <item_id> [count] | admin em|gm <amount> [--account <id or handle>]
                       dotnet run --project server/Server -- admin spawn <reserve> <animal> <males> [females] [x z radius]
    --account names another account (user id or handle); without it the local account gets it.
    admin migrate, with the server stopped, brings the database to this server's schema and starts nothing else: the other commands refuse one that is behind (docs/deploy.md#backups). It does not check that the server is stopped; beside a running one it can clear the mark of the competition counts and leave them behind until a restart fills them again.
    admin content-counts (#2442) prints how the content packages were read, one JSON line per UTC day, newest first, the last 90 days: {"day", "lists": {"signedIn", "stale", "none"}, "files": {...}}:
    reads of the list and file downloads with a valid session, with a session cookie that is none and without one (docs/server.md#content-packages). The running server writes them once a minute. Reads only.
    admin closed-value asks the running server, through its admin listener, about the value for the closed part it holds: {"set", "bytes", "sha256", "missing": [{"day", "launches"}]}; `missing`: the game starts per UTC day that got none,
    newest first, the last 90 days (docs/server.md#closed-part).
    admin closed-counts prints the launchers' reports of the closed part, one JSON line per UTC day and launcher version, newest day first, the last 90 days: {"day", "launcher", "ran", "missing", "failed"}
    (docs/server.md#closed-part). Reads only.
    admin player-ref --hash <ref> | --account <id> | --handle <name> | --hunt <id> tells which account a value of the anti-cheat service's calls is, and back: one JSON line {"ref", "account", "handle"}, with "hunt" (the hunt's value) for --hunt (docs/server.md#anti-cheat-service). Reads only.
    admin brought-harvests <ref> | admin restore-brought <ref> lists the harvests one player's game brought to others (<ref>: his value in the anti-cheat service's calls), one JSON line each, newest first; restore-brought puts all of them back on the boards, and a decision made before the command does not leave them out again (docs/server.md#anti-cheat-service). brought-harvests reads only; restore-brought writes nothing when there is nothing to restore.
    admin maintenance --at <UTC time> [--minutes <expected length>] [--note "<text>"] | admin maintenance --cancel announces a planned downtime (docs/server.md#planned-downtime): hunting players get an in-game notice 30, 10, 5 and 1 minute before it and the website and the launcher show a banner. Without options it says what is announced.
    admin traffic [--country <XX>] [--since <ISO time>] [--gap <seconds>] prints, per country of the hunts since then (default 7 days; `-`: no country recorded), the hunts, the ones that never connected, the ones whose connect got no heartbeat, the ones under 60 s, the ones that ended by silence, the ones with a silence between two heartbeats over --gap seconds (default 60) and the failed % (docs/server.md#network-logs); --country shows one.
    admin faces [--apply] makes every account's face a 3D face of its body's gender (dry run without --apply: prints the counts).
    admin body-fix [--apply] gives the archive-restored accounts that have the restore's old female body (gender 0 or none, the female default head, no listed avatar chosen since) the male body (dry run without --apply: prints the count). Run it once, with the server stopped, after `backup`; a second run changes nothing.
    admin hunting daily --csv <file, or - for the output> [--from <date>] [--to <date>] [--reserve <id>] [--species <id>] (#1779) writes the hunting figures per UTC day, without the 5-player floor, since the server's first day.
    admin event list | admin event add <name> <start> <end> [--kind seasonal] writes the events log (the periods that changed what a hunt paid or how it was played): a gm$ or mission bonus is written by the server when its setting starts, add a period without a money bonus (a seasonal event) with add;
    <start> and <end> are ISO times, no zone means UTC; list prints one line per event.
    admin event-prizes [--apply] after the end of the event of settings.json that has a campaign (docs/server.md#seasonal-events): every account that plays events and made at least the campaign's `qualify` of its animals gets the em$ of every tier the community reached and the lantern trophy of the highest one, once. It refuses before the end; without --apply it only lists the accounts, the em$ and the trophy.
    admin competition-prizes [--apply] pays the places of every competition of settings.json that has ended (docs/server.md#competitions): every hunter of each prize place (equal results share one) gets its em$ and gm$ (wallet row `<name> prize`), its trophy and an inbox message, once; a competition is paid all at once, or not at all. It refuses a competition before its end; without --apply it only lists the winners and each kill that made their value (for review: weapon, ammunition, distance, hits, flags). Stop the server and take a backup before --apply.
    admin competition-void <competition id> <account: user id or handle> [--kill <kill id>] [reason] takes one kill of the account, or without --kill the account, off the competition's board at once and for good.
    admin harvest-flags [--dry-run | --clear <account> <kill id> | --void <account> <kill id>] lists the harvests and pickups the harvest checks flagged (docs/server.md#harvest-checks); --clear lets a flagged kill count again (boards, competitions, campaign, missions, today's daily mission and the community missions), --void keeps it out for good; --dry-run judges every stored harvest and pickup with the checks in force (a check set to off apart), read only, and writes nothing.
    admin competition-check <db file> works on a scratch copy of a state.db it makes and deletes (give it a copy of the live file): the state starts on it with the competitions of settings.json (and fills `competition_entries` when they changed), prints each competition with its `visible_from`, then compares the table with the rows made again from every account's harvests, prints the lines that differ and the time of a fill, and exits 1 when any differ.
    admin mission-rewards [--apply] gives the items and the trophy of the event missions (docs/server.md#missions) that an account completed before the server gave them, once each (a restored completion is skipped); a mission completed since is already recorded and gets nothing more. Without --apply it only lists them.
    admin sales lists the store sales of settings.json (docs/server.md#store-sales): each sale, then its current and its next period with the items (and bundles) on sale in it and what each costs then, so the picks of a random sale can be read before it starts. Nothing is written.
    admin store-items [--check <file>] lists the entries of `store_items` in settings.json (docs/server.md#store-items), each with the item's or bundle's name and its old (catalogue.json) and new em$ and gm$ prices and whether it is for sale; with --check the block of <file>, a candidate settings.json, checked whole as a reload checks it and against the catalogue, before it is installed. Exit 1 and the key and reason for a wrong one. Nothing is written.
    admin price-refund [--apply] [--accounts] (docs/server.md#price-refunds) says, per price that went down, how many accounts get how much: the recorded cuts and, without --apply, what the settings in force here (SERVER_SETTINGS may name a candidate file) would cut. --apply pays the recorded ones, also those that wait; --accounts adds the account numbers.
    admin price-refund --cut <ISO time> --items <id,id> [--apply] [--accounts] does it for a cut made before the server recorded prices: from the catalogue's price to the one in force, for who bought in the 14 days before that time (no zone means UTC).
    admin referral list [--account <id or handle>] lists the recruiters with their code, their recruits (hours and hunterscore since the entry of 'referral' in settings.json, and the state: waiting, qualified over the weekly cap, qualified (same device) (never counted), qualified (same device, not stored yet), qualified (held), qualified (not counted yet), paid, dropped; 'held: paid nothing' on a held recruiter) and the tiers and Discord milestones reached (docs/server.md#referrals); with --account, that account as recruiter and as recruit. Nothing is written.
    admin referral revoke <recruit: id or handle> drops his entry while the recruiter has not been paid for him (the entry stays on record: he cannot enter another code; paid rewards stay).
    admin referral take-back <recruiter: id or handle> <recruit: id or handle>... [--keep-rewards] [--keep-step <n>]... [--apply] cancels those recruits of the recruiter (they stay on record and cannot enter another code; their own codes take nobody) and takes back what only they earned him, paid rewards too: the reward items he still holds, then em$ and gm$ from his wallet, never below 0, then for what is missing what he bought since, newest first (docs/server.md#referrals). With --keep-rewards nothing is taken: he keeps what he was paid, and those steps are not paid again. --keep-step spares the step at n recruits (tier or Discord milestone) for good. Without --apply it only lists what would happen; without --keep-rewards he must not be in a hunt for --apply.
    admin referral pay-qualified [--apply] pays the tier, Discord milestone and extra (past the last step) rewards that are set now to the recruiters who already reached them while the reward was unset or while they were banned, locked or held, once each; a banned, locked or held recruiter is paid nothing. Without --apply it only lists them.
    admin referral pay-welcome [--apply] pays the welcome reward that is set now (`recruit_reward`) to the recruits whose entry paid nothing (they entered a code while it was unset), once each; dropped entries and banned accounts are skipped. Without --apply it only lists them.
    admin referral mark-welcome --since <ISO time> [--apply] marks the entries made at or after that time (no zone means UTC) that have no mark and whose recruit has a "Referral reward" wallet row written at the entry (a server from before `welcome_ts` paid them), so `pay-welcome` skips them: the recovery after a rollback (docs/deploy.md#rollback). Without --apply it lists each entry it would mark and the count.
    admin bounty pay <issue number> <Discord user id or handle> <level> (--thread <forum post id> | --no-thread) [--apply] [--quiet] pays the bug bounty (docs/server.md#bug-bounty) of the level in settings.json 'bug_bounty' for the issue to the account that has that Discord id linked (or the account of that handle or user id), once; the forum post of a report is recorded (--thread: one thread is one reward), a private report has none (--no-thread). Without --apply it only says what it would pay and post. With --apply and --thread the role bot, when set, then posts the reward message in the forum post and sets the Rewarded tag, as the webhook does; --quiet pays without them (for corrections). Refused: an issue or forum post already paid, an unlinked Discord id, a banned account, an unknown level.
    admin bounty list [--account <id or handle>] lists the bug bounty ledger, newest first (issue, time, account, level, gm$, em$, items, forum post) and the total per currency.
    admin backfill-rewards --events <file> [--apply] gives every payment made before the events log existed its base: the file is a JSON array of {"name", "start", "end", "multiplier", "applies_to": "harvest_gm"} bonuses (and name/start/end periods, no multiplier, for events with no bonus);
    a harvest payment inside a bonus's period gets base = paid / multiplier and that event, every other payment base = amount, and the events are written. Without --apply nothing is written (a line per event and the counts); a second run changes nothing. Run it with the server stopped, after `backup`.
    admin backfill-lodges [--apply] [--account <id or handle>] gives a lodge that is listed but has no contents the contents its account's restored lodge_contents save holds:
    it prints one line per account and lodge (would add / added, N slots); a lodge that has contents is never touched, a second run adds nothing, and without --apply nothing is written.
    admin renumber-lodge [--apply] [--account <id or handle>] (#1337) gives the lodges the server granted before new lodges took ids from one global counter (from 10000000) a number from that counter: a lodge the account holds below 10000000 that is in none of its originals (the zips and archived profiles of its restore history) is moved, with both lodge rows, the lodge_id of its stored trophies and its key in the saved lodge_contents.
    Without --apply it is the list: one JSON line per lodge (account, lodge, newId, rows, trophies, contents) and a total line (total, skipped, applied); it opens an existing database of this schema, takes no write lock and writes nothing; --apply changes each lodge in its own short transaction and prints its line after the commit; a second run lists nothing. Originals are never moved: an account whose restore history cannot be read completely is left alone with a {account, skipped} line, and the exit code is 1 when anything was skipped. Run it with nobody in a lodge and no restore or claim running (a running game saves a lodge to the id it loaded), after `backup` (docs/server/lodges.md#lodge-ids).
    admin shot-names [--apply] [--account <id or handle>] (#1564) repairs the trophy shot names the game wrote through the ANSI file API (UTF-8 read as Windows-1252, 1250, 1251 or 1254: `Ã‰lan` for `Élan`) in the kept files and in the imported gallery pictures, gives an imported picture the species its animal names in some language (the gallery shows it in the visitor's language), and gives a kept file that had no proposed kill the one it fits now.
    Without --apply it is the list: one JSON line per changed row (account, shot or photo, what it was and becomes) and a total line (shots, photos, skipped, applied); it opens an existing database of this schema, takes no write lock and writes nothing; --apply changes each row in one statement that holds only while the row is as listed; a second run lists nothing. It writes to stderr how many locale scripts, species and reserves it loaded from mirror_dir and warns when there are none. The exit code is 1 when a row was skipped (it changed meanwhile). Run it after `backup` (docs/server.md#local-trophy-shots).
    admin ammo-fit [--apply] [--account <id or handle>] lists the ammunition stacks that sit in an equipped ammunition slot beside a weapon the catalogue says they do not fit (one line per stack: account, slot, weapon, ammunition, stack) and a total line; with --apply it moves each stack, whole, to the lodge (nothing is lost, the player can equip it under a weapon it fits).
    admin used-up-stacks [--apply] [--account <id or handle>] lists the stacks of consumables (not ammunition, not the free items) that have 0 units left, in the lodge, a backpack or an equipped slot (one line per stack: account, slot, item, stack) and a total line; with --apply it deletes them (the game never loads such a row, and it reports each with quantity 0 at every connect).
    admin empty-ammo [--account <id or handle>] [--apply --undo <new file>] | admin empty-ammo --restore <undo file> [--apply] (#1746; once, with the server stopped) deletes the ammunition boxes with 0 rounds, except the last one of a kind (the proof that the account owns it, a bought one if there is one); skips accounts that played in the last hour, have an open hunt, or a hunt closed for silence that was heard in the last 7 days
    admin empty-hunts [--account <id or handle>] [--apply --undo <new file>] | admin empty-hunts --restore <undo file> [--apply] (#1861) makes every closed hunt that never had a heartbeat (no `last_seen`) count 0 s: it ends at its start, with distance 0, and the `duration` and `distance` of its stored statistics are 0; nothing else is written (no hunterscore, wallet or referral row). One JSON line per hunt as it was ({account, hunt, start, oldEnd, oldDistance, oldStatsDuration, oldStatsDistance}, times as stored) and a total line {hunts, accounts, hoursRemoved, applied} on stdout; --apply needs --undo <file> (a file that does not exist yet, in a folder you keep, e.g. /data in the container): each account's lines are written and flushed there before its rows change, so a run that stops half way leaves the record of what it did. Without --apply it opens an existing database of this schema, takes no write lock and writes nothing. --restore gives the hunts of an undo file back, only those still as the step left them. A second run lists none. Run it once after the deploy that closes such hunts by itself, with the server stopped (docs/server.md#hunt-without-a-heartbeat).
    admin restore-repair [--account <id or handle>] [--apply --undo <new file>] | admin restore-repair --restore <undo file> [--apply] gives back what past restores that replaced a profile dropped: the items bought in the store here (#1473; read from the wallet history) and the items got here (#1924; read from the reward records and the wallet history, lines with "from": "got here"); one line per account and item, then totals by kind of restore, and a total line. It refunds nothing and takes nothing back: a copy over the item's limit, a lodge of a type the account has, a consumable, a paid service or a bundle is left and counted. Skills and trophies are not given back. Without --apply it only lists. --apply needs --undo: what each account was given is written there before its commit, and --restore takes it back.
    A second run gives nothing (it still lists an account with only undecided copies; what stays undecided of an account it gave to is in the undo file); without --apply nothing is written. Run it once, with the server stopped, after `backup`.
    admin backfill-bundle-shares [--apply] [--account <id or handle> --force-run --payment <wallet id>] [--exclude <id or handle>]... (#1729) lets the copies of a bundle bought before each copy had a price be sold back (docs/server.md#selling-back): from the wallet history it finds each bundle payment and the account's copies of its items that have no purchase row, and writes their rows at their share of the price paid. One JSON line per payment (account, payment, currency, paid, the copies with their guid, item and share) and a total line; it ties a payment only when its items are one catalogue bundle's whole list, no other wallet row delivers one of them and exactly one run of copies without a purchase row holds them (every other payment is left with a `skipped` line giving the reason), and records the payment so a second run lists nothing. --exclude leaves an account out (repeatable); --force-run (with --account and --payment only) judges that one payment alone and drops the neighbour and window tests for it, for an account whose history the operator has read. An empty value is refused. It opens an existing database of this schema and never creates or migrates one; without --apply nothing is written and no write lock is taken. Run it once, after `backup` and one start of this version.
    admin mark-restored --account <id or handle> --from <guid> --to <guid> [--apply] (#1450) lets items put into an account by hand be sold back (docs/server.md#selling-back): each copy of the account with a guid from --from to --to (inclusive) that has no purchase row gets the restored mark a restored copy has. It prints one line per copy and a total line; a copy bought here keeps its price, a second run marks nothing, other accounts are untouched, and the sale rules (start kit, equipped, ammunition...) still decide each copy. Without --apply nothing is written.
    admin weapon-skills [--apply] [--account <id or handle>] gives each weapon type one shooting skill: every account's weapon skill rows of one weapon family become one row under the family's representative, with the highest XP any of them holds (no skill is lowered).
    It prints one line per account and family that changes (the rows before and after, ascending by account, then family), one line per family (accounts that change, accounts with a row that rises, how many of them on an item the Skills tab shows, the largest and total rise in XP) and a total line. Without --apply nothing is written; --apply
    changes each account in one transaction; a second run changes nothing. It never runs at start. Run it once, with the server stopped, after `backup` (docs/server.md#one-shooting-skill-per-weapon-type).
    admin restore-stats [--apply] [--account <id or handle>] (#1511) gives the accounts whose archive claim found no statistics (their latest restore says `statistics (not in the zip)`, and they have no statistics row) the statistics of the `Public_user/getByHostname` reply that claim kept, without restoring them again: skills, wallet and play stay.
    It prints one JSON line per account (account, hunterscoreBefore, hunterscoreAfter, achievementsChanged, thresholdsEarned) and a total line (accounts, skipped, pending, applied); `skipped` counts the qualifying accounts whose kept reply has no statistics (nothing to restore); an account with a hunt the server has not counted yet gets a pending line and is left alone (start the server once, then run again). It opens an existing database of this schema and never creates or migrates one. Without --apply nothing is written and no write lock is taken; --apply changes each account in one transaction and counts its hunterscore and achievements as a restore does; a second run lists nothing. Run it once, with the server stopped, after `backup` (docs/server.md#restore-stats).
    admin restore-skills [--apply] [--account <id or handle>] (#1512) gives the accounts whose archive claim stored a new player's skills (their latest restore says `not in the zip: skills`) and that have statistics (run restore-stats first) an estimate of their tracking and spotting: per species the estimate of its counts (spotting 0.1 + 2 x spots, tracking 0.1 + 0.8 x 2.31 x tracks XP, at most the top level) plus the XP earned here since the restore; a skill is never lowered, a species with no count is left.
    It prints one JSON line per account and species that changes (account, species, name, trackingBefore, trackingAfter, spottingBefore, spottingAfter: the numbers of Skill/list) and a total line (accounts, rows, skipped, applied); `skipped` counts the qualifying accounts with no statistics row. Without --apply nothing is written and no write lock is taken; --apply changes each account in one transaction and marks its restore (a line in its report), so a second run lists nothing. It opens an existing database of this schema: a missing one or one that is behind is refused (`admin migrate`), nothing is created or migrated. Run it once, with the server stopped, after `backup` (docs/server.md#restore-skills).
    admin weapon-families prints the table of every weapon item of the catalogue (Markdown, ascending by id): id, name, finish, the family (its representative's id) and why the item is in it (name, chain, shares, alone), then a count line. It writes nothing and the same catalogue prints the same bytes (docs/server.md#weapon-families).
    admin mission-weapons <folder> writes the two audit tables of the weapons the mission objectives accept into the folder: mission-objectives.md (every objective, its weapon condition and the accepted weapons) and weapon-missions.md (every weapon and the objectives that accept it). A community server's catalogue only; the same catalogue gives the same bytes (docs/server.md#weapons-of-a-mission).
    admin ban <account: user id or handle | Steam id (17 digits)> [reason] [--with-ips] bans the Steam id for good (no sign-in with it, deleting the account does not lift it) and sets banned on its current account, if any. The reason is private to the operator (kept in banned_steam, never shown to the player). admin ban --list prints the bans in force (Steam id, time, reason). --with-ips also bans every address the account used in the stored window (an IPv6 address as its /64), as ban-ip does.
    admin unban <Steam id> lifts the ban of the Steam id and of its account; the ban stays on record, the review list shows it on a claim of that Steam id.
    admin ban-device <account: user id or handle | Steam id (17 digits)> [reason] [--only-key <key: 8 characters or more>] [--with-linked] previews a ban of the account's PCs and changes nothing: the device keys it used and every account that used one of them; in a block of their own, the further keys of those accounts, not included. `admin ban` never bans a PC.
    admin ban-device <account> [reason] [--only-key <key>] [--with-linked] --apply --expect <check code of the preview> bans the listed keys and accounts (docs/server.md#pc-bans): every account that used a listed key is banned. --with-linked: also what is reached through others, with its own code. --list: the banned keys.
    admin unban-device <key: 8 characters or more> lifts the ban of a PC; its accounts stay banned until `admin unban`.
    admin signout <account: user id or handle | Steam id (17 digits)> ends every cookie session (website, launcher) and every game token of the account, as the player's own "Sign out everywhere" does (docs/server/sign-in.md#session-guard): a running game fails its next request. Nothing else is changed; the player signs in again with Steam.
    admin devices <account: user id or handle | Steam id (17 digits)> lists the account's cookie sessions (id, kind, browser or launcher version, language, first and last use) and the read counts of its last 14 days (day, reads, busiest minute).
    admin ban-ip <ip | cidr> [reason] bans an address or a range (docs/server.md#network-logs): an IPv4 address bans itself, an IPv6 address its /64, a range exactly that range; the sign-in, Start game and every request of the game with a token from it are refused as a banned Steam id's are, and a signed-in website request from it is signed out. The ban is also made a Cloudflare IP Access Rule when the settings have cloudflare_api_token and cloudflare_zone_id. A range with a private, loopback, link-local or shared address or a trusted_proxies entry in it is refused.
    admin ban-ip --list <ip | cidr> changes nothing (an existing database of this schema is opened as the dry runs do: nothing is created, migrated or purged): it prints the range a ban would hold, whether it may be banned and the accounts seen in it, to read before a ban. admin ban-ip --list prints each ban with its reason, time, the accounts seen on it and whether Cloudflare has its rule (a lifted ban whose rule could not be removed is listed as lifted); admin ban-ip --sync creates the missing rules and removes those of lifted bans. admin unban-ip <ip | cidr> lifts a ban and removes its rule.
    admin range lists the running range sessions (docs/server.md#range-session); admin range --end ends them all: every token of their games is deleted, so those games are signed out.
    admin boards-check <db file> [--local <account id>] MIGRATES AND WRITES the copy of a state.db it is given (a schema before 54 gets its `bests` table filled): never give it the live file. It makes every leaderboard twice, from the players' data as before schema 54 and from `bests`, and prints both times, the time of the best 100 of every species (score and range) of the current season and of the Hall of Fame of the season before, the time of rebuilding every account's rows (the slowest, and its place by harvests; each rolled back) and the rows on which the two differ; exit 1 when any (docs/server.md#leaderboards-and-seasons). --local is the recorded player's account, on no board; without it, the settings' recorded player (the install's connect sample), as the server takes it.
    admin campaign-check <db file> [runs] works on a scratch copy of a state.db it makes and deletes (give it a copy of the live file, never the live file): the state starts on it (migrates, and fills `event_counts` when the rule of the event changed), then the standing of the event of settings.json that has a campaign is made twice, recounted from every account's harvests as the panel did before the table, and read from `event_counts`, and the whole panel answer of the first hunter of the board is timed three ways: the old way with the standing kept, the old way right after it expired (a recount) and from the table. It prints the times (median of `runs`, 5 by default), the time of the fill alone, the whole panel answer of every account that gets one, in parts (median, p90 and slowest, alone and while a writer holds the write lock), and the lines on which the two standings differ (each account's count, the total, the board, the tiers); exit 1 when any (docs/server.md#per-player-aggregates).
    admin hold-profile <archived name | user id> [reason] makes every claim of that archived profile wait for the operator (whatever its hunterscore and account; a `claim` of yours still works); the player sees the same note as for any waiting claim. admin unhold-profile <archived name | user id> lifts it.
    admin hold-account <account: user id or handle | Steam id (17 digits)> [reason] watches an account without banning it: its claims, renames and uploads wait for the operator, and each of its sign-ins, starts and claim lookups posts a line (account, action, time, address) to the review channel, and each of its hunts a line with its figures; hunting, the store and multiplayer work as usual. It is kept by Steam id, so a new account of it is held too. admin unhold-account <same> lifts it. admin hold --list lists the holds (docs/server.md#operator-holds).
    admin hold --report <account> [--days N] prints them for every hunt of the last N days (30) with the server's medians; admin hold-note <account> "<text>" adds a dated note to the hold (at most 500 characters), and the lists show the newest one.
    admin lock-account <account: user id or handle | Steam id (17 digits)> [reason] freezes an account (a dispute, a legal request, a taken-over account): its owner cannot sign in, start the game or play (its web sessions and game tokens end at once), and every other player finds it as a name that does not exist (profile pages, boards, the games list, friends, messages, photos); nothing of it is deleted. It is kept by Steam id, so a new account of it is locked too. A locked contributor is out of the event community total and gets no event prize: unlock before admin event-prizes only an account locked for a dispute or a request, not a taken-over one (the unlock hands it back). Nothing is paid to a locked account (referral rewards, bug bounty), and nothing skipped is paid by itself at the unlock: run `admin referral pay-qualified --apply` and `admin referral pay-welcome --apply` for its referral steps and welcome reward, and `admin bounty pay` for a bug bounty (the log has `bug bounty: issue #<n>: account <id> is banned, locked or being deleted`). admin unlock-account <same> lifts it and gives everything back (the player signs in again). admin lock --list lists the locks (docs/server.md#account-locks).
    admin avatars [--account <id or handle>] [--dry-run] sets the uploaded avatar of every account (or one) whose avatar is the default or a dead upload link, from the avatar host (it must be in picture_link_hosts);
    it prints one line per account: id, handle, set / no uploaded avatar / fetch failed. --dry-run fetches nothing.
    admin avatars --from-game [--account <id or handle>] [--apply] (#1782) gives every account (or one) whose avatar is one of the game's list (the default included) and that took a look-at-self picture in game its newest one as its avatar: dry run without --apply (one line per account and the counts: nothing is created, migrated or written; accounts with their own picture, imported or other, keep it; banned or locked ones are left alone).
    admin avatar reset <account: id or handle> (#1782) sets the account back to the default listed avatar (its head and body stay) and removes its imported and in-game pictures and its look-at-self photos, so the backfill does not give them back: moderation of a picture.
    admin rescore [--account <id or handle>] [--kill <id>] [--apply] scores the stored harvests again with today's rules (every account, one, or with --kill, that account's one harvest) and prints one JSON line per harvest whose score changes:
    {account, kill, species, oldScore, newScore, gmsPaid, context, huntStored} (context: what the kill stored when it was made, null for a kill from before it was stored; huntStored: the hunt row had no event decision, so the kill was judged by the hunt its context stored: it is listed, also for a payment with no score change, and never written or paid, nor counted in the account's line), then a line per account that changed or would be paid. Without --apply it writes nothing; --kill needs --account (kill ids are per account). gm$ already paid are not taken back.
    admin ethics [--account <id or handle>] [--apply] judges every stored kill again by today's ammunition rule (a possessed animal: the event's silver only; a normal one: its species' list, no silver) and prints one JSON line per kill that changes or is reported, in account and kill order:
    {account, kill, species, change, flag, reason, ammo, basis, coat, score, board, boardRows, top10, taxidermied, lodge, slot, photo, gms, ifNormal, ifPossessed, huntStored, context}. context: what the kill stored when it was made (its verdict beside today's); huntStored: the hunt row had no event decision, so the kill was judged by the hunt its context stored: the line is listed and --apply never writes it. change: disqualify (unethical with a stored score: it loses the score and its leaderboard rows),
    unscored (made before the schema-41 step, unethical now and ethical by the rule it was judged by then, no score stored: nothing to change, listed on every run so the list is complete), requalify (ethical, no score: scored and paid as rescore does), flag (only flagged), unflag (its flag goes: the cause is gone).
    flag: kept (unethical and taxidermied or mounted in a lodge, which it keeps) or undecided (a kill of a hunt the server could not decide: it keeps the verdict it was made under, ifNormal and ifPossessed give the rule's two verdicts).
    reason: silver_on_normal | not_silver_on_possessed | not_permitted | undecided; basis: coat | species | hunt | undecided. board: it holds a leaderboard row now (boardRows of them, top10 in a top 10). gm$ already paid, taxidermies, lodge mounts and trophy shots stay.
    Closed hunts whose stored statistics count a verdict otherwise than today's rule are counted again, and the hunterscore with them: whole when a hunt holds a kill with a changed verdict or names an event's species; any other only when nothing but its ethical_kills differs, and never when it has no events of its own (a restored hunt). A dry run first prints one line per such hunt, also for a hunt none of whose kills has a line: {account, hunt, change: "huntStatistics", kills, ethicalKills, newKills, newEthicalKills} (over all species, as stored and as counted now).
    Then a total line. Without --apply the judging writes nothing and takes no lock (the start-up takes the short write transactions of every admin command); --apply writes each change and each account's recount in its own short transaction, and is meant to be run with the server stopped; one --account may be applied beside the running server on the conditions in docs/deploy.md. A second --apply changes nothing (it prints the unscored lines again).
    admin ethics list [--account <id or handle>] [--kind kept|undecided] [--reason <reason>] [--species <id>] [--since <ISO date>] prints the flagged kills (table unethical_kills), one JSON line each, and a total line.
    admin carcasses [--apply] (#2175) gives the stored carcass pick-ups and carcass sightings the elk's species, flags their events and takes what they added off the hunt statistics, the achievement counters and the hunterscore (no gm$ or mission ever counted one). One JSON line per row that changes: {account, change, kill|event|hunt|id, from, to}, then a total line with the number per kind of change. Without --apply it only reads and takes no write lock; --apply writes each account in its own short transaction (players may hunt meanwhile). A second --apply changes nothing.
    admin kill <account: id or handle> <kill> (#1966) prints one JSON line with what the server stored of that kill: {account, kill, species, context, hits: [{event, context}], hunt: {id, event, sent, undecided, source, at}}: the kill's context, its hits (the rows its context names; for a kill with no context the rows of its harvest, null when another kill has the same harvest) with their contexts, and the event decision of the kill's own hunt with its source (connect, host, backfill) and time (null: unknown; hunt null when that hunt is gone). A context, or a copy's missing columns, reads null. It opens an existing database of this schema without migrating it and writes nothing; the start-up's diagnostics go to stderr.
    admin gallery-details [--account <id or handle>] sets the species, score and kill of every restored gallery picture (or of one account's), and restores the saved profile background and ribbon an account lacks, from the zips the server kept (restores/<account>/): nothing is fetched, added or removed;
    it prints one line per account: id, handle, pictures updated of pictures restored.
    A running hunt receives them with its next heartbeat (update 10 / update 15); otherwise the next connect carries them.
    Negative amounts take currency away. With the server running, the same is in its admin API (http://localhost/swagger).
    spawn adds a group to spawn.json in the data folder: the next hunt (connect) has it; x/z default to the start.
    admin missions-rollback [--apply] [--account <id or handle>] reopens the mission objectives the earlier, laxer rules finished without their conditions: each finished harvest or clue objective whose title the server fully understands is checked again against the harvests and clues
    made since its mission was activated, and one that no harvest or clue meets is reopened (one with words the server does not read stays finished and is counted as `kept: not understood` in the total line; so does one met only when a place without a shape in `mission_areas.json`, that the game said nothing of, is taken as entered: its account's line lists it) (a completed mission that loses one is active again, and the missions it had made available are activated so nobody is locked out). gm$, em$ and items already paid are not taken back;
    missions completed before a restore are never touched. Without --apply it only prints one line per account with a change and a total, and writes nothing; --apply changes the rows and keeps a record per account (table mission_rollbacks).
    Run it once, with the server stopped, after `backup`.
    admin card-copies [--account <id or handle>] (#1962) replaces the card token of the account (or of every account, and of every card folder the store has, also those of accounts the database does not know), so no drawn harvest card copy of before is asked for any more, and deletes the copies from the picture store (the folder `photos/-<id>/`): the next share link draws its card again. Safe in the running container. With --account an id also works for an account that is gone (a moved or deleted one whose copies a failed delete left); the way to settle a failed delete ("the card copies of account N were not removed") or before an old image runs again (docs/deploy.md#rollback).
    admin mp-harvests [--apply] moves the harvests of multiplayer games that were credited to the player who harvested the animal to the player who shot it last (the rule the server applies now): for each stored harvest it looks for another account's hit on the same animal (same reserve,
    same individual and species, in the ten minutes before the harvest, in a hunt that overlapped and was still running; both hunts must hold a network event, 29, and both players' records of the animal must agree) newer than the harvester's own last hit. A moved harvest takes its page (a taxidermy or skull bought with it too), kill row and events to the shooter, and a mounted trophy is taken
    off the harvester's lodge; the gm$ are NOT moved (what the harvester was paid stays his, the shooter gets none for it; the shooter's missions checked again may pay their own rewards); each move is one transaction (a failed one is undone and counted); the harvester's missions lose only the objectives that harvest finished (listed in the dry run), the shooter's are checked again, the hunterscore of both is made again, and a record per account and move is kept (table mission_rollbacks).
    It prints one line per moved harvest (kill, species, from, to, gm$) and a total; the first harvest of an animal moves, a second one stays. Without --apply it only prints and writes nothing. Run it once, with the server stopped, after `backup`.
    admin missions-recheck [--account <id or handle>] is the dry run of what the server does at every start: each active mission's open harvest, clue and arrive objectives are checked again against the stored harvests, clues and places under today's rules. It prints one line per account and mission
    (the objectives that would be finished, and, when that completes the mission, the gm$ and em$ it pays), then a total. The start only finishes objectives (it never reopens one, and a finished one is never checked). The dry run writes nothing of its own: each account's check is rolled back, and with spawn_named_animals on the ids the new rules give named animals are worked out in memory (named_animals.json is not written). Loading the state still does the start's normal upkeep on state.db (purge of expired items, the start kit, hunterscore, the migrations), so run it on a copy of the data, with the server stopped. It needs the data folder's state.db and does not create it.
    admin missions-backfill [--apply] [--account <id or handle>] is for the missions the operator's mission_rules.json marks `"finish_all": true` (#2054): each active such mission's open harvest, clue, arrive and spot objectives are checked again against the stored events, and an event finishes EVERY open objective it meets (the server's start never does: it finishes the first one, and reads no stored sightings). It prints one line per account and mission (the objectives, and, when that completes the mission, its pay), one line per mission (objectives and accounts) and a total. Without --apply nothing is written; with --apply the same objectives are finished and paid as the start would, and a second run finds nothing. Run it with the server stopped (one --account may be applied beside the running server on the conditions in docs/deploy.md), after `backup`, and first without --apply on a copy of the data.
    admin missions-audit [--hours N] [--account <id or handle>] [--discord] lists the mission objectives completed in the last N hours (default 24) that look suspicious, one line per objective
    (flag | mission | objective | handle | what met it), grouped by flag (borderline, unmet, rule changed, fast, shared, spike), then the counts. It writes nothing. --discord prints Markdown messages of at most
    2000 characters, separated by a line ---8<---, for a webhook, with one line for the count of `rule changed` instead of one per objective.
    admin missions-stuck [--days N] [--account <id or handle>] [--discord] [--min-candidates N] [--min-sample N] [--min-share P] lists the open harvest, spot and clue objectives the server understands that players of the last N days (default 14)
    attempted and never completed: one line per objective with its candidate events, the accounts that have it open, how many accounts completed it here, how many candidates each condition refused and what the most refusing one saw.
    Listed: at least --min-candidates (5) candidates and no completion, or one condition refusing at least --min-share (90) percent of at least --min-sample (10) candidates. It writes nothing. --discord as for missions-audit.
    admin message --account <id or handle> "<text>" | admin message --all [--yes] "<text>" puts one unread inbox message from the server's notice sender (the one the review decisions write) in one account's inbox or in every account's: plain text, kept as written, at most 2000 characters.
    --all asks for confirmation with the number of accounts; --yes answers it (needed when the input is not a terminal). The game, the launcher and the website show the message as unread.
    admin messages [--account <id or handle>] lists the replies players left to the server, newest first; admin messages --sent lists what was sent (time, recipient, text), newest first; --account narrows either to one account (--sent: its messages and the ones to everyone).
    admin news add|list|edit|hide|lang publishes and changes the posts of the website's and the launcher's feed (state.db in the data folder; a running server shows a change within a minute): `admin news` prints its options.
    admin rename <account> <new handle> [--apply] gives one account (user id or handle) a new handle, checked as a sign-up checks it (3 to 30 letters, digits, - or _, starting with a letter or a digit; free in any case). It changes `accounts.handle` and the handle in the account's profile in one transaction, so the website, the launcher and the game name the new handle at once and the old one is free. Without --apply it writes nothing and says what it would do.
    admin revoke <account> [--delete] [--force] [--apply] [reason] undoes a wrong restore (an archive claim or a restored backup zip) of one account (user id or handle). Without --apply it writes nothing and prints what would go: one `name: count` line per row kind (every table it clears, the restored files, the restore records, friend edges), then what the account did since its earliest restore (hunts, events, wallet changes).
    Without --delete the account is back to the starting profile (items, trophies, lodges, achievements, restored gallery, friend edges; skills and kit as a new account's, the wallet too when a backup zip was restored: a claim never replaced it), its restored user ids and the archived profile are free again (the claim row becomes `revoked` with the reason, which the player gets in the inbox), and the archived name it took is replaced by user-<id>; hunts, kills and photos taken here stay.
    With --delete the account is deleted as the website's delete does (its Steam id waits 24 hours before it can claim; a held or banned account's evidence archive is written first, as for the website's delete). An account that played since its earliest restore, or restored a backup of its own as well as a claim, is refused unless --force; a restored backup zip that gave the account its user id can only be deleted. The reason is at most 500 characters.
    admin photos-move [--apply] [--account <id>] [--verify] [--delete-local] [--pull] (#1851) moves the players' pictures from the local folder `<data_dir>/photos/` to the bucket of the `photo_store` block (without the block it says so and exits 1). Run it in this order: a dry run (counts only), then restart the server with the photo_store block, then `--apply`, then `--verify`, then after a day of live traffic `--delete-local --apply`. `--apply` and `--delete-local` are for AFTER the switch: before it the server still rewrites and deletes files on disk, so the bucket would keep an old copy, and a late upload of an old version would look newer than the file on disk. It reads the folder and the bucket directly, never through the fallback store. Without --apply it only reports, per account and in total: files and bytes local, in the bucket with the same size and MD5, superseded in the bucket (other content, but the bucket's object is newer than the local file: after the switch the server never writes the folder, so the object is the current version), missing in the bucket, different in the bucket (other content and the local file is not older: reported, never overwritten, never deleted) and only in the bucket, and the first 20 of each kind of line (superseded and problems) with both modification times. --apply copies what is missing (write-once, 8 uploads at a time, a progress line every 1000 files); a second run does only what is left, and it is safe beside a running server. --verify (read only) compares every local file with the bucket and exits 2 only when a file is missing in the bucket or different (superseded and only-in-the-bucket are no failure); where the bucket's ETag is not an MD5 the objects are downloaded and compared byte by byte, and the output says so. --delete-local --apply deletes a local file only when this run's own fresh listing of the bucket has an object of that name with the same size and MD5 (or bytes), or a newer object that supersedes it, and the file is still the one that was compared; it stops at the first error, removes the empty account folders and prints what remains; without --apply it prints what it would delete. --pull --apply copies objects missing on the disk back (rollback aid). --account limits any mode to one account. Exit 0 done, 1 usage or settings, 2 a copy, verification or listing problem. Run --verify in the same session before --delete-local.
    admin evidence list|delete <file> works on the evidence archives (`<data_dir>/evidence/<account id>-<UTC time>.zip`) that the delete of a held or banned account keeps: `list` prints one line per file (name, size, time), `delete` removes one file by its bare name (a path is refused). Nothing deletes an archive but this command.
    admin photos-check tries the `photo_store` block of settings.json against the bucket: it puts a probe object photos/0/check-<random>.jpg, reads, lists and writes it again (which must be refused as it exists), deletes it and tries the batch delete of an account's deletion, printing the time of each step and whether the ETag is the object's MD5. It removes the probe even after a failure and exits 1 on a failure, naming the step and the HTTP status and S3 error code. Without the block it says so and exits 0. The server reads the block at its start only: a change needs a restart.
    admin backups-check (#1869) tries the `backup_store` block of settings.json against the backup bucket: it puts a probe object backups/check-<date>-<time>-<random>.txt, reads its head (size and MD5), gets it back, lists the prefix and then tries to delete it. A refused delete (`delete: refused`) is the wanted answer: the bucket lock is active. An accepted delete prints a WARNING (the bucket has no lock rule, a key can delete backups) and exits 2. The probe stays in the bucket until the lifecycle rule expires it. A failed step prints `FAILED` with the step and the HTTP status and S3 error code, never a key or the secret. Exit 0 when every step passed, 1 without the block, 2 when a step failed or the delete was accepted. Run it in the `server-backup` service.
    admin backups-list (#1873) lists the backups of the `backup_store` bucket (keys `backups/<name>-<yyyymmdd>-<HHmmss>.db`; other keys are ignored): one line per object with its key, size, time (UTC) and MD5, in key order, then `<n> objects, <bytes> bytes`. It only reads the bucket. Without the block it says so and exits 1; a failed listing exits 2.
    admin backups-pull <yyyymmdd> [--key <key>] [--to <folder>] (#1873) downloads the day's newest backup (several that day: the others are named in the output and `--key` pulls one) into the folder (default /backups) as `state-<yyyymmdd>-<HHmmss>.db`, written as `<file>.<random>.part` (the leftover `.part` files of earlier pulls of that file are deleted first), checked against the bucket's size and MD5 and renamed (`backups-pull: <path> <bytes> bytes md5 ok`). It never overwrites a file (exit 1) and needs the object's size plus 1 GiB free in the folder (exit 1); a failed download or a mismatch deletes the .part and exits 2. The pulled copy is not rotated and staging does not read it: copy it into place as docs/deploy.md "Restore" says. Run both in the `server-backup` service.
    """;

const string ImportUsage = """
    Restore a backup zip into an account of state.db in the data folder (the zip's reader is src/Restore).

    Usage (repo root): dotnet run --project server/Server -- import backup <zip> [--account <id>] [--take-back-seen]
                       dotnet run --project server/Server -- import pictures <zip> --account <id>
    Any zip is accepted. The account's profile (items, wallet, skills, profile, statistics, achievements, trophies, lodges) is
    replaced, not merged; hunt history stays; the old database is copied beside it first. Without --account the account is the zip's
    user id (created when it does not exist), on a local server (offline_mode true) the local account. The zip is kept in the data folder.
    An account referral rewards were taken back from is refused with what was taken and what the zip holds; --take-back-seen restores it all the same (docs/server/restore.md#review).
    import pictures restores only the zip's pictures (gallery, kill photos, score pages, avatar) onto an existing account and leaves everything else as it is.
    No picture of the account is removed, and one it already has is not added twice. With the zip of one of the account's restores it also fills the gallery entries left without a picture, or removes them; another zip only adds. Gallery links the zip holds no file for are read from what the upload kept, or fetched from picture_link_hosts.
    """;

const string ReviewUsage = """
    The backup zips and the archive claims players sent: every one is kept for an operator and never restored automatically.

    Usage (repo root): dotnet run --project server/Server -- review list | review approve <id> [--keep-handle] [--take-back-seen] [--account <account id>] | review reject <id> [--account <account id>] [reason]
    An id is a number for a zip, c<number> for a claim (c12), or r<account>-<8 hex> for a refused zip (r2000000001-1a2b3c4d).
    --account <account id> (zips only): refuse, and change nothing, when the waiting zip belongs to another account: copy it from the alert or from list.
    list shows each kept zip: id, account, the zip's user id and handle, time and note; "steam id matches" is information, not proof.
    A claim line: c<id>, claim, account, archived user id, archived handle, hunterscore, time, "backup restored" when the account restored its own backup, note; then, when the claiming Steam id was banned before and the ban lifted, "steam id banned before: <ban date>, lifted <date>".
    A hold line: `held profile` (archived user id, handle) or `held account` (Steam id, account), then the time, the reason and, for an account with a `hold-note`, the newest one. A rename line: n<request>, rename, account, old -> new name, time: a held account's rename waits; `approve n<request>` renames it as the player's own rename (his cooldown starts at his request; the rules are checked again, and it applies only the name that was listed) and `reject n<request>` keeps the name and tells the player.
    A banned line: banned, Steam id, account (none: it has no account), the number of sign-in attempts and the time of the last, for a Steam id banned now that tried to sign in (nothing to approve: `admin unban` lifts the ban).
    A lock line: `locked account`, Steam id, account (none: it has no account), handle, time and reason (nothing to approve: `admin unlock-account` lifts it).
    A refused line: r<account>-<8 hex>, refused, account, handle, time, size, reason. Those are zips the reader could not read; they stay until you reject them.
    approve restores a zip by the community rules (once per game user id, never a user id another account holds; an account that has played keeps
    its own user id) and prints the report or the refusal (the refusal is also the zip's note, which the player sees);
    --keep-handle leaves the account its own name instead of the backup's.
    For a zip of an account referral rewards were taken back from, list shows a note under its row and approve is refused with it; --take-back-seen approves it all the same.
    approve c<id> restores the archived profile onto the claiming account (its user id never changes); --keep-handle leaves the account its own name.
    reject deletes the kept zip and its row and keeps the reason (the rest of the line) for the player. A rejected claim stays as a row with its reason.
    Both leave the player a notice in the game.

    review reports lists the problem reports the launcher sent (kept 30 days): reference (p<account>-<8 hex>), account, handle, time, trigger, size.
    review reports <reference> <file> copies that report's zip to <file> (it must not exist yet).
    review diagnostics <account: user id or handle> prints the account's last 30 days: crash reports (time, kind, module, top frames, message), hunts that ended
    without a disconnect (each with the launcher version that started it, when known), hunts under 60 s, how many times the game said the connection to the host failed (event 30), and the country, ASN and address of the hunts of the last 14 days (docs/server.md#network-logs).

    review shots lists the trophy shots players sent, every one kept for you and shown only once approved: id, account, handle, time, state, size, file name, the kept file's path and, when exactly one of the player's kills fits the name, the proposed kill
    (its id, animal, reserve, time and score; "has a picture" when it shows one now). review shots account <user id or handle> lists every file of that account, whatever became of it (review: kept; attached: approved, "attached imported" when it is in the gallery with no kill; removed: rejected).
    review shots --json prints the same as one JSON array, for a script or an agent: [{id, account, handle, ts, time, name, state, size, path, imported (attached rows: true for a gallery picture with no kill), proposed: {kill, animal, reserve, ts, time, score, hasPicture} or null, candidates: [every kill the name fits, as proposed], approve, approveGallery, reject}]; `approve`, `approveGallery` and `reject` are the
    arguments of the command that does it (after `review`), `approve` is null without a proposed kill (`approveGallery` is set on every kept file). --json also goes with `account`.
    review shots <id> save <file> copies a kept picture to <file> (it must not exist yet), to look at it.
    review shots <ids> approve [<kill id> | --gallery] makes a kept picture the trophy shot of the proposed kill, or of that kill of its account (one that shows no picture yet), whatever the file's name says; it shows at once. With --gallery (and no kill id) it goes to the player's
    gallery as an imported picture of no kill, with the date, reserve and animal of its file's name (its number is not shown): no score, rank, board or kill page changes. Use it for a picture of a kill the server does not have.
    <ids> is one id, a comma list and/or ranges (226-275, 226,230,240-245; up to 10000 ids) for approve and reject: one process does them in turn, each with its own line (`<id> approved: …`, `<id> rejected`, `<id> refused: <reason>`); a refusal does not stop the others, and the exit code is 1 when any id was refused. A kill id goes with one id only.
    review shots <ids> reject deletes a kept picture, or a picture approved before (from the gallery too); the same picture is not accepted again, except an imported (--gallery) one, which the player can send again.

    review messages lists the private messages players reported, newest report first: id, the reporter (account and handle), the sender, when it was sent and reported, the reason the reporter picked (spam, abuse, threat, other, or no reason) and the text (line breaks shown as \n). A report keeps its own copy of the text.
    review messages <id> dismiss deletes a report once you have dealt with it (ban the sender with `admin ban`). The reports that name an account go with it when it is deleted.
    """;

const string ClaimUsage = """
    Restore an archived public profile onto an account at once: no lookup limit, no review, no confirmation, whatever the hunterscore.

    Usage (repo root): dotnet run --project server/Server -- claim <account: user id or handle> <archived handle or user id> [--keep-handle]
    The account keeps its user id, hunts, kills and photos; its items, skills, achievements, trophies and lodges are replaced.
    --keep-handle leaves the account its own name instead of the archived one. An earlier claim row of the account is replaced.
    """;

if (args.Length > 0 && args[0] == "page-texts")  // the files of the page texts: no settings needed
    return PageTextsTool.Run(args[1..], Console.Out, Console.Error);

if (args.Length > 0 && args[0] == "mission-texts")  // the files of the mission texts: no settings needed
    return MissionTextsTool.Run(args[1..], Console.Out, Console.Error);

if (args.Length > 0 && args[0] == "item-texts")  // the files of the item texts: no settings needed
    return ItemTextsTool.Run(args[1..], Console.Out, Console.Error);

var words = args.ToList();
string? settingsFile = null;
if (words.IndexOf("--settings") is var at and >= 0)
{
    if (at + 1 >= words.Count) Die("--settings needs a file");
    settingsFile = words[at + 1];
    words.RemoveRange(at, 2);
}
settingsFile ??= Environment.GetEnvironmentVariable("SERVER_SETTINGS") ?? "settings.json";
Settings settings = null!;
try { settings = Settings.Load(settingsFile); }
catch (Exception e) when (e is InvalidDataException or IOException)
{
    // `backup --offsite` (compose's loop) exits 3, never 1: the loop takes exit 1 for an image from before --offsite and makes a plain copy, without the upload (#1871)
    Console.Error.WriteLine(e.Message);
    // check-in's 1 is a wrong command line: unreadable settings are a check-in that was not sent
    CliHooks.Exit(words is ["backup", ..] && words.Contains("--offsite") ? 3 : words is ["check-in", ..] ? 2 : 1);
}
Scoring.Load(settings.Cfg);

var cmd = words.Count > 0 ? words[0] : "serve";
const string Commands = "serve | admin | import | review | claim | coverage | backup | check-hosts | check-facts | check-in | mission-texts";
if (PictureCommand.Parse([.. words]) is { } pictureCommand)  // claim, import, most of review and the admin commands that write pictures or delete accounts
{
    await RunPictures([.. words], pictureCommand);
    return 0;
}
switch (cmd)
{
    case "serve": await Serve(); break;
    case "admin": Admin([.. words.Skip(1)]); break;
    case "import": Die(ImportUsage); break;  // a usage is PictureCommand's
    case "review": Review([.. words.Skip(1)]); break;
    case "claim": Die(ClaimUsage); break;  // a usage is PictureCommand's
    case "coverage": Coverage(words.Contains("--rules")); break;
    case "backup":  // `--offsite` with a backup_store block also uploads the copies (#1871); exit 2 when one failed
        if (DbBackup.Command(words.Skip(1), settings.DataDir, settings.Cfg, Console.Out, Console.Error) is var backupCode and not 0) CliHooks.Exit(backupCode);
        break;
    case "check-hosts":  // docs/server.md#the-game-without-the-player-kit
    {
        List<string> allow = [];
        for (var i = 1; i < words.Count; i++)
            if (words[i] == "--allow" && i + 1 < words.Count) allow.Add(words[++i]);
            else Die("usage: check-hosts [--allow <host name or source>]...");
        var db = Path.Combine(settings.DataDir, "state.db");
        return CheckHosts.Run(new Replay.Game(settings.Cfg, null, settings.MirrorDir), File.Exists(db) ? db : null, allow, Console.Out);  // read-only: safe beside a running server
    }
    case "check-facts": return FactsCheck.Run((string)settings.Cfg["install_dir"]!, Console.Out);  // docs/server.md#the-facts-file
    case "check-in":  // the host's audit script reports its jobs with it (docs/deploy.md#monitoring)
        if (CheckIn.Command([.. words.Skip(1)], settings.Cfg, Console.Out, Console.Error) is var checkInCode and not 0) CliHooks.Exit(checkInCode);
        break;
    default: Die($"unknown command {cmd}: {Commands}"); break;
}
return 0;

// text that comes from a player, his backup zip or an archive, as one console line shows it
static string Shown(string? text) => State.Printable(text, int.MaxValue, '?');

static void Die(string message)
{
    Console.Error.WriteLine(message);
    CliHooks.Exit(1);
}

// The database of a command run beside the live server (docs/deploy.md#admin-commands-on-the-vps, #2201): an existing one of this server's schema is opened, nothing is created, migrated or filled, so the command holds the write lock only for its own writes.
// `migrate`: an --apply that is run with the server stopped, which migrates the database as the server's start would; no command makes a new one.
// `olderCopy`: a read that answers null for a column it does not find, so it also takes a database from before an additive step.
State? CommandState(bool readOnly = false, bool migrate = false, bool olderCopy = false)
{
    if (migrate) RequireDatabase();
    else if (!olderCopy) CommandStore();  // refused before anything is loaded: loading can write the missing bonus-period row
    try
    {
        var state = Replay.LoadState(settings.Cfg, settings.DataDir, readOnly: readOnly, upkeep: false, migrate: migrate);
        if (state is not null) state.OldProfiles = new Archive((string)settings.Cfg["archive_db"]!);
        return state;
    }
    catch (RefillTakenOverException e) { Die($"{e.Message}: the command can simply be run again"); return null; }
    catch (InvalidOperationException e) { Die(e.Message); return null; }
}

// a command that migrates would make a new, empty database where there is none, or a schema in an empty file (the other opens refuse that themselves, Store.RequireCurrent)
void RequireDatabase()
{
    var path = Path.Combine(settings.DataDir, "state.db");
    if (!File.Exists(path)) Die($"no database at {path}");
    if (Store.WhyNotMigrated(path) is { } why) Die($"{path}: {why}: nothing was changed");
}

// A command that writes pictures or deletes accounts works on its own only while no server runs on the data folder; beside one it runs inside it, where the pictures' locks cover it (docs/server.md#picture-commands-and-the-running-server, #1863).
async Task RunPictures(string[] words, PictureCommand command)
{
    FileStream? alone = null;
    if (command.Loading == PictureCommand.Load.Import) Directory.CreateDirectory(settings.DataDir);
    if (command.Writes && Directory.Exists(settings.DataDir))  // no folder: no server holds it, and the command says that there is no database
    {
        try { alone = ServerLock.TryAlone(settings.DataDir); }
        catch (InvalidOperationException e) { Die($"{e.Message}; nothing was changed"); }
        if (alone is null)
        {
            if (words[0] == "import") words[2] = Path.GetFullPath(words[2]);  // the zip as this folder names it, not the server's
            var sent = await CommandRelay.SendAsync(settings.Listeners, settings.DataDir, words, Console.Out, Console.Error);
            if (sent != 0) CliHooks.Exit(sent);
            return;
        }
    }
    using var held = alone;
    State? state;
    try { state = command.Loading == PictureCommand.Load.Import ? Replay.LoadState(settings.Cfg, settings.DataDir, upkeep: false) : CommandState(readOnly: command.Loading == PictureCommand.Load.ReadOnly); }
    catch (RefillTakenOverException e) { Die($"{e.Message}: the command can simply be run again"); return; }
    if (state == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
    if (command.Writes) RequireDecisionKey(state.Store);  // before a picture is named under the key, or a delete is noted with it
    var code = await command.RunAsync(new(state, () => new Uploads(state, settings.DataDir) { Pictures = PictureLinks.FromCfg(settings.Cfg) }, () => OpenClaims(state), settings.Cfg, settings.DataDir, Console.Out, Console.Error));
    if (code != 0) CliHooks.Exit(code);
}

// Decisions.CheckKey for a command that writes what is keyed, before it reads or makes the key: the check alone, unless `write`
void RequireDecisionKey(Store store, bool calls = false, bool write = false)
{
    try
    {
        if (Decisions.CheckKey(store, calls, write) is { } line && write) Console.WriteLine(line);
    }
    catch (InvalidOperationException e) { Die(e.Message); }
}

// the same for a command that needs no player state; `olderCopy`: it answers without the tables a database from before an additive step lacks
Store CommandStore(bool migrate = false, bool olderCopy = false)
{
    if (migrate) RequireDatabase();
    try
    {
        var store = new Store(Path.Combine(settings.DataDir, "state.db"), null, upkeep: false, migrate: migrate);
        if (!migrate && !olderCopy) store.RequireComplete();
        return store;
    }
    catch (InvalidOperationException e) { Die(e.Message); throw; }
}

void Admin(string[] a)
{
    if (a.Contains("--help"))  // before anything is opened, as a usage error is
    {
        Die(a[0] switch { "news" => NewsCommand.Usage, "maintenance" => Maintenance.Usage, "traffic" => Traffic.Usage, "evidence" => Evidence.Usage, _ => AdminUsage });
        return;
    }
    if (a is ["migrate"])  // the schema step alone, for a database no server may start on yet (a restored copy before its IP bans are checked)
    {
        var database = Path.Combine(settings.DataDir, "state.db");
        if (!File.Exists(database)) { Die($"no database at {database}"); return; }
        if (Store.WhyNotMigrated(database) is { } why) { Die($"{database}: {why}: nothing was changed"); return; }
        try { _ = new Store(database, upkeep: false); }
        catch (InvalidOperationException e) { Die(e.Message); return; }
        catch (Microsoft.Data.Sqlite.SqliteException e) { Die($"{database}: not migrated: {e.Message}"); return; }
        Console.WriteLine($"{database}: migrated to this server's schema ({Store.Version}); nothing else was started");
        return;
    }
    if (a.Length > 0 && a[0] == "photos-move")
    {
        if (PhotoMove.Parse(a[1..]) is not { } move) { Die(AdminUsage); return; }
        if (R2Config.Parse(settings.Cfg["photo_store"]) is not { } r2) { Die("photos-move: settings.json has no photo_store block: the pictures are on the local disk, there is no bucket to move them to"); return; }
        var code = PhotoMove.Run(move, Path.Combine(settings.DataDir, "photos"), new R2PhotoStore(r2), Console.Out, Console.Error);
        if (code != 0) CliHooks.Exit(code);
        return;
    }
    if (a.Length > 0 && a[0] == "news")
    {
        var path = Path.Combine(settings.DataDir, "state.db");
        if (!File.Exists(path)) Die($"no database at {path}: the server has not run here yet");
        var code = NewsCommand.Run(a[1..], () => new News(CommandStore(), settings.DataDir), settings.Cfg, Console.Out, Console.Error, Console.In);
        if (code != 0) CliHooks.Exit(code);
        return;
    }
    if (a.Length > 0 && a[0] == "content-counts")
    {
        if (a.Length != 1) { Die(AdminUsage); return; }
        var path = Path.Combine(settings.DataDir, "state.db");
        if (!File.Exists(path)) Die($"no database at {path}: the server has not run here yet");
        var reading = CommandStore(olderCopy: true);  // a read: nothing is created, migrated or written
        reading.ReadOnly();
        foreach (var day in ContentCounts.Days(reading))
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(day, System.Text.Json.JsonSerializerOptions.Web));
        return;
    }
    if (a.Length > 0 && a[0] == "closed-counts")
    {
        if (a.Length != 1) { Die(AdminUsage); return; }
        if (!File.Exists(Path.Combine(settings.DataDir, "state.db"))) Die($"no database at {Path.Combine(settings.DataDir, "state.db")}: the server has not run here yet");
        var reading = CommandStore(olderCopy: true);  // a read: nothing is created, migrated or written
        reading.ReadOnly();
        foreach (var day in ClosedCounts.Days(reading))
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(day, System.Text.Json.JsonSerializerOptions.Web));
        return;
    }
    if (a.Length > 0 && a[0] == "closed-value")
    {
        if (a.Length != 1) { Die(AdminUsage); return; }
        var asked = CommandRelay.ReadAsync(settings.Listeners, "closed-value", Console.Out, Console.Error).GetAwaiter().GetResult();  // the command line is synchronous
        if (asked != 0) CliHooks.Exit(asked);
        return;
    }
    if (a.Length > 0 && a[0] == "player-ref")
    {
        // which account a value of the anti-cheat service's calls is, and back (docs/server.md#anti-cheat-service): read from the database, no admin listener needed
        if (a[1..] is not [var option and ("--hash" or "--account" or "--handle" or "--hunt"), var value]) { Die(AdminUsage); return; }
        var path = Path.Combine(settings.DataDir, "state.db");
        if (!File.Exists(path)) Die($"no database at {path}: the server has not run here yet");
        // reading the key makes one when there is none, and every value would then be a new one
        if (!File.Exists(path + ".jwtkey")) Die($"no {path}.jwtkey: no value has been made with this database yet");
        long? number = null;
        if (option is "--account" or "--hunt")
        {
            if (!long.TryParse(value, out var parsed)) { Die($"{option} takes a number, not {value}"); return; }
            number = parsed;
        }
        var reading = CommandStore(olderCopy: true);  // a read: nothing is created, migrated or written
        reading.ReadOnly();
        var found = PlayerRef.Find(reading, option == "--hash" ? value : null, option == "--account" ? number : null,
                                   option == "--handle" ? value : null, option == "--hunt" ? number : null);
        if (found is null) { Die($"no account for {option} {value}"); return; }
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(found, System.Text.Json.JsonSerializerOptions.Web));
        return;
    }
    if (a.Length > 0 && a[0] is "brought-harvests" or "restore-brought")
    {
        // the harvests one player's game brought to others (docs/server.md#anti-cheat-service), by his value in the service's calls; read from the database
        if (a[1..] is not [var bringer]) { Die(AdminUsage); return; }
        var path = Path.Combine(settings.DataDir, "state.db");
        if (!File.Exists(path)) Die($"no database at {path}: the server has not run here yet");
        var store = CommandStore(olderCopy: true);  // the server's start makes the tables; neither command does
        BroughtHarvest[]? rows;
        if (a[0] == "restore-brought")
        {
            // where decisions count, the boards are rebuilt with the command's rows: that needs the server's rules (the event and the competitions)
            if (store.Filtering)
            {
                if (CommandState() is not { } rules)
                {
                    Die("decisions count here and the server's rules cannot be loaded (install_dir): the boards could not be rebuilt, nothing written");
                    return;
                }
                store = rules.Store;
            }
            try { rows = Decisions.Restore(store, bringer, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); }
            catch (InvalidOperationException e) { Die(e.Message); return; }
        }
        else
        {
            store.ReadOnly();
            using var con = store.Open();
            rows = Decisions.List(con, bringer);
        }
        foreach (var row in rows ?? [])
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(row, System.Text.Json.JsonSerializerOptions.Web));
        if (rows is null)
            Console.WriteLine("nothing to restore: no harvest, decision or shadowed hunt is stored for this value; nothing written");
        else if (a[0] == "restore-brought")
            Console.WriteLine($"restored {rows.Length} brought harvests, {rows.Count(r => r.Hidden)} of them were left out (listed above as they were)");
        return;
    }
    if (a.Length > 0 && a[0] == "maintenance")
    {
        var path = Path.Combine(settings.DataDir, "state.db");
        if (!File.Exists(path)) Die($"no database at {path}: the server has not run here yet");
        var code = Maintenance.Run(a[1..], () => CommandStore(), DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Console.Out, Console.Error);
        if (code != 0) CliHooks.Exit(code);
        return;
    }
    // a state that only reads (nothing is created, migrated or written). The start-up's diagnostics go to stderr, so stdout holds the command's own output alone
    State ReadState(bool olderCopy = false)
    {
        State? loaded;
        var output = Console.Out;
        Console.SetOut(Console.Error);
        try { loaded = CommandState(readOnly: true, olderCopy: olderCopy); }
        finally { Console.SetOut(output); }
        if (loaded == null) Die("no connect sample in the install: nothing to seed the player state from");
        return loaded!;
    }
    if (a.Length > 0 && a[0] == "hunting")
    {
        if (a is not ["hunting", "daily", .. var options]) { Die(HuntingExport.Usage); return; }
        if (HuntingExport.Parse(options, out var problem) is not { } export) { Die(problem); return; }
        if (export.Write(ReadState(olderCopy: true), Console.Out, Console.Error) != 0) CliHooks.Exit(1);  // with `--csv -` stdout is the file
        return;
    }
    if (a.Length > 0 && a[0] == "evidence")
    {
        var code = Evidence.Run(a[1..], settings.DataDir, Console.Out, Console.Error);
        if (code != 0) CliHooks.Exit(code);
        return;
    }
    if (a.Length > 0 && a[0] == "photos-check")
    {
        if (a.Length != 1) { Die(AdminUsage); return; }
        if (PhotoCheck.Run(R2Config.Parse(settings.Cfg["photo_store"]), Console.Out, Console.Error) != 0) CliHooks.Exit(1);
        return;
    }
    if (a.Length > 0 && a[0] == "backups-check")
    {
        if (a.Length != 1) { Die(AdminUsage); return; }
        var code = BackupCheck.Run(BackupStoreConfig.Parse(settings.Cfg["backup_store"]), Console.Out, Console.Error);
        if (code != 0) CliHooks.Exit(code);
        return;
    }
    if (a.Length > 0 && a[0] == "backups-list")
    {
        if (a.Length != 1) { Die(AdminUsage); return; }
        var code = BackupRestore.List(BackupStoreConfig.Parse(settings.Cfg["backup_store"]), Console.Out, Console.Error);
        if (code != 0) CliHooks.Exit(code);
        return;
    }
    if (a.Length > 0 && a[0] == "backups-pull")
    {
        if (BackupRestore.ParsePull(a[1..]) is not { } pull) { Die(AdminUsage); return; }
        var code = BackupRestore.Pull(BackupStoreConfig.Parse(settings.Cfg["backup_store"]), pull, Console.Out, Console.Error);
        if (code != 0) CliHooks.Exit(code);
        return;
    }
    if (a.Length > 0 && a[0] == "traffic")
    {
        var path = Path.Combine(settings.DataDir, "state.db");
        if (!File.Exists(path)) Die($"no database at {path}: the server has not run here yet");
        var code = Traffic.Run(a[1..], () => CommandStore(), DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Console.Out, Console.Error);
        if (code != 0) CliHooks.Exit(code);
        return;
    }
    if (a.Length > 0 && a[0] == "rescore")
    {
        if (AdminApi.ParseRescoreArgs(a[1..]) is not var (name, kill, apply)) { Die(AdminUsage); return; }
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the player state from"); return; }
        long? only = null;
        if (name is not null && (only = AdminApi.ResolveAccount(loaded, name)) is null) Die($"no account {name}");
        List<(long, long, double)> scores = [];
        foreach (var r in loaded.Rescore(only, !apply, kill, scores))
        {
            foreach (var h in r.Harvests)
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { account = r.Account, kill = h.Kill, species = h.Species, oldScore = h.OldScore, newScore = h.NewScore, gmsPaid = h.GmsPaid, huntStored = h.HuntStored, context = h.Context }));
            if (r.Rescored > 0 || r.Paid > 0)
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { account = r.Account, rescored = r.Rescored, paid = r.Paid, gms = r.Gms, applied = apply }));
        }
        foreach (var b in State.BoundsReport(scores))
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { species = b.Species, gender = b.Gender, harvests = b.Harvests, outside = b.Outside, min = b.Min, max = b.Max, lowest = b.Lowest, highest = b.Highest }));
        Console.WriteLine(apply ? "applied (the boards of a running server show it at once)" : "dry run: nothing written; add --apply to write");
        return;
    }
    if (a.Length > 0 && a[0] == "boards-check")
    {
        if (a.Length is not (2 or 4) || a.Length == 4 && (a[2] != "--local" || !long.TryParse(a[3], out _))) { Die(AdminUsage); return; }
        if (!File.Exists(a[1])) { Die($"no database at {a[1]}"); return; }
        var local = a.Length == 4 ? long.Parse(a[3]) : Replay.SampleAccount(settings.Cfg) ?? -1;
        Console.WriteLine($"opening {a[1]}: it is migrated and filled if its schema is older than {Store.Version}, so this writes to it");
        if (BoardCheck.Run(a[1], local, Console.Out) != 0) CliHooks.Exit(1);
        return;
    }
    if (a.Length > 0 && a[0] == "campaign-check")
    {
        var campaignRuns = 5;
        if (a.Length is not (2 or 3) || a.Length == 3 && !(int.TryParse(a[2], out campaignRuns) && campaignRuns > 0)) { Die(AdminUsage); return; }
        if (!File.Exists(a[1])) { Die($"no database at {a[1]}"); return; }
        var scratch = Directory.CreateTempSubdirectory("campaign-check").FullName;
        var different = 0;
        try
        {
            File.Copy(a[1], Path.Combine(scratch, "state.db"));
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var loaded = Replay.LoadState(settings.Cfg, scratch, readOnly: true);
            if (loaded == null) { Console.Error.WriteLine("no connect sample in the install: nothing to open the copy with"); different = 1; }
            else
            {
                Console.WriteLine($"start of the state on the copy (open, migrate, the fills the schema needs): {timer.ElapsedMilliseconds} ms");
                different = CampaignCheck.Run(loaded, campaignRuns, Console.Out);
                Console.WriteLine($"fill of event_counts from every account's harvests (the fill alone, run again): {loaded.RefillCampaignCounts()} ms");
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(scratch, true);
        }
        if (different != 0) CliHooks.Exit(1);
        return;
    }
    // Before `--apply`, compare the `disqualify` and `unscored` lines of the dry run with a reference list; the output depends only on the database, so two dry runs over the same data print the same lines.
    if (a.Length > 0 && a[0] == "ethics")
    {
        var list = a.Length > 1 && a[1] == "list";
        Dictionary<string, string?> opts = [];
        for (var i = list ? 2 : 1; i < a.Length; i++)
        {
            var flag = a[i] == "--apply";
            if (!a[i].StartsWith("--", StringComparison.Ordinal) || opts.ContainsKey(a[i]) || !flag && i + 1 >= a.Length) Die(AdminUsage);
            opts[a[i]] = flag ? null : a[++i];
        }
        string[] known = list ? ["--account", "--kind", "--reason", "--species", "--since"] : ["--account", "--apply"];
        long? species = null, since = null;
        if (opts.Keys.Except(known).Any()
            || opts.TryGetValue("--species", out var sp) && !long.TryParse(sp, out _)
            || opts.TryGetValue("--since", out var at) && !DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _))
            Die(AdminUsage);
        if (opts.TryGetValue("--species", out sp)) species = long.Parse(sp!, CultureInfo.InvariantCulture);
        if (opts.TryGetValue("--since", out at)) since = DateTimeOffset.Parse(at!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUnixTimeSeconds();
        var loaded = CommandState(migrate: opts.ContainsKey("--apply"));
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the player state from"); return; }
        long? only = null;
        if (opts.TryGetValue("--account", out var named) && (only = AdminApi.ResolveAccount(loaded, named!)) is null) Die($"no account {named}");
        static Dictionary<string, int> Count<T>(IEnumerable<T> rows, Func<T, string?> key) =>
            rows.Where(r => key(r) is not null).GroupBy(r => key(r)!).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count());
        if (list)
        {
            var flagged = loaded.FlaggedKills(only, opts.GetValueOrDefault("--kind"), opts.GetValueOrDefault("--reason"), species, since);
            foreach (var f in flagged)
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
                {
                    account = f.Account,
                    kill = f.Kill,
                    kind = f.Kind,
                    species = f.Species,
                    coat = f.Coat,
                    reason = f.Reason,
                    ammo = f.Ammo,
                    basis = f.Basis,
                    ifNormal = f.IfNormal,
                    ifPossessed = f.IfPossessed,
                    taxidermied = f.Taxidermied,
                    lodge = f.Lodge,
                    slot = f.Slot,
                    lostScore = f.LostScore,
                    flagged = DateTimeOffset.FromUnixTimeSeconds(f.Ts).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                }));
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { total = flagged.Count, kinds = Count(flagged, f => f.Kind), reasons = Count(flagged, f => f.Reason) }));
            return;
        }
        var apply = opts.ContainsKey("--apply");
        var judged = loaded.JudgeKills(only, !apply);
        if (!apply)  // a recount can have no kill line: the operator checks it by these
            foreach (var h in loaded.RecountedHunts)
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { account = h.Account, hunt = h.Hunt, change = "huntStatistics", kills = h.Kills, ethicalKills = h.Ethical, newKills = h.NewKills, newEthicalKills = h.NewEthical }));
        foreach (var j in judged)
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
            {
                account = j.Account,
                kill = j.Kill,
                species = j.Species,
                change = j.Change,
                flag = j.Flag,
                reason = j.Reason,
                ammo = j.Ammo,
                basis = j.Basis,
                coat = j.Coat,
                score = j.Score,
                board = j.Board,
                boardRows = j.BoardRows,
                top10 = j.Top10,
                taxidermied = j.Taxidermied,
                lodge = j.Lodge,
                slot = j.Slot,
                photo = j.Photo,
                gms = j.Gms,
                ifNormal = j.IfNormal,
                ifPossessed = j.IfPossessed,
                huntStored = j.HuntStored,
                context = j.Context,
            }));
        var written = judged.Where(j => !j.HuntStored).ToList();  // the totals are what --apply writes: a kill judged by its stored hunt is listed, counted only in huntStored
        var lost = written.Where(j => j.Change == "disqualify").ToList();
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            changes = Count(written, j => j.Change),
            flags = Count(written, j => j.Flag),
            reasons = Count(lost, j => j.Reason),
            lostScore = lost.Sum(j => j.Score),
            boards = lost.Count(j => j.Board),
            boardRows = lost.Sum(j => j.BoardRows),
            top10 = lost.Sum(j => j.Top10),
            unscored = written.Count(j => j.Change == "unscored"),
            gmsKept = lost.Sum(j => j.Gms),
            gmsPaid = written.Where(j => j.Change == "requalify").Sum(j => j.Gms),
            recountHunts = loaded.Recounted.Hunts,
            recountAccounts = loaded.Recounted.Accounts,
            huntStored = judged.Count(j => j.HuntStored),
            applied = apply,
        }));
        Console.WriteLine(apply ? "applied (the boards of a running server show it at once)" : "dry run: nothing written; add --apply to write");
        return;
    }
    if (a.Length > 0 && a[0] == "kill")
    {
        if (a.Length != 3 || !long.TryParse(a[2], out var killId)) { Die(AdminUsage); return; }
        State? loaded;
        var json = Console.Out;
        Console.SetOut(Console.Error);  // the start-up's diagnostics (a refused settings block, an unknown sale) go to stderr: stdout is the one JSON line
        try { loaded = CommandState(readOnly: true, olderCopy: true); }  // nothing is created, migrated or written
        finally { Console.SetOut(json); }
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the player state from"); return; }
        if (AdminApi.ResolveAccount(loaded, a[1]) is not { } owner) { Die($"no account {a[1]}"); return; }
        if (loaded.KillRead(owner, killId) is not { } read) { Die($"no kill {killId} of account {a[1]}"); return; }
        Console.WriteLine(read.ToJsonString());
        return;
    }
    if (a.Length > 0 && a[0] == "gallery-details")
    {
        if (a[1..] is not ([] or ["--account", _])) Die(AdminUsage);
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        long? only = null;
        if (a.Length == 3 && (only = AdminApi.ResolveAccount(loaded, a[2])) is null) Die($"no account {a[2]}");
        try { foreach (var line in loaded.SweepGalleryDetails(settings.DataDir, only)) Console.WriteLine(line); }
        catch (RestoreException e) { Die($"refused: {Shown(e.Message)}"); }
        return;
    }
    if (a is ["avatars", ..]) Die(AdminUsage);  // the usages of these are PictureCommand's
    // A recruit whose unpaid entry a ban or `referral revoke` dropped is skipped by `pay-welcome` for good, also after an unban: pay him by hand (`admin item`, the wallet) if he should have it.
    if (a.Length > 0 && a[0] == "referral")
    {
        DateTimeOffset from = default;
        List<string> takeBack = [];  // `take-back`: the recruits and flags, its --keep-step values apart
        HashSet<long> keepSteps = [];
        if (a[1..] is ["mark-welcome", "--since", var marked, ..] && a.Length <= 5 && a.Skip(4).All(x => x == "--apply"))
        {
            if (!DateTimeOffset.TryParse(marked, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out from)) { Die($"--since needs an ISO time (no zone means UTC), not {marked}"); return; }
        }
        else if (a[1..] is ["take-back", _, .. var given])
        {
            takeBack = [.. given];
            for (int i; (i = takeBack.IndexOf("--keep-step")) >= 0; takeBack.RemoveRange(i, 2))
            {
                if (i + 1 >= takeBack.Count || !long.TryParse(takeBack[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var step)) { Die(AdminUsage); return; }
                keepSteps.Add(step);
            }
            if (takeBack.All(x => x is "--apply" or "--keep-rewards") || takeBack.Any(x => x.StartsWith("--", StringComparison.Ordinal) && x is not ("--apply" or "--keep-rewards"))) { Die(AdminUsage); return; }
        }
        else if (a[1..] is not (["list"] or ["list", "--account", _] or ["revoke", _] or ["pay-qualified"] or ["pay-qualified", "--apply"] or ["pay-welcome"] or ["pay-welcome", "--apply"])) { Die(AdminUsage); return; }
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        if (loaded.ReferralRefusal is { } refused) { Die(refused); return; }
        long? Resolve(string name) => AdminApi.ResolveAccount(loaded, name) is { } id && loaded.Store.AccountExists(id) ? id : null;
        switch (a[1..])
        {
            case ["list"]:
                foreach (var line in loaded.ReferralReport(null)) Console.WriteLine(line);
                break;
            case ["list", "--account", var name]:
                if (Resolve(name) is not { } listed) { Die($"no account {name}"); return; }
                foreach (var line in loaded.ReferralReport(listed)) Console.WriteLine(line);
                break;
            case ["revoke", var recruit]:
                if (Resolve(recruit) is not { } revoked) { Die($"no account {recruit}"); return; }
                var (done, message) = loaded.RevokeReferral(revoked);
                if (!done) Die(message);
                Console.WriteLine(message);
                break;
            case ["take-back", var theirs, ..]:
                if (Resolve(theirs) is not { } recruiter) { Die($"no account {theirs}"); return; }
                var recruits = new List<long>();
                foreach (var word in takeBack.Where(x => x is not ("--apply" or "--keep-rewards")))
                {
                    if (Resolve(word) is not { } one) { Die($"no account {word}"); return; }
                    recruits.Add(one);
                }
                var (why, report) = loaded.TakeBackReferrals(recruiter, recruits, takeBack.Contains("--apply"), takeBack.Contains("--keep-rewards"), keepSteps);
                if (why is not null) { Die(why); return; }
                foreach (var line in report) Console.WriteLine(line);
                break;
            case ["pay-qualified"] or ["pay-qualified", "--apply"]:
                foreach (var line in loaded.PayReferralMilestones(a.Contains("--apply"))) Console.WriteLine(line);
                break;
            case ["mark-welcome", ..]:
                foreach (var line in loaded.MarkWelcomePaid(from.ToUnixTimeSeconds(), a.Contains("--apply"))) Console.WriteLine(line);
                break;
            case ["pay-welcome"] or ["pay-welcome", "--apply"]:
                foreach (var line in loaded.PayWelcomeRewards(a.Contains("--apply"))) Console.WriteLine(line);
                break;
        }
        return;
    }
    if (a.Length > 0 && a[0] == "bounty")
    {
        var payment = a[1..] is ["pay", .. var payWords] ? BugBountyHook.ParsePayArgs(payWords) : null;
        if (payment is null && a[1..] is not (["list"] or ["list", "--account", _])) { Die(AdminUsage); return; }
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        if (loaded.BountyRefusal is { } refused) { Die(refused); return; }
        switch (a[1..])
        {
            case ["list"]:
                foreach (var line in loaded.BountyReport(null)) Console.WriteLine(line);
                break;
            case ["list", "--account", var name]:
                if (AdminApi.ResolveAccount(loaded, name) is not { } listed || !loaded.Store.AccountExists(listed)) { Die($"no account {name}"); return; }
                foreach (var line in loaded.BountyReport(listed)) Console.WriteLine(line);
                break;
            case ["pay", ..]:
                var (issue, reporter, level, thread, apply, quiet) = payment!.Value;
                if (apply) RequireDecisionKey(loaded.Store);  // the ledger's hashes are keyed by the same file
                (string Key, BountyOutcome Outcome, long Account)? result = null;
                var (done, message) = loaded.PayBountyByHand(issue, reporter, level, thread, apply, (key, outcome, account) => result = (key, outcome, account));
                if (!done) { Die(message); return; }
                Console.WriteLine(message);
                if (thread is null || quiet || result is not var (paidKey, paidOutcome, paidAccount)) break;
                var tag = loaded.BugBounty?.RewardedTag;
                if (LinkedRoles.RoleBot.From(settings.Cfg) is not { } roleBot) { Console.WriteLine("the role bot is not set: the thread cannot be checked, no message and no tag " + (apply ? "were posted" : "would be posted")); break; }
                using (var discordHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 1 << 20 })
                {
                    var roles = new LinkedRoles(loaded, discordHttp, (string?)settings.Cfg["discord_client_id"] ?? "", (string?)settings.Cfg["discord_client_secret"] ?? "", (string)settings.Cfg["web_host"]!, roleBot);
                    var hook = new BugBountyHook(loaded, roles);
                    var forum = loaded.BugBounty!.Forum;
                    if (!apply) Console.WriteLine(hook.Preview(thread, forum, paidAccount, tag).GetAwaiter().GetResult());
                    else
                    {
                        var (posted, tagged, why) = hook.Announce(issue, thread, paidKey, paidOutcome, tag, forum, paidAccount).GetAwaiter().GetResult();
                        Console.WriteLine(why is not null && !posted && !tagged ? $"thread {thread}: nothing posted and no tag: {why}"
                            : $"thread {thread}: message {(posted ? "posted" : "not posted (see the log lines above)")}; Rewarded tag {(tag is null ? "not set in settings.json" : tagged ? "set" : "not set (see the log lines above)")}");
                    }
                }
                break;
        }
        return;
    }
    if (a.Length > 0 && a[0] == "price-refund")
    {
        var (apply, accounts) = (a.Contains("--apply"), a.Contains("--accounts"));
        var rest = a[1..].Where(x => x is not ("--apply" or "--accounts")).ToArray();
        long? cut = null;
        var ids = new List<long>();
        if (rest is ["--cut", var time, "--items", var list])
        {
            cut = RewardEvents.ParseTime(time);
            foreach (var word in list.Split(','))
                if (long.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var id)) ids.Add(id);
                else cut = null;
            if (cut is null) { Die("price-refund: --cut needs an ISO time (no zone means UTC) and --items item ids with commas between"); return; }
        }
        else if (rest.Length > 0) { Die(AdminUsage); return; }
        var loaded = CommandState(readOnly: !apply);
        if (loaded == null) { Die("no connect sample in the install: no catalogue to know the prices by"); return; }
        if (loaded.StoreItemsRefused) { Die("store_items is refused by the catalogue, so these are not your prices: `admin store-items` says why"); return; }
        try { foreach (var line in cut is { } ts ? loaded.PastPriceCut(ts, ids, apply, accounts) : loaded.PriceRefundReport(apply, accounts)) Console.WriteLine(line); }
        catch (InvalidDataException e) { Die(e.Message); }
        return;
    }
    if (a is ["store-items"] or ["store-items", "--check", _])
    {
        // the installed block is not loaded with the state: the report below says what is wrong with it, and nothing of it mixes into the check of another file
        var block = settings.Cfg["store_items"];
        settings.Cfg.Remove("store_items");
        if (a is [_, _, var file])
            try { block = Settings.Load(file).Cfg["store_items"]; }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { Die($"{file}: {e.Message}"); return; }
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: no catalogue to check the store items against"); return; }
        try { foreach (var line in loaded.StoreItemsReport(block)) Console.WriteLine(line); }
        catch (InvalidDataException e) { Die(e.Message); }
        return;
    }
    if (a is ["sales"])
    {
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to list the sales of"); return; }
        foreach (var line in loaded.SalesReport()) Console.WriteLine(line);
        return;
    }
    if (a.Length > 0 && a[0] == "event")
    {
        if (a[1..] is ["list"])
            foreach (var line in RewardEvents.List(CommandStore())) Console.WriteLine(line);
        else if (a[1..] is ["add", var name, var fromText, var toText, .. var more] && (more.Length == 0 || more is ["--kind", _]))
        {
            var (start, end) = (RewardEvents.ParseTime(fromText), RewardEvents.ParseTime(toText));
            var kind = more.Length == 2 ? more[1].Trim() : RewardEvents.Seasonal;
            if (start is null || end is null || end <= start || name.Trim().Length == 0 || kind.Length == 0) { Die(AdminUsage); return; }
            Console.WriteLine($"event {RewardEvents.Add(CommandStore(), name.Trim(), kind, start.Value, end.Value)}: {name.Trim()} ({kind}), {RewardEvents.Iso(start.Value)} .. {RewardEvents.Iso(end.Value)}");
        }
        else Die(AdminUsage);
        return;
    }
    if (a.Length > 0 && a[0] == "backfill-rewards")
    {
        var apply = a.Contains("--apply");
        if (a[1..].Where(x => x != "--apply").ToArray() is not ["--events", var file]) { Die(AdminUsage); return; }
        List<RewardEvents.EventSpec> specs;
        try { specs = RewardEvents.ParseSpecs(File.ReadAllText(file)); }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { Die($"events file {file}: {e.Message}"); return; }
        foreach (var line in RewardEvents.Backfill(CommandStore(migrate: apply), specs, apply)) Console.WriteLine(line);
        Console.WriteLine(apply ? "applied" : "dry run: nothing written; add --apply to write");
        return;
    }
    // Give the campaign prizes once, after the event's end: stop the server, `backup`, run the dry run and read its list, then `--apply`.
    if (a.Length > 0 && a[0] == "event-prizes")
    {
        if (a[1..].Any(x => x != "--apply")) Die(AdminUsage);
        var loaded = CommandState(migrate: a.Contains("--apply"));
        if (loaded == null) { Die("no connect sample in the install: nothing to give the prizes from"); return; }
        foreach (var line in loaded.EventPrizes(a.Contains("--apply"))) Console.WriteLine(line);
        return;
    }
    // Pay before removing an ended competition from settings.json: removing it deletes its board, and with it who won.
    if (a.Length > 0 && a[0] == "competition-prizes")
    {
        if (a[1..].Any(x => x != "--apply")) Die(AdminUsage);
        var applyPrizes = a.Contains("--apply");
        // the dry run is safe on the live database: nothing is created, migrated or filled (loading may write the missing bonus-period row the server itself would write), and it is read-only from the prize step on
        var loaded = CommandState(readOnly: !applyPrizes, migrate: applyPrizes);
        if (loaded == null) { Die("no connect sample in the install: nothing to give the prizes from"); return; }
        if (!applyPrizes)
        {
            loaded.Store.ReadOnly();
        }
        foreach (var line in loaded.CompetitionPrizes(applyPrizes)) Console.WriteLine(line);
        return;
    }
    if (a.Length > 0 && a[0] == "harvest-flags")
    {
        if (a[1..] is ["--dry-run"])
        {
            var judge = CommandState(readOnly: true);
            if (judge == null) { Die("no connect sample in the install: nothing to judge the harvests with"); return; }
            judge.Store.ReadOnly();
            foreach (var line in judge.HarvestFlagDryRun()) Console.WriteLine(line);
            return;
        }
        if (a[1..] is not ([] or [("--clear" or "--void"), _, _])) { Die(AdminUsage); return; }
        long flagKill = 0;
        if (a.Length == 4 && !long.TryParse(a[3], out flagKill)) { Die(AdminUsage); return; }
        var flags = CommandState();
        if (flags == null) { Die("no connect sample in the install: nothing to open the accounts with"); return; }
        if (a.Length == 1)
        {
            foreach (var line in flags.HarvestFlagList()) Console.WriteLine(line);
            return;
        }
        var (decided, flagLine) = flags.HarvestFlagDecide(a[2], flagKill, a[1] == "--clear");
        if (!decided) { Die(flagLine); return; }
        Console.WriteLine(flagLine);
        return;
    }
    if (a is ["competition-void", var voidCompetition, var voidWho, .. var voidRest])
    {
        long? voidKill = null;
        if (voidRest is ["--kill", var killText, ..])
        {
            if (!long.TryParse(killText, out var k) || k <= 0) { Die(AdminUsage); return; }
            (voidKill, voidRest) = (k, voidRest[2..]);
        }
        if (!long.TryParse(voidCompetition, out var competitionId)) { Die(AdminUsage); return; }
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to open the accounts with"); return; }
        var (voided, voidLine) = loaded.CompetitionVoid(competitionId, voidWho, voidKill, string.Join(' ', voidRest));
        if (!voided) { Die(voidLine); return; }
        Console.WriteLine(voidLine);
        return;
    }
    if (a is ["competition-check", var checkDb])
    {
        if (!File.Exists(checkDb)) { Die($"no database at {checkDb}"); return; }
        var scratch = Directory.CreateTempSubdirectory("competition-check").FullName;
        var different = 0;
        try
        {
            File.Copy(checkDb, Path.Combine(scratch, "state.db"));
            var loaded = Replay.LoadState(settings.Cfg, scratch, upkeep: false);
            if (loaded == null) { Console.Error.WriteLine("no connect sample in the install: nothing to open the copy with"); different = 1; }
            else different = CompetitionCheck.Run(loaded, Console.Out);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(scratch, true);
        }
        if (different != 0) CliHooks.Exit(1);
        return;
    }
    if (a.Length > 0 && a[0] == "mission-rewards")
    {
        if (a[1..].Any(x => x != "--apply")) Die(AdminUsage);
        var loaded = CommandState(migrate: a.Contains("--apply"));
        if (loaded == null) { Die("no connect sample in the install: nothing to give the rewards from"); return; }
        foreach (var line in loaded.MissionRewardsCatchUp(a.Contains("--apply"))) Console.WriteLine(line);
        return;
    }
    if (a.Length > 0 && a[0] == "faces")
    {
        if (a[1..].Any(x => x != "--apply")) Die(AdminUsage);
        var loaded = CommandState(migrate: a.Contains("--apply"));
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        Console.WriteLine(loaded.FixFaces(a.Contains("--apply")));
        return;
    }
    if (a.Length > 0 && a[0] == "body-fix")
    {
        if (a[1..].Any(x => x != "--apply")) Die(AdminUsage);
        var loaded = CommandState(migrate: a.Contains("--apply"));
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        Console.WriteLine(loaded.FixArchiveBodies(a.Contains("--apply")));
        return;
    }
    if (a.Length > 0 && a[0] == "backfill-lodges")
    {
        var apply = a.Contains("--apply");
        var rest = a[1..].Where(x => x != "--apply").ToArray();
        if (rest is not ([] or ["--account", _])) Die(AdminUsage);
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        long? only = null;
        if (rest.Length == 2 && (only = AdminApi.ResolveAccount(loaded, rest[1])) is null) Die($"no account {rest[1]}");
        foreach (var line in loaded.BackfillLodgeContents(apply, only)) Console.WriteLine(line);
        Console.WriteLine(apply ? "applied" : "dry run: nothing written; add --apply to write");
        return;
    }
    if (a.Length > 0 && a[0] == "carcasses")
    {
        if (a[1..] is not ([] or ["--apply"])) { Die(AdminUsage); return; }
        var loaded = CommandState(readOnly: true);
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the player state from"); return; }
        var apply = a.Length > 1;
        var changes = State.CarcassChanges.ToDictionary(c => c, _ => 0);
        var accounts = new HashSet<long>();
        foreach (var line in loaded.CorrectCarcasses(apply))  // printed account by account: a run that stops has shown what it wrote
        {
            Console.WriteLine(line.ToJsonString());
            changes[(string)line["change"]!]++;
            accounts.Add((long)line["account"]!);
        }
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { total = changes.Values.Sum(), changes, accounts = accounts.Count, applied = apply }));
        Console.WriteLine(apply ? "applied (the boards of a running server show it at once)" : "dry run: nothing written; add --apply to write");
        return;
    }
    if (a.Length > 0 && a[0] == "renumber-lodge")
    {
        var apply = a.Contains("--apply");
        var rest = a[1..].Where(x => x != "--apply").ToArray();
        if (rest is not ([] or ["--account", _])) Die(AdminUsage);
        var loaded = CommandState(readOnly: true);
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        long? only = null;
        if (rest.Length == 2 && (only = AdminApi.ResolveAccount(loaded, rest[1])) is null) Die($"no account {rest[1]}");
        var archive = new Archive((string)settings.Cfg["archive_db"]!);
        var lines = loaded.RenumberLodges(apply, id => State.OriginalLodgeIds(loaded.Store, archive, settings.DataDir, id), out var skipped, only);
        foreach (var line in lines) Console.WriteLine(line);
        if (skipped > 0) CliHooks.Exit(1);  // some account or lodge was left alone: the run is not complete
        return;
    }
    // The web server may stay up during `--apply` (a row changes only if it is still as listed), unlike most `--apply` commands; no start runs this.
    if (a.Length > 0 && a[0] == "shot-names")
    {
        var apply = a.Contains("--apply");
        var rest = a[1..].Where(x => x != "--apply").ToArray();
        if (rest is not ([] or ["--account", _])) Die(AdminUsage);
        var loaded = CommandState(readOnly: true);
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        long? only = null;
        if (rest.Length == 2 && (only = AdminApi.ResolveAccount(loaded, rest[1])) is null) Die($"no account {rest[1]}");
        var names = loaded.LocaleSpecies;
        Console.Error.WriteLine($"locale names: {names.Scripts} scripts, {names.Species} species, {names.Reserves} reserves (mirror_dir {settings.MirrorDir})");
        if (names.Species == 0 || names.Reserves == 0) Console.Error.WriteLine("warning: the locale scripts name no species or no reserve: is mirror_dir right? Nothing is matched by another language's name, and no species is stored.");
        var lines = loaded.RepairShotNames(apply, out var skipped, only);
        foreach (var line in lines) Console.WriteLine(line);
        if (skipped > 0) CliHooks.Exit(1);
        return;
    }
    if (a.Length > 0 && a[0] == "ammo-fit")
    {
        var apply = a.Contains("--apply");
        var rest = a[1..].Where(x => x != "--apply").ToArray();
        if (rest is not ([] or ["--account", _])) Die(AdminUsage);
        var loaded = CommandState(migrate: apply);
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        long? only = null;
        if (rest.Length == 2 && (only = AdminApi.ResolveAccount(loaded, rest[1])) is null) Die($"no account {rest[1]}");
        foreach (var line in loaded.MoveMisfitAmmo(apply, only)) Console.WriteLine(line);
        return;
    }
    if (a.Length > 0 && a[0] == "used-up-stacks")
    {
        var apply = a.Contains("--apply");
        var rest = a[1..].Where(x => x != "--apply").ToArray();
        if (rest is not ([] or ["--account", _])) Die(AdminUsage);
        var loaded = CommandState(migrate: apply);
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        long? only = null;
        if (rest.Length == 2 && (only = AdminApi.ResolveAccount(loaded, rest[1])) is null) Die($"no account {rest[1]}");
        foreach (var line in loaded.DeleteUsedUpStacks(apply, only)) Console.WriteLine(line);
        return;
    }
    if (a.Length > 0 && a[0] is "empty-hunts" or "empty-ammo")
    {
        var apply = a.Contains("--apply");
        var rest = a[1..].Where(x => x != "--apply").ToArray();
        string? undoFile = null, restoreFile = null, accountWord = null;
        for (var i = 0; i < rest.Length; i += 2)
        {
            if (i + 1 >= rest.Length) { Die(AdminUsage); return; }
            if (rest[i] == "--undo" && undoFile is null) undoFile = rest[i + 1];
            else if (rest[i] == "--restore" && restoreFile is null) restoreFile = rest[i + 1];
            else if (rest[i] == "--account" && accountWord is null) accountWord = rest[i + 1];
            else { Die(AdminUsage); return; }
        }
        if ((restoreFile is not null && (undoFile is not null || accountWord is not null)) || (apply && restoreFile is null && undoFile is null) || (!apply && undoFile is not null)) { Die(AdminUsage); return; }
        if (undoFile is not null && File.Exists(undoFile)) { Die($"{undoFile} exists: an undo record is never overwritten"); return; }
        var loaded = CommandState(readOnly: true);
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        if (restoreFile is not null)
        {
            Console.WriteLine(a[0] == "empty-ammo" ? loaded.RestoreEmptyAmmo(File.ReadLines(restoreFile), apply) : loaded.RestoreEmptyHunts(File.ReadLines(restoreFile), apply));
            return;
        }
        long? only = null;
        if (accountWord is not null && (only = AdminApi.ResolveAccount(loaded, accountWord)) is null) Die($"no account {accountWord}");
        using var undo = undoFile is null ? null : new StreamWriter(new FileStream(undoFile, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
        foreach (var line in a[0] == "empty-ammo" ? loaded.DeleteEmptyAmmo(apply, only, undo) : loaded.EmptyNoHeartbeatHunts(apply, only, undo)) Console.WriteLine(line);
        return;
    }
    if (a.Length > 0 && a[0] == "mark-restored")
    {
        var apply = a.Contains("--apply");
        var rest = a[1..].Where(x => x != "--apply").ToArray();
        if (rest is not ["--account", var name, "--from", var lo, "--to", var hi]
            || !long.TryParse(lo, out var first) || !long.TryParse(hi, out var last) || first < 1 || last < first) { Die(AdminUsage); return; }
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        if (AdminApi.ResolveAccount(loaded, name) is not { } target || !loaded.Store.AccountExists(target)) { Die($"no account {name}"); return; }
        foreach (var line in loaded.MarkRestoredRange(target, first, last, apply)) Console.WriteLine(line);
        return;
    }
    if (a.Length > 0 && a[0] == "backfill-bundle-shares")
    {
        var apply = a.Contains("--apply");
        var force = a.Contains("--force-run");
        long forcedPayment = 0;
        string? pick = null, pay = null;
        List<string> excluded = [];
        var rest = a[1..].Where(x => x is not ("--apply" or "--force-run")).ToArray();
        for (var i = 0; i < rest.Length; i += 2)
        {
            if (i + 1 >= rest.Length) Die(AdminUsage);
            else if (rest[i] == "--account" && pick is null) pick = rest[i + 1];
            else if (rest[i] == "--exclude") excluded.Add(rest[i + 1]);
            else if (rest[i] == "--payment" && pay is null) pay = rest[i + 1];
            else Die(AdminUsage);
        }
        if (rest.Where((x, k) => k % 2 == 1).Any(string.IsNullOrWhiteSpace)) Die("an empty value: --account, --exclude and --payment take an id or handle, never nothing (an empty one would read as the local account)");
        if (force != (pay is not null) || force && pick is null) Die("--force-run needs --account and --payment <wallet id>, and --payment only goes with --force-run");
        if (pay is not null && !long.TryParse(pay, out forcedPayment)) Die($"--payment {pay}: a wallet row number");
        var loaded = CommandState(readOnly: true);
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        long? only = null;
        if (pick is not null && (only = AdminApi.ResolveAccount(loaded, pick)) is null) Die($"no account {pick}");
        HashSet<long> skip = [];
        foreach (var name in excluded)
            if (AdminApi.ResolveAccount(loaded, name) is { } id) skip.Add(id); else Die($"no account {name}");
        try { foreach (var line in loaded.BackfillBundleShares(apply, only, skip, force ? forcedPayment : null)) Console.WriteLine(line); }
        catch (InvalidOperationException e) { Die(e.Message); }
        return;
    }
    // Read the dry run before `--apply`: it also lists an item an operator took back by hand before the restore, and copies counted as `restored` may be the very item returned with `admin mark-restored`.
    if (a.Length > 0 && a[0] == "restore-repair")
    {
        var apply = a.Contains("--apply");
        var rest = a[1..].Where(x => x != "--apply").ToArray();
        string? undoFile = null, restoreFile = null, accountWord = null;
        for (var i = 0; i < rest.Length; i += 2)
        {
            if (i + 1 >= rest.Length) { Die(AdminUsage); return; }
            if (rest[i] == "--undo" && undoFile is null) undoFile = rest[i + 1];
            else if (rest[i] == "--restore" && restoreFile is null) restoreFile = rest[i + 1];
            else if (rest[i] == "--account" && accountWord is null) accountWord = rest[i + 1];
            else { Die(AdminUsage); return; }
        }
        if ((restoreFile is not null && (undoFile is not null || accountWord is not null)) || (apply && restoreFile is null && undoFile is null) || (!apply && undoFile is not null)) { Die(AdminUsage); return; }
        if (undoFile is not null && File.Exists(undoFile)) { Die($"{undoFile} exists: an undo record is never overwritten"); return; }
        Directory.CreateDirectory(settings.DataDir);
        var loaded = CommandState(migrate: apply);
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        if (restoreFile is not null)
        {
            foreach (var line in loaded.UndoRepair(File.ReadLines(restoreFile), apply))
                Console.WriteLine(line);
            return;
        }
        long? only = null;
        if (accountWord is not null && (only = AdminApi.ResolveAccount(loaded, accountWord)) is null) Die($"no account {accountWord}");
        using var undo = undoFile is null ? null : new StreamWriter(new FileStream(undoFile, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
        foreach (var line in loaded.RepairRestores(apply, only, undo)) Console.WriteLine(line);
        return;
    }
    // Before `--apply`, as for the other one-time data steps: rehearse on a copy of the live database (`admin migrate` on the copy, then the dry run) and read it; then stop the server, `backup`, apply. The step changes every account.
    if (a.Length > 0 && a[0] == "weapon-skills")
    {
        var apply = a.Contains("--apply");
        var rest = a[1..].Where(x => x != "--apply").ToArray();
        if (rest is not ([] or ["--account", _])) Die(AdminUsage);
        var loaded = CommandState(migrate: apply);
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        long? only = null;
        if (rest.Length == 2 && (only = AdminApi.ResolveAccount(loaded, rest[1])) is null) Die($"no account {rest[1]}");
        foreach (var line in loaded.MergeWeaponSkills(apply, only)) Console.WriteLine(line);
        return;
    }
    if (a.Length > 0 && a[0] == "restore-stats")
    {
        var apply = a.Contains("--apply");
        var rest = a[1..].Where(x => x != "--apply").ToArray();
        if (rest is not ([] or ["--account", _])) Die(AdminUsage);
        var loaded = CommandState(readOnly: true);
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        long? only = null;
        if (rest.Length == 2 && (only = AdminApi.ResolveAccount(loaded, rest[1])) is null) Die($"no account {rest[1]}");
        foreach (var line in loaded.RestoreStatistics(apply, only)) Console.WriteLine(line);
        return;
    }
    if (a.Length > 0 && a[0] == "restore-skills")
    {
        var apply = a.Contains("--apply");
        var rest = a[1..].Where(x => x != "--apply").ToArray();
        if (rest is not ([] or ["--account", _])) Die(AdminUsage);
        var loaded = CommandState(readOnly: true);
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        long? only = null;
        if (rest.Length == 2 && (only = AdminApi.ResolveAccount(loaded, rest[1])) is null) Die($"no account {rest[1]}");
        foreach (var line in loaded.RestoreSkills(apply, only)) Console.WriteLine(line);
        return;
    }
    // Run it and read it after a catalogue or install change: a new finish that joins no family has its own shooting skill, and nothing else says so.
    if (a.Length > 0 && a[0] == "weapon-families")
    {
        if (a.Length != 1) Die(AdminUsage);
        var scratch = Directory.CreateTempSubdirectory("weapon-families").FullName;
        try
        {
            var loaded = Replay.LoadState(settings.Cfg, scratch);
            if (loaded == null) { Die("no connect sample in the install: no catalogue"); return; }
            foreach (var line in loaded.Weapons.Table()) Console.WriteLine(line);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(scratch, true);
        }
        return;
    }
    if (a.Length > 0 && a[0] == "mission-weapons")
    {
        if (a.Length != 2) Die(AdminUsage);
        var scratch = Directory.CreateTempSubdirectory("mission-weapons").FullName;
        try
        {
            var loaded = Replay.LoadState(settings.Cfg, scratch);
            if (loaded == null || !loaded.HasMissions) { Die("no missions: they need a catalogue file and offline_mode false"); return; }
            Directory.CreateDirectory(a[1]);
            foreach (var (file, lines) in loaded.MissionWeaponTables())
                File.WriteAllText(Path.Combine(a[1], file), string.Join('\n', lines) + "\n");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(scratch, true);
        }
        return;
    }
    // Don't apply it blindly after a release that changes how objectives are judged: it reopens what the old rules finished and today's do not. Run it once more after a release that reads more titles, to judge the ones listed as kept because not understood.
    // A reopened objective that needs a coat only a seasonal event gives can be finished again only while that event runs.
    if (a.Length > 0 && a[0] == "missions-rollback")
    {
        var apply = a.Contains("--apply");
        var rest = a[1..].Where(x => x != "--apply").ToArray();
        if (rest is not ([] or ["--account", _])) Die(AdminUsage);
        var loaded = CommandState(migrate: apply);
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        long? only = null;
        if (rest.Length == 2 && (only = AdminApi.ResolveAccount(loaded, rest[1])) is null) Die($"no account {rest[1]}");
        foreach (var line in loaded.RollbackMissions(apply, only)) Console.WriteLine(line);
        return;
    }
    if (a.Length > 0 && a[0] == "card-copies")
    {
        if (a[1..] is not ([] or ["--account", _])) Die(AdminUsage);
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        long? only = null;
        if (a.Length == 3 && (only = long.TryParse(a[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : AdminApi.ResolveAccount(loaded, a[2])) is null) Die($"no account {a[2]}");
        if (only is <= 0) Die("an account id is 1 or more (the folder of account 0 would be its pictures)");
        foreach (var id in only is { } one ? new[] { one }.AsEnumerable() : loaded.Store.AccountIds().Union(loaded.Cards.CardFolders()).Where(x => x > 0).Order())
            Console.WriteLine($"account {id}: {loaded.DropCardCopies(id)} card copies removed");
        return;
    }
    if (a.Length > 0 && a[0] == "mp-harvests")
    {
        if (a[1..].Any(x => x != "--apply")) Die(AdminUsage);
        var apply = a.Contains("--apply");
        var loaded = CommandState(migrate: apply);
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        var rows = apply && SeamSettings.Calls(settings.Cfg);  // a dry run writes no brought row and needs no key
        RequireDecisionKey(loaded.Store, calls: rows, write: apply);
        if (rows) loaded.DecisionRefs = new(loaded.Store.JwtKey);  // a harvest moved here gets its brought row, as a credited one
        foreach (var line in loaded.MoveMpHarvests(apply)) Console.WriteLine(line);
        return;
    }
    // Writes nothing and does no start upkeep, so it is safe beside players on a database of this server's schema. Before a deploy that migrates, run it on a copy after `admin migrate` there.
    if (a.Length > 0 && a[0] == "missions-recheck")
    {
        if (a[1..] is not ([] or ["--account", _])) Die(AdminUsage);
        if (!File.Exists(Path.Combine(settings.DataDir, "state.db"))) { Die($"no state.db in {settings.DataDir}: nothing to check"); return; }
        var loaded = CommandState(readOnly: true);  // the named animals' ids are worked out in memory: named_animals.json is not written
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        long? only = null;
        if (a.Length == 3 && (only = AdminApi.ResolveAccount(loaded, a[2])) is null) Die($"no account {a[2]}");
        foreach (var line in loaded.RecheckMissions(only)) Console.WriteLine(line);
        return;
    }
    if (a.Length > 0 && a[0] == "missions-backfill")
    {
        var apply = a.Contains("--apply");
        var rest = a[1..].Where(x => x != "--apply").ToArray();
        if (rest is not ([] or ["--account", _])) Die(AdminUsage);
        if (!File.Exists(Path.Combine(settings.DataDir, "state.db"))) { Die($"no state.db in {settings.DataDir}: nothing to check"); return; }
        var loaded = CommandState(readOnly: !apply);
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        long? only = null;
        if (rest.Length == 2 && (only = AdminApi.ResolveAccount(loaded, rest[1])) is null) Die($"no account {rest[1]}");
        foreach (var line in loaded.RecheckMissions(only, backfill: true, apply: apply)) Console.WriteLine(line);
        return;
    }
    // Its `rule changed` lines name every objective whose printed rule line changed, not only the stricter ones. In the 24 hours after a back-fill with `finish_all` it may report `spike`; that is expected.
    if (a.Length > 0 && a[0] == "missions-audit")
    {
        var (hours, discord) = (24.0, false);
        string? whom = null;
        for (var i = 1; i < a.Length; i++)
            if (a[i] == "--discord") discord = true;
            else if (a[i] == "--hours" && i + 1 < a.Length)
            {
                if (!double.TryParse(a[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out hours) || !double.IsFinite(hours) || hours <= 0) Die(AdminUsage);
            }
            else if (a[i] == "--account" && i + 1 < a.Length) whom = a[++i];
            else Die(AdminUsage);
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        long? only = null;
        if (whom != null && (only = AdminApi.ResolveAccount(loaded, whom)) is null) Die($"no account {whom}");
        foreach (var line in loaded.AuditMissions(hours, only, discord)) Console.WriteLine(line);
        return;
    }
    if (a.Length > 0 && a[0] == "missions-stuck")
    {
        var (discord, numbers) = (false, new Dictionary<string, double> { ["--days"] = 14, ["--min-candidates"] = 5, ["--min-sample"] = 10, ["--min-share"] = 90 });
        string? whom = null;
        for (var i = 1; i < a.Length; i++)
            if (a[i] == "--discord") discord = true;
            else if (a[i] == "--account" && i + 1 < a.Length) whom = a[++i];
            else if (numbers.ContainsKey(a[i]) && i + 1 < a.Length)
            {
                if (!double.TryParse(a[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number) || number <= 0) Die(AdminUsage);
                numbers[a[i++]] = number;
            }
            else Die(AdminUsage);
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        long? only = null;
        if (whom != null && (only = AdminApi.ResolveAccount(loaded, whom)) is null) Die($"no account {whom}");
        foreach (var line in loaded.StuckMissions(numbers["--days"], only, discord, (int)numbers["--min-candidates"], (int)numbers["--min-sample"], numbers["--min-share"])) Console.WriteLine(line);
        return;
    }
    // No client can answer a server notice today (the game cannot send; the website and the launcher send to friends only), so `messages` lists no reply: a message that asks something must say where to answer (the Discord server).
    if (a.Length > 0 && a[0] == "message")
    {
        if (AdminMessages.ParseSend(a[1..]) is not var (whom, all, yes, text)) { Die(AdminUsage); return; }
        if (AdminMessages.Refuse(text) is { } why) { Die(why); return; }
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        long? only = null;
        if (!all && (only = AdminApi.ResolveAccount(loaded, whom)) is null) { Die($"no account {whom}"); return; }
        if (all && !yes)
        {
            if (Console.IsInputRedirected) { Die("--all asks for confirmation: add --yes to send without it"); return; }
            Console.Write($"Send this message to all {loaded.Store.AccountIds().Count} accounts? [y/N] ");
            if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase)) { Die("nothing sent"); return; }
        }
        var sent = AdminMessages.Send(loaded.Store, only, text);
        Console.WriteLine(all ? $"sent to {sent} accounts" : $"sent to account {only}");
        return;
    }
    if (a.Length > 0 && a[0] == "messages")
    {
        if (AdminMessages.ParseList(a[1..]) is not var (whom, sentLog)) { Die(AdminUsage); return; }
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        long? only = null;
        if (whom is not null && (only = AdminApi.ResolveAccount(loaded, whom)) is null) { Die($"no account {whom}"); return; }
        static string Flat(string s) => s.ReplaceLineEndings(" ");
        if (sentLog)
        {
            var log = AdminMessages.SentLog(loaded.Store, only);
            foreach (var m in log)
                Console.WriteLine($"{DateTimeOffset.FromUnixTimeSeconds(m.Ts):u}\t{(m.Account is { } to ? $"account {to} {m.Handle}" : $"all ({m.Recipients} accounts)")}\t{Flat(m.Text)}");
            if (log.Count == 0) Console.WriteLine("no message sent");
        }
        else
        {
            var replies = AdminMessages.Replies(loaded.Store, only);
            foreach (var r in replies)
                Console.WriteLine($"{DateTimeOffset.FromUnixTimeSeconds(r.Ts):u}\taccount {r.Account} {r.Handle}\t{State.Printable(Flat(r.Text), int.MaxValue, '?')}");
            if (replies.Count == 0) Console.WriteLine("no reply");
        }
        return;
    }
    if (a.Length > 0 && a[0] == "spawn")
    {
        var n = a.Skip(3).Select(s => int.TryParse(s, out var v) ? (int?)v : null).ToArray();
        int reserve = 0;
        if (a.Length < 4 || !int.TryParse(a[1], out reserve) || n.Any(v => v is null) || n.Length is 3 or 4 or > 5) Die(AdminUsage);
        var spawner = new Spawner(Path.Combine(settings.DataDir, "spawn.json"));
        var req = new Spawner.Request(reserve, a[2], n[0], n.Length > 1 ? n[1] : 0, n.Length > 2 ? n[2] : null, n.Length > 3 ? n[3] : null,
                                      n.Length > 4 ? n[4] : null, null, null, null, null);
        var errors = Spawner.Validate(req);
        if (errors.Count > 0) Die(string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        Console.WriteLine($"spawn entry {spawner.Add(req).Id} added: the next hunt has it");
        return;
    }
    // `revoke --delete` takes the claim row with the account, so its reason is kept nowhere and the player has no inbox: tell him the reason yourself.
    if (a is ["revoke", ..]) Die($"admin revoke: no account, an unknown or repeated option, or a reason of more than {AdminApi.MaxReason} characters.\n{AdminUsage}");
    if (a.Length > 0 && a[0] == "rename")
    {
        if (AdminApi.ParseRenameArgs(a[1..]) is not var (target, handle, apply)) { Die(AdminUsage); return; }
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        var (done, _, error) = AdminApi.Rename(loaded, target, handle, apply);
        if (done is null) Die(error!);
        if (!apply) Console.WriteLine($"Dry run: nothing was written. Add --apply to rename account {done!.Account} from {done.Old} to {done.New}.");
        return;
    }
    if (a is ["hold-profile", var holdProfile, .. var holdProfileWhy])
    {
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        if (OpenClaims(loaded).HoldProfile(holdProfile, string.Join(' ', holdProfileWhy)) is not { } held) { Die($"no archived player {holdProfile}"); return; }
        Console.WriteLine($"held the archived profile {Shown(held.Handle)} (user id {held.Uid}): every claim of it waits for the operator");
        return;
    }
    if (a is ["unhold-profile", var unholdProfile])
    {
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        if (loaded.Store.UnholdProfile(unholdProfile) is not { } lifted) { Die($"the archived profile {unholdProfile} is not held"); return; }
        Console.WriteLine($"lifted the hold of the archived profile {lifted}");
        return;
    }
    if (a is ["hold-account" or "unhold-account", var holdAccount, .. var holdAccountWhy] && (a[0] == "hold-account" || holdAccountWhy.Length == 0))
    {
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        var (steam, _, error) = Holds.Target(loaded, holdAccount);
        if (steam is null) { Die(error!); return; }
        var holder = loaded.Store.AccountBySteam(steam) is { } owner ? $" and its account {owner}" : " (it has no account)";
        if (a[0] == "hold-account")
        {
            loaded.Store.HoldAccount(steam, string.Join(' ', holdAccountWhy));
            Console.WriteLine($"held Steam id {steam}{holder}: its claims, renames and uploads wait for the operator, and its sign-ins, starts, claim lookups and hunts are alerted");
        }
        else if (loaded.Store.UnholdAccount(steam))
        {
            Console.WriteLine($"lifted the hold of Steam id {steam}{holder}");
            if (loaded.Store.AccountBySteam(steam) is not null) Console.WriteLine("nothing skipped during the hold is paid by itself: run `admin referral pay-qualified` (dry run, then --apply) for its referral steps");
        }
        else Die($"Steam id {steam} is not held");
        return;
    }
    if (a is ["signout" or "devices", var sessionsOf])
    {
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        if (AdminApi.ResolveAccountOrSteam(loaded, sessionsOf) is not { } owner) { Die($"no account {sessionsOf}"); return; }
        static string At(long ts) => DateTimeOffset.FromUnixTimeSeconds(ts).ToString("u", CultureInfo.InvariantCulture);
        if (a[0] == "signout")
            Console.WriteLine($"signed out account {owner}: {loaded.Store.SignOutEverywhere(owner)} cookie session(s) and every game token ended");
        else
        {
            var devices = loaded.Store.DevicesOf(owner);
            foreach (var d in devices)
                Console.WriteLine($"{d.Id}\t{d.Kind ?? "earlier"}{(d.Launcher ? " (launcher)" : "")}\t{d.Label ?? "-"}\t{d.Lang ?? "-"}\tfirst {At(d.First)}\tlast {At(d.Last)}");
            if (devices.Count == 0) Console.WriteLine("no cookie session");
            foreach (var (jkt, kind, first, last) in loaded.Store.DeviceKeysOf(owner))
                Console.WriteLine($"device key {jkt[..12]}\t{kind}\tfirst {At(first)}\tlast {At(last)}");
            foreach (var (day, reads, peak) in loaded.Store.ReadDaysOf(owner))
                Console.WriteLine($"reads {DateTimeOffset.FromUnixTimeSeconds(day * 86400):yyyy-MM-dd}\t{reads} reads\tbusiest minute {peak}");
        }
        return;
    }
    if (a is ["hold-note", var noted, _, ..])
    {
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        var note = string.Join(' ', a[2..]);
        if (string.IsNullOrWhiteSpace(note)) { Die(AdminUsage); return; }
        var (steam, _, error) = Holds.Target(loaded, noted);
        if (steam is null) { Die(error!); return; }
        if (!loaded.Store.AddHoldNote(steam, note)) { Die($"Steam id {steam} is not held"); return; }
        Console.WriteLine($"noted on the hold of Steam id {steam}");
        return;
    }
    if (a is ["hold", "--report", var reported, .. var period])
    {
        var days = 30;
        if (period.Length > 0 && (period is not ["--days", var given] || !int.TryParse(given, NumberStyles.None, CultureInfo.InvariantCulture, out days) || days == 0)) { Die(AdminUsage); return; }
        var loaded = CommandState(readOnly: true);
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        if (AdminApi.ResolveAccountOrSteam(loaded, reported) is not { } owner) { Die($"no account {reported}"); return; }
        if (loaded.HeldHuntReport(owner, days) is not { } report) { Die($"account {owner} is not held"); return; }
        foreach (var line in report) Console.WriteLine(line);
        return;
    }
    if (a is ["hold", "--list"])
    {
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        var holds = loaded.Store.Lines();
        foreach (var line in holds) Console.WriteLine(line);
        if (holds.Count == 0) Console.WriteLine("nothing is held");
        return;
    }
    if (a is ["lock-account" or "unlock-account", var lockWho, .. var lockWhy] && (a[0] == "lock-account" || lockWhy.Length == 0))
    {
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        var locking = a[0] == "lock-account";
        Locks.LockResult? done;
        string? error;
        if (locking) (done, _, error) = Locks.LockAccount(loaded, lockWho, string.Join(' ', lockWhy));
        else (done, _, error, _) = Locks.UnlockAccount(loaded, lockWho);
        if (done is null) { Die(error!); return; }
        var owner = done.Account is { } id ? $" and its account {id}" : " (it has no account)";
        Console.WriteLine(locking ? $"locked Steam id {done.Steam}{owner}: its sessions and game tokens are ended and nobody else sees it" : $"lifted the lock of Steam id {done.Steam}{owner}: the player signs in again");
        if (done.Opened) Console.WriteLine($"account {done.Account} was closed with no delete order: it is opened too (a ban of its Steam id stays)");
        if (!locking && done.Account is not null) Console.WriteLine("nothing skipped during the lock is paid by itself: run `admin referral pay-qualified` and `admin referral pay-welcome` (dry run, then --apply) for its referral steps and welcome reward, and `admin bounty pay` for a bug bounty (the log has `bug bounty: issue #<n>: account <id> is banned, locked or being deleted`)");
        return;
    }
    if (a is ["lock", "--list"])
    {
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        var locks = loaded.Store.LockLines();
        foreach (var line in locks) Console.WriteLine(line);
        if (locks.Count == 0) Console.WriteLine("nothing is locked");
        return;
    }
    if (a is ["ban", "--list"])
    {
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        var bans = loaded.Store.ActiveBans();
        foreach (var (steam, ts, reason) in bans)
            Console.WriteLine($"{steam}\t{DateTimeOffset.FromUnixTimeSeconds(ts).ToString("u", CultureInfo.InvariantCulture)}\t{(reason == "" ? "-" : reason)}");
        if (bans.Count == 0) Console.WriteLine("no banned Steam id");
        return;
    }
    // `--with-ips` bans every address of the account without a preview: list them first (`review diagnostics <account>`) and preview each with `ban-ip --list`.
    // After a ban for a picture, purge its URL at Cloudflare: the server answers 404 at once, but a cached copy stays reachable for up to 4 hours.
    if (a.Length > 0 && a[0] == "ban")
    {
        if (a.Length < 2) Die(AdminUsage);
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        var withIps = a.Contains("--with-ips");
        IpBans.For(loaded, settings.TrustedProxies, settings.Cfg);
        var (done, _, error) = AdminApi.BanAsync(loaded, a[1], string.Join(' ', a[2..].Where(w => w != "--with-ips")), withIps).GetAwaiter().GetResult();  // the command line is synchronous
        if (done is null) Die(error!);
        Console.WriteLine($"banned Steam id {done!.Steam}" + (done.Account is { } banned ? $" and its account {banned}" : " (it has no account)"));
        foreach (var line in new Holds.BanHeld(done.Held ?? [], done.AlreadyHeld ?? [], done.NameOnly ?? [], done.HoldError).Lines()) Console.WriteLine(line);
        if (done.Addresses is { } addresses)
        {
            foreach (var ban in addresses.Banned) Console.WriteLine($"banned {ban.Range}" + $" ({ban.Describe()})");
            foreach (var skipped in addresses.Skipped) Console.WriteLine($"skipped: {skipped}");
            if (addresses.Banned.Count == 0) Console.WriteLine("the account has no address to ban");
        }
        return;
    }
    if (a is ["range"] or ["range", "--end"])  // docs/server.md#range-session
    {
        var loaded = CommandState(readOnly: a.Length == 1);
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        if (a.Length == 2) { Console.WriteLine($"ended {loaded.Store.EndRangeSessions()} range session(s)"); return; }
        var sessions = loaded.Store.RangeSessions();
        foreach (var (player, handle, since) in sessions)
            Console.WriteLine($"{player} {handle}: started {DateTimeOffset.FromUnixTimeSeconds((long)since):yyyy-MM-dd HH:mm} UTC");
        Console.WriteLine($"{sessions.Count} range session(s)");
        return;
    }
    // Read its accounts before an address ban: more than the player's own mean a shared address (mobile, CGNAT), which the server cannot tell from a home one. The ban cuts the running hunts of everyone on it at their next heartbeat:
    // then ban the account alone, or a narrower range.
    if (a is ["ban-ip", "--list", var preview])  // read only, like the dry runs above: an existing database of this schema, nothing created, migrated or purged, no write lock
    {
        var loaded = CommandState(readOnly: true);
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        var (done, error) = IpBans.For(loaded, settings.TrustedProxies, settings.Cfg).Preview(preview);
        if (done is null) Die(error!);
        Console.WriteLine($"{done!.Range}\t{(done.Refusal is { } refused ? $"would be refused: {refused}" : "may be banned")}\taccounts {(done.Accounts.Count == 0 ? "-" : string.Join(' ', done.Accounts))}");
        return;
    }
    if (a.Length > 0 && a[0] is "ban-ip" or "unban-ip")
    {
        if (a is not (["ban-ip", "--list" or "--sync"] or ["ban-ip", not ("--list" or "--sync"), ..] or ["unban-ip", _])) { Die(AdminUsage); return; }
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        var ips = IpBans.For(loaded, settings.TrustedProxies, settings.Cfg);
        static string At(long ts) => DateTimeOffset.FromUnixTimeSeconds(ts).ToString("u", CultureInfo.InvariantCulture);
        if (a is ["ban-ip", "--list"])
        {
            var bans = ips.List();
            foreach (var ban in bans)
                Console.WriteLine($"{ban.Range}\t{(ban.Lifted ? "lifted, " : "")}{ban.Describe()}\t{At(ban.Ts)}\t{(ban.Reason == "" ? "-" : ban.Reason)}\taccounts {(ban.Accounts.Count == 0 ? "-" : string.Join(' ', ban.Accounts))}");
            if (bans.Count == 0) Console.WriteLine("no banned address");
        }
        else if (a is ["ban-ip", "--sync"])
        {
            try
            {
                var (created, removed, failed) = ips.SyncAsync().GetAwaiter().GetResult();
                if (ips.Mirrors) { Console.WriteLine($"Cloudflare: {created} rules created, {removed} removed, {failed} failed"); if (failed > 0) Environment.Exit(1); }
                else Console.WriteLine("every ban is marked for the zone to be reconciled: the running server does it within seconds (ban-ip --list shows how far)");
            }
            catch (InvalidOperationException e) { Die(e.Message); }
        }
        else if (a is ["ban-ip", var target, .. var why])
        {
            var (done, error) = ips.BanAsync(target, string.Join(' ', why)).GetAwaiter().GetResult();
            if (done is null) Die(error!);
            Console.WriteLine($"banned {done!.Range}" + $" ({done.Describe()})");
        }
        else if (a is ["unban-ip", var lift])
        {
            var (done, pending, error) = ips.UnbanAsync(lift).GetAwaiter().GetResult();
            if (!done) Die(error!);
            Console.WriteLine($"lifted the ban of {IpRange.Parse(lift)!.Value}" + (pending ? " (Cloudflare: pending, the running server removes the rule)" : ""));
        }
        return;
    }
    if (a.Length > 0 && a[0] is "ban-device" or "unban-device")  // docs/server.md#pc-bans
    {
        var command = DeviceBans.Command.Parse(a);
        if (command is null) { Die(AdminUsage); return; }
        var loaded = CommandState(readOnly: command.Reads);
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        var code = command.Run(loaded, Console.Out, Console.Error);
        if (code != 0) CliHooks.Exit(code);
        return;
    }
    if (a.Length > 0 && a[0] == "unban")
    {
        if (a.Length != 2) Die(AdminUsage);
        var loaded = CommandState();
        if (loaded == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
        var (done, _, error) = AdminApi.Unban(loaded, a[1]);
        if (done is null) Die(error!);
        Console.WriteLine($"lifted the ban of Steam id {done!.Steam}" + (done.Account is { } lifted ? $" and of its account {lifted}" : ""));
        foreach (var p in done.Released ?? []) Console.WriteLine($"released the hold of archived profile {p.Uid} ({State.Printable(p.Handle, int.MaxValue, '?')})");
        if (done.HoldError is { } unreleased) Console.WriteLine($"the profile holds of the ban were NOT released ({unreleased}): see `admin hold --list` and `admin unhold-profile`");
        foreach (var key in done.PcStillBanned ?? [])
            Console.WriteLine($"{(done.Account is null ? "a PC banned together with it" : "its PC")} is still banned: device key {key} (`admin unban-device {key}` lifts that)");
        return;
    }
    string? who = null;
    if (a.Length >= 2 && a[^2] == "--account") { who = a[^1]; a = a[..^2]; }
    if (a.Length is not (2 or 3) || a[0] is not ("item" or "em" or "gm") || (a[0] != "item" && a.Length == 3)) Die(AdminUsage);
    long itemId = 0, count = 1;
    double amount = 0;
    if (a[0] == "item"
            ? !long.TryParse(a[1], out itemId) || (a.Length == 3 && !long.TryParse(a[2], out count))
            : !double.TryParse(a[1], NumberStyles.Float, CultureInfo.InvariantCulture, out amount))
        Die(AdminUsage);
    var state = CommandState();
    if (state == null) { Die("no connect sample in the install: nothing to seed the player state from"); return; }
    var account = AdminApi.ResolveAccount(state, who);
    if (account is null) Die($"no account {who}");
    if (a[0] == "item")
    {
        if (count is < 1 or > AdminApi.MaxStacks || !state.GrantItems(account!.Value, itemId, count))
            Die($"item {itemId}: unknown, bad count (1 to {AdminApi.MaxStacks}) or more than the account may own of it");
        Console.WriteLine($"granted {count} x {Py.Str(state.ItemInfo(itemId)!["name"])} ({itemId})");
    }
    else
    {
        if (!AdminApi.ValidAmount(amount)) Die($"{a[1]}: not a number from -2^53 to 2^53");
        var balance = state.Give(account!.Value, a[0], amount);
        if (balance == null) Die($"{a[0]} unchanged: balance would drop below 0");
        Console.WriteLine($"{a[0]} balance: {Py.Str(balance)}");
    }
}

// `review shots`: an archive claim brings no single hunts, so a trophy shot of such a player fits no kill and can only go to the gallery (`approve --gallery`).
void Review(string[] a)
{
    if (a is ["reports", ..] or ["diagnostics", _])
    {
        ReviewReports(a);
        return;
    }
    if (a is ["messages"] or ["messages", _, "dismiss"])
    {
        ReviewMessages(a);
        return;
    }
    Die(ReviewUsage);  // list, approve, reject and shots are PictureCommand's
}

Claims OpenClaims(State state) => new(state, new Archive((string)settings.Cfg["archive_db"]!), settings.DataDir) { Pictures = PictureLinks.FromCfg(settings.Cfg) };

FileStream HoldOneServer()
{
    try { return ServerLock.TryOneServer(settings.DataDir) ?? throw new InvalidOperationException($"{settings.DataDir}: a server is already running on this folder; commands: {Commands}"); }
    catch (InvalidOperationException e) { Die(e.Message); throw; }
}

async Task<FileStream> HoldServerLock()
{
    try { return await ServerLock.ServeAsync(settings.DataDir, Console.WriteLine, CliHooks.Stop); }
    catch (InvalidOperationException e) { Die(e.Message); throw; }
}

// The missions the catalogue defines and how many of their objectives the server understands (State.MissionCoverage), on the data files of data_dir. --rules adds every objective's rule in words, sorted
// by mission and objective so two runs can be diffed; the warnings where a rule disagrees with its mission's own data end the report, with or without --rules.
// Known limit: the scratch folder has no live named_animals.json, so it can miss that a reserve has no room left for a named animal.
void Coverage(bool rules)
{
    var scratch = Directory.CreateTempSubdirectory("coverage-missions").FullName;
    try
    {
        Console.WriteLine("missions:");
        foreach (var line in Replay.LoadState(settings.Cfg, scratch)?.MissionCoverage(rules) ?? ["no connect sample in the install: no catalogue"])
            Console.WriteLine("  " + line);
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(scratch, true);
    }
}

async Task Serve()
{
    if (Staging.Enabled)
        // at the start only: a running server serves past the stamp until deploy/staging-wipe.sh (cron) stops it
        try { Staging.CheckNotExpired(settings.DataDir, DateTimeOffset.UtcNow); }
        catch (InvalidDataException e) { Die(e.Message); }
    foreach (var l in settings.Listeners)
        foreach (var file in new[] { l.Cert, l.Key })
            if (file is not null && !File.Exists(file)) Die($"{file}: not found (listener {l.Address}:{l.Port})");
    Directory.CreateDirectory(settings.DataDir);
    using var oneServer = HoldOneServer();  // a second server of the folder ends here, before it opens the database or changes a file (#2621)
    var start = new StartLog(Console.Out);
    start.Step("process and settings");
    using var serverLock = await HoldServerLock();  // before the folder is touched: a command that writes pictures on its own must see this server, also while it starts or hangs (#1863)
    start.Step("server lock");
    Console.WriteLine($"archives: {ArcList.ArchiveIndex((string)settings.Cfg["install_dir"]!).Count} entries");
    start.Step("archive index");
    State? state = null;
    try
    {
        state = Replay.LoadState(settings.Cfg, settings.DataDir, Console.Out, recount: false, start: start, serving: true);  // the recount is one of the start passes (StartPasses)
        // before the start's purge: under another key file it would drop the anti-cheat service's stored decisions for good
        if (state is not null && Decisions.CheckKey(state.Store, state.Online && SeamSettings.Calls(settings.Cfg)) is { } line) Console.WriteLine(line);
    }
    catch (InvalidOperationException e) { Die(e.Message); }
    Console.WriteLine("player state: " + (state != null ? Path.Combine(settings.DataDir, "state.db") : "off (no connect sample in the install)"));
    if (state != null) Console.WriteLine(PhotoStores.StartLine(settings.Cfg, settings.DataDir));
    if (state is { Online: true })
    {
        var (places, message) = Places.Open((string?)settings.Cfg["geoip_file"], clock: () => state.Clock());
        state.Places = places;
        Console.WriteLine(message);
        var (nat, natMessage) = NatClients.Open((string?)settings.Cfg["natpt_clients_file"]);
        state.Nat = nat;
        Console.WriteLine(natMessage);
        state.KeepGames(Path.Combine(settings.DataDir, "games.json"));
    }
    if (state?.OverriddenObjectives is > 0 and var overrides)
        Console.WriteLine($"missions: {overrides} objective rules from {State.MissionRulesFile}");
    if (state?.MissionAreas is > 0 and var areas)
        Console.WriteLine($"missions: {areas} shapes from {State.MissionAreasFile}");
    if (state?.FinishAllMissions is { Length: > 0 } finishAll)
        Console.WriteLine($"missions: finish_all on {string.Join(", ", finishAll)}");
    var lodgesAfterListening = false;
    if (state is not null && (bool?)settings.Cfg["offline_mode"] == false)  // a community server
    {
        start.Step("places, NAT clients, games");
        // the lodges its accounts' lodge items lack are added after the ports open (StartPasses.AfterListening); before them only for the start that still has the ownership limits pass to run, which came after them
        lodgesAfterListening = state.OwnLimitsEnforced();
        if (!lodgesAfterListening)
        {
            state.BackfillLodges();
            start.Step("lodge backfill");
        }
        foreach (var line in state.EnforceOwnLimits())  // once: the copies over an item's limit. The server makes no backup at start and the deploy takes none: the operator copies the database before (docs/deploy.md)
            Console.WriteLine(line);
        start.Step("ownership limits");
    }
    var certs = new List<X509Certificate2>();
    try
    {
        var game = new Replay.Game(settings.Cfg, state, settings.MirrorDir) { PageTexts = PageTexts.Load((string)settings.Cfg["page_texts_dir"]!, Console.Out) };
        ClientPages.LogChoice(game, Console.Out);
        var app = ServerApp.Build(new ServerOptions(game, settings.DataDir,
            Console: true, settings.TrustedProxies, settings.HostHeader, settings.MaxBodyBytes,
            AdminListeners: settings.AdminListeners, WebsitePeers: settings.WebsitePeers, Start: start), k =>
        {
            foreach (var l in settings.Listeners)
            {
                X509Certificate2? tls = null;
                if (l.Cert is not null)
                {
                    using var pem = X509Certificate2.CreateFromPemFile(l.Cert, l.Key);
                    // SChannel can't use a PEM load's ephemeral key
                    certs.Add(tls = X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null));
                }
                // HTTP/1.1 only: ALPN would move the client's embedded browser to h2. TLS versions: the OS default
                k.Listen(l.Address, l.Port, o => { o.Protocols = HttpProtocols.Http1; if (tls != null) o.UseHttps(tls); });
            }
        });
        var loops = app.Services.GetRequiredService<Loops>();
        Console.WriteLine("listening on " + string.Join(", ", settings.Listeners.Select(l => $"{(l.Cert is null ? "http" : "https")}://{l.Address}:{l.Port}{(l.Admin ? " (admin)" : "")}")));
        if (DirectHost.StartLine(settings.Cfg) is { } direct) Console.WriteLine(direct);  // docs/server.md#the-game-without-the-player-kit
        if (state is { Online: true })
            Console.WriteLine($"leaderboards: {state.UnsureRestored} restored trophies could be non-typical racks (their score fits both) and rank on the typical boards");
        if (state is not null)
        {
            // LiveReferrals stays off until the start passes have decided and run
            state.SettingsStart = settings.Raw!.ToJsonString();  // with the bonuses in force at a decision, the settings version a kill records
            var bonuses = new GmBonusWatch(state, settingsFile, settings, game) { Alert = text => Alerts.Review(game.Cfg, text) };  // every setting again within 5 s of a change of the file (docs/server.md#settings-reload)
            state.ClosedValue.Look(bonuses.Log, bonuses.Alert);  // before the first launch is answered
            loops.Start(stop => bonuses.Run(stop));
        }
        loops.Start(stop => { Replay.CheckMirror(settings.MirrorDir, stop); return Task.CompletedTask; });  // the mirror's pictures are looked at beside the serving (docs/server.md#mirror-pictures)
        start.Step("server built");
        await app.StartAsync();
        start.Step("ports opened");
        start.Listening();
        if (state is not null)  // the server answers while the lodges are backfilled, the stamp is decided and the passes run: each account in transactions of its own (docs/server.md, "The start passes")
            _ = Task.Run(() => StartPasses.AfterListening(state, settings.DataDir, settings.Cfg, lodgesAfterListening, start));
        try
        {
            await app.WaitForShutdownAsync(CliHooks.Stop);
            await CommandRelay.FinishAsync(TimeSpan.FromSeconds(15));  // the last sync is sent; a restore of an admin command gets the rest of the stop to write its pictures
        }
        finally { await app.DisposeAsync(); }
    }
    finally
    {
        foreach (var c in certs) c.Dispose();  // disposing deletes a loaded key's temporary file
    }
}

void ReviewReports(string[] a)
{
    if (!(a is ["reports"] or ["reports", _, _] or ["diagnostics", _])) Die(ReviewUsage);
    var state = CommandState();
    if (state == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
    var reports = new ProblemReports(state, settings.DataDir);
    switch (a)
    {
        case ["diagnostics", var who]:
            if (AdminApi.ResolveAccount(state, who) is not { } account) { Die($"no account {who}"); return; }
            foreach (var line in Diagnostics.Of(state.Store, account, DateTimeOffset.UtcNow.ToUnixTimeSeconds()).Lines()) Console.WriteLine(line);
            break;
        case ["reports", var reference, var file]:
            if (reports.PathOf(reference) is not { } zip) { Die($"no problem report {reference}"); return; }
            try { File.Copy(zip, file); }
            catch (IOException e) { Die($"cannot write {file}: {e.Message}"); }
            Console.WriteLine($"{reference} saved to {file}");
            break;
        default:
            var all = reports.List();
            foreach (var r in all)
                Console.WriteLine($"{r.Reference}\taccount {r.Account}\thandle {r.Handle ?? "(deleted)"}\t{DateTimeOffset.FromUnixTimeSeconds(r.Ts):u}\t{r.Trigger}\t{r.Size} bytes");
            if (all.Count == 0) Console.WriteLine("no problem reports");
            break;
    }
}

void ReviewMessages(string[] a)
{
    var state = CommandState();
    if (state == null) { Die("no connect sample in the install: nothing to seed the accounts from"); return; }
    if (a is ["messages", var id, "dismiss"])
    {
        if (!long.TryParse(id, out var report) || !MessageReports.Dismiss(state.Store, report)) { Die($"no reported message {id}"); return; }
        Console.WriteLine($"{report} dismissed");
        return;
    }
    var all = MessageReports.List(state.Store);
    foreach (var r in all)
        Console.WriteLine($"{r.Id}\treported by account {r.Reporter} {r.ReporterHandle ?? "(deleted)"}\tsent by account {r.Sender} {r.SenderHandle ?? "(deleted)"}\tsent {DateTimeOffset.FromUnixTimeSeconds(r.SentTs):u}\treported {DateTimeOffset.FromUnixTimeSeconds(r.Ts):u}\t{(r.Reason is { } why ? $"reason {why}" : "no reason")}\t{State.Printable(r.Content.ReplaceLineEndings("\\n"), State.MessageMax * 2)}");
    if (all.Count == 0) Console.WriteLine("no reported messages");
}

