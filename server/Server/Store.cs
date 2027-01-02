// The one database of a server: schema and migrations (run once, at startup), accounts and tokens.
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Resurgence.Server;

/// <summary>The server's database file. Opening a Store migrates it; every connection after that is a pooled one from
/// Open(account), scoped to that account. A local server is the same Store with one account.</summary>
public sealed class Store
{
    // A table or column added below that holds personal data (sessions, tokens, addresses, devices, messages, Discord tokens, network data of a hunt) must be added to the scrub of deploy/staging-reset.sh, which copies the live database to staging.

    /// <summary>Tables with an `account_id` column: Db refuses SQL on them that does not bind the account.</summary>
    public static readonly string[] PlayerTables =
        ["items", "wallet", "skills", "kills", "harvests", "expeditions", "events", "pending", "photos", "messages",
         "profile", "statistics", "achievements", "trophies", "lodges", "extras", "loadouts", "restore_audit", "uploads", "upload_results", "wallet_log",
         "missions", "mission_prefs", "mission_rollbacks", "challenges", "daily_missions", "own_limit_removals", "unethical_kills", "harvest_links", "purchases"];

    /// <summary>PRAGMA user_version of the schema below. A change adds a step to Migrate and raises this. A new table or column with personal data also goes into the scrub lists of deploy/staging-reset.sh, which checks only the names listed there.</summary>
    public const int Version = 55;

    const string A = "account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE";

    // the cookie of the website and of the launcher's start page; a separate table, so a cookie is never a game token
    const string WebSessions = """
        CREATE TABLE web_sessions (
            hash TEXT PRIMARY KEY,                           -- SHA-256 of the cookie value, hex
            account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
            expires_ts INTEGER NOT NULL);
        """;

    // the zips a community upload kept without restoring them (manual review), and the user ids a restore has taken: one
    // account restores a game user id once, so the id is the key of a table of its own (not per player: it is the check across players)
    const string Uploads = $"""
        CREATE TABLE uploads (
            id INTEGER PRIMARY KEY AUTOINCREMENT, {A}, ts INTEGER NOT NULL, zip_sha256 TEXT NOT NULL, user_id INTEGER, note TEXT NOT NULL);
        CREATE INDEX uploads_account ON uploads (account_id, id);
        CREATE TABLE restored_ids (
            user_id INTEGER PRIMARY KEY, account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, ts INTEGER NOT NULL);
        CREATE INDEX restored_ids_account ON restored_ids (account_id);
        """;

    // what the operator decided about a kept zip, for the player: kind restored (user_id, handle, handle_kept) or rejected (user_id, reason)
    const string UploadResults = $"""
        CREATE TABLE upload_results (
            id INTEGER PRIMARY KEY, {A}, ts INTEGER NOT NULL, kind TEXT NOT NULL, user_id INTEGER, handle TEXT, handle_kept INTEGER NOT NULL, reason TEXT NOT NULL);
        CREATE INDEX upload_results_account ON upload_results (account_id, id);
        """;

    // the account's missions: a row per active (state 2) or completed (3) mission, with the ids of its finished objectives in the
    // order they were finished (JSON); a mission without a row is not started. Ids may have no definition (a restored account's).
    // mission_prefs is the page's switches and favourite mission packs (JSON), one row per account once it has used missions.
    // since: the last event before the mission was activated here (NULL: not known, a row from before schema 30); seen: the events after it are the ones the mission's
    // progress is checked against (State.Mark); kept: the finished objectives a restore brought or a harvest of another player's kill finished (JSON; State.HarvesterEvent), `*` for a mission completed before the restore; earlier: the
    // objectives finished before `seen` (JSON): no harvest after it finished them; rules (schema 35): the fingerprint of the rule each finished objective was finished under
    // (JSON object: objective id to fingerprint, `{}` for none; State.Fingerprint), which the audit compares with today's rule.
    const string NoRules = "{}";  // the `rules` of a mission row that has finished no objective since schema 35 (a raw interpolated string has no literal braces)

    const string Missions = $"""
        CREATE TABLE missions (
            {A}, mission_id INTEGER NOT NULL, state INTEGER NOT NULL, objectives TEXT NOT NULL,
            since INTEGER, seen INTEGER NOT NULL DEFAULT 0, kept TEXT NOT NULL DEFAULT '[]', earlier TEXT NOT NULL DEFAULT '[]', rules TEXT NOT NULL DEFAULT '{NoRules}',
            PRIMARY KEY (account_id, mission_id)) WITHOUT ROWID;
        CREATE TABLE mission_prefs (account_id INTEGER PRIMARY KEY REFERENCES accounts (id) ON DELETE CASCADE, body TEXT NOT NULL);
        {MissionRollbacks}
        """;

    // what a rollback of the missions (State.RollbackMissions) reopened for an account: JSON with the missions and objectives, and the missions it kept unlocked
    const string MissionRollbacks = $"""
        CREATE TABLE IF NOT EXISTS mission_rollbacks (id INTEGER PRIMARY KEY, {A}, ts INTEGER NOT NULL, record TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS mission_rollbacks_account ON mission_rollbacks (account_id, id);
        """;

    // the copies of an item the pass at start removed from an account because it owned more than its limit (State.EnforceOwnLimits): the removed row whole (guid, item, slot, metadata, units), `ts` unix seconds;
    // own_limit_pass (shared, not per player) has a row once the pass has run: it runs once, so a later start never removes a copy
    const string OwnLimitRemovals = $"""
        CREATE TABLE IF NOT EXISTS own_limit_removals (id INTEGER PRIMARY KEY, {A}, ts INTEGER NOT NULL, guid INTEGER NOT NULL, item_id INTEGER NOT NULL, slot INTEGER NOT NULL, metadata TEXT NOT NULL, units INTEGER);
        CREATE INDEX IF NOT EXISTS own_limit_removals_account ON own_limit_removals (account_id, id);
        CREATE TABLE IF NOT EXISTS own_limit_pass (done_ts INTEGER NOT NULL);
        """;

    // the local trophy shots the players sent (#637, State.AddLocalShot): one row per picture (the SHA-256 of the file) per account, whatever became of it: `review` (every accepted file: kept as
    // `shots/<sha256>.jpg` for the operator, never shown before it is approved; `proposed` is the kill whose name it fits, exactly one), `attached` (approved: the picture of a kill, or an imported gallery picture of no kill; `photo_id` is its `photos` row, cleared when that picture is removed by its owner or by a reject of an imported one: the same file can then be sent again) or `removed` (the operator deleted it: the same picture is refused). `name` is the file's name as
    // sent. Not in PlayerTables: `review shots` lists every account's rows; it goes with its account (`DeleteAccount`) and moves with it (`Restorer.Adopt`). It has NO foreign key, like `handle_history`: a server of an older version, after a rollback, does not know the table, and its `Adopt` (a restore that gives the account another user id) would fail at commit on a child row it never moved.
    const string LocalShotsTable = $"""
        CREATE TABLE IF NOT EXISTS local_shots (
            id INTEGER PRIMARY KEY, account_id INTEGER NOT NULL, ts INTEGER NOT NULL, sha256 TEXT NOT NULL, name TEXT NOT NULL, state TEXT NOT NULL, photo_id INTEGER, size INTEGER NOT NULL, proposed INTEGER);
        CREATE INDEX IF NOT EXISTS local_shots_account ON local_shots (account_id, sha256);
        CREATE INDEX IF NOT EXISTS local_shots_sha ON local_shots (sha256);
        """;

    // the account's daily missions: one JSON row (frozen, the day of the streak and its date, the finished objectives, the broken streak, the days completed here)
    const string DailyMissions = """
        CREATE TABLE daily_missions (account_id INTEGER PRIMARY KEY REFERENCES accounts (id) ON DELETE CASCADE, body TEXT NOT NULL);
        """;

    // the account's completed challenges: a challenge without a row is not completed. `id` is the row number the reply shows; `objectives` is the definition's text
    // as it was when the challenge was completed, with `completed` added; the hash is the definition's.
    const string Challenges = $"""
        CREATE TABLE IF NOT EXISTS challenges (
            id INTEGER PRIMARY KEY, {A}, challenge_id INTEGER NOT NULL, objectives TEXT NOT NULL, objectives_hash TEXT NOT NULL, challenge_date TEXT,
            UNIQUE (account_id, challenge_id));
        """;

    /// <summary>The completed challenges of a restored zip: its saved reply of `Challenge/get_user_challenges` (the extras file of that name; `completed` 0 or 1, false or true),
    /// each completed row as saved. `$a` is the account; the migration reads every account and replaces it with the column.</summary>
    internal const string RestoredChallenges = """
        INSERT OR IGNORE INTO challenges (account_id, challenge_id, objectives, objectives_hash, challenge_date)
        SELECT $a, CAST(j.key AS INTEGER),
               CASE WHEN json_type(j.value, '$.objectives') = 'text' THEN json_extract(j.value, '$.objectives') ELSE '[]' END,
               CASE WHEN json_type(j.value, '$.objectives_hash') = 'text' THEN json_extract(j.value, '$.objectives_hash') ELSE '' END,
               CASE WHEN json_type(j.value, '$.challenge_date') = 'text' THEN json_extract(j.value, '$.challenge_date') END
        FROM extras e, json_each(e.body) j
        WHERE e.account_id = $a AND e.path GLOB 'Challenge_get_user_challenges*.json' AND json_type(e.body) = 'object' AND json_type(j.value) = 'object'
          AND j.key NOT GLOB '*[^0-9]*' AND json_extract(j.value, '$.completed') = 1
        ORDER BY e.path, CAST(j.key AS INTEGER)
        """;

    // an account's loadouts: the id is global (the key of the page's PUT), so it is the table's own rowid; entries is the JSON list of items the page reads
    const string Loadouts = $"""
        CREATE TABLE loadouts (
            id INTEGER PRIMARY KEY, {A}, name TEXT NOT NULL, color INTEGER NOT NULL, entries TEXT NOT NULL);
        CREATE INDEX loadouts_account ON loadouts (account_id, id);
        """;

    /// <summary>The loadouts of a restored zip: its saved reply of `/game/user/loadout` (the extras file `game_user_loadout.json`), in order, under new ids
    /// (the saved ids are global to the game's accounts). A name that is no text, a color that is no whole number and items that are no list are read as
    /// "", 0 and []. `$a` is the account; the migration reads every account and replaces it with the column.</summary>
    internal const string RestoredLoadouts = """
        INSERT INTO loadouts (account_id, name, color, entries)
        SELECT $a,
               CASE WHEN json_type(j.value, '$.name') = 'text' THEN json_extract(j.value, '$.name') ELSE '' END,
               CASE WHEN json_type(j.value, '$.color') = 'integer' THEN json_extract(j.value, '$.color') ELSE 0 END,
               CASE WHEN json_type(j.value, '$.items') = 'array' THEN json_extract(j.value, '$.items') ELSE '[]' END
        FROM extras e, json_each(e.body) j
        WHERE e.account_id = $a AND e.path = 'game_user_loadout.json' AND json_type(e.body) = 'array' AND json_type(j.value) = 'object'
        """;

    // friend edges: account_id asked other_id (`request`), or the two are friends (`friend`: accepted here, or one's restored list
    // holds the other). No foreign keys: a restored edge may name a player with no account here yet; it counts once that account
    // exists (the reads join accounts). DeleteAccount drops both directions.
    const string Friends = """
        CREATE TABLE friends (
            account_id INTEGER NOT NULL, other_id INTEGER NOT NULL, state TEXT NOT NULL,
            PRIMARY KEY (account_id, other_id)) WITHOUT ROWID;
        CREATE INDEX friends_other ON friends (other_id);
        """;

    // one row per change of a wallet balance made here: `amount` is signed, `after` the balance after it, `item_ids` the item ids bought (JSON array).
    // `base` is the amount without any bonus and `bonus_event` the events_log row that changed it (null: none); a row from before they existed has base NULL, which reads as `amount` (docs/server.md#reward-bases-and-events)
    const string WalletLog = $"""
        CREATE TABLE wallet_log (
            n INTEGER PRIMARY KEY, {A}, ts INTEGER NOT NULL, currency TEXT NOT NULL, amount REAL NOT NULL, after REAL NOT NULL, summary TEXT NOT NULL, item_ids TEXT NOT NULL,
            base REAL, bonus_event INTEGER);
        CREATE INDEX wallet_log_account ON wallet_log (account_id, currency, n);
        """;

    // the periods that changed what a hunt paid or how it was played: a gm$ or mission bonus (multiplier set) or a seasonal event (none); shared, not per player.
    // kind: gm_bonus | mission_bonus | seasonal | ...; applies_to: what the multiplier multiplies (`harvest_gm`), empty for none; times are Unix seconds, the period is start_ts <= t < end_ts
    const string EventsLog = """
        CREATE TABLE IF NOT EXISTS events_log (
            id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, kind TEXT NOT NULL, start_ts INTEGER NOT NULL, end_ts INTEGER NOT NULL,
            multiplier REAL, applies_to TEXT NOT NULL DEFAULT '');
        """;

    // the stored kills `admin ethics --apply` (State.JudgeKills) leaves in a state today's ammunition rule (#582, State.AmmoCheck) would not give them, flagged so they can be found later
    // (`admin ethics list`); no player sees the flag. kind kept: an unethical kill (disqualified) that keeps a mount, `taxidermied` (1 or 0) and/or the lodge (`lodges.n`) and `slot` (`slot_id`) that
    // hold it, with its `reason` (silver_on_normal | not_silver_on_possessed | not_permitted), `ammo` (the item id of its first hit outside the list), `basis` (how the animal's kind was decided:
    // coat | species | hunt, State.KindOf) and `lost_score` (the stored score it had: 0 when it had none). kind undecided (reason and basis undecided): a kill of a hunt the schema-41 step could not decide
    // (`expeditions.event_undecided`) whose coat proves nothing, which keeps the verdict it was made under and which the rule could judge otherwise: `if_normal` and `if_possessed` (ethical | unethical).
    // species, coat (its spawn's `texture`) and ts (when it was flagged, Unix seconds) on both
    const string UnethicalKills = $"""
        CREATE TABLE IF NOT EXISTS unethical_kills (
            {A}, kill_id INTEGER NOT NULL, kind TEXT NOT NULL, species INTEGER, coat INTEGER, reason TEXT NOT NULL, ammo INTEGER, basis TEXT, if_normal TEXT, if_possessed TEXT,
            taxidermied INTEGER NOT NULL DEFAULT 0, lodge INTEGER, slot INTEGER, lost_score REAL NOT NULL DEFAULT 0, ts INTEGER NOT NULL,
            PRIMARY KEY (account_id, kill_id));
        """;

    // #1965, every start and guarded by its own IF NOT EXISTS (not by the version): what the server knew and decided at each hit (event 1) and miss (event 21) when it stored it (State.RecordHit),
    // keyed by the event's row id (`events.id`); `body` is the JSON, `pop_key` a number made of the hit's `population_key` (NULL: a miss, or none) to find the earlier hits of the same population. Recording only: nothing reads it to judge or pay. Not in PlayerTables (the account's own `Db` binds `$a` all the same); it goes with its account (`DeleteAccount`) and moves with it (`Restorer.Adopt`). It has NO foreign key, like `local_shots` and `handle_history`: a server of the version before, after a rollback, does not know the table, and a restore that gives an account another user id would fail at its commit on rows that stay with the old id.
    const string HitContextTable = $"""
        CREATE TABLE IF NOT EXISTS hit_context (
            account_id INTEGER NOT NULL, event_id INTEGER NOT NULL, pop_key INTEGER, body TEXT NOT NULL,
            PRIMARY KEY (account_id, event_id)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS hit_context_pop ON hit_context (account_id, pop_key);
        """;

    // schema 44 (#1041): a multiplayer harvest State.TryCredit gave the member who shot the animal last (`owner`, its kill `kill_id`), noted on the harvester's side (account_id) by the animal as the
    // harvester's game knows it (`individual`, `spawn` its latest event 7 then), so the trophy shot the harvester takes of it afterwards is that kill's (State.Heartbeat, event 4). Restorer.Adopt moves both ids
    const string HarvestLinks = $"""
        CREATE TABLE IF NOT EXISTS harvest_links (
            id INTEGER PRIMARY KEY, {A}, individual INTEGER, spawn INTEGER,
            owner INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, kill_id INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS harvest_links_account ON harvest_links (account_id, individual);
        CREATE INDEX IF NOT EXISTS harvest_links_owner ON harvest_links (owner);
        """;

    // schema 45 (#1047): the items a random store sale (settings.json `store_sales`, StoreSales.cs) put on sale in each of its periods and at what percentage, written once per period (State.RecordSalePicks); shared by all players
    const string StoreSalePicks = """
        CREATE TABLE IF NOT EXISTS store_sale_picks (
            sale TEXT NOT NULL, period_start INTEGER NOT NULL, period_end INTEGER NOT NULL, item_id INTEGER NOT NULL, percent REAL NOT NULL,
            PRIMARY KEY (sale, period_start, item_id)) WITHOUT ROWID;
        """;

    // schema 46 (#928): the copies State.WebSell can sell back, one row per item copy (`guid`, `item_id`). A copy a store purchase of one item delivered has the `currency` paid (em or gm) and the whole `paid` price of that copy
    // (the discounted one on a sale); a copy a restore or an archive claim brought has `restored` 1, `currency` gm and `paid` 0: it sells at the catalogue's gm$ price. `ts` is unix seconds. A bundle's items have a row at their share of its price (#1729, State.Charge; `admin backfill-bundle-shares` for the ones bought before); a grant, a reward and the
    // start kit have no row: no proof of what they cost, so they are not sold back. Deliver drops the row of a guid it reuses; a restore clears the rows with the items (PlayerRows.ClearModel)
    const string Purchases = $"""
        CREATE TABLE IF NOT EXISTS purchases (
            {A}, guid INTEGER NOT NULL, item_id INTEGER NOT NULL, currency TEXT NOT NULL, paid INTEGER NOT NULL, ts INTEGER NOT NULL, restored INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (account_id, guid)) WITHOUT ROWID;
        """;

    // once, when the table is made: the copies an account that restored a backup or claimed an archive holds then are marked restored, except those of an item the account also bought here before the table
    // existed (its wallet_log lists the item id): which copy is which cannot be told, so none of them is. Copies given after the table exists (purchases, grants) are not marked
    // Neither the restore audit nor the rows list which copies a restore brought, so this also marks an item the operator granted earlier and a purchase from before the wallet history: they sell as restored (40 % of the catalogue's gm$ price).
    internal const string RestoredBackfill = """
        INSERT OR IGNORE INTO purchases (account_id, guid, item_id, currency, paid, ts, restored)
            SELECT i.account_id, i.guid, i.item_id, 'gm', 0, CAST(strftime('%s', 'now') AS INTEGER), 1 FROM items i
            WHERE EXISTS (SELECT 1 FROM restore_audit r WHERE r.account_id = i.account_id)
              AND NOT EXISTS (SELECT 1 FROM wallet_log w, json_each(w.item_ids) j WHERE w.account_id = i.account_id AND w.amount < 0 AND j.value = i.item_id);
        """;

    // the claims of the operator's archive (docs/server.md#archive-claims): one row per account, ever (state waiting, restored, rejected or revoked: the operator took a restore back, `admin revoke`); several accounts may
    // name the same archived user id (the later ones wait for the operator). claim_lookups counts an account's lookups per UTC day (the day number since 1970)
    // keep_handle: the player chose to keep the account's own name
    const string ClaimTables = """
        CREATE TABLE claims (
            id INTEGER PRIMARY KEY AUTOINCREMENT, account_id INTEGER NOT NULL UNIQUE REFERENCES accounts (id) ON DELETE CASCADE, archived_uid INTEGER NOT NULL, handle TEXT NOT NULL,
            hunterscore INTEGER NOT NULL, state TEXT NOT NULL, ts INTEGER NOT NULL, decided_ts INTEGER, note TEXT NOT NULL, keep_handle INTEGER NOT NULL);
        CREATE INDEX claims_uid ON claims (archived_uid);
        CREATE TABLE claim_lookups (
            account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, day INTEGER NOT NULL, n INTEGER NOT NULL,
            PRIMARY KEY (account_id, day)) WITHOUT ROWID;
        """;

    // banned_steam: the Steam ids the operator banned, with the time and the reason; not tied to an account row, so a delete of the account does not lift it. A lifted ban keeps its row (lifted_ts)
    // so the review list can say the id was banned before. steam_deletions: when the account of a Steam id was deleted (Steam id and time only), for the claim cooldown after a delete.
    const string SteamTables = """
        CREATE TABLE IF NOT EXISTS banned_steam (
            steam_id64 TEXT PRIMARY KEY, ts INTEGER NOT NULL, reason TEXT NOT NULL, lifted_ts INTEGER) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS steam_deletions (
            steam_id64 TEXT PRIMARY KEY, ts INTEGER NOT NULL) WITHOUT ROWID;
        """;

    // what the operator sent to players (AdminMessages): one row per `admin message`, with the account it went to (NULL: every account, `recipients` of them) and the text;
    // it goes with its account when that is deleted (and moves with it when a restore gives the account another user id: Restorer.Adopt). Not in PlayerTables: a broadcast has no account.
    // A player's reply to the notice sender is not here: it would be a `messages` row of that player with a `sender` other than State.SYSTEM_SENDER (`admin messages` lists those); no client writes one yet.
    const string AdminMessagesTable = """
        CREATE TABLE IF NOT EXISTS admin_messages (
            id INTEGER PRIMARY KEY, ts INTEGER NOT NULL, account_id INTEGER REFERENCES accounts (id) ON DELETE CASCADE, recipients INTEGER NOT NULL, text TEXT NOT NULL);
        """;

    // the host's multiplayer bans (#937, docs/server/multiplayer.md#the-hosts-bans): `host_id` banned `banned_id` from its games (the in-game Ban button, User/ban_player) at `ts`. Like friends, no foreign keys:
    // DeleteAccount drops both directions, Restorer.Adopt moves both, and the reads join accounts.
    const string HostBans = """
        CREATE TABLE IF NOT EXISTS host_bans (
            host_id INTEGER NOT NULL, banned_id INTEGER NOT NULL, ts INTEGER NOT NULL,
            PRIMARY KEY (host_id, banned_id)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS host_bans_banned ON host_bans (banned_id);
        """;

    // the addresses of the accounts (#1758, docs/server.md#network-logs): one row per account and address with the first and the last time it was seen at a sign-in, a launch, a connect or a signed-in request, and the account's Steam id then
    // (so a deleted account's rows can be kept while its ban lasts: ClearOldIps, DeleteAccount); banned_ips: the banned addresses and ranges (`cidr`), the time and reason, the time it was lifted (the row waits for its Cloudflare rule to go) and the
    // id of the Cloudflare rule that mirrors it (NULL: none). Like friends, no foreign keys (the rows of a banned account outlive it): DeleteAccount drops the rows, Restorer.Adopt moves them. Not in PlayerTables: `ban-ip` reads every account's rows.
    const string IpTables = """
        CREATE TABLE IF NOT EXISTS account_ips (
            account_id INTEGER NOT NULL, ip TEXT NOT NULL, first_ts INTEGER NOT NULL, last_ts INTEGER NOT NULL, steam_id64 TEXT,
            PRIMARY KEY (account_id, ip)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS account_ips_last ON account_ips (last_ts);
        CREATE TABLE IF NOT EXISTS banned_ips (
            cidr TEXT PRIMARY KEY, ts INTEGER NOT NULL, reason TEXT NOT NULL, lifted_ts INTEGER, rule_id TEXT,
            rev INTEGER NOT NULL DEFAULT 1, synced INTEGER NOT NULL DEFAULT 0, last_error TEXT) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS ip_ban_meta (k TEXT PRIMARY KEY, v INTEGER NOT NULL) WITHOUT ROWID;
        """;

    // an account's busiest minute and its reads in one UTC day (`day` is the Unix time divided by 86400), kept 14 days (#1761, State.FlushReadDays): the numbers the read limits are judged by. No foreign key, like `account_ips`:
    // DeleteAccount drops the rows and Restorer.Adopt moves them
    const string ReadDaysTable = """
        CREATE TABLE IF NOT EXISTS read_days (
            account_id INTEGER NOT NULL, day INTEGER NOT NULL, reads INTEGER NOT NULL, peak INTEGER NOT NULL, PRIMARY KEY (account_id, day)) WITHOUT ROWID;
        """;

    // the launchers' device keys of an account (#1761, docs/server/sign-in.md#device-key): the RFC 7638 thumbprint of a key, its kind (`tpm`, `soft`) and its first and last use, purged <see cref="DeviceKeys.DeviceDays"/> days after the last one.
    // No foreign key, like `read_days`: DeleteAccount drops the rows and Restorer.Adopt moves them
    const string DevicesTable = """
        CREATE TABLE IF NOT EXISTS devices (
            account_id INTEGER NOT NULL, key_jkt TEXT NOT NULL, key_kind TEXT NOT NULL, first_ts INTEGER NOT NULL, last_ts INTEGER NOT NULL, PRIMARY KEY (account_id, key_jkt)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS devices_key ON devices (key_jkt);
        """;

    /// <summary>The one SQL test of "same device" (#1954): do the accounts `recruit` and `recruiter` (columns or parameters) share a device key, each used after `since` (the callers pass now less <see cref="DeviceKeys.DeviceDays"/> days, the two-accounts alert's window)?</summary>
    internal static string SharedDevice(string recruit, string recruiter, string since) =>
        $"EXISTS (SELECT 1 FROM devices a JOIN devices b ON b.key_jkt = a.key_jkt WHERE a.account_id = {recruit} AND b.account_id = {recruiter} AND a.last_ts > {since} AND b.last_ts > {since})";

    /// <summary>The accounts under an operator's lock (by the lock row, not the flag: a ban on top of a lock sets the flag to 1 and the lock stays): a lock freezes their rows, so the purges that age rows out leave theirs (<see cref="Locks"/>).</summary>
    const string LockedAccounts = "SELECT a.id FROM accounts a JOIN locked_accounts l ON l.steam_id64 = a.steam_id64";

    // the accounts whose addresses are kept past the 14 days: banned or locked now (the flag, or an active ban of the Steam id), and the rows of `account_ips` that belong to one (an account deleted since is known by the Steam id on its rows)
    // `banned` 3 is a delete order (AccountDeletes.Flag), no ban: such an account counts when it is locked too
    const string BannedAccounts = "SELECT id FROM accounts WHERE banned NOT IN (0, 3) OR (banned = 3 AND steam_id64 IN (SELECT steam_id64 FROM locked_accounts)) OR steam_id64 IN (SELECT steam_id64 FROM banned_steam WHERE lifted_ts IS NULL)";
    const string KeptForBan = $"(account_id IN ({BannedAccounts}) OR COALESCE(steam_id64 IN (SELECT steam_id64 FROM banned_steam WHERE lifted_ts IS NULL), 0))";
    // the accounts whose Steam id is held now (#1791, Holds): their addresses and reports are kept like a banned account's, until the hold is lifted
    const string HeldAccounts = "SELECT a.id FROM accounts a JOIN held_accounts h ON h.steam_id64 = a.steam_id64";
    const string KeptForHold = $"account_id IN ({HeldAccounts})";
    const string KeptAddresses = $"{BannedAccounts} UNION {HeldAccounts}";
    /// <summary>The accounts whose problem and crash reports the 30-day purges leave: held, banned (the flag is 1, or an active ban of the Steam id) but not locked alone: a lock keeps addresses, never reports.</summary>
    internal const string KeptReports = $"SELECT id FROM accounts WHERE banned = 1 OR steam_id64 IN (SELECT steam_id64 FROM banned_steam WHERE lifted_ts IS NULL) UNION {HeldAccounts}";

    /// <summary>Are the account's reports kept past 30 days now (<see cref="KeptReports"/>).</summary>
    public bool ReportsKept(long account)
    {
        using var con = Open();
        return con.Scalar($"SELECT 1 WHERE ? IN ({KeptReports})", account) is not null;
    }

    // every rename (#1268): the account, the handle it left and the one it took, when, and by whom (`self` the player, `admin` the operator). The handle left is reserved for that account for `rename_cooldown_days` (Reserved),
    // so nobody else takes it at once. Like friends, no foreign keys (an older server that does not know the table can still delete or re-id the account): DeleteAccount drops the rows, Restorer.Adopt moves them. Not in
    // PlayerTables: the reservation is looked up across accounts.
    // While an older server runs on the database after a rollback, reservations are not enforced, and an account it moves to another user id loses its history.
    const string HandleHistoryTable = """
        CREATE TABLE IF NOT EXISTS handle_history (
            id INTEGER PRIMARY KEY, account_id INTEGER NOT NULL, old_handle TEXT NOT NULL COLLATE NOCASE, new_handle TEXT NOT NULL, ts INTEGER NOT NULL, kind TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS handle_history_account ON handle_history (account_id, id);
        CREATE INDEX IF NOT EXISTS handle_history_old ON handle_history (old_handle);
        """;

    // private messages between friends (#1545, docs/server.md#messages): one row per message (`sender` and `recipient` are account ids, `read` is 1 once the recipient opened the conversation); message_blocks: `blocker`
    // refuses what `blocked` sends (the sender is not told); message_reports: the text of a message the recipient reported, kept for `review messages` (its own copy; DeleteAccount drops the reports that name the
    // account). Like friends, no foreign keys (an older server that does not know the tables can still delete or re-id an account): DeleteAccount drops the rows, Restorer.Adopt moves them. Not in PlayerTables:
    // both ends are accounts. The notice sender's messages stay in `messages`.
    // None of the three is part of a backup zip: a player who deletes the account and restores a zip loses the conversations.
    const string PrivateMessageTables = """
        CREATE TABLE IF NOT EXISTS private_messages (
            id INTEGER PRIMARY KEY, sender INTEGER NOT NULL, recipient INTEGER NOT NULL, content TEXT NOT NULL, ts INTEGER NOT NULL, read INTEGER NOT NULL DEFAULT 0);
        CREATE INDEX IF NOT EXISTS private_messages_recipient ON private_messages (recipient, sender, id);
        CREATE INDEX IF NOT EXISTS private_messages_sender ON private_messages (sender, recipient);
        CREATE TABLE IF NOT EXISTS message_blocks (
            blocker INTEGER NOT NULL, blocked INTEGER NOT NULL, ts INTEGER NOT NULL, PRIMARY KEY (blocker, blocked)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS message_blocks_blocked ON message_blocks (blocked);
        CREATE TABLE IF NOT EXISTS message_reports (
            id INTEGER PRIMARY KEY, ts INTEGER NOT NULL, reporter INTEGER NOT NULL, sender INTEGER NOT NULL, message_id INTEGER NOT NULL UNIQUE, content TEXT NOT NULL, sent_ts INTEGER NOT NULL);
        """;

    // Discord Linked Roles (LinkedRoles.cs, docs/server.md#discord-linked-roles). discord_links: one row per account and per Discord id (both UNIQUE), the user's two OAuth tokens sealed (AES-GCM, the key
    // derived from the secret key file; both null once Discord refused the refresh token), when the access token ends, and the hunterscore last pushed (null: none yet). It goes with its account (and moves
    // with it: Restorer.Adopt). discord_rewards: the reward ledger, one row per Discord id ever paid: `hash` is its keyed hash (never the id), `account_id` the account that was paid (UNIQUE: one reward per
    // account too). The row stays when the account is deleted, with the account cleared, so a recreated account, or another one with that Discord id, is not paid again.
    // Never purge discord_rewards: one hash per paid Discord id, no handle and no time, is the least that stops a second payment. Keyed (HMAC), because a Discord id is guessable and a plain hash could be turned back.
    // Neither is in PlayerTables: a Discord id is looked up across accounts.
    const string DiscordTables = """
        CREATE TABLE IF NOT EXISTS discord_links (
            account_id INTEGER PRIMARY KEY REFERENCES accounts (id) ON DELETE CASCADE, discord_id TEXT NOT NULL UNIQUE,
            access_token TEXT, refresh_token TEXT, expires_ts INTEGER NOT NULL DEFAULT 0, pushed_score INTEGER, pushed_handle TEXT, linked_ts INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS discord_rewards (
            hash TEXT PRIMARY KEY, account_id INTEGER UNIQUE REFERENCES accounts (id) ON DELETE SET NULL) WITHOUT ROWID;
        """;

    // schema 52 (#929, Referrals.cs, docs/server.md#referrals). referral_codes: the account's own code, made when first asked for (unique). referrals: one row per recruit ever (the code may be entered once, a revoked
    // entry stays so it is not entered again): who recruited him, when, and his hunterscore and server playtime then (`score_at_entry`, `seconds_at_entry`: the qualification counts what is gained after), when he
    // qualified, when the recruiter was paid for him (`paid_ts`: the recruit counts toward the tiers and the weekly cap from then) and `revoked` (the operator, or a ban before payment, dropped the unpaid entry).
    // referral_steam: the Steam ids that entered a code, once for good (no foreign key: it outlives the account, so deleting it and signing up again gives no second entry).
    // referral_payouts: a tier or Discord milestone (`kind`) the recruiter reached, once each; `paid` 0 when it was reached while its reward was unset (`admin referral pay-qualified` pays it later). referral_release:
    // when the feature first started, once (the days the accounts that already existed have to enter a code run from it). Not in PlayerTables: they name two accounts; Restorer.Adopt moves the ids.
    const string ReferralTables = """
        CREATE TABLE IF NOT EXISTS referral_codes (
            account_id INTEGER PRIMARY KEY REFERENCES accounts (id) ON DELETE CASCADE, code TEXT NOT NULL UNIQUE);
        CREATE TABLE IF NOT EXISTS referrals (
            recruit_id INTEGER PRIMARY KEY REFERENCES accounts (id) ON DELETE CASCADE, recruiter_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
            entered_ts INTEGER NOT NULL, score_at_entry REAL NOT NULL, seconds_at_entry REAL NOT NULL, qualified_ts INTEGER, paid_ts INTEGER, revoked INTEGER NOT NULL DEFAULT 0);
        CREATE INDEX IF NOT EXISTS referrals_recruiter ON referrals (recruiter_id);
        CREATE TABLE IF NOT EXISTS referral_payouts (
            recruiter_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, kind TEXT NOT NULL, recruits INTEGER NOT NULL, paid_ts INTEGER NOT NULL, paid INTEGER NOT NULL,
            PRIMARY KEY (recruiter_id, kind, recruits)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS referral_release (ts INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS referral_steam (steam_id64 TEXT PRIMARY KEY, ts INTEGER NOT NULL) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS referral_takebacks (id INTEGER PRIMARY KEY, account_id INTEGER NOT NULL, ts INTEGER NOT NULL, record TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS referral_takebacks_account ON referral_takebacks (account_id);
        """;

    // the daily links (#1563, DailyLinks.cs, docs/server.md#daily-links): a claim of an account for a link (`link`, the setting's key in lower case) on a UTC date (`day`, yyyy-MM-dd) at `ts`. The unique key decides a claim made twice, also at once. Rows older
    // than 30 days are deleted at every start. Not in PlayerTables, and NO foreign key, like `handle_history`: a server of an older version, after a rollback, does not know the table, and its `Adopt` would fail at commit on a child row it never moved.
    // DeleteAccount drops the rows, Restorer.Adopt moves them.
    const string DailyLinkTables = """
        CREATE TABLE IF NOT EXISTS daily_link_claims (
            account_id INTEGER NOT NULL, link TEXT NOT NULL, day TEXT NOT NULL, ts INTEGER NOT NULL,
            PRIMARY KEY (account_id, link, day)) WITHOUT ROWID;
        """;

    // the bug bounty's ledger (#1560, BugBounty.cs, docs/server.md#bug-bounty): one row per issue paid. `issue` (the key) and `thread` (the Discord forum post; null for a payment by command without one) are each unique, so an issue and a thread are paid once whatever
    // the order or the number of the requests; `item_ids` is a JSON array of the items given. It names an account: it goes with it (`DeleteAccount`) and moves with it (`Restorer.Adopt`). It has NO foreign key, like `local_shots` and `handle_history`: a server of an older version, after a rollback, does not know the table, and its `Adopt` (a restore that gives the account another user id) would fail at commit on a row it never moved. Not in PlayerTables: `admin bounty list` reads every account's rows.
    // `bug_bounty_paid`: a keyed hash (HMAC with a key derived from the secret key file, never the number or id) of every issue and thread paid, no account: it outlives the account, like `discord_rewards`, so deleting the account and linking the same Discord to a new one never pays the same issue or thread again.
    // A database restored without its key file (`<db>.jwtkey`) hashes differently: issues and posts paid to an account deleted since no longer count as paid and could be paid again.
    const string BugBountyTable = """
        CREATE TABLE IF NOT EXISTS bug_bounty (
            issue INTEGER PRIMARY KEY, thread TEXT UNIQUE, account_id INTEGER NOT NULL,
            level TEXT NOT NULL, gm INTEGER NOT NULL, em INTEGER NOT NULL, item_ids TEXT NOT NULL, ts INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS bug_bounty_account ON bug_bounty (account_id);
        CREATE TABLE IF NOT EXISTS bug_bounty_paid (hash TEXT PRIMARY KEY) WITHOUT ROWID;
        """;

    // the game's crash and error reports (CrashReports): one row per event id and account, kept 30 days; not in PlayerTables, because the purge
    // runs over every account at once. `frames` is a JSON array of frame texts (CrashReports.Frame), the crashing one first.
    const string CrashReports = $"""
        CREATE TABLE IF NOT EXISTS crash_reports (
            n INTEGER PRIMARY KEY, {A}, event_id TEXT NOT NULL, ts INTEGER NOT NULL, kind TEXT NOT NULL, module TEXT, frames TEXT NOT NULL, message TEXT NOT NULL, release TEXT,
            UNIQUE (account_id, event_id));
        CREATE INDEX IF NOT EXISTS crash_reports_ts ON crash_reports (ts);
        """;

    // when the taxidermy went live and when the window of the harvests made before it ends (TaxidermyGrace); one row, shared by all players, so not in PlayerTables.
    // A new database has no older harvest: start 0.
    // Why a window: a harvest made before the taxidermy had a price was already in the lodge editor, so its 72 hours run from the first start with the feature, not from the harvest.
    const string TaxidermyGraceTable = "CREATE TABLE IF NOT EXISTS taxidermy_grace (start INTEGER NOT NULL, grace_end INTEGER NOT NULL);";

    // the leaderboard seasons (docs/server.md#leaderboards-and-seasons), shared by all players: `start` and `end` are Unix seconds, both inclusive; the current season has no end.
    // Season 0 (all time) is never stored. Season 1 is everything up to the community server's first day (the restored harvests), 2 starts that day.
    const string SeasonsTable = "CREATE TABLE IF NOT EXISTS seasons (no INTEGER PRIMARY KEY, start INTEGER NOT NULL, end INTEGER);";

    /// <summary>When Season 2 starts: 2026-11-12 00:00:00 UTC, the day after the official servers' last.</summary>
    public static readonly long SecondSeasonStart = new DateTimeOffset(2026, 11, 12, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    static readonly string SeasonsSeed = SeasonsTable + $"INSERT OR IGNORE INTO seasons VALUES (1, 0, {SecondSeasonStart - 1}), (2, {SecondSeasonStart}, NULL);";

    // the news posts the feed shows (docs/server.md#news), shared by all players: times are Unix seconds, `picture` the extension of the stored file (data_dir/news/<id>.<ext>), `slot:<name>` for an asset slot of the website and the launcher (docs/images.md), NULL for none, `updated` the version of its link.
    // An id is never reused (it names the picture file and the link). `news_texts` has a row per language, English always.
    const string NewsTables = """
        CREATE TABLE IF NOT EXISTS news (
            id INTEGER PRIMARY KEY AUTOINCREMENT, published INTEGER NOT NULL, until INTEGER, link TEXT, picture TEXT,
            pinned INTEGER NOT NULL DEFAULT 0, hidden INTEGER NOT NULL DEFAULT 0, updated INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS news_texts (
            news_id INTEGER NOT NULL REFERENCES news (id) ON DELETE CASCADE, lang TEXT NOT NULL, title TEXT NOT NULL, body TEXT NOT NULL, link_text TEXT,
            PRIMARY KEY (news_id, lang)) WITHOUT ROWID;
        """;

    // the news tables, and the posts the feed had compiled in while the table has no row. Run at every start and guarded by its own checks only, so it is right whatever other schema steps ran before it, or came later
    static void CreateNews(Db con)
    {
        con.Script(NewsTables);
        if ((long)con.Scalar("SELECT COUNT(*) FROM news")! == 0) NewsSeed.Insert(con);
    }

    // a player's count toward each community mission of an event, and whether the reward was paid; shared by all players, so not in PlayerTables
    const string CommunityProgress = $"""
        CREATE TABLE IF NOT EXISTS community_progress (
            event TEXT NOT NULL, mission_id INTEGER NOT NULL, {A}, count INTEGER NOT NULL, paid INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (event, mission_id, account_id)) WITHOUT ROWID;
        """;

    // what `admin event-prizes --apply` gave an account for the campaign of an event (the highest tier's `level` and `em`, at `ts`; rows from before #2026 hold the summed `em`): one row each, so a second run gives nothing; shared, not in PlayerTables
    const string EventPrizes = $"""
        CREATE TABLE IF NOT EXISTS event_prizes (
            event TEXT NOT NULL, {A}, level INTEGER NOT NULL, em INTEGER NOT NULL, ts INTEGER NOT NULL,
            PRIMARY KEY (event, account_id)) WITHOUT ROWID;
        """;

    /// <summary>An older server (after a rollback) moves an account's hunts to its new id in a restore but knows nothing of the present tables: their rows stay under the old id, which no account has any more or a new one has taken.
    /// The hunt (`present_hunts.hunt`, `present_pickups.hunt`) is the global expedition id, so its owner now says where the rows belong: they move there, and the gifts (`present_prizes`, no hunt) of an old id that has no hunt of its own left
    /// go with them. What has no owner is dropped by the caller.</summary>
    static void MovePresentsOfMovedAccounts(Db con)
    {
        // ponytail: statements over two accounts' rows (`Unchecked`: Db refuses a per-player table without `$a`); the ids are numbers read from the database
        var moves = con.UncheckedRows("SELECT DISTINCT h.account_id, e.account_id FROM present_hunts h JOIN expeditions e ON e.id = h.hunt WHERE e.account_id <> h.account_id")
            .Select(r => (From: (long)r[0], To: (long)r[1])).ToList();
        foreach (var (from, to) in moves)
        {
            foreach (var table in new[] { "present_hunts", "present_pickups" })
                con.Unchecked($"UPDATE OR IGNORE {table} SET account_id = {to} WHERE account_id = {from} AND hunt IN (SELECT id FROM expeditions WHERE account_id = {to})");
            if (con.UncheckedRows($"SELECT 1 FROM present_hunts WHERE account_id = {from}").Count == 0)
                con.Unchecked($"UPDATE OR IGNORE present_prizes SET account_id = {to} WHERE account_id = {from}");
        }
    }

    /// <summary>Rows of `trophy_posts` of an account that is gone (all, or just `id`, which the caller deletes next): a post that is still on Discord becomes `deleting` (the feed's loop deletes the message and then the row), the others go.</summary>
    internal static void DropTrophyRowsOfGoneAccounts(Db con, long? id = null)
    {
        var gone = id is { } a ? $"account_id = {a}" : "account_id NOT IN (SELECT id FROM accounts)";
        con.Exec($"UPDATE trophy_posts SET state = 'deleting', due_ts = 0, tries = 0 WHERE state IN ('posted', 'deleting') AND message_id IS NOT NULL AND {gone}");
        con.Exec($"DELETE FROM trophy_posts WHERE state <> 'deleting' AND {gone}");
    }

    // #2053, the trophy feed (docs/server.md#trophy-feed): one row per animal (`individual`: minus the id of the kill the shot shows, #2167; the column keeps its name and the key for a rollback) whose trophy shot waits to be posted to Discord, was posted, or was skipped. `photo_id` is the newest shot of the animal, `due_ts` when it is
    // posted (each new shot pushes it back), `state` waiting, posted, skipped or failed, `tries` the failed attempts, `message_id` Discord's id of the post (kept to delete it with the picture), `webhook_id` and `channel_id` the webhook that posted it and its channel (a delete goes only through the same webhook), `posted_ts` when. Shared, not in PlayerTables; every
    // start and guarded by IF NOT EXISTS (`Version` unchanged). NO foreign key, like `present_hunts`: a restore that gives an account another user id would fail at commit on rows that stay with the old id; `DeleteAccount` drops the account's, `Restorer.Adopt` moves them.
    const string TrophyPosts = """
        CREATE TABLE IF NOT EXISTS trophy_posts (
            account_id INTEGER NOT NULL, individual INTEGER NOT NULL, photo_id INTEGER NOT NULL, due_ts INTEGER NOT NULL, state TEXT NOT NULL, tries INTEGER NOT NULL DEFAULT 0,
            message_id TEXT, posted_ts INTEGER, webhook_id TEXT, channel_id TEXT, PRIMARY KEY (account_id, individual)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS trophy_posts_due ON trophy_posts (state, due_ts);
        CREATE INDEX IF NOT EXISTS trophy_posts_photo ON trophy_posts (account_id, photo_id);
        """;

    // #1977, the Christmas presents (docs/server.md, "Presents"): `present_hunts` the hunts whose connect placed an event's presents (a pickup pays only in one, by the `event` it recorded), `present_pickups` one row per pickup the server judged
    // (`collectable` the game's id, type and place of the pickup, so a resend in another hunt is the same row; `event_id` its first event row, which the missions and the community total read), `present_prizes` the gift of each tier item an account
    // was given (a second pass gives nothing; `gm` the gm$ of an item it paid back instead, which a restore that keeps the wallet keeps). `event` is the event's name and the year of its start (`christmas@2026`). Shared, not in PlayerTables; every start and guarded
    // by IF NOT EXISTS (`Version` unchanged). NO foreign key, like `bug_bounty`: an older server after a rollback does not know the tables, and its restore that gives an account another user id would fail at commit on rows that stay with the old
    // id; a start moves the rows an older server's restore left under the old id to the account that owns their hunt now (`MovePresentsOfMovedAccounts`) and drops those with no owner, `DeleteAccount` drops the account's, `Restorer.Adopt` moves them.
    const string PresentTables = """
        CREATE TABLE IF NOT EXISTS present_hunts (
            account_id INTEGER NOT NULL, hunt INTEGER NOT NULL, event TEXT NOT NULL, PRIMARY KEY (account_id, hunt)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS present_pickups (
            account_id INTEGER NOT NULL, hunt INTEGER NOT NULL, collectable TEXT NOT NULL, event TEXT NOT NULL, type INTEGER NOT NULL, event_id INTEGER NOT NULL,
            PRIMARY KEY (account_id, event, collectable)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS present_pickups_event ON present_pickups (event, account_id);
        CREATE TABLE IF NOT EXISTS present_prizes (
            event TEXT NOT NULL, account_id INTEGER NOT NULL, level INTEGER NOT NULL, item INTEGER NOT NULL, gm INTEGER NOT NULL, ts INTEGER NOT NULL,
            PRIMARY KEY (event, account_id, level, item)) WITHOUT ROWID;
        """;

    // #1976: the kills (kill 0: the whole account) the operator took off a competition's board (`admin competition-void`), and what `admin competition-prizes --apply` paid: one row for each hunter paid (`Competition.SharedPlaceStep`
    // for the further ones of a shared place), and any row marks the whole competition as paid, so a second run gives nothing; no foreign key: the record stays when the winner's account is deleted. Shared, not in PlayerTables
    const string CompetitionTables = $"""
        CREATE TABLE IF NOT EXISTS competition_voids (
            competition INTEGER NOT NULL, {A}, kill INTEGER NOT NULL, reason TEXT NOT NULL, ts INTEGER NOT NULL,
            PRIMARY KEY (account_id, competition, kill)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS competition_prizes (
            competition INTEGER NOT NULL, place INTEGER NOT NULL, account_id INTEGER NOT NULL, kill INTEGER NOT NULL, value REAL NOT NULL, em INTEGER NOT NULL, gm INTEGER NOT NULL, ts INTEGER NOT NULL,
            PRIMARY KEY (competition, place)) WITHOUT ROWID;
        """;

    // the harvest checks' flags (#1975, HarvestChecks.cs): one row per flagged harvest (kill_id) or pickup (kill_id NULL), by its event row; `checks` the reasons, `state` flagged, refused, cleared or voided, or carcass (no check's finding, #2175)
    // (`decided` when the operator set the last two); shared, not in PlayerTables
    // Its foreign key binds older servers too: one that does not know the table cannot give an account another user id while it has a row here.
    const string HarvestFlagTables = $"""
        CREATE TABLE IF NOT EXISTS harvest_flags (
            {A}, event_id INTEGER NOT NULL, kill_id INTEGER, checks TEXT NOT NULL, state TEXT NOT NULL, ts INTEGER NOT NULL, decided INTEGER,
            PRIMARY KEY (account_id, event_id)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS harvest_flags_kill ON harvest_flags (account_id, kill_id);
        """;

    // the event missions an account was given the items and trophy of (#1356), at `ts`: one row each, so a second completion or the catch-up gives nothing; shared, not in PlayerTables
    const string MissionRewards = $"""
        CREATE TABLE IF NOT EXISTS mission_rewards (
            {A}, mission_id INTEGER NOT NULL, ts INTEGER NOT NULL,
            PRIMARY KEY (account_id, mission_id)) WITHOUT ROWID;
        """;

    // #1876: `photo_versions` is one counter per account, bumped after every write, delete and account delete in the picture store, by whichever process makes it (<see cref="KnownNamesPhotoStore"/>): a server whose name list of the
    // account was made at an older number lists again. Shared, not in PlayerTables; no foreign key and never deleted (the number only grows), every start and guarded by IF NOT EXISTS (`Version` unchanged: an older server ignores it).
    const string PictureVersionsTable = "CREATE TABLE IF NOT EXISTS photo_versions (account_id INTEGER PRIMARY KEY, v INTEGER NOT NULL) WITHOUT ROWID";

    // #2138, the launchers' reports of whether the game of a launch has the client-side species (State.SetSpeciesContent): one row per launch that reported, kept while the launch has a token (PurgeExpired), so a restart of the server
    // keeps what a running game is told. Shared, not in PlayerTables; every start and guarded by IF NOT EXISTS (`Version` unchanged). NO foreign key, like `present_hunts`; `DeleteAccount` drops the account's, `Restorer.Adopt` moves them.
    const string SpeciesReports = "CREATE TABLE IF NOT EXISTS species_reports (account_id INTEGER NOT NULL, launch TEXT NOT NULL, ok INTEGER NOT NULL, PRIMARY KEY (account_id, launch)) WITHOUT ROWID";

    // #2375, the mark of each account's last heartbeat with events (State.MarkEvents): how many it had and their SHA-256, nothing of their content. Shared, not in PlayerTables; every start and
    // guarded by IF NOT EXISTS (`Version` unchanged). NO foreign key, like `present_hunts`; `DeleteAccount` drops the account's (a start drops those an older server's delete left), `Restorer.Adopt` moves it.
    const string HeartbeatMarks = "CREATE TABLE IF NOT EXISTS heartbeat_marks (account_id INTEGER PRIMARY KEY, n INTEGER NOT NULL, digest BLOB NOT NULL) WITHOUT ROWID";

    // #2284, what a launch's report says of its game for the add-ons (State.LaunchContent): the version of the permanent content package it mounted (0: none) and the add-ons it was started with, comma-separated. Beside `species_reports`
    // and written with its row, as a table of its own: an older server writes that one without naming its columns. Kept and moved as that table is.
    const string AddonReports = "CREATE TABLE IF NOT EXISTS addon_reports (account_id INTEGER NOT NULL, launch TEXT NOT NULL, content_version INTEGER NOT NULL, addons TEXT NOT NULL, PRIMARY KEY (account_id, launch)) WITHOUT ROWID";

    // #2780, what a launch's report says of an optional part of the start (State.StartPart): one row per start that said it, with the last value, for `StartPartDays` days from the first (PurgeExpired), so longer than the launch's tokens.
    // Shared, not in PlayerTables; every start and guarded by IF NOT EXISTS (`Version` unchanged: an older server ignores it). NO foreign key, like `present_hunts`; `DeleteAccount` drops the account's (a start drops those an older
    // server's delete left), `Restorer.Adopt` moves them.
    public const int StartPartDays = 30;
    const string StartParts = "CREATE TABLE IF NOT EXISTS start_parts (account_id INTEGER NOT NULL, launch TEXT NOT NULL, part TEXT NOT NULL, ts INTEGER NOT NULL, PRIMARY KEY (account_id, launch)) WITHOUT ROWID";

    // #1729: `bundle_shares` is one row: `since`, when this server first started with the rule that a bundle's copies are tied to their share of the price in `purchases` (State.Charge). `admin backfill-bundle-shares` reads only the
    // payments before it, a later one wrote its own rows. Shared, not in PlayerTables.
    // `bundle_share_payments` is one row per payment (`wallet_log.n`) the back-fill tied, so a sale of one of its copies never reopens it. No foreign key (like `bug_bounty`): an older server after a rollback cannot know to move the rows when its restore gives an account another id, and a deferred key would fail its commit; this server deletes the rows with the account and drops the ones of an id no account has at start.
    const string BundleSharesTable = $"""
        CREATE TABLE IF NOT EXISTS bundle_shares (since INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS bundle_share_payments (
            account_id INTEGER NOT NULL, payment INTEGER NOT NULL, ts INTEGER NOT NULL,
            PRIMARY KEY (account_id, payment)) WITHOUT ROWID;
        """;

    // #1473: `restore_keep` is one row: `lodge_last`, the highest lodge id the server ever granted or retired (the lodge of an item a restore refunded: State.NextLodgeId goes above it, so an id whose lodge is gone is never given again), and `since`, when this
    // server first started with the rule that a restore keeps what was bought here (a restore after it lost nothing: State.RepairRestores looks only at the ones before). Shared, not in PlayerTables. `restore_repairs` is one row per payment
    // (`wallet_log.n`) the repair of past restores (State.RepairRestores) handled, with the copies it gave back and the price it refunded, so a second run lists nothing; shared like `mission_rewards`
    // The "lost nothing" above fails for a restore made by an older server after `since` (beside a new image, or after a rollback): it lost items and is never repaired. So run the repair's dry run only after
    // `serve` of the new version has started, never from a new image beside an old server that still serves.
    const string RestoreKeeps = $"""
        CREATE TABLE IF NOT EXISTS restore_keep (lodge_last INTEGER NOT NULL, since INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS restore_repairs (
            {A}, payment INTEGER NOT NULL, ts INTEGER NOT NULL, given INTEGER NOT NULL,
            PRIMARY KEY (account_id, payment)) WITHOUT ROWID;
        """;

    /// <summary>The first user id the server gives to an account of its own. A user id that comes from a backup is
    /// never this high, so the two never collide; the last one is int.MaxValue (the game's ids are 32-bit).</summary>
    // The highest server id ever handed out: an id in an old alert or log never names another player.
    static readonly string IdCounter = $"CREATE TABLE IF NOT EXISTS id_counter (last INTEGER NOT NULL); INSERT INTO id_counter SELECT COALESCE((SELECT MAX(id) FROM accounts WHERE id >= {FirstServerId}), {FirstServerId - 1}) WHERE NOT EXISTS (SELECT 1 FROM id_counter);";

    public const long FirstServerId = 2_000_000_000;

    // Ids that come from outside (a restored zip's guid and kill_id) are keyed with the account; the ids the server
    // allocates for the client (expedition, photo) stay rowids and are looked up with the account as well.
    static readonly string Schema = $"""
        CREATE TABLE accounts (
            id INTEGER PRIMARY KEY,                          -- the game's user id
            steam_id64 TEXT UNIQUE,
            handle TEXT NOT NULL UNIQUE COLLATE NOCASE,
            created_ts INTEGER NOT NULL,
            claimed_ts INTEGER,
            banned INTEGER NOT NULL DEFAULT 0,                -- 1: banned (banned_steam), 2: locked (Locks.cs), 3: being deleted (AccountDeletes.cs); each keeps the account out of every read of the others
            seasonal_events INTEGER NOT NULL DEFAULT 1,       -- 0: the player opted out of seasonal events
            discord_invited INTEGER NOT NULL DEFAULT 0,       -- 1: the website or the launcher showed the player the Discord invite once
            restore_offered INTEGER NOT NULL DEFAULT 0,       -- 1: the website or the launcher offered the player the restore page once
            start_kit INTEGER NOT NULL DEFAULT 0,             -- the version of the start kit the account has (facts `start.version`; 0: from before the kit): an older one gets the items added since, once
            account TEXT NOT NULL);                          -- the connect reply's `account` object
        CREATE TABLE tokens (
            hash TEXT PRIMARY KEY,                           -- SHA-256 of the token, hex
            account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
            created_ts INTEGER NOT NULL,
            expires_ts INTEGER);
        CREATE INDEX tokens_account ON tokens (account_id);
        {Friends}
        {WebSessions}
        {Uploads}
        {UploadResults}
        {CrashReports}
        {WalletLog}
        {EventsLog}
        {Missions}
        {Challenges}
        {DailyMissions}
        {ClaimTables}
        {SteamTables}
        {AdminMessagesTable}
        {HostBans}
        {CommunityProgress}
        {Loadouts}
        {OwnLimitRemovals}
        {HandleHistoryTable}

        CREATE TABLE items (
            {A}, guid INTEGER NOT NULL, item_id INTEGER NOT NULL, slot INTEGER NOT NULL, metadata TEXT NOT NULL, units INTEGER,
            PRIMARY KEY (account_id, guid)) WITHOUT ROWID;
        CREATE TABLE wallet (
            {A}, currency TEXT NOT NULL, amount REAL NOT NULL,
            PRIMARY KEY (account_id, currency)) WITHOUT ROWID;
        CREATE TABLE skills (
            {A}, kind TEXT NOT NULL, key INTEGER NOT NULL, xp REAL NOT NULL,
            PRIMARY KEY (account_id, kind, key)) WITHOUT ROWID;
        CREATE TABLE kills (
            {A}, kill_id INTEGER NOT NULL, individual INTEGER, species INTEGER, harvest TEXT NOT NULL,
            PRIMARY KEY (account_id, kill_id));
        CREATE INDEX kills_individual ON kills (account_id, individual);
        CREATE TABLE harvests (
            {A}, kill_id INTEGER NOT NULL, body TEXT NOT NULL, hidden INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (account_id, kill_id));
        CREATE TABLE expeditions (
            id INTEGER PRIMARY KEY, {A}, reserve INTEGER, location_id INTEGER, start_ts REAL NOT NULL, end_ts REAL,
            first_event INTEGER, distance INTEGER, last_seen REAL,
            stats TEXT,   -- a hunt's statistics (State.HuntStatsOf): stored at its close; an open hunt's counts so far carry "open": true and are stored again by the heartbeats that bring events of it
            start_time INTEGER,   -- the time of day the launch picked, in minutes after midnight (NULL: the recorded one)
            tent INTEGER,         -- the guid of the placed tent the hunt starts at (NULL: it starts at location_id)
            last_x REAL, last_z REAL,   -- the horizontal position (metres) of the hunt's latest heartbeat (NULL: none yet)
            walked REAL,          -- the metres between consecutive heartbeats so far, a jump no one walks or drives left out (NULL: no position came); the hunt's distance when the game's disconnect brings none
            event TEXT,           -- the seasonal event of the hunt, decided by its first connect ('': none; NULL: not decided yet): the fallback of its kills whose coat proves nothing (State.HuntEvent, State.KindOf)
            event_until INTEGER); -- the last event row that event judges: a tutorial started after it (NULL: every row of the hunt). Schema 41 adds event_undecided and event_backfilled (BackfillHuntEvents); #1964 adds event_source and event_at (where and when the decision was made)
        CREATE INDEX expeditions_account ON expeditions (account_id, end_ts);
        CREATE TABLE events (
            id INTEGER PRIMARY KEY, {A}, event INTEGER, body TEXT NOT NULL, ts REAL,  -- ts: when the server received it (NULL before schema 14)
            individual GENERATED ALWAYS AS (json_extract(body, '$.individual')) VIRTUAL,
            picked INTEGER,   -- schema 53 (#1124): 1 for a harvest another member picked up that State.CreditHarvest stored for the member who shot the animal
            hand INTEGER);    -- #2000: an event the missions judge (a harvest, spot, clue, place entered or present picked up) stored by a server that has #2000: 1 made in a multiplayer session (and every pick), 0 not; NULL stored before (State.HandOf). picked and hand last, as the steps that add them to an older database put them
        CREATE INDEX events_account ON events (account_id, id);
        CREATE INDEX events_individual ON events (account_id, event, individual, id);
        CREATE TABLE pending (id INTEGER PRIMARY KEY, {A}, body TEXT NOT NULL);
        CREATE INDEX pending_account ON pending (account_id, id);
        CREATE TABLE photos (
            id INTEGER PRIMARY KEY, {A}, hash INTEGER, photo_type INTEGER, shot_id INTEGER, individual INTEGER, file TEXT,
            spawn INTEGER,   -- the event 7 of the animal when the photo was asked for: the kill of that animal is the one the photo shows
            saved TEXT);     -- a picture a restore unpacked: JSON with the label and animal of its saved gallery entry; NULL for a photo taken here
        CREATE INDEX photos_account ON photos (account_id);
        CREATE TABLE messages (   -- account_id is the recipient
            id INTEGER PRIMARY KEY, {A}, sender INTEGER NOT NULL, content TEXT NOT NULL, ts INTEGER NOT NULL,
            read INTEGER NOT NULL DEFAULT 0);
        CREATE INDEX messages_unread ON messages (account_id, read);
        CREATE INDEX messages_sender ON messages (account_id, sender, id);

        -- what a restored backup zip carries beyond the tables above (PlayerModel); JSON in text columns (ADR 0001)
        CREATE TABLE profile (account_id INTEGER PRIMARY KEY REFERENCES accounts (id) ON DELETE CASCADE, body TEXT NOT NULL);
        CREATE TABLE statistics (
            account_id INTEGER PRIMARY KEY REFERENCES accounts (id) ON DELETE CASCADE,
            user_stats TEXT NOT NULL, distance REAL NOT NULL, duration REAL NOT NULL, bust_through_score INTEGER, lane_bandit_score INTEGER);
        CREATE TABLE achievements (
            {A}, id INTEGER NOT NULL, category_id INTEGER NOT NULL, group_id INTEGER NOT NULL, value TEXT NOT NULL, triggers TEXT NOT NULL,
            PRIMARY KEY (account_id, id));
        CREATE TABLE trophies (n INTEGER PRIMARY KEY, {A}, source TEXT NOT NULL, id TEXT NOT NULL, node TEXT NOT NULL);
        CREATE INDEX trophies_account ON trophies (account_id, source, id);
        CREATE TABLE lodges (n INTEGER PRIMARY KEY, {A}, source TEXT NOT NULL, id TEXT NOT NULL, node TEXT NOT NULL);
        CREATE INDEX lodges_account ON lodges (account_id, source, id);
        CREATE TABLE extras (
            {A}, path TEXT NOT NULL, body TEXT NOT NULL,
            PRIMARY KEY (account_id, path));
        CREATE TABLE restore_audit (
            id INTEGER PRIMARY KEY, {A}, ts INTEGER NOT NULL, zip_sha256 TEXT NOT NULL, mode TEXT NOT NULL, report TEXT NOT NULL);
        CREATE INDEX restore_audit_account ON restore_audit (account_id, ts);
        """;

    string connectionString;

    readonly string path;

    /// <summary><paramref name="campaign"/>: the counter of the campaign's harvests every connection carries (<see cref="EventCountsTable"/> needs the ammunition rule of the <see cref="State"/>); a store opened without one (an admin tool) leaves `event_counts` as it is.</summary>
    public Store(string path, ICampaignCount? campaign = null, bool upkeep = true, bool migrate = true, StartLog? start = null)
    {
        this.path = path;
        Campaign = campaign;
        connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = true }.ToString();
        if (migrate) Migrate(start: start);
        else
        {
            RequireCurrent();
            using var con = Open();
            Filtering = Decisions.Marked(con);
        }
        if (upkeep)
        {
            Upkeep();
            start?.Step("database: data passes");
        }
    }

    /// <summary>A pooled connection for one account (null: only the shared tables, accounts and tokens).</summary>
    public Db Open(long? account = null) => new(connectionString, account) { Campaign = Campaign, Filtering = Filtering };

    /// <summary>Others see the boards without what the anti-cheat service's decisions leave out (Withheld.cs): the mode is `enforce`. Read from `boards_mark` as the store opens; the server sets it (<see cref="Filter"/>).</summary>
    public bool Filtering { get; private set; }

    /// <summary>The server's start: whether decisions are applied, kept in the database. A change refills the aggregate tables from every account's data, and the shown hunterscores and posted trophies of the
    /// accounts with something left out are brought up to date, in one transaction. A server that never applied them writes nothing.</summary>
    public void Filter(bool on)
    {
        if (!on && !Filtering) return;
        using var con = Open();
        if (on != Filtering) ReadAhead.Database(path);  // the change refills the aggregates, under the write lock
        con.Begin();
        con.Script(on ? "CREATE TABLE IF NOT EXISTS boards_mark (enforce INTEGER PRIMARY KEY); INSERT OR IGNORE INTO boards_mark VALUES (1)" : "DELETE FROM boards_mark");
        Filtering = con.Filtering = on;
        Aggregates.Migrate(con);
        con.Exec("UPDATE accounts SET shown_hunterscore = NULL WHERE shown_hunterscore IS NOT NULL");
        if (on)
            foreach (var id in Decisions.Withholding(con))
            {
                var mine = con.Sharing(id);
                Campaign?.StoreShownScore(mine);
                Decisions.Withdraw(mine);
            }
        con.Commit();
    }

    /// <summary>Where <see cref="JwtKey"/> is kept.</summary>
    internal string KeyFile => path + ".jwtkey";

    /// <summary>The key file of the values of the anti-cheat service's calls exists (reading <see cref="JwtKey"/> makes one when it does not).</summary>
    internal bool HasKey => jwtKey is not null || File.Exists(KeyFile);

    /// <summary>The hunterscore of the account row <paramref name="a"/> as <paramref name="viewer"/> sees it (null: another player): its own for the viewer's row, else the shown one.</summary>
    internal string ScoreSql(string a, long? viewer = null)
    {
        var real = $"COALESCE(json_extract({a}.account, '$.hunterscore'), 0)";
        if (!Filtering) return real;
        var shown = $"COALESCE({a}.shown_hunterscore, json_extract({a}.account, '$.hunterscore'), 0)";
        return viewer is { } v ? $"(CASE WHEN {a}.id = {v} THEN {real} ELSE {shown} END)" : shown;
    }

    /// <summary>Every connection opened after this one is read-only (SQLite's read-only mode), or writable again: a dry run on the live database that cannot write by mistake.</summary>
    public void ReadOnly(bool on = true) =>
        connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = true, Mode = on ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate }.ToString();

    internal ICampaignCount? Campaign { get; }

    /// <summary>The picture store's change counter of the account (0: nothing changed since the table was made).</summary>
    public long PictureVersion(long account)
    {
        using var con = Open();
        return con.Scalar("SELECT v FROM photo_versions WHERE account_id = ?", account) as long? ?? 0;
    }

    /// <summary>One more change in the account's pictures; the new number.</summary>
    public long BumpPictureVersion(long account)
    {
        using var con = Open();
        return (long)con.Scalar("INSERT INTO photo_versions (account_id, v) VALUES (?, 1) ON CONFLICT (account_id) DO UPDATE SET v = v + 1 RETURNING v", account)!;
    }

    /// <summary>When the taxidermy went live (Unix seconds; 0 for a database made with it) and when the window ends for the harvests made before then.</summary>
    public (long Start, long End) TaxidermyGrace()
    {
        using var con = Open();
        var row = con.Rows("SELECT start, grace_end FROM taxidermy_grace")[0];
        return ((long)row[0], (long)row[1]);
    }

    /// <summary>A leaderboard season: `Start` and `End` in Unix seconds, both inclusive; `End` is null for the current one.</summary>
    public sealed record Season(long No, long Start, long? End);

    /// <summary>The seasons, oldest first (season 0, all time, is not stored); the last is the current one.</summary>
    public List<Season> Seasons()
    {
        using var con = Open();
        return SeasonsOf(con);
    }

    /// <summary>The same on a connection the caller has open (the aggregates of a harvest read it in the harvest's transaction).</summary>
    internal static List<Season> SeasonsOf(Db con) =>
        [.. con.Rows("SELECT no, start, end FROM seasons ORDER BY no").Select(r => new Season((long)r[0], (long)r[1], r[2] as long?))];

    /// <summary>The number of the season the Unix time falls in: the stored one it lies in; a time before the first starts is in the first, a time after the current one's start in the current.</summary>
    public static long SeasonAt(IReadOnlyList<Season> seasons, long ts) =>
        seasons.LastOrDefault(s => ts >= s.Start)?.No ?? seasons[0].No;

    /// <summary>Close the current season at `now - 1` and open the next number at `now`; the new season, or null when `now` is not after the current one's start (an empty season). A harvest of the second
    /// the season starts in, stored just before it, was put in the ended season by its own transaction and belongs to the new one (its time is `now` or later): the rows of the accounts that have one are made again.</summary>
    public Season? StartSeason(long now)
    {
        var current = Seasons().Last();  // one server process (ADR 0001): nothing starts a season between this read and the write
        if (now <= current.Start) return null;
        using (var con = Open())
        {
            con.Begin();
            con.Exec("UPDATE seasons SET end = ? WHERE no = ?", now - 1, current.No);
            con.Exec("INSERT INTO seasons VALUES (?, ?, NULL)", current.No + 1, now);
            con.Commit();
        }
        var from = DateTimeOffset.FromUnixTimeSeconds(now).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");  // the harvest page's time: text, in time order
        foreach (var id in AccountIds())
        {
            using var con = Open(id);
            if (con.Scalar("SELECT 1 FROM harvests WHERE account_id = $a AND json_extract(body, '$.timestamp') >= ? LIMIT 1", from) is null) continue;
            con.Begin();
            Aggregates.Rebuild(con, id);
            con.Commit();
        }
        return new(current.No + 1, now, null);
    }

    /// <summary>The data passes of every start, each in its own short transaction so that none holds the write lock a player's request waits for (#1199): the schema in <see cref="Migrate"/> is one short
    /// transaction, these are not part of it. Only the server's start runs them (`serve`: `upkeep`); an admin command opens the store without them.
    /// The edges that name the old user id of a restored zip or claim are moved to the account that holds it (a claim or restore made before the edges were resolved left them so); driven by those ids,
    /// not by a scan of the friends table; idempotent.
    /// It runs before the ports open, as a request before it would miss a friend. Nearly every start has nothing to move, so one query says what there is (a transaction for every restored id was what
    /// it cost, #2102): the ids no account has that an edge still names.</summary>
    void Upkeep()
    {
        using var shared = Open();
        var moved = shared.UncheckedRows("SELECT uid FROM (SELECT user_id AS uid FROM restored_ids UNION SELECT archived_uid FROM claims WHERE state = 'restored')"
                                         + " WHERE NOT EXISTS (SELECT 1 FROM accounts WHERE id = uid) AND (EXISTS (SELECT 1 FROM friends WHERE account_id = uid) OR EXISTS (SELECT 1 FROM friends WHERE other_id = uid))");
        foreach (var uid in moved)
        {
            using var con = Open();
            con.Begin();
            ReconnectFriends(con, (long)uid[0]);
            con.Commit();
        }
    }

    /// <summary>A consistent copy of the whole database beside it (`VACUUM INTO`, file name `&lt;db&gt;.bak-&lt;UTC time&gt;`); returns its path.</summary>
    public string Backup()
    {
        var stamp = $"{path}.bak-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}";
        var target = stamp;
        for (var n = 1; File.Exists(target); n++)
            target = $"{stamp}-{n}";
        using var con = Open();
        con.Script($"VACUUM INTO '{target.Replace("'", "''")}'");
        return target;
    }

    /// <summary>A store on a database in memory, for <see cref="Columns"/> alone: nothing is opened yet.</summary>
    Store()
    {
        path = ":memory:";
        connectionString = "Data Source=:memory:";
    }

    /// <summary>Every table and column a start of this server leaves in a database, read off an empty one in memory that <see cref="Migrate"/> ran on, so a new step needs no list of its own.</summary>
    static readonly Lazy<(string Table, string Column)[]> Expected = new(() =>
    {
        (string, string)[] made = [];
        new Store().Migrate(con => made = Columns(con));
        return made;
    });

    static (string Table, string Column)[] Columns(Db con) =>
        [.. con.Rows("SELECT m.name, p.name FROM sqlite_master m JOIN pragma_table_info(m.name) p WHERE m.type = 'table'").Select(r => ((string)r[0], (string)r[1]))];

    /// <summary>Every table and column a start of this server leaves is there, else <see cref="InvalidOperationException"/>: the additive steps of <see cref="Migrate"/> raise no version, so the schema number alone lets a command in that would fail
    /// after it has already changed something, such as a picture in the store (#1910). Only reads.</summary>
    public void RequireComplete()
    {
        using var con = Open();
        var have = Columns(con).ToHashSet();
        foreach (var (table, column) in Expected.Value)
            if (!have.Contains((table, column)))
                throw new InvalidOperationException($"the database has no {table}.{column}, which this server adds: {HowToMigrate}");
    }

    /// <summary>Why `admin migrate` must leave the file alone, or null for a database with accounts in its schema. Only read, so an empty or foreign file stays as it is (the schema step would make a new database of an empty one).</summary>
    public static string? WhyNotMigrated(string path)
    {
        try
        {
            // a lock is waited for by Db's busy timeout, and once more by the provider's retries for DefaultTimeout seconds (30 without it)
            using var con = new Db(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 5 }.ToString(), null);
            return con.Scalar("SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'accounts'") is null ? "not a database of this server (empty, or no accounts in it)" : null;
        }
        catch (SqliteException e) when (e.SqliteErrorCode is 11 or 26) { return $"not a readable database: {e.Message}"; }  // SQLITE_CORRUPT, SQLITE_NOTADB
        catch (SqliteException e) { return $"the database cannot be opened or read (rights, a lock): {e.Message}"; }
    }

    // deploy/rollout.sh looks for this text in an older image's output (of `admin news list`, AdminMigrateTests): it never rolls back onto a migrated database
    static InvalidOperationException Newer(long version) => new($"the database is from a newer server (schema {version}, this one knows {Version})");

    // why not "start the server": the first pass after a start deletes the Cloudflare rules of the IP bans the database does not name, which on a restored copy are the newest ones
    const string HowToMigrate = "with the server stopped, run `admin migrate` (on a restored copy, do not start the server before its IP bans are checked: docs/deploy.md, \"Restore for real\")";

    /// <summary>`migrate` false (an admin command beside the live server, #1337, #2201): the database must exist and be this server's schema; nothing is created or migrated, and the schema step's write lock is not taken.</summary>
    void RequireCurrent()
    {
        if (!File.Exists(path)) throw new InvalidOperationException($"no database at {path}");
        using var con = Open();
        var version = (long)con.Scalar("PRAGMA user_version")!;
        if (version > Version) throw Newer(version);
        if (version < Version) throw new InvalidOperationException($"the database is at schema {version}, this server's is {Version}: {HowToMigrate}");
    }

    /// <param name="done">Sees the database on the connection the steps ran on, after them (<see cref="Expected"/>: a database in memory is gone with that connection).</param>
    void Migrate(Action<Db>? done = null, StartLog? start = null)
    {
        using var con = Open();
        con.Script("PRAGMA journal_mode = WAL");  // persistent: set once, with the schema
        con.Filtering = Decisions.Marked(con);
        // a schema step or a rebuild of an aggregate is due: before the write lock is taken (the checks in it are made again)
        if ((long)con.Scalar("PRAGMA user_version")! is > 0 and < Version || Aggregates.Due(con))
            ReadAhead.Database(path);
        con.Begin();
        start?.Step("database: opened, write lock taken");
        var version = (long)con.Scalar("PRAGMA user_version")!;
        if (version > Version)
            throw Newer(version);
        if (version == 0)
        {
            if ((long)con.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'items'")! > 0)
                throw new InvalidOperationException("the database predates accounts: delete it and start again");
            con.Script(Schema);
            con.Script(IdCounter);
            con.Script(TaxidermyGraceTable + "INSERT INTO taxidermy_grace VALUES (0, 0);");
            con.Script(SeasonsSeed);
        }
        else
        {
            if (version < 2) con.Script(WebSessions);
            if (version < 3) con.Script(Uploads);
            if (version < 4) con.Script(UploadResults);
            if (version < 5) con.Script("ALTER TABLE expeditions ADD COLUMN stats TEXT");
            if (version < 6) con.Script(Friends);
            if (version < 7) con.Script("UPDATE expeditions SET stats = NULL WHERE end_ts IS NOT NULL");  // closed hunts count their pickups: stored again at the start
            if (version < 8 && (long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('photos') WHERE name = 'spawn'")! == 0)
            {
                // the n-th photo of an account came with its n-th event 4 (no photo was deleted before this version)
                con.Script("ALTER TABLE photos ADD COLUMN spawn INTEGER");
                con.Script("UPDATE photos SET spawn = (SELECT MAX(s.id) FROM events s WHERE s.account_id = photos.account_id AND s.event = 7 AND s.individual = photos.individual"
                           + " AND s.id < (SELECT e.id FROM events e WHERE e.account_id = photos.account_id AND e.event = 4"
                           + " AND (SELECT COUNT(*) FROM events f WHERE f.account_id = e.account_id AND f.event = 4 AND f.id < e.id)"
                           + " = (SELECT COUNT(*) FROM photos q WHERE q.account_id = photos.account_id AND q.id < photos.id)))");
            }
            if (version < 9) con.Script("ALTER TABLE harvests ADD COLUMN hidden INTEGER NOT NULL DEFAULT 0");
            if (version < 10 && (long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('photos') WHERE name = 'saved'")! == 0)
                con.Script("ALTER TABLE photos ADD COLUMN saved TEXT");
            if (version < 11) con.Script(WalletLog);
            if (version < 12)
            {
                con.Script(Loadouts);
                con.Script(RestoredLoadouts.Replace("$a", "e.account_id"));
            }
            if (version < 13) con.Script(Missions);
            if (version < 14)
            {
                if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('events') WHERE name = 'ts'")! == 0)
                    con.Script("ALTER TABLE events ADD COLUMN ts REAL");
                con.Script(Challenges);
                con.Script(RestoredChallenges.Replace("$a", "e.account_id"));
            }
            if (version < 15) con.Script(DailyMissions);
            if (version < 16 && (long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = 'start_time'")! == 0)
                con.Script("ALTER TABLE expeditions ADD COLUMN start_time INTEGER");
            if (version < 17 && (long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('accounts') WHERE name = 'seasonal_events'")! == 0)
                con.Script("ALTER TABLE accounts ADD COLUMN seasonal_events INTEGER NOT NULL DEFAULT 1");
            if (version < 18) con.Script(ClaimTables);
            if (version < 19) con.Script(CommunityProgress);
            if (version < 20 && (long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('accounts') WHERE name = 'discord_invited'")! == 0)
                con.Script("ALTER TABLE accounts ADD COLUMN discord_invited INTEGER NOT NULL DEFAULT 0");
            if (version < 21 && (long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = 'tent'")! == 0)
                con.Script("ALTER TABLE expeditions ADD COLUMN tent INTEGER");
            if (version < 22 && (long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('accounts') WHERE name = 'start_kit'")! == 0)
                con.Script("ALTER TABLE accounts ADD COLUMN start_kit INTEGER NOT NULL DEFAULT 0");
            if (version < 23 && (long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('accounts') WHERE name = 'restore_offered'")! == 0)
                con.Script("ALTER TABLE accounts ADD COLUMN restore_offered INTEGER NOT NULL DEFAULT 0");
            if (version < 24)
            {
                // ids are never reused (approve and reject delete the row): an id in an old alert must not name another player's zip.
                // The counter starts at 100 at least, above the small ids that earlier alerts and logs already showed.
                con.Script($"""
                    CREATE TABLE uploads_new (
                        id INTEGER PRIMARY KEY AUTOINCREMENT, {A}, ts INTEGER NOT NULL, zip_sha256 TEXT NOT NULL, user_id INTEGER, note TEXT NOT NULL);
                    INSERT INTO uploads_new SELECT id, account_id, ts, zip_sha256, user_id, note FROM uploads;
                    DROP TABLE uploads;
                    ALTER TABLE uploads_new RENAME TO uploads;
                    CREATE INDEX uploads_account ON uploads (account_id, id);
                    DELETE FROM sqlite_sequence WHERE name = 'uploads';
                    INSERT INTO sqlite_sequence (name, seq) VALUES ('uploads', MAX(100, (SELECT COALESCE(MAX(id), 0) FROM uploads)));
                    """);
            }
            // The counter starts at the highest server id now in use: ids freed before this step (adopted or deleted) may be handed out once more.
            if (version < 25) con.Script(IdCounter);
            if (version < 26)
            {
                // claim ids are never reused (deleting the account deletes its claim): a c<id> in an old alert must not name another player's claim. Floor 100 as for uploads.
                con.Script("""
                    CREATE TABLE claims_new (
                        id INTEGER PRIMARY KEY AUTOINCREMENT, account_id INTEGER NOT NULL UNIQUE REFERENCES accounts (id) ON DELETE CASCADE, archived_uid INTEGER NOT NULL, handle TEXT NOT NULL,
                        hunterscore INTEGER NOT NULL, state TEXT NOT NULL, ts INTEGER NOT NULL, decided_ts INTEGER, note TEXT NOT NULL, keep_handle INTEGER NOT NULL);
                    INSERT INTO claims_new SELECT id, account_id, archived_uid, handle, hunterscore, state, ts, decided_ts, note, keep_handle FROM claims;
                    DROP TABLE claims;
                    ALTER TABLE claims_new RENAME TO claims;
                    CREATE INDEX claims_uid ON claims (archived_uid);
                    DELETE FROM sqlite_sequence WHERE name = 'claims';
                    INSERT INTO sqlite_sequence (name, seq) VALUES ('claims', MAX(100, (SELECT COALESCE(MAX(id), 0) FROM claims)));
                    """);
            }
            if (version < 27) con.Script(CrashReports);
            if (version < 28)  // the first start with the taxidermy: every harvest made until now has a window of 72 hours from now
                con.Script(TaxidermyGraceTable + $"INSERT INTO taxidermy_grace SELECT {Now()}, {Now() + State.TaxidermyHours * 3600L} WHERE NOT EXISTS (SELECT 1 FROM taxidermy_grace);");
            if (version < 29) con.Script(SeasonsSeed);
            if (version < 30)
            {
                con.Script(MissionRollbacks);
                if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('missions') WHERE name = 'since'")! == 0)
                    con.Script("""
                        ALTER TABLE missions ADD COLUMN since INTEGER;
                        ALTER TABLE missions ADD COLUMN seen INTEGER NOT NULL DEFAULT 0;
                        ALTER TABLE missions ADD COLUMN kept TEXT NOT NULL DEFAULT '[]';
                        ALTER TABLE missions ADD COLUMN earlier TEXT NOT NULL DEFAULT '[]';
                        -- the rows are older than the events they will be checked against: only the events from now on are theirs, and what an active mission has finished is earlier
                        UPDATE missions SET seen = COALESCE((SELECT MAX(id) FROM events WHERE events.account_id = missions.account_id), 0);
                        UPDATE missions SET earlier = objectives WHERE state = 2;
                        -- what a restore brought stays as it was: a mission completed before it, and the finished objectives of an active one
                        UPDATE missions SET kept = '*' WHERE state = 3 AND EXISTS (SELECT 1 FROM extras e, json_each(e.body, '$.completed') c
                            WHERE e.account_id = missions.account_id AND e.path = 'Mission_missions.json' AND json_valid(e.body) AND c.value = missions.mission_id);
                        UPDATE missions SET kept = COALESCE((SELECT json_extract(e.body, '$.states."' || missions.mission_id || '".objectives') FROM extras e
                            WHERE e.account_id = missions.account_id AND e.path = 'Mission_missions.json' AND json_valid(e.body)
                            AND EXISTS (SELECT 1 FROM json_each(e.body, '$.active') a WHERE a.value = missions.mission_id)), '[]') WHERE kept = '[]';
                        """);
            }
            // A hunt closed before schema 31 keeps the distance it had: no positions were stored for it, so nothing can be measured afterwards (no backfill is possible).
            if (version < 31 && (long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = 'walked'")! == 0)
                con.Script("ALTER TABLE expeditions ADD COLUMN last_x REAL; ALTER TABLE expeditions ADD COLUMN last_z REAL; ALTER TABLE expeditions ADD COLUMN walked REAL");
            if (version < 32) con.Script(SteamTables);
            // every start, guarded by its own checks and not by the version: a database made by another branch's schema number (merge or deploy in any order) gets the table and the columns too
            con.Script(EventsLog);
            if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('wallet_log') WHERE name = 'base'")! == 0)
                con.Script("ALTER TABLE wallet_log ADD COLUMN base REAL; ALTER TABLE wallet_log ADD COLUMN bonus_event INTEGER");
            // the rule of each finished objective, as it read when the objective was finished (a JSON object: objective id to fingerprint); the objectives finished before have none.
            // Guarded by the column alone, not by the version, so it is right whatever order the schema steps are merged and deployed in.
            if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('missions') WHERE name = 'rules'")! == 0)
                con.Script($"ALTER TABLE missions ADD COLUMN rules TEXT NOT NULL DEFAULT '{NoRules}'");
        }
        // every start, whatever the version: schema steps of the batch may be deployed in any order, so this one is not gated on a number (IF NOT EXISTS makes it idempotent)
        con.Script(AdminMessagesTable);
        con.Script(Maintenance.Table);  // docs/server.md#planned-downtime: no schema number
        CreateNews(con);  // schema 36, and not a `version <` step: see CreateNews
        // schema 37, guarded by the column and not by the version (every start): 1 when the player chose imperial units (yards, pounds) in the game's settings
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('accounts') WHERE name = 'use_imperial'")! == 0)
            con.Script("ALTER TABLE accounts ADD COLUMN use_imperial INTEGER NOT NULL DEFAULT 0");
        // additive column (#1336), guarded by the column and not by the version (every start); an older server ignores it, so `Version` stays: the time zone the player chose for the times the pages show ('' follows the browser's)
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('accounts') WHERE name = 'time_zone'")! == 0)
            con.Script("ALTER TABLE accounts ADD COLUMN time_zone TEXT NOT NULL DEFAULT ''");
        // additive column (#938), guarded by the column and not by the version (every start); an older server ignores it, so `Version` stays: the profile header picture the player chose ('' keeps the default one)
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('accounts') WHERE name = 'header_picture'")! == 0)
            con.Script("ALTER TABLE accounts ADD COLUMN header_picture TEXT NOT NULL DEFAULT ''");
        // additive column (#2127), guarded by the column and not by the version (every start); an older server ignores it, so `Version` stays: the game's language of the account's latest launch (NULL: none noted)
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('accounts') WHERE name = 'launch_language'")! == 0)
            con.Script("ALTER TABLE accounts ADD COLUMN launch_language TEXT");
        // additive column (#1497), guarded by the column and not by the version (every start); an older server ignores it, so `Version` stays: how the pages write a date (NULL is the default, year-month-day)
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('accounts') WHERE name = 'date_format'")! == 0)
            con.Script("ALTER TABLE accounts ADD COLUMN date_format TEXT");
        // additive column (#1497), guarded by the column and not by the version (every start); an older server ignores it, so `Version` stays: how the pages write a time (NULL is the default, 24-hour)
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('accounts') WHERE name = 'time_format'")! == 0)
            con.Script("ALTER TABLE accounts ADD COLUMN time_format TEXT");
        // additive column (#1961), guarded by the column and not by the version (every start); an older server ignores it, so `Version` stays: the player's harvest card as JSON (NULL is the default card)
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('accounts') WHERE name = 'harvest_card'")! == 0)
            con.Script("ALTER TABLE accounts ADD COLUMN harvest_card TEXT");
        // schema 38, every start and guarded by its own IF NOT EXISTS (not by the version): what the pass at start removed, and the mark that it has run
        con.Script(OwnLimitRemovals);
        con.Script(HandleHistoryTable);  // #1268, every start and guarded by its own IF NOT EXISTS (not by the version): an older server ignores the table, so `Version` stays
        // additive table (#637), guarded by its own IF NOT EXISTS and not by the version (every start); an older server ignores it, so `Version` stays
        con.Script(LocalShotsTable);
        // schema 39, guarded by the columns and not by the version (every start): the seasonal event a hunt's kills are judged by; the hunts before it are decided with none ('')
        // so their kills keep their judgement
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = 'event'")! == 0)
            con.Script("ALTER TABLE expeditions ADD COLUMN event TEXT; UPDATE expeditions SET event = ''");
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = 'event_until'")! == 0)
            con.Script("ALTER TABLE expeditions ADD COLUMN event_until INTEGER");
        // #1964, guarded by the columns and not by the version (every start): where a hunt's event decision came from (`connect`, `host`; the connect writes them) and when it was made (unix seconds);
        // NULL: every hunt decided before these columns, which State.HuntDecisionOf reads as `backfill` when the schema-41 step set the hunt's event, else unknown
        foreach (var column in (string[])["event_source TEXT", "event_at REAL"])
            if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = ?", column.Split(' ')[0])! == 0)
                con.Script($"ALTER TABLE expeditions ADD COLUMN {column}");
        con.Script(DiscordTables);  // schema 40, every start and guarded by its own IF NOT EXISTS (not by the version), like the steps above
        // schema 41 (#582), guarded by the table and not by the version (every start; it runs once): the kills are judged per animal from now on. The closed hunts recorded without an event ('', every hunt
        // from before schema 39 among them) get the event their own sightings prove (marked `event_backfilled`, so a hunt whose event its first connect recorded can be told apart), or are marked undecided
        // (BackfillHuntEvents); the stored statistics of the closed hunts with a kill are cleared, so the start-up loop (State, UpdateHunterscore) counts their ethical kills and the hunterscores again by the
        // rule; `schema_marks` keeps when the step ran and the last event row before it (the kills made before the rule, State.JudgeKills); then the table of the flagged kills. No score, no wallet row and
        // no other table is written
        if ((long)con.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'unethical_kills'")! == 0)
        {
            foreach (var column in (string[])["event_undecided TEXT", "event_backfilled INTEGER"])
                if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = ?", column.Split(' ')[0])! == 0)
                    con.Script($"ALTER TABLE expeditions ADD COLUMN {column}");
            BackfillHuntEvents(con, Facts.Default);
            con.Script("UPDATE expeditions SET stats = NULL WHERE end_ts IS NOT NULL AND stats IS NOT NULL"
                       + " AND id IN (SELECT json_extract(h.body, '$.expedition_id') FROM harvests h WHERE h.account_id = expeditions.account_id)");
            con.Script($"""
                CREATE TABLE IF NOT EXISTS schema_marks (version INTEGER PRIMARY KEY, ts INTEGER NOT NULL, last_event INTEGER NOT NULL);
                INSERT OR REPLACE INTO schema_marks VALUES (41, {Now()}, (SELECT COALESCE(MAX(id), 0) FROM events));
                """);
            con.Script(UnethicalKills);
        }
        // schema 43 (#969), guarded by the columns and not by the version (every start): how often a banned Steam id tried to sign in (BanAttempt)
        foreach (var column in (string[])["last_attempt INTEGER", "attempts INTEGER NOT NULL DEFAULT 0"])
            if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('banned_steam') WHERE name = ?", column.Split(' ')[0])! == 0)
                con.Script($"ALTER TABLE banned_steam ADD COLUMN {column}");
        con.Script(HostBans);  // schema 42 (#937), every start and guarded by its own IF NOT EXISTS (not by the version), like the steps above
        con.Script(IpTables);  // #1758, every start and guarded by its own IF NOT EXISTS (not by the version): an older server ignores the tables, so `Version` stays
        // additive columns (#1761), guarded by the column and not by the version (every start); an older server ignores them, so `Version` stays: what a cookie session knows about itself. `kind`: web (the website's sign-in), app (the launcher's
        // or another app's exchange) or link (the old start page), NULL for a session made before (answered as always); `label`: the browser (`Firefox 133 · Windows`) or the launcher's version; `browser`: the key a change of browser is
        // told by (family, OS, mobile); `lang`: the first language of the browser; `launcher`: 1 on an app session whose creation request carried the launcher's User-Agent; `created_ts`, `last_ts`: first and last use
        // and the launcher's device key the session is bound to (`key_jkt`, its thumbprint; `key_kind`: tpm or soft; `rekey_ts`: when a lost key was last replaced; all NULL: an unbound session)
        foreach (var column in new[] { "kind TEXT", "label TEXT", "browser TEXT", "lang TEXT", "launcher INTEGER NOT NULL DEFAULT 0", "created_ts INTEGER", "last_ts INTEGER", "key_jkt TEXT", "key_kind TEXT", "rekey_ts INTEGER" })
            if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('web_sessions') WHERE name = ?", column.Split(' ')[0])! == 0)
                con.Script($"ALTER TABLE web_sessions ADD COLUMN {column}");
        con.Script(ReadDaysTable);  // #1761, every start and guarded by its own IF NOT EXISTS (not by the version)
        con.Script(DevicesTable);  // #1761, the same
        con.Script(DeviceBans.Table);  // the PCs the operator banned (`admin ban-device`), the same
        // schema 44 (#1041), every start and guarded by the table and the columns (not by the version): a trophy shot of another member's kill is that kill's photo (`photos.kill_id`, in the shooter's
        // account), and `taker` is the account whose game took and uploads it (its gallery links it). The columns after them are what is recorded of an upload (PictureRecords.cs); an older server ignores them and no picture is filled in
        con.Script(HarvestLinks);
        foreach (var column in (string[])["taker INTEGER REFERENCES accounts (id) ON DELETE SET NULL", "kill_id INTEGER", "size INTEGER", "sha256 TEXT", "black INTEGER", "repeat_of INTEGER", "upload_failed INTEGER"])
            if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('photos') WHERE name = ?", column.Split(' ')[0])! == 0)
                con.Script($"ALTER TABLE photos ADD COLUMN {column}");
        con.Script("CREATE INDEX IF NOT EXISTS photos_taker ON photos (taker) WHERE taker IS NOT NULL");
        // additive column (#1962), guarded by the column and not by the version (every start); an older server ignores it, so `Version` stays: the account's card token, a random value (NULL: none yet) that is part of the name of every
        // drawn card copy of the share links and is replaced whenever the copies are dropped (State.DropCardCopies), so a copy of before is never served again and a draw that began before the drop can only store a name nothing asks for
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('accounts') WHERE name = 'card_token'")! == 0)
            con.Script("ALTER TABLE accounts ADD COLUMN card_token TEXT");
        // schema 53 (#1124), guarded by the column and not by the version (every start), like the steps above: `picked` is 1 on a harvest another member picked up that State.CreditHarvest stored for the member who shot the
        // animal; the missions' objectives never count it (before #2000: those that ask for a harvest), when it is made nor when they are checked again (NULL: every other event, and every harvest stored before this column; State.HandOf)
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('events') WHERE name = 'picked'")! == 0)
            con.Script("ALTER TABLE events ADD COLUMN picked INTEGER");
        // #2000, the same: `hand` (State.HandOf), written by this server on the events the missions judge; an older server neither writes nor reads it, so an event it stored (NULL) keeps the rule it was counted under, whenever it was stored
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('events') WHERE name = 'hand'")! == 0)
            con.Script("ALTER TABLE events ADD COLUMN hand INTEGER");
        // schema 51 (#1032), guarded by the column and not by the version (every start): the event the hunt's first connect sent as `ingame_event` ('' none; NULL: decided before this column, then it is `event`'s), so that
        // every later connect of the hunt sends the same; `event` stays the event whose content was sent
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = 'event_sent'")! == 0)
            con.Script("ALTER TABLE expeditions ADD COLUMN event_sent TEXT");
        // follow-up of #1355, guarded by the column and not by the version (every start): 1 on the hunt of a joiner who started at a tent of the game's host (`tent` is the hunt's own placed tent; the
        // joiner has none), so the hunt history names its start a tent as the host's does (NULL: every other hunt, and every hunt before this column)
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = 'host_tent'")! == 0)
            con.Script("ALTER TABLE expeditions ADD COLUMN host_tent INTEGER");
        // #2000, the same: `hand` of a hunt a launch opened, as `events.hand` (State.HandOf): 1 started in a multiplayer session, 0 not; NULL, a hunt the game opened itself, or one an older server stored (the rule before)
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = 'hand'")! == 0)
            con.Script("ALTER TABLE expeditions ADD COLUMN hand INTEGER");
        // additive column (#1447), guarded by the column and not by the version (every start); an older server ignores it, so `Version` stays: the launcher version (numeric core, `0.50.1`) of the User-Agent of the
        // `POST /auth/launch` that opened the hunt (NULL: a start the game made itself, a browser's or no User-Agent, and every hunt before this column)
        // A start that failed at load is a closed hunt without a heartbeat (`end_ts` set, `last_seen` NULL; an open one may only await its first). Per day and launcher version, to see a release that breaks starts:
        //   SELECT date(start_ts, 'unixepoch') AS day, COALESCE(launcher, 'none') AS launcher, COUNT(*) AS starts, SUM(end_ts IS NOT NULL AND last_seen IS NULL) AS failed_at_load FROM expeditions GROUP BY day, launcher ORDER BY day DESC, launcher;
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = 'launcher'")! == 0)
            con.Script("ALTER TABLE expeditions ADD COLUMN launcher TEXT");
        // additive columns (#1489), guarded by the column and not by the version (every start); an older server ignores them, so `Version` stays: `connection` is how the hunt's game reached the server, `direct` (the direct host) or
        // `kit` (the old connection setup), set by the connect (NULL: a hunt that never connected, and every hunt before this column); `connection_why` is the reason the launcher gave at the launch for that connection
        // (NULL: a start the game made itself, an older launcher's)
        // Both exist to see who still uses the old connection setup and why, which decides when it can go (#654). The reasons are those of launchers 0.56.0 and 0.57.0; a launcher that only starts directly sends none.
        // `kit` with the reason `the server announces it` is a direct start that fell back: the launcher states the expected reason when it asks for the launch, before it tests the direct host. Count per day:
        //   SELECT date(start_ts, 'unixepoch') AS day, COALESCE(connection, 'none') AS connection, COALESCE(connection_why, 'none') AS why, COUNT(*) AS hunts FROM expeditions GROUP BY day, connection, why ORDER BY day DESC, connection, why;
        foreach (var column in new[] { "connection", "connection_why" })
            if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = ?", column)! == 0)
                con.Script($"ALTER TABLE expeditions ADD COLUMN {column} TEXT");
        // additive columns (#1613), guarded by the column and not by the version (every start); an older server ignores them, so `Version` stays: where the hunt's game connected from, set by the launch and the connect:
        // `country` (Cloudflare's `CF-IPCountry`, two letters, `XX` unknown, `T1` Tor), `ip` (cleared after <see cref="IpDays"/> days, <see cref="ClearOldIps"/>) and `asn` (the network's number, `X-Client-ASN`, a Cloudflare Transform Rule's header).
        // NULL: a hunt from before the columns, one with no trusted proxy in front, and every hunt the retention cleared (`ip`)
        foreach (var column in new[] { "country", "ip", "asn" })
            if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = ?", column)! == 0)
                con.Script($"ALTER TABLE expeditions ADD COLUMN {column} TEXT");
        // additive column (#1613), guarded by the column and not by the version (every start): the longest silence in seconds between two heartbeats of the hunt (NULL: none yet, and every hunt before this column)
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = 'max_gap'")! == 0)
            con.Script("ALTER TABLE expeditions ADD COLUMN max_gap REAL");
        // additive columns (#1764), guarded by the column and not by the version (every start); an older server ignores them, so `Version` stays: `launch` is the launch a token was made for (NULL: a token from before the column,
        // the uploader's and the local server's), `idle_s` marks a refresh token and is the seconds it may go unused (NULL: every other token), `range_session` (#2574) is 1 on the session token of a range session
        // (RangeSession.cs; NULL: every other token), `tutorial` is the tutorial's id on the session token of a tutorial's start (SetTutorial; NULL: every other token)
        foreach (var column in (string[])["launch TEXT", "idle_s INTEGER", "range_session INTEGER", "tutorial INTEGER"])
            if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('tokens') WHERE name = ?", column.Split(' ')[0])! == 0)
                con.Script($"ALTER TABLE tokens ADD COLUMN {column}");
        con.Script("CREATE INDEX IF NOT EXISTS tokens_launch ON tokens (account_id, launch)");  // #1764, every start: the launch's deadline is read at every refresh
        // additive column (#2053), guarded by the column and not by the version (every start); an older server ignores it, so `Version` stays: 0 when the player turned the trophy feed off (NULL is on)
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('accounts') WHERE name = 'trophy_feed'")! == 0)
            con.Script("ALTER TABLE accounts ADD COLUMN trophy_feed INTEGER");
        con.Script(TrophyPosts);  // #2053, every start and guarded by its own IF NOT EXISTS (not by the version), like the steps above
        DropTrophyRowsOfGoneAccounts(con);  // #2053, every start: the rows of accounts that are gone (a restore or an older server's delete) are cleaned like DeleteAccount does
        con.Script(StoreSalePicks);  // schema 45 (#1047), every start and guarded by its own IF NOT EXISTS (not by the version), like the steps above
        // #1159, every start and guarded by its own IF NOT EXISTS (not by the version), like the steps above: the hunterscore of every heartbeat with hunt events reads the open hunt's harvests through it (State.HuntStatsOf), not all the account's under the write lock
        con.Script("CREATE INDEX IF NOT EXISTS harvests_expedition ON harvests (account_id, json_extract(body, '$.expedition_id'))");
        if ((long)con.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'purchases'")! == 0)  // schema 46 (#928), every start and guarded by the table (not by the version), like the steps above
        {
            con.Script(Purchases);
            con.Script(RestoredBackfill);
        }
        // schema 52 (#929), every start and guarded by its own IF NOT EXISTS (not by the version), like the steps above; the release time is written once, by the first start that has the tables
        con.Script(ReferralTables);
        con.Exec("INSERT INTO referral_release (ts) SELECT ? WHERE NOT EXISTS (SELECT 1 FROM referral_release)", Now());
        // additive column (#1558), guarded by the column and not by the version (every start); an older server ignores it, so `Version` stays: when the recruit's welcome reward was paid (NULL: not paid, `admin referral pay-welcome` pays it)
        // Every entry that exists when the column is made counts as unpaid: deploy a server with it before `recruit_reward` is first set, or `pay-welcome` pays again what an older server paid at entry.
        // Once the reward is set, never roll back to a server from before it (that one pays at entry and leaves it NULL): the steps if unavoidable are in docs/deploy.md#rollback.
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('referrals') WHERE name = 'welcome_ts'")! == 0)
            con.Script("ALTER TABLE referrals ADD COLUMN welcome_ts INTEGER");
        // additive column (#1954), as `welcome_ts`: whether the recruit shared a device with the recruiter when he qualified (1: he never counts; 0: not; NULL: not judged yet)
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('referrals') WHERE name = 'same_device'")! == 0)
        {
            con.Script("ALTER TABLE referrals ADD COLUMN same_device INTEGER");
            // those who qualified before the column and are not counted yet: judged now, from the keys there are before the start's purge (only here, with the column; the next check judges a row an older image left NULL after a rollback)
            con.Exec($"UPDATE referrals SET same_device = {SharedDevice("referrals.recruit_id", "referrals.recruiter_id", "?1")} WHERE qualified_ts IS NOT NULL AND paid_ts IS NULL", Now() - DeviceKeys.DeviceDays * 86400L);
        }
        // additive columns (#2678), as `welcome_ts`: when `admin referral take-back` cancelled an entry (NULL: it did not). The entry is also `revoked` with no `paid_ts`, so an older server neither counts it nor pays for it
        foreach (var table in new[] { "referrals", "referral_steam" })
            if ((long)con.Scalar($"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = 'cancelled_ts'")! == 0)
                con.Script($"ALTER TABLE {table} ADD COLUMN cancelled_ts INTEGER");
        con.Script(DailyLinkTables);  // #1563, every start and guarded by its own IF NOT EXISTS (not by the version), like the steps above
        con.Exec("DELETE FROM daily_link_claims WHERE day < ?", DateTime.UnixEpoch.AddSeconds(Now() - 30 * 86400).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        con.Script(EventPrizes);  // #962, every start and guarded by its own IF NOT EXISTS (not by the version), like the steps above
        con.Script(CompetitionTables);  // #1976, the same
        con.Script(HarvestFlagTables);  // #1975, the same; before the aggregates, whose rows leave a flagged harvest out
        // #2386, the same: a hunt's start (State.HuntStart, part of every sighting lookup) walks the account's hunts from the newest and stops at the first that began before the row, in the index alone. Without it each lookup
        // read and sorted all of the account's hunts. Before the aggregates, whose `bests` rebuild looks up every kill, and before Decisions' index of the shadowed hunts: of two indexes that fit, SQLite takes the one made later
        con.Script("CREATE INDEX IF NOT EXISTS expeditions_account_id ON expeditions (account_id, id, first_event)");
        Decisions.Migrate(con);  // #2253, every start and guarded by its own IF NOT EXISTS and column checks (not by the version): the anti-cheat service's decisions
        con.Filtering = Filtering = Decisions.Marked(con);  // before the aggregates, whose rows depend on it
        con.Script(MissionRewards);  // #1356, the same
        con.Script(PresentTables);  // #1977, the same
        MovePresentsOfMovedAccounts(con);
        foreach (var table in new[] { "present_hunts", "present_pickups", "present_prizes" })
            con.Exec($"DELETE FROM {table} WHERE account_id NOT IN (SELECT id FROM accounts)");
        con.Script(RestoreKeeps);  // #1473, the same
        con.Script(BundleSharesTable);  // #1729, the same
        con.Script(PictureVersionsTable);  // #1876, the same
        con.Script($"INSERT INTO bundle_shares SELECT {Now()} WHERE NOT EXISTS (SELECT 1 FROM bundle_shares)");
        con.Exec("DELETE FROM bundle_share_payments WHERE account_id NOT IN (SELECT id FROM accounts)");  // an older server's restore moved the account under another id
        con.Script(BugBountyTable);  // #1560, the same
        // the lodge counter starts at the highest lodge id any account holds now: a granted lodge a restore deletes later never gives its id back
        con.Script($"INSERT INTO restore_keep SELECT * FROM (SELECT COALESCE(MAX(CAST(id AS INTEGER)), 0), {Now()} FROM lodges) WHERE NOT EXISTS (SELECT 1 FROM restore_keep)");
        // #1159, every start and guarded by its own IF NOT EXISTS (not by the version), like the steps above: a heartbeat's challenge reads the deaths of the last minutes (Challenges.cs, DeathRows) and the harvests by receive time through it, not all the account's events under the write lock
        con.Script("CREATE INDEX IF NOT EXISTS events_ts ON events (account_id, event, ts)");
        start?.Step("database: schema");
        Aggregates.Migrate(con);  // schema 54 (#747), every start and guarded by its tables (not by the version), like the steps above: the per-player aggregates (`bests`, ...) are made and filled once
        start?.Step("database: aggregate tables");
        con.Script(PrivateMessageTables);  // schema 55 (#1545), every start and guarded by its own IF NOT EXISTS (not by the version), like the steps above
        // additive column (#1677), guarded by the column and not by the version (every start); an older server ignores it, so `Version` stays: the reason code the player picked with a report (NULL: none, and every report before this column)
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('message_reports') WHERE name = 'reason'")! == 0)
            con.Script("ALTER TABLE message_reports ADD COLUMN reason TEXT");
        PriceRefunds.Migrate(con);  // #2712, every start and guarded by its own IF NOT EXISTS and column check (an older server names the columns it writes, so `Version` stays)
        Holds.Migrate(con);  // #1760, every start and guarded by its own IF NOT EXISTS and by the placeholder rows themselves (not by the version): the operator's holds, and the hand-written `held` claim rows turned into profile holds
        Locks.Migrate(con);  // the same, guarded by its own IF NOT EXISTS: the operator's account locks
        AccountDeletes.Migrate(con);  // #2502, the same, guarded by its own IF NOT EXISTS (an older server ignores the table, so `Version` stays): the delete orders
        ContentCounts.Migrate(con);  // #2442, the same, guarded by its own IF NOT EXISTS: the reads of the content packages per day
        ClosedCounts.Migrate(con);  // the same: the launchers' reports of the closed part per day, numbers only
        // #1402, once (the mark in `schema_marks` is keyed by the issue number, not a schema number; every start, guarded by it and not by the version): the loadout rows of the accounts that own more units of the loadout item
        // than they have loadouts (a profile restored from public data brought the item and no loadout), State.AddMissingLoadouts. No other table is written; an older server ignores the mark.
        con.Script("CREATE TABLE IF NOT EXISTS schema_marks (version INTEGER PRIMARY KEY, ts INTEGER NOT NULL, last_event INTEGER NOT NULL)");
        if (con.Scalar("SELECT 1 FROM schema_marks WHERE version = 1402") is null)
        {
            long rows = 0, accounts = 0;
            foreach (var r in con.Rows("SELECT id FROM accounts ORDER BY id"))
                if (State.AddMissingLoadouts(con.Sharing((long)r[0])) is var added and > 0)
                    (rows, accounts) = (rows + added, accounts + 1);
            con.Exec("INSERT INTO schema_marks VALUES (1402, ?, 0)", Now());  // last_event is the schema-41 mark's; unused here
            if (rows > 0) Console.WriteLine($"loadouts: {rows} empty loadouts added for {accounts} accounts that own more loadout slots than loadouts");
        }
        con.Script(SpeciesReports);  // #2138, every start and guarded by its own IF NOT EXISTS (not by the version), like the steps above
        con.Script(HeartbeatMarks);  // #2375, the same
        con.Exec("DELETE FROM heartbeat_marks WHERE account_id NOT IN (SELECT id FROM accounts)");
        con.Script(StartParts);  // #2780, the same
        con.Exec("DELETE FROM start_parts WHERE account_id NOT IN (SELECT id FROM accounts)");
        con.Exec("INSERT OR IGNORE INTO schema_marks VALUES (2138, ?, 0)", Now());  // once: since when this database keeps the reports, a launch from before has none (State.LaunchPredatesReports)
        // #1458, every start and guarded by the column and by its own `ts IS NULL` (not by the version), like the steps above: `photos.ts`, the time the gallery is ordered by, is added and every picture without one gets it (State.FillPhotoTimes); a second start sets none
        if (State.FillPhotoTimes(con) is var (photoTimes, photoTimesImported) && photoTimes > 0)
            Console.WriteLine($"photo times set: {photoTimes} ({photoTimesImported} imported)");
        start?.Step("database: schema after the aggregate tables");
        State.KeyTrophyPosts(con);  // #2167 and #2226, every start, idempotent; after the photo times, which it reads
        start?.Step("database: trophy post keys");
        // #1573, every start and guarded by its own IF NOT EXISTS (not by the version): `photo_counter` is the highest photo id ever handed out (State.NextPhotoId), seeded from the photos there are. `photos.id` is a bare
        // rowid, so without it deleting the newest photo lets the next one take its id, and with it the name (a name is made of the account and the id): the deleted photo's public link would open the new picture. An older server ignores the table
        con.Script("CREATE TABLE IF NOT EXISTS photo_counter (last INTEGER NOT NULL); INSERT INTO photo_counter SELECT COALESCE((SELECT MAX(id) FROM photos), 0) WHERE NOT EXISTS (SELECT 1 FROM photo_counter);");
        // #1965, every start and guarded by the table and the column (not by the version): the context of each hit and miss, and of each kill (`kills.context`, JSON: State.RecordKill; NULL on the kills made before it), and the game's version a hunt connected with (`expeditions.client_version`, the connect's `client_version`; NULL: none)
        con.Script(HitContextTable);
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('kills') WHERE name = 'context'")! == 0)
            con.Script("ALTER TABLE kills ADD COLUMN context TEXT");
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = 'client_version'")! == 0)
            con.Script("ALTER TABLE expeditions ADD COLUMN client_version TEXT");
        // additive column (#1411), guarded by the column and not by the version (every start); an older server ignores it, so `Version` stays: how far the open counted objectives of an active mission are
        // (JSON; State.Tally, NULL: none counted). Made from the stored events, which the start passes count again (State.ConfirmMissions)
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('missions') WHERE name = 'counts'")! == 0)
            con.Script("ALTER TABLE missions ADD COLUMN counts TEXT");

        // #2284, the add-ons (docs/server.md#add-on-animals), every start and guarded by its own IF NOT EXISTS and column checks (not by the version, so an older server still opens the database): a launch's report (AddonReports),
        // the add-ons a player switched off (`accounts.addons_off`, ids with commas) and those a hunt's first connect decided (`expeditions.addons`, ids with commas; NULL: none, the hunts before it too)
        con.Script(AddonReports);
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('accounts') WHERE name = 'addons_off'")! == 0)
            con.Script("ALTER TABLE accounts ADD COLUMN addons_off TEXT NOT NULL DEFAULT ''");
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = 'addons'")! == 0)
            con.Script("ALTER TABLE expeditions ADD COLUMN addons TEXT");
        // #939, a finished migration: feeders refilled by event 23 before the refill rule kept their old fields, and get them from those events here, once, in the upgrade's own transaction. The rule shipped within
        // schema 36 (server-1.42.2); every server from 37 on applies it in the transaction that stores the refill. Run at every start before (#2102); the one difference: a restore that puts back an older copy of a
        // feeder is no longer brought up to date by the next start, only by its next refill
        if (version is > 0 and < 37)
            foreach (var r in con.Rows("SELECT id FROM accounts ORDER BY id"))
                Feeders.Backfill(con.Sharing((long)r[0]));
        if (version < Version)
            con.Script($"PRAGMA user_version = {Version}");
        con.Commit();
        Decisions.Repair(con);  // #2253: rows an older server left astray, in a transaction of their own only when there are any
        start?.Step("database: rest of the schema step, commit");
        done?.Invoke(con);
    }

    /// <summary>Schema 41 (#582): a closed hunt recorded without an event ('') gets the event of <paramref name="facts"/> its sightings (event 7, from its first event to the next hunt's, a tutorial after
    /// `event_until` left out) prove (<see cref="Facts.Proves"/>: a creature or a possessed coat), when at least one does and none proves a normal animal or another event; otherwise it stays ''.
    /// One with no deciding sighting at all, on a reserve the event has content on and not ended before the first hunt that has the event (after this backfill) started, gets `event_undecided`: the
    /// event it may have had (`admin ethics` flags its kills whose verdict depends on it). One range of event rows per hunt.</summary>
    static void BackfillHuntEvents(Db con, Facts facts)
    {
        var accounts = con.Rows("SELECT id FROM accounts").Select(r => (long)r[0]).ToList();
        var nothing = new List<(long Account, long Hunt, long Reserve, double End)>();
        foreach (var account in accounts)
        {
            var mine = con.Sharing(account);
            foreach (var hunt in mine.Rows("SELECT e.id, e.first_event, COALESCE(e.event_until, ?1), COALESCE((SELECT MIN(n.first_event) FROM expeditions n WHERE n.account_id = $a AND n.id > e.id), ?1),"
                                           + " COALESCE(e.reserve - 1, e.location_id / 100, -1), e.end_ts"
                                           + " FROM expeditions e WHERE e.account_id = $a AND e.event = '' AND e.end_ts IS NOT NULL AND e.first_event IS NOT NULL", long.MaxValue).ToList())
            {
                string? proved = null;
                bool decided = false, mixed = false;
                foreach (var s in mine.Rows("SELECT json_extract(body, '$.species'), json_extract(body, '$.texture') FROM events WHERE account_id = $a AND event = 7 AND id > ? AND id <= ? AND id <= ?",
                                            hunt[1], hunt[2], hunt[3]))
                    if (facts.Proves(Py.FromSql(s[0]), Py.FromSql(s[1]), out _) is { } p)
                    {
                        decided = true;
                        mixed |= p == "" || proved is not null && proved != p;
                        proved ??= p == "" ? null : p;
                    }
                if (proved is not null && !mixed)
                    mine.Exec("UPDATE expeditions SET event = ?, event_backfilled = 1 WHERE account_id = $a AND id = ?", proved, hunt[0]);
                else if (!decided)
                    nothing.Add((account, (long)hunt[0], (long)hunt[4], Convert.ToDouble(hunt[5])));
            }
        }
        foreach (var name in facts.EventNames)
        {
            var first = accounts.Select(a => con.Sharing(a).Scalar("SELECT MIN(start_ts) FROM expeditions WHERE account_id = $a AND event = ?", name)).OfType<double>().DefaultIfEmpty(double.MaxValue).Min();
            foreach (var (account, hunt, reserve, end) in nothing.Where(h => h.End >= first && facts.Event(name, (int)h.Reserve) is not null))
                con.Sharing(account).Exec("UPDATE expeditions SET event_undecided = ? WHERE account_id = $a AND id = ? AND event_undecided IS NULL", name, hunt);
        }
    }

    // ---- accounts

    public bool AccountExists(long id)
    {
        using var con = Open();
        return con.Scalar("SELECT 1 FROM accounts WHERE id = ?", id) is not null;
    }

    public long? AccountBySteam(string steamId64)
    {
        using var con = Open();
        return con.Scalar("SELECT id FROM accounts WHERE steam_id64 = ?", steamId64) as long?;
    }

    public long? AccountByHandle(string handle)
    {
        using var con = Open();
        return con.Scalar("SELECT id FROM accounts WHERE handle = ?", handle) as long?;
    }

    /// <summary>The next free user id of the server's own range. Callers that then create the account hold one lock, so
    /// two sign-ins never get the same one (one server process, ADR 0001).</summary>
    public long NextServerId()
    {
        using var con = Open();
        con.Begin();
        var last = (long)con.Scalar("SELECT last FROM id_counter")!;
        var next = Math.Max(last, (con.Scalar("SELECT MAX(id) FROM accounts WHERE id >= ?", FirstServerId) as long?) ?? 0) + 1;
        if (next > int.MaxValue) throw new InvalidOperationException("the server's user ids are used up");
        con.Exec("UPDATE id_counter SET last = ?", next);  // an insert that then fails burns the number: fine
        con.Commit();
        return next;
    }

    public string? HandleOf(long id)
    {
        using var con = Open();
        return con.Scalar("SELECT handle FROM accounts WHERE id = ?", id) as string;
    }

    /// <remarks>`claims.handle` and `upload_results.handle` keep the old name on purpose: they record what the archive and the restore said. The first own rename skips the cooldown to repair a typo made at sign-up or a restored profile that came back under an old name.</remarks>
    /// <summary>The rename of an existing account (the caller has checked the handle's form), by the player (<paramref name="self"/>) or the operator: `accounts.handle` and the handle in the two stored copies the reads use, the connect `account`
    /// object and the restored profile (<see cref="Retitle"/>), and a `handle_history` row, in one transaction. Refusal, with nothing written: `taken` (another account has the handle, any case), `reserved` (another account left it
    /// less than <paramref name="days"/> days ago) or, for a player's own rename only, `cooldown` (his last own rename was less than <paramref name="days"/> days ago; Until is when the next is possible; the first is free, and the operator's
    /// renames neither start nor wait for it). Without <paramref name="apply"/> the transaction only reads. <paramref name="now"/> is Unix seconds.</summary>
    public (string? Refusal, long Until) Rename(long id, string handle, bool apply, bool self, long now, int days, long? at = null, Func<Db, bool>? inTx = null)
    {
        using var con = Open(id);
        con.Begin(apply);
        if (con.Scalar("SELECT 1 FROM accounts WHERE handle = ? AND id <> $a", handle) is not null) return ("taken", 0);
        if (Reserved(con, handle, id, now, days)) return ("reserved", 0);
        if (self && at is null && LastSelfRename(con) is long last && last + days * 86400L > now) return ("cooldown", last + days * 86400L);  // a held account's waiting request counts as its last rename
        if (!apply) return (null, 0);
        if (inTx is not null && !inTx(con)) return ("stale", 0);  // the operator's decision on a waiting request (#1760): decided in this transaction, or not at all
        var old = (string)con.Scalar("SELECT handle FROM accounts WHERE id = $a")!;
        var account = JsonNode.Parse((string)con.Scalar("SELECT account FROM accounts WHERE id = $a")!)!.AsObject();
        Retitle(account, handle);
        con.Exec("UPDATE accounts SET handle = ?, account = ? WHERE id = $a", handle, Py.Dumps(account));
        if (RestoredReads.Me(con) is { } me)
        {
            Retitle(me, handle);
            PlayerRows.SetProfile(con, me);
        }
        con.Exec("INSERT INTO handle_history (account_id, old_handle, new_handle, ts, kind, asked_ts) VALUES ($a, ?, ?, ?, ?, ?)", old, handle, now, self ? "self" : "admin", at);  // `ts`: when the handle was left (its reservation runs from then); `at`: the time of the player's request the operator approves, where his cooldown starts
        if (self && at is null) con.Exec("DELETE FROM held_renames WHERE account_id = $a");  // a rename of his own that is applied supersedes a request nobody decided (his cooldown had run out)
        con.Commit();
        return (null, 0);
    }

    static bool Reserved(Db con, string handle, long? except, long now, int days) =>
        con.Scalar("SELECT 1 FROM handle_history WHERE old_handle = ? AND account_id IS NOT ? AND ts + ? > ?", handle, except, days * 86400L, now) is not null;

    /// <summary>Is the handle reserved: an account other than <paramref name="except"/> left it less than <paramref name="days"/> days ago (a sign-up cannot take it, <see cref="Rename"/> refuses it).
    /// A reserved handle is no redirect: `/hunters/&lt;old handle&gt;` answers 404, so links a player shared stop working after a rename.</summary>
    public bool Reserved(string handle, long? except, long now, int days)
    {
        using var con = Open();
        return Reserved(con, handle, except, now, days);
    }

    /// <summary>Did this account leave the handle (any case) less than <paramref name="days"/> days ago: it is still reserved for it, whichever of its renames that was.</summary>
    public bool ReservedFor(long id, string handle, long now, int days)
    {
        using var con = Open();
        return con.Scalar("SELECT 1 FROM handle_history WHERE account_id = ? AND old_handle = ? AND ts + ? > ?", id, handle, days * 86400L, now) is not null;
    }

    /// <summary>The handle the account left last, while it is still reserved for him; null when it left none in the last <paramref name="days"/> days.</summary>
    public string? FormerHandle(long id, long now, int days)
    {
        using var con = Open();
        return con.Scalar("SELECT old_handle FROM handle_history WHERE account_id = ? AND ts + ? > ? ORDER BY id DESC LIMIT 1", id, days * 86400L, now) as string;
    }

    /// <summary>When the player's own last rename was (Unix seconds); null when he made none (his first is free of the cooldown).</summary>
    public long? LastSelfRename(long id)
    {
        using var con = Open();
        return LastSelfRename(con.Sharing(id));
    }

    static long? LastSelfRename(Db con) =>
        con.Scalar("SELECT MAX(ts) FROM (SELECT COALESCE(asked_ts, ts) AS ts FROM handle_history WHERE account_id = $a AND kind = 'self' UNION ALL SELECT ts FROM held_renames WHERE account_id = $a)") as long?;

    /// <summary>When the account's last own rename that was applied was asked for (an approved request: the time of the request), null for none; a request that waits does not count.</summary>
    public long? LastAppliedSelfRename(long id)
    {
        using var con = Open();
        return con.Scalar("SELECT MAX(COALESCE(asked_ts, ts)) FROM handle_history WHERE account_id = ? AND kind = 'self'", id) as long?;
    }

    /// <summary>Make a stored copy of an account's Me/me or `account` object name <paramref name="handle"/>: its `handle`, and its `hostname` as that handle in lower case, whatever text the copy held (the pages
    /// build a player's profile link from `hostname`, which is looked up as a handle).</summary>
    public static void Retitle(JsonObject copy, string handle)
    {
        copy["handle"] = handle;
        copy["hostname"] = handle.ToLowerInvariant();
    }

    /// <summary>Has the account played: a hunt was opened (`expeditions`) or an event came in (`events`). Only its starting rows otherwise.</summary>
    public bool Played(long id)
    {
        using var con = Open(id);
        return con.Scalar("SELECT 1 FROM expeditions WHERE account_id = $a LIMIT 1") is not null
            || con.Scalar("SELECT 1 FROM events WHERE account_id = $a LIMIT 1") is not null;
    }

    /// <summary>The account that restored a backup of this game user id (once per user id); null when none has.</summary>
    public long? RestoredBy(long userId)
    {
        using var con = Open();
        return con.Scalar("SELECT account_id FROM restored_ids WHERE user_id = ?", userId) as long?;
    }

    /// <summary>Whether the account plays seasonal events: yes unless it opted out (<see cref="SetPlaysEvents"/>).</summary>
    public bool PlaysEvents(long id)
    {
        using var con = Open();
        return con.Scalar("SELECT seasonal_events FROM accounts WHERE id = ?", id) is not 0L;
    }

    public void SetPlaysEvents(long id, bool plays)
    {
        using var con = Open();
        con.Exec("UPDATE accounts SET seasonal_events = ? WHERE id = ?", plays ? 1 : 0, id);
    }

    /// <summary>The ids of the add-ons the account switched off (<see cref="SetAddonOn"/>); every other one is on.</summary>
    public IReadOnlyList<string> AddonsOff(long id)
    {
        using var con = Open();
        return con.Scalar("SELECT addons_off FROM accounts WHERE id = ?", id) is string { Length: > 0 } off ? off.Split(',') : [];
    }

    /// <summary>The account's switch of one add-on; it counts from the next start of its game.</summary>
    public void SetAddonOn(long id, string addon, bool on)
    {
        using var con = Open();
        con.Begin();
        var off = (con.Scalar("SELECT addons_off FROM accounts WHERE id = ?", id) as string ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Where(a => a != addon);
        con.Exec("UPDATE accounts SET addons_off = ? WHERE id = ?", string.Join(',', on ? off : off.Append(addon)), id);
        con.Commit();
    }

    /// <summary>Whether the account chose imperial units (yards, pounds) for the game and the pages; metric unless it did (<see cref="SetUsesImperial"/>).</summary>
    public bool UsesImperial(long id)
    {
        using var con = Open();
        return con.Scalar("SELECT use_imperial FROM accounts WHERE id = ?", id) is 1L;
    }

    /// <summary>Whether the account has linked a Discord account (<see cref="LinkedRoles"/>): the website and the launcher stop offering the link then.</summary>
    public bool DiscordLinked(long id)
    {
        using var con = Open();
        return con.Scalar("SELECT 1 FROM discord_links WHERE account_id = ?", id) is not null;
    }

    public void SetUsesImperial(long id, bool imperial)
    {
        using var con = Open();
        con.Exec("UPDATE accounts SET use_imperial = ? WHERE id = ?", imperial ? 1 : 0, id);
    }

    /// <summary>Whether <paramref name="zone"/> can be kept as the account's time zone: empty (the browser's) or the shape of a tz database name (<c>Europe/Paris</c>, <c>America/Argentina/Buenos_Aires</c>, <c>UTC</c>, <c>Etc/GMT+5</c>).
    /// The pages look the name up themselves and show UTC for one they do not know, so the shape is all that is checked.</summary>
    public static bool ValidTimeZone(string zone) => zone.Length == 0 || zone.Length <= 64 && System.Text.RegularExpressions.Regex.IsMatch(zone, @"\A[A-Za-z0-9_+\-]+(/[A-Za-z0-9_+\-]+){0,2}\z");

    /// <summary>The game's language of the account's latest launch (<see cref="State.NoteLanguage"/>); null when none was noted.</summary>
    public string? LaunchLanguageOf(long id)
    {
        using var con = Open();
        return con.Scalar("SELECT launch_language FROM accounts WHERE id = ?", id) as string;
    }

    public void SetLaunchLanguage(long id, string code)
    {
        using var con = Open();
        con.Exec("UPDATE accounts SET launch_language = ?1 WHERE id = ?2 AND launch_language IS NOT ?1", code, id);
    }

    /// <summary>The time zone the account chose for the times of the pages (a tz database name); empty to follow the browser's (<see cref="SetTimeZone"/>).</summary>
    public string TimeZoneOf(long id)
    {
        using var con = Open();
        return con.Scalar("SELECT time_zone FROM accounts WHERE id = ?", id) as string ?? "";
    }

    public void SetTimeZone(long id, string zone)
    {
        using var con = Open();
        con.Exec("UPDATE accounts SET time_zone = ? WHERE id = ?", zone, id);
    }

    /// <summary>The date formats a player can choose for the pages (<c>DisplayFormats.Dates</c> of the pages; a test keeps the two lists equal): year-month-day, day/month/year, month/day/year; the first is the default.</summary>
    public static readonly string[] DateFormats = ["yyyy-MM-dd", "dd/MM/yyyy", "MM/dd/yyyy"];

    /// <summary>How the account's pages write a date, one of <see cref="DateFormats"/> (<see cref="SetDateFormat"/>); the default until one is chosen.</summary>
    public string DateFormatOf(long id)
    {
        using var con = Open();
        return con.Scalar("SELECT date_format FROM accounts WHERE id = ?", id) as string ?? DateFormats[0];
    }

    public void SetDateFormat(long id, string format)
    {
        using var con = Open();
        con.Exec("UPDATE accounts SET date_format = ? WHERE id = ?", format, id);
    }

    /// <summary>The time formats a player can choose for the pages (<c>DisplayFormats.Times</c> of the pages; a test keeps the two lists equal): 24-hour <c>14:30</c>, 12-hour <c>2:30 PM</c>; the first is the default.</summary>
    public static readonly string[] TimeFormats = ["HH:mm", "h:mm tt"];

    /// <summary>How the account's pages write a time, one of <see cref="TimeFormats"/> (<see cref="SetTimeFormat"/>); the default until one is chosen.</summary>
    public string TimeFormatOf(long id)
    {
        using var con = Open();
        return con.Scalar("SELECT time_format FROM accounts WHERE id = ?", id) as string ?? TimeFormats[0];
    }

    public void SetTimeFormat(long id, string format)
    {
        using var con = Open();
        con.Exec("UPDATE accounts SET time_format = ? WHERE id = ?", format, id);
    }

    /// <summary>The account's harvest card (#1961), <see cref="HarvestCardSettings.Default"/> until one is saved. The website's and the launcher's viewers and the share link's server-drawn card (#1962) read it here.</summary>
    public HarvestCardSettings HarvestCardOf(long id)
    {
        using var con = Open();
        return HarvestCardSettings.Parse(con.Scalar("SELECT harvest_card FROM accounts WHERE id = ?", id) as string, stored: true) ?? HarvestCardSettings.Default;
    }

    /// <summary>Whether the player's trophy shots may be posted to the Discord channel (#2053): on until the player turns it off.</summary>
    public bool TrophyFeedOn(long id)
    {
        using var con = Open();
        return con.Scalar("SELECT trophy_feed FROM accounts WHERE id = ?", id) is not 0L;
    }

    public void SetTrophyFeed(long id, bool on)
    {
        using var con = Open();
        con.Exec("UPDATE accounts SET trophy_feed = ? WHERE id = ?", on ? null : 0L, id);
    }

    /// <summary>The Discord id the account linked (Linked Roles), null without a link.</summary>
    public string? DiscordIdOf(long id)
    {
        using var con = Open();
        return con.Scalar("SELECT discord_id FROM discord_links WHERE account_id = ?", id) as string;
    }

    /// <summary>The account's card token (<see cref="RotateCardToken"/>): "0" for an account that has none yet, null for an account that is not there.</summary>
    public string? CardToken(long id)
    {
        using var con = Open();
        return con.Rows("SELECT card_token FROM accounts WHERE id = ?", id).FirstOrDefault() is { } row ? row[0] as string ?? "0" : null;
    }

    /// <summary>Give the account a new random card token: every drawn copy of its cards, which has the old one in its name, is no longer asked for. Random and not counted: a database restored to an older state brings back that state's token,
    /// whose copies were drawn from the facts of that state (every change of them rotates it), never a token that later facts used.</summary>
    public string RotateCardToken(long id)
    {
        using var con = Open();
        var token = NewCardToken();
        con.Exec("UPDATE accounts SET card_token = ? WHERE id = ?", token, id);
        return token;
    }

    /// <summary>The same inside the transaction of a command that changes what a card shows (a kill, its score, a picture's kill): the old token and the change end together, so no stop in between leaves a card of the old facts asked for.
    /// `con` is the account's (`$a`).</summary>
    public void RotateCardToken(Db con) => con.Exec("UPDATE accounts SET card_token = ? WHERE id = $a", NewCardToken());

    static string NewCardToken() => Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8));

    /// <summary>Keeps the account's card; null goes back to the default one. The one place a card is written: whatever caches a drawn copy of it drops it here.</summary>
    public void SetHarvestCard(long id, HarvestCardSettings? card)
    {
        using var con = Open();
        con.Exec("UPDATE accounts SET harvest_card = ? WHERE id = ?", card?.ToJson().ToJsonString(), id);
    }

    /// <summary>The file name of the profile header picture the account chose (<see cref="State.SetHeaderPicture"/>); empty for the default one.</summary>
    public string HeaderPictureOf(long id)
    {
        using var con = Open();
        return con.Scalar("SELECT header_picture FROM accounts WHERE id = ?", id) as string ?? "";
    }

    public void SetHeaderPicture(long id, string file)
    {
        using var con = Open();
        con.Exec("UPDATE accounts SET header_picture = ? WHERE id = ?", file, id);
    }

    /// <summary>True the first time it is asked for the account, false after: the one-time Discord invite of the website and the launcher.</summary>
    public bool NoteDiscordInvite(long id)
    {
        using var con = Open();
        return con.Exec("UPDATE accounts SET discord_invited = 1 WHERE id = ? AND discord_invited = 0", id) > 0;
    }

    /// <summary>True the first time it is asked for the account, false after or when the account restored a backup zip or has an upload (an archive claim never blocks it): the one-time restore offer of the website and the launcher.</summary>
    public bool NoteRestoreOffer(long id)
    {
        using var con = Open(id);
        return con.Exec("UPDATE accounts SET restore_offered = 1 WHERE id = ? AND restore_offered = 0", id) > 0
            && con.Scalar("SELECT 1 WHERE EXISTS (SELECT 1 FROM restore_audit WHERE account_id = $a AND zip_sha256 NOT LIKE 'archive:%' AND mode <> 'merge') OR EXISTS (SELECT 1 FROM uploads WHERE account_id = $a)") is null;
    }

    /// <summary>Delete an account and, by the foreign keys, everything of it: every per-player row, its tokens, its cookie
    /// sessions, its Steam id and handle, its Discord link and tokens; its friend edges both ways; and its private messages (sent and received), blocks and reports. Files are the caller's.
    /// What outlives the delete (a promise to players): `steam_deletions` (Steam id and time `at`, default now, for the claim cooldown); `banned_steam` (a delete does not undo a ban; a lifted row stays too);
    /// `held_accounts`, `held_notes`, `held_profiles` and `locked_accounts` (until the operator lifts them); `discord_rewards` and `bug_bounty_paid` (keyed hashes, the account cleared, so nothing is paid twice);
    /// `referral_steam` (Steam id and times, so no second entry and a cancelled one stays cancelled); `competition_prizes` and `photo_versions` (no Steam id or name); a banned account's `account_ips` rows (under the negative id, until the ban ends); a banned PC's `banned_devices` row (until the ban ends);
    /// the anti-cheat decisions' keyed values (`attestation_keep_days`); a trophy shot taken of another member's kill (that member's photo, only `taker` is cleared).
    /// The restore page's delete box (`Restore.Delete.*` and `Data.Delete.Records`, which the privacy page shows too) tells the player: a new record that survives needs its words there, in every language.</summary>
    public void DeleteAccount(long id, long? at = null)
    {
        using var con = Open();
        con.Begin();
        Holds.KeepThroughDelete(con, id);
        con.Exec("INSERT OR REPLACE INTO steam_deletions (steam_id64, ts) SELECT steam_id64, ?2 FROM accounts WHERE id = ?1 AND steam_id64 IS NOT NULL", id, at ?? Now());
        con.Exec("DELETE FROM friends WHERE account_id = ?1 OR other_id = ?1", id);
        con.Exec("DELETE FROM host_bans WHERE host_id = ?1 OR banned_id = ?1", id);
        con.Exec("DELETE FROM handle_history WHERE account_id = ?", id);
        con.Exec("DELETE FROM held_renames WHERE account_id = ?", id);  // no foreign key (the table's comment); held_accounts and held_profiles are not the account's and stay
        con.Exec("DELETE FROM private_messages WHERE sender = ?1 OR recipient = ?1", id);  // no foreign keys (the tables' comment): what the account sent and what it received
        con.Exec("DELETE FROM message_blocks WHERE blocker = ?1 OR blocked = ?1", id);
        con.Exec("DELETE FROM message_reports WHERE reporter = ?1 OR sender = ?1", id);
        con.Exec("DELETE FROM bug_bounty WHERE account_id = ?", id);  // no foreign key (the table's comment); bug_bounty_paid stays
        con.Exec("DELETE FROM referral_takebacks WHERE account_id = ?", id);  // no foreign key
        con.Exec("DELETE FROM local_shots WHERE account_id = ?", id);
        con.Exec("DELETE FROM hit_context WHERE account_id = ?", id);  // no foreign key (the table's comment)
        con.Exec("DELETE FROM read_days WHERE account_id = ?", id);  // no foreign key (the table's comment)
        con.Exec("DELETE FROM devices WHERE account_id = ?", id);  // no foreign key (the table's comment)
        con.Exec($"DELETE FROM account_ips WHERE account_id = ? AND NOT {KeptForBan}", id);  // no foreign key; the rows of a banned account stay while its ban lasts (the Steam id is on the row)
        con.Exec("UPDATE OR REPLACE account_ips SET account_id = -account_id WHERE account_id = ?", id);  // what stays is evidence, not the account's: under a negative id, so that a restore that takes this user id later does not inherit it
        con.Exec("DELETE FROM bundle_share_payments WHERE account_id = ?", id);  // no foreign key (the table's comment)
        foreach (var table in new[] { "present_hunts", "present_pickups", "present_prizes" })
            con.Exec($"DELETE FROM {table} WHERE account_id = ?", id);  // no foreign key (the tables' comment)
        con.Exec("DELETE FROM daily_link_claims WHERE account_id = ?", id);
        con.Exec("DELETE FROM addon_reports WHERE account_id = ?", id);
        con.Exec("DELETE FROM species_reports WHERE account_id = ?", id);  // no foreign key (the table's comment)
        con.Exec("DELETE FROM start_parts WHERE account_id = ?", id);  // the same
        con.Exec("DELETE FROM heartbeat_marks WHERE account_id = ?", id);  // no foreign key (the table's comment)
        Decisions.Delete(con, this, id, at ?? Now());  // no foreign key (the tables' comment); solo_players names no account and stays
        DropTrophyRowsOfGoneAccounts(con, id);  // no foreign key (the table's comment); the account is deleted below, its Discord posts by the feed's loop
        con.Exec("DELETE FROM accounts WHERE id = ?", id);
        Aggregates.Rebuild(con, id);  // no account: its aggregate rows go
        con.Commit();
    }

    /// <summary>When the account this Steam id had was last deleted (Unix seconds); null when none was, or the record is older than the claim cooldown and was purged.</summary>
    public long? DeletedAt(string steamId64)
    {
        using var con = Open();
        return con.Scalar("SELECT ts FROM steam_deletions WHERE steam_id64 = ?", steamId64) as long?;
    }

    // ---- bans by Steam id

    /// <summary>Is this Steam id banned now: no sign-in with it makes or opens an account.</summary>
    public bool IsBanned(string steamId64) => BanReason(steamId64) is not null;

    /// <summary>The operator's reason for the Steam id's ban ("" when he gave none), null when it is not banned now. Private to the operator: no answer to a player carries it.</summary>
    public string? BanReason(string steamId64)
    {
        using var con = Open();
        return con.Scalar("SELECT COALESCE(reason, '') FROM banned_steam WHERE steam_id64 = ? AND lifted_ts IS NULL", steamId64) as string;
    }

    /// <summary>Ban the Steam id (a ban again replaces the time and the reason), set `banned` on its current account, if any, and hold that account's archived profiles (<see cref="Holds.HoldForBan"/>); returns both.</summary>
    public (long? Account, Holds.BanHeld? Holds) Ban(string steamId64, string reason, long at, Archive? archive = null)
    {
        using var con = Open();
        con.Begin();
        var done = Ban(con, steamId64, reason, at, archive);
        con.Commit();
        return done;
    }

    /// <summary><see cref="Ban(string, string, long, Archive)"/> in the caller's transaction (also the PC ban's, <see cref="DeviceBans"/>).</summary>
    internal static (long? Account, Holds.BanHeld? Holds) Ban(Db con, string steamId64, string reason, long at, Archive? archive)
    {
        con.Exec("INSERT INTO banned_steam (steam_id64, ts, reason, lifted_ts) VALUES (?1, ?2, ?3, NULL) ON CONFLICT (steam_id64) DO UPDATE SET ts = ?2, reason = ?3, lifted_ts = NULL", steamId64, at, reason);
        con.Exec("UPDATE accounts SET banned = 1 WHERE steam_id64 = ?", steamId64);  // a locked account too: the ban's refusal wins, and Unban gives the lock its flag back
        var account = con.Scalar("SELECT id FROM accounts WHERE steam_id64 = ?", steamId64) as long?;
        if (account is not { } banned) return (null, null);
        Aggregates.Rebuild(con, banned);  // a banned account is on no board
        return (banned, Holds.HoldForBan(con, archive, banned, steamId64, at));
    }

    /// <summary>Lift the ban of the Steam id and of its current account, if any, and release the profile holds the ban set (<see cref="Holds.ReleaseForUnban"/>); the ban's row stays with its lift time. Lifted false: it was not banned.</summary>
    public (bool Lifted, List<Holds.Profile> Released, string? HoldError) Unban(string steamId64, long at)
    {
        using var con = Open();
        con.Begin();
        var lifted = con.Exec("UPDATE banned_steam SET lifted_ts = ?2 WHERE steam_id64 = ?1 AND lifted_ts IS NULL", steamId64, at) > 0;
        lifted |= con.Exec($"UPDATE accounts SET banned = CASE WHEN id IN (SELECT account_id FROM account_deletions) THEN {AccountDeletes.Flag} WHEN steam_id64 IN (SELECT steam_id64 FROM locked_accounts) THEN {Locks.Flag} ELSE 0 END"
                            + " WHERE steam_id64 = ? AND banned = 1", steamId64) > 0;
        var account = con.Scalar("SELECT id FROM accounts WHERE steam_id64 = ?", steamId64) as long?;
        if (account is { } unbanned)
        {
            Aggregates.Rebuild(con, unbanned);
            // a PC ban stands until `unban-device`: a session on a banned PC does not come back with the account
            if (lifted) con.Exec("DELETE FROM web_sessions WHERE account_id = ? AND key_jkt IN (SELECT key_jkt FROM banned_devices)", unbanned);
        }
        var (released, error) = lifted ? Holds.ReleaseForUnban(con, steamId64, account) : ([], null);
        con.Commit();
        return (lifted, released, error);
    }

    /// <summary>When the Steam id was banned and, if it was lifted, when; null when it never was.</summary>
    public (long Ts, long? Lifted)? BanOf(string steamId64)
    {
        using var con = Open();
        var rows = con.Rows("SELECT ts, lifted_ts FROM banned_steam WHERE steam_id64 = ?", steamId64).ToList();
        return rows.Count == 0 ? null : ((long)rows[0][0], rows[0][1] as long?);
    }

    /// <summary>The Steam ids banned now, oldest first: Steam id, time and the operator's reason ("" without one). What `admin ban --list` prints.</summary>
    public List<(string Steam, long Ts, string Reason)> ActiveBans()
    {
        using var con = Open();
        return [.. con.Rows("SELECT steam_id64, ts, COALESCE(reason, '') FROM banned_steam WHERE lifted_ts IS NULL ORDER BY ts, steam_id64")
            .Select(r => ((string)r[0]!, (long)r[1]!, (string)r[2]!))];
    }

    /// <summary>One sign-in attempt of a Steam id that is banned now: counts it on the ban row and returns the count with the time of the attempt before (null: the first). Null: no ban row (an account flagged banned by hand).</summary>
    public (long Attempts, long? Previous)? BanAttempt(string steamId64, long at)
    {
        using var con = Open();
        con.Begin();
        var rows = con.Rows("SELECT attempts, last_attempt FROM banned_steam WHERE steam_id64 = ? AND lifted_ts IS NULL", steamId64).ToList();
        if (rows.Count > 0) con.Exec("UPDATE banned_steam SET attempts = attempts + 1, last_attempt = ?2 WHERE steam_id64 = ?1", steamId64, at);
        con.Commit();
        return rows.Count == 0 ? null : ((long)rows[0][0]! + 1, rows[0][1] as long?);
    }

    /// <summary>The Steam ids banned now that tried to sign in: Steam id, attempts, time of the last, most recent first.</summary>
    public List<(string Steam, long Attempts, long Last)> BanAttempts()
    {
        using var con = Open();
        return [.. con.Rows("SELECT steam_id64, attempts, last_attempt FROM banned_steam WHERE lifted_ts IS NULL AND attempts > 0 ORDER BY last_attempt DESC, steam_id64")
            .Select(r => ((string)r[0]!, (long)r[1]!, (long)r[2]!))];
    }

    // ---- friends (the Friends table)

    // the accounts at the other end of an edge that count: not banned, not `excluded` (the recorded player's), never the account itself
    const string Counted = "SELECT id FROM accounts WHERE banned = 0 AND id IS NOT ?2 AND id <> ?1";
    const string FriendIds = "SELECT other_id FROM friends WHERE account_id = ?1 AND state = 'friend' UNION SELECT account_id FROM friends WHERE other_id = ?1 AND state = 'friend'";

    /// <summary>The account's friends, the accounts that asked it (incoming requests) and those it asked (pending), by user id;
    /// an edge counts only while both accounts exist here.</summary>
    public (List<long> Friends, List<long> Requests, List<long> Pending) FriendsOf(long id, long? excluded)
    {
        using var con = Open();
        List<long> Ids(string sql) => [.. con.Rows($"SELECT * FROM ({sql}) INTERSECT {Counted}", id, excluded).Select(r => (long)r[0])];
        return (Ids(FriendIds),
                Ids($"SELECT account_id FROM friends WHERE other_id = ?1 AND state = 'request' EXCEPT SELECT * FROM ({FriendIds})"),
                Ids($"SELECT other_id FROM friends WHERE account_id = ?1 AND state = 'request' EXCEPT SELECT * FROM ({FriendIds})"));
    }

    /// <summary>Friend/add by `id` of `other`: accepts other's open request (they become friends), else asks other; nothing
    /// when they are friends already.</summary>
    public void AddFriend(long id, long other)
    {
        using var con = Open();
        con.Begin();
        if (con.Scalar($"SELECT 1 FROM ({FriendIds}) WHERE other_id = ?2", id, other) is null)
        {
            var accept = con.Scalar("SELECT 1 FROM friends WHERE account_id = ? AND other_id = ? AND state = 'request'", other, id) is not null;
            con.Exec("INSERT OR REPLACE INTO friends (account_id, other_id, state) VALUES (?, ?, ?)", id, other, accept ? "friend" : "request");
            if (accept) con.Exec("DELETE FROM friends WHERE account_id = ? AND other_id = ?", other, id);
        }
        con.Commit();
    }

    /// <summary>Friend/remove: every edge between the two goes (a declined, cancelled or removed request or friendship).</summary>
    public void RemoveFriend(long id, long other)
    {
        using var con = Open();
        con.Exec("DELETE FROM friends WHERE (account_id = ?1 AND other_id = ?2) OR (account_id = ?2 AND other_id = ?1)", id, other);
    }

    // ---- the host's multiplayer bans (the host_bans table)

    /// <summary>`host` bans `banned` from its games; a second ban keeps the first one's time.</summary>
    public void BanFromGames(long host, long banned)
    {
        using var con = Open();
        con.Exec("INSERT OR IGNORE INTO host_bans (host_id, banned_id, ts) VALUES (?, ?, ?)", host, banned, Now());
    }

    /// <summary>`host` lifts its ban of `banned`; false when there was none.</summary>
    public bool UnbanFromGames(long host, long banned)
    {
        using var con = Open();
        return con.Exec("DELETE FROM host_bans WHERE host_id = ? AND banned_id = ?", host, banned) > 0;
    }

    /// <summary>The hosts that banned the player from their games.</summary>
    public HashSet<long> BannedBy(long banned)
    {
        using var con = Open();
        return [.. con.Rows("SELECT host_id FROM host_bans WHERE banned_id = ?", banned).Select(r => (long)r[0])];
    }

    /// <summary>The players `host` banned that still have an account: user id and ban time, the latest first.</summary>
    public List<(long Account, long Ts)> GameBansOf(long host)
    {
        using var con = Open();
        return [.. con.Rows($"SELECT b.banned_id, b.ts FROM host_bans b JOIN accounts a ON a.id = b.banned_id AND a.banned <> {AccountDeletes.Flag} AND NOT {Locks.Of()} WHERE b.host_id = ? ORDER BY b.ts DESC, b.banned_id", host).Select(r => ((long)r[0], (long)r[1]))];
    }

    /// <summary>The account that now holds the profile of the old user id `uid` (inside the caller's transaction): the account with that id (it kept its own, or took the
    /// zip's), else the account a zip of that user id was restored onto (`restored_ids`; it proves more than the archive), else the account of the first restored claim
    /// of that archived user id. Null while none does. `State.HoldersOf` (the inbox) repeats this order in one SQL query for a whole list: change both together.
    /// `import backup --account` onto an account with another user id writes no `restored_ids` row, so friends naming the old id are not connected until that profile has an account of its own.
    /// A zip approved for another account after someone claimed the profile makes the zip's account the holder for edges made from then on; friends the claimant has stay with the claimant (nothing moves back).</summary>
    public static long? Holder(Db con, long uid) =>
        (con.Scalar("SELECT id FROM accounts WHERE id = ?", uid) as long?)
        ?? (con.Scalar("SELECT account_id FROM restored_ids WHERE user_id = ?", uid) as long?)
        ?? (con.Scalar("SELECT account_id FROM claims WHERE archived_uid = ? AND state = 'restored' ORDER BY id LIMIT 1", uid) as long?);

    /// <summary>A restore's edge (inside its transaction), each end as the account that holds that user id now (<see cref="Holder"/>; an id nobody holds yet stays as it is, and
    /// <see cref="ReconnectFriends"/> moves it later): a `friend` edge replaces a request of the same direction; any other edge the pair has already stays.
    /// Known: a friendship removed here comes back with the next restore of a backup whose friend list holds it.</summary>
    public static void RestoreFriendEdge(Db con, long id, long other, string state)
    {
        (id, other) = (Holder(con, id) ?? id, Holder(con, other) ?? other);
        if (id > 0 && other > 0 && id != other)
            con.Exec("INSERT INTO friends (account_id, other_id, state) VALUES (?, ?, ?)"
                     + " ON CONFLICT (account_id, other_id) DO UPDATE SET state = excluded.state WHERE excluded.state = 'friend'", id, other, state);
    }

    /// <summary>The edges that still name the old user id `uid`, which no account has, name the account that holds its profile now, if one does (inside the caller's transaction):
    /// an edge saved before that profile was claimed or restored here connects once it is. Idempotent.</summary>
    public static void ReconnectFriends(Db con, long uid)
    {
        if (Holder(con, uid) is not { } holder || holder == uid) return;
        foreach (var e in con.Rows("SELECT account_id, other_id, state FROM friends WHERE account_id = ?1 OR other_id = ?1", uid))
        {
            con.Exec("DELETE FROM friends WHERE account_id = ? AND other_id = ?", e[0], e[1]);  // the old edge goes, so a friendship removed here is not made again by the next start
            RestoreFriendEdge(con, (long)e[0], (long)e[1], (string)e[2]);
        }
    }

    /// <summary>The Steam id the account signed in with; null when it has none.</summary>
    public string? SteamId64(long id)
    {
        using var con = Open();
        return con.Scalar("SELECT steam_id64 FROM accounts WHERE id = ?", id) as string;
    }

    /// <summary>The connect reply's `account` object of an account, naming its current handle (`accounts.handle`).</summary>
    public JsonObject AccountJson(long id) => FindAccountJson(id) ?? throw new InvalidOperationException($"no account {id}");

    /// <summary><see cref="AccountJson"/>, null when the account does not exist (a session that outlived its account).</summary>
    public JsonObject? FindAccountJson(long id)
    {
        using var con = Open();
        if (con.Rows("SELECT account, handle FROM accounts WHERE id = ?", id).SingleOrDefault() is not { } row) return null;
        var account = JsonNode.Parse((string)row[0])!.AsObject();
        Retitle(account, (string)row[1]);  // the column is the handle; the stored object may be older (a hand edit of the column)
        return account;
    }

    /// <summary>The account's place on the hunterscore board among the accounts not banned, except `excluded`: 1 for the highest;
    /// equal hunterscores are numbered in account id order (a missing hunterscore is 0).</summary>
    public long Rank(long id, long? excluded = null, long? viewer = null)
    {
        using var con = Open();
        var (theirs, mine) = (ScoreSql("o", viewer), ScoreSql("a", viewer));
        return (long)con.Scalar("SELECT 1 + COUNT(*) FROM accounts o JOIN accounts a ON a.id = ?1"
                                + " WHERE o.banned = 0 AND o.id IS NOT ?2 AND o.id <> a.id"
                                + $" AND ({theirs} > {mine} OR ({theirs} = {mine} AND o.id < a.id))",
                                id, excluded)!;
    }

    /// <summary>Rows of the hunterscore board (the order of Rank) from `offset`, at most `limit`.</summary>
    public List<(long Rank, long Id, string Handle, long Hunterscore)> Board(long? excluded, int offset, int limit, long? viewer = null)
    {
        using var con = Open();
        return con.Rows($"SELECT id, handle, {ScoreSql("accounts", viewer)} AS hs FROM accounts"
                        + " WHERE banned = 0 AND id IS NOT ? ORDER BY hs DESC, id LIMIT ? OFFSET ?", excluded, limit, offset)
            .Select((r, i) => (offset + i + 1L, (long)r[0], (string)r[1], Convert.ToInt64(r[2]))).ToList();
    }

    /// <summary>The account's `avatar_url`; null when it has none.</summary>
    public string? AvatarUrl(long id)
    {
        using var con = Open();
        return con.Scalar("SELECT json_extract(account, '$.avatar_url') FROM accounts WHERE id = ?", id) as string;
    }

    /// <summary>The user id of the archived profile the account claimed and had restored; null for none.</summary>
    public long? ArchivedUid(long id)
    {
        using var con = Open();
        return con.Scalar("SELECT archived_uid FROM claims WHERE account_id = ? AND state = 'restored'", id) as long?;
    }

    /// <summary>The id of every account.</summary>
    public List<long> AccountIds()
    {
        using var con = Open();
        return [.. con.Rows("SELECT id FROM accounts").Select(r => (long)r[0])];
    }

    /// <summary>The `avatar_url` of every account that has one, by user id.</summary>
    public List<(long Id, string Url)> AvatarUrls()
    {
        using var con = Open();
        return [.. con.Rows("SELECT id, json_extract(account, '$.avatar_url') FROM accounts WHERE json_extract(account, '$.avatar_url') IS NOT NULL").Select(r => ((long)r[0], (string)r[1]))];
    }

    /// <summary>Point the account's picture at `url`: its `avatar_url` and the `avatar` of its restored profile. A `face` also sets the account's `face` and its `avatar` and `avatar_id` (the last two where it has them: the `picture`, else the face), as a restore does; a `gender` sets the account's `gender`.</summary>
    public void SetAvatar(long id, string url, long? face, long? gender = null, long? picture = null)
    {
        using (var con = Open())
        {
            con.Exec("UPDATE accounts SET account = json_set(account, '$.avatar_url', ?) WHERE id = ?", url, id);
            if (face is { } f)
                con.Exec("UPDATE accounts SET account = json_replace(json_set(account, '$.face', ?1), '$.avatar', ?3, '$.avatar_id', ?3) WHERE id = ?2", f, id, picture ?? f);
            if (gender is { } g)
                con.Exec("UPDATE accounts SET account = json_set(account, '$.gender', ?) WHERE id = ?", g, id);
        }
        using var mine = Open(id);
        mine.Exec("UPDATE profile SET body = json_set(body, '$.avatar', ?) WHERE account_id = $a", url);
        if (gender is { } g2)
            mine.Exec("UPDATE profile SET body = json_set(body, '$.gender', ?) WHERE account_id = $a", g2);
    }

    /// <summary>Every account's `avatar_url`, `face` and `gender` (null where it has none), by user id.</summary>
    public List<(long Id, string? Url, long? Face, long? Gender)> FacesAndGenders()
    {
        using var con = Open();
        return [.. con.Rows("SELECT id, json_extract(account, '$.avatar_url'), json_extract(account, '$.face'), json_extract(account, '$.gender') FROM accounts").Select(r => ((long)r[0], r[1] as string, r[2] as long?, r[3] as long?))];
    }

    /// <summary>Set the account's `face` and `gender` (and the restored profile's `gender`).</summary>
    public void SetFaceAndGender(long id, long face, long gender)
    {
        using (var con = Open())
            con.Exec("UPDATE accounts SET account = json_set(account, '$.face', ?, '$.gender', ?) WHERE id = ?", face, gender, id);
        using var mine = Open(id);
        mine.Exec("UPDATE profile SET body = json_set(body, '$.gender', ?) WHERE account_id = $a", gender);
    }

    /// <summary>Set the account's body: `gender` and `face`, `avatar` and `avatar_id` (where it has them, as a restore writes them) and the restored profile's `gender`; the picture address stays.</summary>
    public void SetBody(long id, long face, long gender)
    {
        using (var con = Open())
            con.Exec("UPDATE accounts SET account = json_replace(json_set(account, '$.face', ?1, '$.gender', ?2), '$.avatar', ?1, '$.avatar_id', ?1) WHERE id = ?3", face, gender, id);
        using var mine = Open(id);
        mine.Exec("UPDATE profile SET body = json_set(body, '$.gender', ?) WHERE account_id = $a", gender);
    }

    /// <summary>The accounts of a claim `restored` with `gender` 0 or none that never restored a zip (an audit row of another zip than an archive claim's, a `merge` apart): id, `avatar_url` and `face`.</summary>
    public List<(long Id, string? Url, long? Face)> ArchiveFemaleBodies()
    {
        List<(long Id, string? Url, long? Face)> rows;
        using (var con = Open())
            rows = [.. con.Rows("SELECT a.id, json_extract(a.account, '$.avatar_url'), json_extract(a.account, '$.face') FROM accounts a JOIN claims c ON c.account_id = a.id "
                                + "WHERE c.state = 'restored' AND COALESCE(json_extract(a.account, '$.gender'), 0) = 0 ORDER BY a.id").Select(r => ((long)r[0], r[1] as string, r[2] as long?))];
        return [.. rows.Where(r =>
        {
            using var mine = Open(r.Id);
            return mine.Scalar("SELECT 1 FROM restore_audit WHERE account_id = $a AND zip_sha256 NOT LIKE 'archive:%' AND mode <> 'merge'") is null;
        })];
    }

    /// <summary>Set the account's `gender` when it differs and the account never restored anything (no restored id, no restore audit, no claim); true when it changed.</summary>
    public bool FixGenderUnlessRestored(long id, long gender)
    {
        using var con = Open();
        if (con.Scalar("SELECT 1 FROM accounts WHERE id = ? AND json_extract(account, '$.gender') IS NOT ?", id, gender) is null
            || con.Scalar("SELECT 1 FROM restored_ids WHERE account_id = ? UNION ALL SELECT 1 FROM claims WHERE account_id = ?", id, id) is not null) return false;
        using (var mine = Open(id))
            if (mine.Scalar("SELECT 1 FROM restore_audit WHERE account_id = $a") is not null) return false;
        return con.Exec("UPDATE accounts SET account = json_set(account, '$.gender', ?) WHERE id = ?", gender, id) > 0;
    }

    /// <summary>The minigames' boards by kind: the game id of heartbeat event 17 (<see cref="RestoredReads.BestScore"/>).</summary>
    public static readonly IReadOnlyDictionary<string, long> GameIds =
        System.Collections.Frozen.FrozenDictionary.ToFrozenDictionary(new Dictionary<string, long> { ["lanebandit"] = 1, ["bustthrough"] = 0 });

    /// <summary>A minigame's whole board (a kind of <see cref="GameIds"/>): the accounts with a score above 0, highest first, equal scores in account id order; the caller pages it.
    /// ponytail: statistics is a per-player table, so each account is read on its own connection (Db refuses a cross-account read); two queries per account
    /// on every page view, fine for the accounts of a community server. Copy the scores to the accounts row if that gets slow.</summary>
    public List<(long Id, string Handle, long Score)> GameBoard(string kind, long? excluded)
    {
        var game = GameIds[kind];
        List<(long Id, string Handle)> accounts;
        using (var con = Open())
            accounts = [.. con.Rows("SELECT id, handle FROM accounts WHERE banned = 0 AND id IS NOT ? ORDER BY id", excluded).Select(r => ((long)r[0], (string)r[1]))];
        var scored = new List<(long Id, string Handle, long Score)>();
        foreach (var (id, handle) in accounts)
        {
            using var con = Open(id);
            if (RestoredReads.BestScore(con, game) is { } score and > 0)
                scored.Add((id, handle, score));
        }
        return [.. scored.OrderByDescending(s => s.Score)];  // a stable sort: equal scores keep the account id order
    }

    /// <summary>An account on the boards and the profile pages, by user id (a long) or handle (a string, any case); null when
    /// unknown, banned or `excluded`.</summary>
    public long? Listed(object idOrHandle, long? excluded)
    {
        using var con = Open();
        return con.Scalar($"SELECT id FROM accounts WHERE {(idOrHandle is long ? "id" : "handle")} = ? AND banned = 0 AND id IS NOT ?", idOrHandle, excluded) as long?;
    }

    /// <summary>Is the account banned or locked (the flag, or the lock row a ban on top of the lock leaves): every read of the others leaves it out (one that does not exist is not hidden: it has nothing to show).</summary>
    public bool Hidden(long id)
    {
        using var con = Open();
        return con.Scalar($"SELECT 1 FROM accounts a WHERE a.id = ? AND (a.banned <> 0 OR {Locks.Of()})", id) is not null;
    }

    /// <summary>The accounts of <paramref name="ids"/> that are <see cref="Hidden"/>, in one read.</summary>
    public HashSet<long> HiddenAmong(IEnumerable<long> ids)
    {
        using var con = Open();
        return [.. con.Rows($"SELECT a.id FROM accounts a WHERE (a.banned <> 0 OR {Locks.Of()}) AND a.id IN ({string.Join(',', ids.Distinct())})").Select(r => (long)r[0]!)];  // account ids are numbers
    }

    /// <summary>The accounts whose handle contains the text (any case), the exact handle first, then by handle, at most `limit`; never `self`, a banned one or `excluded`.</summary>
    public List<long> SearchHandles(string text, long self, long? excluded, int limit)
    {
        using var con = Open();
        return [.. con.Rows("SELECT id FROM accounts WHERE banned = 0 AND id <> ?1 AND id IS NOT ?2 AND instr(lower(handle), lower(?3)) > 0 ORDER BY lower(handle) = lower(?3) DESC, handle COLLATE NOCASE LIMIT ?4",
                            self, excluded, text, limit).Select(r => (long)r[0])];
    }

    /// <summary>Add an account and, in the same transaction, let seed fill its rows (the server's starting data, or an
    /// importer's). id is the game's user id; account is the connect reply's `account` object. Throws when the id,
    /// the handle or the Steam id is taken. startKit is the version of the start kit the seed gives (`accounts.start_kit`).</summary>
    public void CreateAccount(long id, string handle, JsonObject account, string? steamId64 = null, Action<Db>? seed = null, long startKit = 1)
    {
        using var con = Open(id);
        con.Begin();
        // a locked Steam id's new account is locked from its first row (no sign-in makes one, but an operator's import may)
        con.Exec($"INSERT INTO accounts (id, steam_id64, handle, created_ts, start_kit, account, banned) VALUES (?, ?, ?, ?, ?, ?, CASE WHEN ? IN (SELECT steam_id64 FROM locked_accounts) THEN {Locks.Flag} ELSE 0 END)",
                 id, steamId64, handle, Now(), startKit, Py.Dumps(account), steamId64);
        if (steamId64 is not null) Decisions.Appeared(con, this, steamId64);
        seed?.Invoke(con);
        con.Commit();
    }

    // ---- tokens

    /// <summary>A new token for the account (the game's session, an API access token, a JWT: all the same here). The
    /// database keeps only its hash, so this is the one time anyone sees it. lifetime null: it never expires. prefix:
    /// text in front of the random part (a JWT's header and payload). launch, idle: see <see cref="AddToken"/>.</summary>
    public string CreateToken(long accountId, TimeSpan? lifetime = null, string prefix = "", string? launch = null, TimeSpan? idle = null) =>
        CreateTokenUnder(null, accountId, lifetime, prefix, launch, idle)!;

    /// <summary><see cref="CreateToken"/> kept only while <paramref name="under"/> is valid (<see cref="AddTokenUnder"/>); null when it is gone (null <paramref name="under"/>: always kept).</summary>
    public string? CreateTokenUnder(Credential? under, long accountId, TimeSpan? lifetime = null, string prefix = "", string? launch = null, TimeSpan? idle = null)
    {
        var token = prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(20));  // 40 hex, the shape of the game's session
        return AddTokenUnder(under, token, accountId, lifetime, launch, idle) ? token : null;
    }

    /// <summary>Keep a token somebody else built (a signed JWT); returns it. <paramref name="launch"/> is the <see cref="NewLaunch"/> id of the game start the token belongs to. <paramref name="idle"/> makes it a refresh token:
    /// it ends after that long without a use (<see cref="UseRefreshToken"/>), or at its lifetime when that comes first.</summary>
    public string AddToken(string token, long accountId, TimeSpan? lifetime = null, string? launch = null, TimeSpan? idle = null)
    {
        AddTokenUnder(null, token, accountId, lifetime, launch, idle);
        return token;
    }

    /// <summary>The credential a game token is issued under: a token of `tokens` (the refresh token, the game's session) or a cookie session of `web_sessions`, by its hash.</summary>
    public readonly record struct Credential(bool WebSession, string Hash)
    {
        public static Credential OfToken(string token) => new(false, Store.Hash(token));
        public static Credential OfCookie(string cookie) => new(true, Store.Hash(cookie));
    }

    /// <summary><see cref="AddToken"/>, but only while <paramref name="under"/> is still valid, checked by the INSERT itself: SQLite takes the write lock before the statement reads, so the check and the write are one step against every other writer
    /// (Sign out everywhere ends the credential and every token of the account in one transaction, from this process or the command line's: one that commits first leaves nothing written here, one that commits after deletes it). False: nothing was kept.</summary>
    public bool AddTokenUnder(Credential? under, string token, long accountId, TimeSpan? lifetime = null, string? launch = null, TimeSpan? idle = null)
    {
        var now = Now();
        using var con = Open();
        long? expires = lifetime is { } l ? now + (long)Math.Min(l.TotalSeconds, idle?.TotalSeconds ?? double.MaxValue) : idle is { } i ? now + (long)i.TotalSeconds : null;
        if (launch is not null && LaunchDeadline(con, accountId, launch) is { } deadline)
            expires = Math.Min(expires ?? deadline, deadline);  // no token outlives its launch's 7 days, whenever it was made (a refresh token, a hunt's session in a game that has run for days): the run's first rows end last, so its deadline never moves
        // nothing is kept for a locked account: a credential made in a race with the lock would come alive at the unlock
        var check = $" WHERE NOT EXISTS (SELECT 1 FROM accounts a WHERE a.id = ?2 AND {Locks.Of()})" + (under is { } c ? $" AND EXISTS (SELECT 1 FROM {(c.WebSession ? "web_sessions" : "tokens")} WHERE hash = ?7 AND account_id = ?2 AND (expires_ts IS NULL OR expires_ts > ?3))" : "");
        return con.Exec($"INSERT INTO tokens (hash, account_id, created_ts, expires_ts, launch, idle_s) SELECT ?1, ?2, ?3, ?4, ?5, ?6{check}",
                        Hash(token), accountId, now, expires, launch, idle is { } w ? (long)w.TotalSeconds : null, under?.Hash) > 0;
    }

    /// <summary>When a launch ends for good: <see cref="Lifetimes.Refresh"/> after its oldest token was made (null: no token of it yet).</summary>
    public long? LaunchDeadline(long account, string launch)
    {
        using var con = Open();
        return LaunchDeadline(con, account, launch);
    }

    /// <summary>A converted launch (`&lt;account&gt;-&lt;first creation&gt;`) carries its start in its name, so no purge moves its deadline; another launch's start is its oldest token (its session, which lasts the 7 days).</summary>
    static long? LaunchDeadline(Db con, long account, string launch) =>
        (launch.IndexOf('-') is var dash and > 0 ? long.Parse(launch[(dash + 1)..]) : con.Scalar("SELECT MIN(created_ts) FROM tokens WHERE account_id = ? AND launch = ?", account, launch) as long?) is { } start
            ? start + (long)Lifetimes.Refresh.TotalSeconds : null;

    /// <summary>The id of one start of the game (a launch URL, Launch/start, start_mp, join): its session, access and refresh tokens carry it in `tokens.launch`.</summary>
    public static string NewLaunch() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    /// <summary>Put a launch on a session token made before the launch was known (a multiplayer start makes the session first); one that has a launch keeps it.</summary>
    public void SetLaunch(string token, string launch)
    {
        using var con = Open();
        con.Begin();
        if (con.Scalar("SELECT account_id FROM tokens WHERE hash = ? AND launch IS NULL", Hash(token)) is long account)  // its end is the launch's at the latest, as AddTokenUnder's
            con.Exec("UPDATE tokens SET launch = ?2, expires_ts = CASE WHEN ?3 IS NULL THEN expires_ts ELSE MIN(COALESCE(expires_ts, ?3), ?3) END WHERE hash = ?1", Hash(token), launch, LaunchDeadline(con, account, launch));
        con.Commit();
    }

    // ---- tutorials: the mark is on the start's session token, so it outlives a restart and goes with the token (no token of its launch lasts longer). It speaks for the whole launch: the game's pages move items with
    // the launch's access token, not with its session. A game has one launch and cannot start a hunt by itself; a start made with its token all the same ends the mark (EndTutorial)

    /// <summary>Make <paramref name="session"/> the session of a start of the catalogue's tutorial <paramref name="tutorial"/>.</summary>
    public void SetTutorial(string session, long tutorial)
    {
        using var con = Open();
        con.Exec("UPDATE tokens SET tutorial = ? WHERE hash = ?", tutorial, Hash(session));
    }

    /// <summary>The tutorial <paramref name="session"/> was started for, else null.</summary>
    public long? TutorialOf(string session)
    {
        using var con = Open();
        return con.Scalar("SELECT tutorial FROM tokens WHERE hash = ?", Hash(session)) as long?;
    }

    /// <summary>Whether the launch of <paramref name="token"/> is a tutorial's; null when it names no launch (no token, a web session, a token made for none).</summary>
    public bool? InTutorial(Credential? token)
    {
        if (token is not { WebSession: false } game) return null;
        using var con = Open();
        return con.Scalar("SELECT EXISTS (SELECT 1 FROM tokens m WHERE m.account_id = t.account_id AND m.launch = t.launch AND m.tutorial IS NOT NULL) FROM tokens t WHERE t.hash = ? AND t.launch IS NOT NULL",
            game.Hash) is long marked ? marked != 0 : null;
    }

    /// <summary>A hunt started with <paramref name="token"/> shares its launch: that launch is a tutorial's no more.</summary>
    public void EndTutorial(Credential? token)
    {
        if (token is not { WebSession: false } game) return;
        using var con = Open();
        con.Exec("UPDATE tokens SET tutorial = NULL WHERE tutorial IS NOT NULL AND (account_id, launch) IN (SELECT account_id, launch FROM tokens WHERE hash = ?)", game.Hash);
    }

    // ---- range sessions (RangeSession.cs, #2574): the mark is on the launch's session token, so it outlives a restart and goes with the token; the launch is at the range as long as it lives

    // the marked launches, so a server with no range session reads nothing per request
    ConcurrentDictionary<string, byte>? rangeLaunches;

    ConcurrentDictionary<string, byte> RangeLaunches => LazyInitializer.EnsureInitialized(ref rangeLaunches, () =>
    {
        using var con = Open();
        return new(con.Rows("SELECT launch FROM tokens WHERE range_session IS NOT NULL AND launch IS NOT NULL").Select(r => KeyValuePair.Create((string)r[0], (byte)0)));
    });

    /// <summary>Make the launch of <paramref name="session"/> a range session.</summary>
    public void SetRangeSession(string session)
    {
        using var con = Open();
        con.Exec("UPDATE tokens SET range_session = 1 WHERE hash = ?", Hash(session));
        if (con.Scalar("SELECT launch FROM tokens WHERE hash = ?", Hash(session)) is string launch)
            RangeLaunches[launch] = 0;
    }

    /// <summary>Whether nothing a request with these tokens sends may be kept: the launch of the first token that resolves (the one the handlers take) is a range session.</summary>
    public bool InRange(IEnumerable<string> tokens)
    {
        if (RangeLaunches.IsEmpty || !tokens.Any()) return false;
        using var con = Open();
        foreach (var token in tokens)
            if (con.Rows("SELECT t.launch FROM tokens t JOIN accounts a ON a.id = t.account_id WHERE t.hash = ? AND (t.expires_ts IS NULL OR t.expires_ts > ?) AND a.banned = 0", Hash(token), Now()) is [var row])
                return row[0] is string launch && RangeLaunches.ContainsKey(launch);
        return false;
    }

    /// <summary>Whether the launch of <paramref name="token"/> is a range session, read on <paramref name="con"/>.</summary>
    public bool IsRangeLaunch(Db con, string token) =>
        !RangeLaunches.IsEmpty && con.Scalar("SELECT launch FROM tokens WHERE hash = ?", Hash(token)) is string launch && RangeLaunches.ContainsKey(launch);

    /// <summary>Forget the range launches that have no token left to use (the server's timer): with none left, no request reads for them again.</summary>
    public void ForgetRangeLaunches()
    {
        if (RangeLaunches.IsEmpty) return;
        var known = RangeLaunches.Keys.ToArray();  // taken before the read: a session started meanwhile is not forgotten
        using var con = Open();
        var live = con.Rows("SELECT DISTINCT s.launch FROM tokens s JOIN tokens t ON t.account_id = s.account_id AND t.launch = s.launch WHERE s.range_session IS NOT NULL AND (t.expires_ts IS NULL OR t.expires_ts > ?)", Now())
            .Select(r => (string)r[0]).ToHashSet();
        foreach (var launch in known)
            if (!live.Contains(launch))
                RangeLaunches.TryRemove(launch, out _);
    }

    /// <summary>The range sessions whose tokens still work, oldest first: the account, its handle and when the game was started.</summary>
    public List<(long Account, string Handle, double Since)> RangeSessions()
    {
        using var con = Open();
        return con.Rows("SELECT s.account_id, a.handle, MIN(t.created_ts) FROM tokens s JOIN accounts a ON a.id = s.account_id JOIN tokens t ON t.account_id = s.account_id AND t.launch = s.launch"
                        + " WHERE s.range_session IS NOT NULL AND (t.expires_ts IS NULL OR t.expires_ts > ?) GROUP BY s.account_id, s.launch ORDER BY 3", Now())
            .Select(r => ((long)r[0], (string)r[1], Convert.ToDouble(r[2]))).ToList();
    }

    /// <summary>End every range session: every token of its launch is deleted, so its game is signed out. The number of sessions ended.</summary>
    public int EndRangeSessions()
    {
        var ended = RangeSessions().Count;
        using var con = Open();
        con.Exec("DELETE FROM tokens WHERE (account_id, launch) IN (SELECT account_id, launch FROM tokens WHERE range_session IS NOT NULL)");
        return ended;
    }

    /// <summary>The launch of a token (null: it has none).</summary>
    public string? LaunchOf(string token)
    {
        using var con = Open();
        return con.Scalar("SELECT launch FROM tokens WHERE hash = ?", Hash(token)) as string;
    }

    /// <summary>Whether <paramref name="token"/> is a live token of <paramref name="account"/> whose launch is the account's latest, read on <paramref name="con"/> (the caller's transaction). Launches are ordered by their start, the oldest token of each, so a renewal of an older launch's token never makes it the latest.</summary>
    public bool IsLatestLaunch(Db con, long account, string token)
    {
        var launch = con.Scalar("SELECT t.launch FROM tokens t JOIN accounts a ON a.id = t.account_id WHERE t.hash = ? AND t.account_id = ? AND (t.expires_ts IS NULL OR t.expires_ts > ?) AND a.banned = 0", Hash(token), account, Now()) as string;
        // a launch with no token left to use is not the latest, whether or not a purge has deleted its rows yet; the order is still of each launch's first token
        return launch is not null && launch == con.Scalar("SELECT launch FROM tokens WHERE account_id = ? AND launch IS NOT NULL GROUP BY launch HAVING MAX(expires_ts IS NULL OR expires_ts > ?)"
                                                          + " ORDER BY MIN(created_ts) DESC, MIN(rowid) DESC LIMIT 1", account, Now()) as string;
    }

    /// <summary>The launch of a game token credential (null: none, a cookie session, or no credential).</summary>
    public string? LaunchOf(Credential? under)
    {
        if (under is not { WebSession: false } token) return null;
        using var con = Open();
        return con.Scalar("SELECT launch FROM tokens WHERE hash = ?", token.Hash) as string;
    }

    /// <summary>The game presents a refresh token (a refresh JWT, an `r` token): its account, launch (null: a token that has none, the photo uploader's before it carries its session's and a local server's first; one is never made up here) and creation time when it is live, else null.
    /// A live one stays live for another <see cref="Lifetimes.RefreshIdle"/> (its own idle time), and never past the earlier of its own creation plus <see cref="Lifetimes.Refresh"/> and its launch's deadline (<see cref="LaunchDeadline"/>: <see cref="Lifetimes.Refresh"/> after the
    /// launch's oldest token, or after the token's own creation when it has no launch): a token not used for the idle time, or past the deadline, is refused whatever its row says (#1764). A banned account's token is refused.
    /// Returns the deadline as the last member.</summary>
    public (long Account, string? Launch, long Deadline)? UseRefreshToken(string token)
    {
        using var con = Open();
        var (now, hash, max) = (Now(), Hash(token), (long)Lifetimes.Refresh.TotalSeconds);
        const string Deadline = "(MIN(created_ts, CASE WHEN launch LIKE '%-%' THEN CAST(substr(launch, instr(launch, '-') + 1) AS INTEGER)"
                                + " ELSE COALESCE((SELECT MIN(t2.created_ts) FROM tokens t2 WHERE t2.account_id = tokens.account_id AND t2.launch = tokens.launch), created_ts) END) + ?3)";
        con.Begin();  // the update and the read are one step: a Sign out everywhere cannot delete the row between them
        if (con.Exec($"UPDATE tokens SET idle_s = COALESCE(idle_s, ?2), expires_ts = MIN(?1 + COALESCE(idle_s, ?2), {Deadline})"
                     + $" WHERE hash = ?4 AND expires_ts > ?1 AND {Deadline} > ?1 AND EXISTS (SELECT 1 FROM accounts WHERE id = account_id AND banned = 0)",
                     now, (long)Lifetimes.RefreshIdle.TotalSeconds, max, hash) == 0)
        {
            con.Rollback();
            return null;
        }
        var row = con.Rows($"SELECT account_id, launch, {Deadline.Replace("?3", "?1")} FROM tokens WHERE hash = ?2", max, hash)[0];
        con.Commit();
        return ((long)row[0], row[1] as string, (long)row[2]);
    }

    /// <summary>The refresh tokens that an older server made (30 days, no launch, no idle limit) get this server's rules once (#1764, at start-up). They are grouped into launches (the tokens of one account no more than
    /// <see cref="LegacyLaunchGap"/> seconds apart: the game asked for a new one every 15 minutes at most; two starts in a row may be one group) named `&lt;account&gt;-&lt;start&gt;` (the group's first token, or 2 days before its newest when the group is longer: <see cref="LegacyLongestLaunch"/>), and every token of a group
    /// ends at the earliest of <see cref="Lifetimes.RefreshIdle"/> after now, its own creation plus <see cref="Lifetimes.Refresh"/> and the launch's start plus <see cref="Lifetimes.Refresh"/> (the launch's deadline, which the launch's name carries, so no purge moves it). Nothing is deleted by guesswork:
    /// a token that no game uses ends within a day and <see cref="PurgeExpired"/> takes it, a token a game uses slides on, never past its own 7 days; only a token past its own 7 days or of a launch past its 7 days is deleted here. A second call converts nothing. Returns the counts deleted and live.</summary>
    public (long Deleted, long Kept) RetireLegacyRefresh(long? at = null)
    {
        using var con = Open();
        var (now, max, idle) = (at ?? Now(), (long)Lifetimes.Refresh.TotalSeconds, (long)Lifetimes.RefreshIdle.TotalSeconds);
        con.Begin();
        con.Exec("""
            WITH t AS (SELECT hash, account_id, created_ts, COALESCE(created_ts - LAG(created_ts) OVER w > ?1, 1) AS fresh FROM tokens
                       WHERE idle_s IS NULL AND launch IS NULL AND expires_ts - created_ts = ?2 WINDOW w AS (PARTITION BY account_id ORDER BY created_ts, hash)),
                 r AS (SELECT hash, account_id, created_ts, SUM(fresh) OVER (PARTITION BY account_id ORDER BY created_ts, hash) AS run FROM t),
                 g AS (SELECT hash, account_id, MIN(created_ts) OVER (PARTITION BY account_id, run) AS first, MAX(created_ts) OVER (PARTITION BY account_id, run) AS newest FROM r),
                 l AS (SELECT hash, account_id, MAX(first, newest - ?6) AS start FROM g)
            UPDATE tokens SET launch = l.account_id || '-' || l.start, idle_s = ?3, expires_ts = MIN(created_ts + ?4, l.start + ?4, ?5 + ?3) FROM l WHERE tokens.hash = l.hash
            """, LegacyLaunchGap, LegacyRefreshLife, idle, max, now, LegacyLongestLaunch);
        var deleted = con.Exec("DELETE FROM tokens WHERE idle_s IS NOT NULL AND launch LIKE '%-%' AND expires_ts <= ?", now);  // a token over 7 days old, or of a launch that started over 7 days ago
        var kept = (long)con.Scalar("SELECT COUNT(*) FROM tokens WHERE idle_s IS NOT NULL AND expires_ts > ?", now)!;
        con.Commit();
        return (deleted, kept);
    }

    /// <summary>What an older server gave a refresh token: 30 days from its creation, the one lifetime nothing else in `tokens` has.</summary>
    const long LegacyRefreshLife = 30 * 86400L;

    /// <summary>The longest a launch can have run before its newest token, with a margin (the longest hunt in 30 days was 38.7 hours): a group of old tokens that spans more (back-to-back starts that merged) takes its start as this long before its newest token, so a game still running is never given a deadline that has passed.</summary>
    const long LegacyLongestLaunch = 2 * 86400L;

    /// <summary>Seconds between two refresh tokens of one account still counted as one launch (<see cref="RetireLegacyRefresh"/>): the game asked every 10 to 15 minutes while it ran.</summary>
    const long LegacyLaunchGap = 1800;

    /// <summary>Drop one token (a launch that could not be finished).</summary>
    public void DeleteToken(string token)
    {
        using var con = Open();
        con.Exec("DELETE FROM tokens WHERE hash = ?", Hash(token));
    }

    /// <summary>The HMAC key of the JWTs (HS256): 32 random bytes in a file beside the database, made on first use. The
    /// client never checks a signature; the server does when a refresh token comes back.
    /// Keep `&lt;db&gt;.jwtkey` with the database: it also keys every stored photo's file name, the stored Discord tokens (sealed) and the paid-reward ledgers. A missing file is made again silently; then photo
    /// addresses are lost, Discord tokens unreadable (players link again) and rewards of deleted accounts could be paid twice. Where stored anti-cheat decisions need the lost key, none is made: the server does
    /// not start (<see cref="Decisions.CheckKey"/>). `backup` does not copy it, so that a copy of the database holds no readable token: copy it off the host by hand.</summary>
    public byte[] JwtKey
    {
        get
        {
            if (jwtKey is { } known) return known;
            lock (keyGate)
            {
                if (!File.Exists(KeyFile))
                {
                    Decisions.RequireNoneStored(this);  // a new key would name none of the anti-cheat decisions' values
                    File.WriteAllBytes(KeyFile, RandomNumberGenerator.GetBytes(32));
                }
                return jwtKey = File.ReadAllBytes(KeyFile);
            }
        }
    }

    volatile byte[]? jwtKey;
    readonly Lock keyGate = new();

    /// <summary>The account a token belongs to; null when it is unknown, expired or its account is banned.</summary>
    public long? ResolveToken(string token)
    {
        using var con = Open();
        return con.Scalar("SELECT t.account_id FROM tokens t JOIN accounts a ON a.id = t.account_id"
                          + " WHERE t.hash = ? AND (t.expires_ts IS NULL OR t.expires_ts > ?) AND a.banned = 0",
                          Hash(token), Now()) as long?;
    }

    /// <summary>The account and the launch of a token that resolves (<see cref="ResolveToken"/>); null when it does not. One row, so the launch is the winning token's own.</summary>
    public (long Account, string? Launch)? ResolveTokenWithLaunch(string token)
    {
        using var con = Open();
        return con.Rows("SELECT t.account_id, t.launch FROM tokens t JOIN accounts a ON a.id = t.account_id"
                        + " WHERE t.hash = ? AND (t.expires_ts IS NULL OR t.expires_ts > ?) AND a.banned = 0", Hash(token), Now()) is [var row, ..] ? ((long)row[0], row[1] as string) : null;
    }

    // ---- web sessions (the cookie of the website and of the start page)
    // A table of their own, not `tokens`, on purpose: a cookie is never a game token, and a game token (a launch URL carries some) never a cookie.

    /// <summary>Seconds a session's `last_ts` may lag: a session in use writes once in this time, and its expiry moves with it (<see cref="Lifetimes.Cookie"/> after the last write: a session slides).</summary>
    public const int SlideSeconds = 600;

    /// <summary>A new session cookie. <paramref name="kind"/> says who asked (`web`, `app` or `link`; null only for a test's bare session), <paramref name="label"/> the launcher's version when the creating request was the launcher's,
    /// <paramref name="launcher"/> that it was (rule D, <see cref="SessionGuard"/>), <paramref name="keyJkt"/> and <paramref name="keyKind"/> the device key it is bound to (<see cref="DeviceKeys"/>; null: unbound), whose `devices` row
    /// is written in the same transaction (the hourly purge never sees the binding without it). <paramref name="shownJkt"/>: a key the request showed and the session is not bound to (`session_bind: off`); nothing is kept when either key
    /// is banned (<see cref="DeviceBans"/>).</summary>
    public string CreateWebSession(long accountId, TimeSpan lifetime, string? kind = null, string? label = null, bool launcher = false, string? keyJkt = null, string? keyKind = null, string? shownJkt = null)
    {
        var cookie = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var now = Now();
        using var con = Open();
        con.Begin();
        try
        {
            // a locked account's session is not kept (the cookie then resolves to nothing): one made in a race with the lock would come alive at the unlock. Nor one on a banned PC (a race with `ban-device`)
            var kept = con.Exec($"INSERT INTO web_sessions (hash, account_id, expires_ts, kind, label, launcher, created_ts, last_ts, key_jkt, key_kind) SELECT ?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10 WHERE NOT EXISTS (SELECT 1 FROM accounts a WHERE a.id = ?2 AND {Locks.Of()}) AND NOT EXISTS (SELECT 1 FROM banned_devices WHERE key_jkt IN (?9, ?11))",
                                Hash(cookie), accountId, now + (long)lifetime.TotalSeconds, kind, label, launcher ? 1 : 0, now, now, keyJkt, keyKind, shownJkt) > 0;
            if (kept && keyJkt is not null) UsedDevice(con, accountId, keyJkt, keyKind!, now);
            con.Commit();
        }
        catch
        {
            con.Rollback();
            throw;
        }
        return cookie;
    }

    /// <summary>A cookie session as stored (<see cref="FindWebSession"/>): who, what kind (null: made before #1761), whether the launcher made it, the browser key and label, the first use, the last write of `last_ts`,
    /// and the device key it is bound to (thumbprint, kind, the last re-key; null: unbound).</summary>
    public sealed record WebSession(string Hash, long Account, string? Kind, bool Launcher, string? Browser, string? Label, long? Created, long? Last, string? Lang = null, string? KeyJkt = null, string? KeyKind = null, long? Rekeyed = null);

    /// <summary>The session of a cookie; null when it is unknown, expired or its account is banned. A read that finds `last_ts` <see cref="SlideSeconds"/> old (or none) writes it and moves the expiry <see cref="Lifetimes.Cookie"/> on.</summary>
    public WebSession? FindWebSession(string cookie) => FindWebSession(cookie, out _);

    /// <summary><see cref="FindWebSession(string)"/>; <paramref name="banned"/>: null because the cookie is an unexpired session of a banned account (a lock is not a ban).</summary>
    public WebSession? FindWebSession(string cookie, out bool banned)
    {
        var (hash, now) = (Hash(cookie), Now());
        using var con = Open();
        var r = con.Rows("SELECT s.account_id, s.kind, s.launcher, s.browser, s.label, s.created_ts, s.last_ts, s.lang, s.key_jkt, s.key_kind, s.rekey_ts, a.banned FROM web_sessions s JOIN accounts a ON a.id = s.account_id"
                         + " WHERE s.hash = ? AND s.expires_ts > ?", hash, now).FirstOrDefault();
        banned = r is not null && (long)r[11]! == 1;
        if (r is null || (long)r[11]! != 0) return null;
        var last = r[6] as long?;
        if (last is not { } at || now - at >= SlideSeconds)
            con.Exec("UPDATE web_sessions SET last_ts = ?2, expires_ts = MAX(expires_ts, ?2 + ?3) WHERE hash = ?1", hash, now, (long)Lifetimes.Cookie.TotalSeconds);
        return new(hash, (long)r[0]!, r[1] as string, (long)r[2]! != 0, r[3] as string, r[4] as string, r[5] as long?, last, r[7] as string, r[8] as string, r[9] as string, r[10] as long?);
    }

    /// <summary>A use of the device key <paramref name="jkt"/> by the session <paramref name="hash"/> of <paramref name="account"/>, which is bound to <paramref name="was"/> (null: unbound): binds it to the key when that differs
    /// (<paramref name="rekey"/> records the time of a lost key's replacement) and records the use in `devices` (`last_ts` at most once a day, enough for the 90-day purge), both in one transaction (BEGIN IMMEDIATE) that first checks
    /// the session is still that account's and bound to <paramref name="was"/>: the hourly purge, an account's deletion or adoption and another bind commit before or after it, never between. False, with nothing written: it changed
    /// meanwhile, or the key is banned (<see cref="DeviceBans"/>). A session made before the kinds (`kind` NULL) becomes an `app` session of the launcher whose version <paramref name="launcher"/> is (#1784).</summary>
    public bool UseKey(string hash, long account, string? was, string jkt, string kind, bool rekey, long now, string? launcher = null)
    {
        using var con = Open();
        con.Begin();
        try
        {
            if (con.Scalar("SELECT 1 FROM web_sessions WHERE hash = ? AND account_id = ? AND key_jkt IS ? AND NOT EXISTS (SELECT 1 FROM banned_devices WHERE key_jkt = ?)", hash, account, was, jkt) is null)
            {
                con.Rollback();
                return false;
            }
            if (was != jkt)
                con.Exec("UPDATE web_sessions SET key_jkt = ?2, key_kind = ?3, rekey_ts = CASE WHEN ?4 THEN ?5 ELSE rekey_ts END,"
                         + " launcher = CASE WHEN kind IS NULL AND ?6 IS NOT NULL THEN 1 ELSE launcher END, label = CASE WHEN kind IS NULL THEN COALESCE(?6, label) ELSE label END, kind = COALESCE(kind, 'app') WHERE hash = ?1",
                         hash, jkt, kind, rekey ? 1 : 0, now, launcher);
            UsedDevice(con, account, jkt, kind, now);
            con.Commit();
            return true;
        }
        catch
        {
            con.Rollback();
            throw;
        }
    }

    static void UsedDevice(Db con, long account, string jkt, string kind, long now)
    {
        if (con.Scalar("SELECT last_ts FROM devices WHERE account_id = ? AND key_jkt = ?", account, jkt) is not long last || now - last >= 86400)
            con.Exec("INSERT INTO devices (account_id, key_jkt, key_kind, first_ts, last_ts) VALUES (?1, ?2, ?3, ?4, ?4) ON CONFLICT (account_id, key_jkt) DO UPDATE SET last_ts = ?4, key_kind = ?3", account, jkt, kind, now);
    }

    /// <summary>The other accounts that used the device key <paramref name="jkt"/> within the last <see cref="DeviceKeys.DeviceDays"/> days (two accounts on one device).</summary>
    public List<long> OthersOnDevice(long account, string jkt, long now)
    {
        using var con = Open();
        return [.. con.Rows("SELECT account_id FROM devices WHERE key_jkt = ? AND account_id <> ? AND last_ts > ? ORDER BY account_id", jkt, account, now - DeviceKeys.DeviceDays * 86400L).Select(r => (long)r[0]!)];
    }

    /// <summary>The account's device keys, the latest use first: thumbprint, kind, first and last use.</summary>
    public List<(string Jkt, string Kind, long First, long Last)> DeviceKeysOf(long account)
    {
        using var con = Open();
        return [.. con.Rows("SELECT key_jkt, key_kind, first_ts, last_ts FROM devices WHERE account_id = ? ORDER BY last_ts DESC, key_jkt", account).Select(r => ((string)r[0]!, (string)r[1]!, (long)r[2]!, (long)r[3]!))];
    }

    /// <summary>Deletes the device keys last used <see cref="DeviceKeys.DeviceDays"/> days or more before <paramref name="now"/> (the hourly purge), and the binding of every session to a key its account has no `devices` row of any more:
    /// the session goes on, unbound (its launcher binds it again with its next proof), and the thumbprint is gone with the row. The rows of a banned key stay while its ban lasts: they say which accounts used that PC.</summary>
    public int PurgeDevices(long now)
    {
        using var con = Open();
        con.Begin();
        var purged = con.Exec($"DELETE FROM devices WHERE last_ts <= ? AND account_id NOT IN ({LockedAccounts}) AND key_jkt NOT IN (SELECT key_jkt FROM banned_devices)", now - DeviceKeys.DeviceDays * 86400L);
        con.Exec("UPDATE web_sessions SET key_jkt = NULL, key_kind = NULL WHERE key_jkt IS NOT NULL AND NOT EXISTS (SELECT 1 FROM devices d WHERE d.account_id = web_sessions.account_id AND d.key_jkt = web_sessions.key_jkt)");
        con.Commit();
        return purged;
    }

    /// <summary>The account of a cookie; null when it is unknown, expired or its account is banned.</summary>
    public long? ResolveWebSession(string cookie) => FindWebSession(cookie)?.Account;

    /// <summary>A web session's browser: its key, label and language, written at the first sight and again when only the version or the language changed (the guard never calls it for another family or OS).</summary>
    public void SetBrowser(string hash, string key, string label, string? lang)
    {
        using var con = Open();
        con.Exec("UPDATE web_sessions SET browser = ?2, label = ?3, lang = ?4 WHERE hash = ?1", hash, key, label, lang);
    }

    /// <summary>One signed-in device of an account (<see cref="DevicesOf"/>): `Id` names it (the first 16 characters of its session's hash, for <see cref="RevokeDevice"/>), its `Kind`, the browser or launcher `Label`, the first `Lang`, the first and the last use.</summary>
    public sealed record Device(string Id, string? Kind, string? Label, string? Lang, long First, long Last, bool Launcher);

    /// <summary>The account's sessions, latest use first. A session made before #1761 has no times: its expiry minus <see cref="Lifetimes.Cookie"/> stands for both.</summary>
    public List<Device> DevicesOf(long account)
    {
        using var con = Open();
        return [.. con.Rows("SELECT hash, kind, label, lang, created_ts, last_ts, expires_ts, launcher FROM web_sessions WHERE account_id = ? AND expires_ts > ? ORDER BY COALESCE(last_ts, expires_ts) DESC, hash", account, Now())
            .Select(r => new Device(((string)r[0]!)[..16], r[1] as string, r[2] as string, r[3] as string,
                r[4] as long? ?? (long)r[6]! - (long)Lifetimes.Cookie.TotalSeconds, r[5] as long? ?? (long)r[6]! - (long)Lifetimes.Cookie.TotalSeconds, (long)r[7]! != 0))];
    }

    /// <summary>Ends the account's session named by <paramref name="id"/> (<see cref="Device.Id"/>); false when it has none. Another account's session is never touched.</summary>
    public bool RevokeDevice(long account, string id)
    {
        if (id.Length != 16 || !id.All(char.IsAsciiHexDigitLower)) return false;
        using var con = Open();
        return con.Exec("DELETE FROM web_sessions WHERE account_id = ? AND substr(hash, 1, 16) = ?", account, id) > 0;
    }

    /// <summary>Ends every cookie session of the account and every game token of it (the running game fails its next request and the player starts again). The number of sessions ended.</summary>
    public int SignOutEverywhere(long account)
    {
        using var con = Open();
        con.Begin();
        var sessions = EndSessions(con, account);
        con.Commit();
        return sessions;
    }

    /// <summary><see cref="SignOutEverywhere"/> in the caller's transaction (also the lock's, <see cref="Locks"/>). The number of sessions ended.</summary>
    public static int EndSessions(Db con, long account)
    {
        var sessions = con.Exec("DELETE FROM web_sessions WHERE account_id = ?", account);
        con.Exec("DELETE FROM tokens WHERE account_id = ?", account);
        return sessions;
    }

    /// <summary>Saves a UTC day's counts of an account (<see cref="State.FlushReadDays"/>): the reads, and the most in one minute; a row of the day kept before keeps the larger of each. False: nothing written (the account is gone).</summary>
    public bool SaveReadDay(long account, long day, int reads, int peak, long? born = null)
    {
        using var con = Open();
        // only while the account exists, in the same statement: counts held in memory for an account deleted or given another id meanwhile (by this process or the command line) are dropped, never written under its old number;
        // `born` (its `created_ts` when counted, <see cref="BornOf"/>): nor under the same number taken by another account since
        return con.Exec("INSERT INTO read_days (account_id, day, reads, peak) SELECT id, ?2, ?3, ?4 FROM accounts WHERE id = ?1 AND (?5 IS NULL OR created_ts = ?5)"
                        + " ON CONFLICT (account_id, day) DO UPDATE SET reads = MAX(reads, ?3), peak = MAX(peak, ?4)", account, day, reads, peak, born) > 0;
    }

    /// <summary>The account's `created_ts`, which tells it from an account that had its id before (deleted, then the id taken again by a restore); null when there is none.</summary>
    public long? BornOf(long account)
    {
        using var con = Open();
        return con.Scalar("SELECT created_ts FROM accounts WHERE id = ?", account) as long?;
    }

    /// <summary>What was saved for the UTC day <paramref name="day"/>: account, reads, peak minute and the account's <see cref="BornOf"/> (read again at a start, so a restart goes on from the day's counts).</summary>
    public List<(long Account, int Reads, int Peak, long Born)> ReadDay(long day)
    {
        using var con = Open();
        return [.. con.Rows("SELECT r.account_id, r.reads, r.peak, a.created_ts FROM read_days r JOIN accounts a ON a.id = r.account_id WHERE r.day = ?", day)
                      .Select(r => ((long)r[0]!, (int)(long)r[1]!, (int)(long)r[2]!, (long)r[3]!))];
    }

    /// <summary>The account's saved read days, newest first: day (Unix time divided by 86400), reads, peak minute.</summary>
    public List<(long Day, long Reads, long Peak)> ReadDaysOf(long account)
    {
        using var con = Open();
        return [.. con.Rows("SELECT day, reads, peak FROM read_days WHERE account_id = ? ORDER BY day DESC", account).Select(r => ((long)r[0]!, (long)r[1]!, (long)r[2]!))];
    }

    /// <summary>Days a read count is kept, from the start of its UTC day.</summary>
    public const int ReadDayKeep = 14;

    /// <summary>Deletes the read days that began <see cref="ReadDayKeep"/> days or more before <paramref name="now"/> (the hourly purge): a count is gone 14 days after its day began.</summary>
    public int PurgeReadDays(long now)
    {
        using var con = Open();
        return con.Exec($"DELETE FROM read_days WHERE day <= ? AND account_id NOT IN ({LockedAccounts})", now / 86400 - ReadDayKeep);
    }

    /// <summary>Drop the session of a cookie whose account no longer exists; a session of an account that is there (a banned one too) stays.</summary>
    public void DeleteOrphanWebSession(string cookie)
    {
        using var con = Open();
        con.Exec("DELETE FROM web_sessions WHERE hash = ? AND NOT EXISTS (SELECT 1 FROM accounts WHERE id = account_id)", Hash(cookie));
    }

    public void DeleteWebSession(string cookie) => DeleteWebSessionHash(Hash(cookie));

    /// <summary>Drop the session whose cookie hashes to <paramref name="hash"/>; false when there was none (another request ended it first).</summary>
    public bool DeleteWebSessionHash(string hash)
    {
        using var con = Open();
        return con.Exec("DELETE FROM web_sessions WHERE hash = ?", hash) > 0;
    }

    /// <summary>Drop the tokens and cookies that have expired (at startup and every hour: an ended session's browser details go with its row), and the deletion times older than the claim cooldown (<see cref="PurgeDeletions"/>).</summary>
    public void PurgeExpired()
    {
        using var con = Open();
        var now = Now();
        con.Exec("DELETE FROM tokens WHERE expires_ts <= ?", now);
        con.Exec("DELETE FROM species_reports WHERE NOT EXISTS (SELECT 1 FROM tokens t WHERE t.account_id = species_reports.account_id AND t.launch = species_reports.launch)");  // a report goes with its launch
        con.Exec("DELETE FROM addon_reports WHERE NOT EXISTS (SELECT 1 FROM tokens t WHERE t.account_id = addon_reports.account_id AND t.launch = addon_reports.launch)");
        con.Exec("DELETE FROM start_parts WHERE ts <= ?", now - StartPartDays * 86400L);
        con.Exec("DELETE FROM web_sessions WHERE expires_ts <= ?", now);
        PurgeDeletions(now);
    }

    /// <summary>Days an address is kept: a hunt's (`expeditions.ip`; its country and network stay with the hunt) and an account's (`account_ips`), except for an account that is banned (a ban that lasts), locked or held.
    /// A public promise depends on it: the privacy text (`Data.Keep.Text`) says IP addresses are gone three months at most after their last use, and an address stays up to about 22 days with working backups (14 in the database
    /// and 8 in the bucket; about 21 without the bucket, with seven daily copies). Before raising this or the days a backup stays, check that sum and the text.</summary>
    public const int IpDays = 14;

    /// <summary>Clears the address of every hunt that started, and deletes every account address last seen, more than <c>IpDays - 1</c> days before <paramref name="now"/> (at startup and in the daily purge; a failed run is tried again within the hour), so that with a purge a day apart no address is older than <see cref="IpDays"/> days;
    /// the addresses of an account that is banned, locked or held now stay (the next purge after its unban, unlock or unhold clears them). The number of hunts cleared.</summary>
    public int ClearOldIps(long now, Action? found = null)
    {
        using var con = Open();
        var cutoff = now - (IpDays - 1) * 86400L;
        con.Exec($"DELETE FROM account_ips WHERE last_ts < ? AND NOT {KeptForBan} AND NOT {KeptForHold}", cutoff);
        con.Exec($"DELETE FROM account_ips WHERE account_id < 0 AND NOT {KeptForBan}");  // what a deleted account's ban kept goes at the first purge after the ban ends, young or old
        // ponytail: statements over every account (Db refuses that for a per-player table, `Unchecked` does not look): they only blank a column, and they are cheaper than a call per account
        // ponytail: the purge runs once a day, so the cutoff is a day short of the promise: an address is at most IpDays old when it goes. Run it more often (and cut at IpDays) if a day's slack ever matters
        // No index names the hunts that still have an address, so they are all read: without the write lock, which this would otherwise hold for seconds while players' writes wait (it runs beside them).
        // The update reads each found row again by its id, with every condition: an account may be banned, or a hunt's id used again, meanwhile.
        var due = $"ip IS NOT NULL AND start_ts < {cutoff} AND account_id NOT IN ({KeptAddresses})";  // the cutoff is a number, formatted in
        var ids = con.UncheckedRows($"SELECT id FROM expeditions WHERE {due}");
        found?.Invoke();  // a test's look at the gap between the search and the update
        return ids.Count == 0 ? 0 : con.Unchecked($"UPDATE expeditions SET ip = NULL WHERE id IN ({string.Join(',', ids.Select(r => (long)r[0]))}) AND {due}");
    }

    /// <summary>The addresses stored for the account (<see cref="IpBans.Seen"/>): address, first and last seen, newest first.</summary>
    public List<(string Ip, long First, long Last)> AddressesOf(long account)
    {
        using var con = Open();
        return [.. con.Rows("SELECT ip, first_ts, last_ts FROM account_ips WHERE account_id = ? ORDER BY last_ts DESC, ip LIMIT 100", account).Select(r => ((string)r[0], (long)r[1], (long)r[2]))];
    }

    /// <summary>Delete the deletion times older than the claim cooldown: at startup and in the daily purge.</summary>
    public void PurgeDeletions(long now)
    {
        using var con = Open();
        con.Exec("DELETE FROM steam_deletions WHERE ts <= ?", now - Claims.CooldownHours * 3600L);
    }

    internal static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    internal static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
}
