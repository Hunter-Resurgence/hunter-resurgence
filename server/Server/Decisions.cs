// What the anti-cheat service decided, as this server keeps it (docs/server.md#anti-cheat-service): a hunt's mark (`expeditions.shadowed`, `shadowed_at`), a player's solo-only limit
// (`solo_players`) and the harvests one player's game brought to another (`brought_harvests`). A decision is applied only when it is newer than the stored one; of two with the same `at`
// the more lenient one counts (shown before held before shadowed, shown before left out, the earlier end of a solo-only limit), whatever their order, so a page sent again writes nothing and opens no write transaction.
// While decisions are applied (the store's `Filtering`, Withheld.cs), what a decision leaves out or brings back is rebuilt in the decision's own transaction.
using System.Globalization;

namespace Resurgence.Server;

/// <summary>A harvest one player's game brought to another, as `GET /admin/brought-harvests` and `admin brought-harvests` list it: the shooter and his kill, when it was harvested (Unix seconds), the value of
/// the bringer's hunt, whether that hunt is shadowed (<c>Marked</c>), whether the kill is left off the boards (<c>Hidden</c>) and the latest decision's time (Unix milliseconds).</summary>
public sealed record BroughtHarvest(long Account, string Handle, long Kill, long Ts, string? Hunt, bool Marked, bool Hidden, long? DecidedAt);

public static class Decisions
{
    /// <summary>A decision's time may lie this far ahead of the server's clock (seconds); a solo-only limit may end this many days ahead, and its row stays as long after both its end and its decision; the
    /// hashes of a deleted account stay this many days on a harvest that is neither marked nor left out; at most this many solo-only rows name a player no account has.</summary>
    public const int FutureSeconds = 300, SoloDays = 90, HashDays = 7, UnknownSolos = 10_000;

    // No foreign key, like `present_hunts`: a server of the version before, after a rollback, does not know the tables, and a restore that gives an account another user id would fail at its commit on rows
    // that stay with the old id. DeleteAccount drops the shooter's rows, Restorer.Adopt moves them, a start puts right what an older server changed. `player` and `hunt` are hashes (SeamRefs): in
    // `brought_harvests` the bringer's; `expedition` is the shooter's hunt, by which a start finds a row an older server's restore left under the old id. `brought_decisions` holds the latest `brought`
    // decision of a player an account has (hunt '': all of them; else only a hunt that player had), for harvests that get their row later. `solo_players.stored` is when the server stored the row, whatever time the decision carries. `decision_deletions` says when an account named by these hashes was deleted.
    // `decision_key` holds the fingerprint of the key the hashes are made with, or `accept` (CheckKey).
    const string Tables = """
        CREATE TABLE IF NOT EXISTS solo_players (player TEXT PRIMARY KEY, until INTEGER NOT NULL, at INTEGER NOT NULL, known INTEGER NOT NULL, stored INTEGER NOT NULL) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS brought_harvests (
            account_id INTEGER NOT NULL, kill_id INTEGER NOT NULL, ts INTEGER NOT NULL, expedition INTEGER, player TEXT, hunt TEXT,
            marked INTEGER NOT NULL DEFAULT 0, hunt_at INTEGER, hidden INTEGER NOT NULL DEFAULT 0, decided_at INTEGER,
            harvested TEXT, PRIMARY KEY (account_id, kill_id)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS brought_harvests_player ON brought_harvests (player, hunt) WHERE player IS NOT NULL;
        CREATE TABLE IF NOT EXISTS brought_decisions (player TEXT NOT NULL, hunt TEXT NOT NULL, hidden INTEGER NOT NULL, at INTEGER NOT NULL, PRIMARY KEY (player, hunt)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS decision_deletions (player TEXT NOT NULL, deleted_at INTEGER NOT NULL, PRIMARY KEY (player, deleted_at)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS decision_key (id INTEGER PRIMARY KEY CHECK (id = 1), fingerprint TEXT NOT NULL);
        """;

    // every hash stored, whether an account had it, and the newest thing an account of it left
    const string Named = "SELECT player, MAX(had) AS had, MAX(t) AS t FROM (SELECT player, 1 AS had, ts AS t FROM brought_harvests WHERE player IS NOT NULL UNION ALL SELECT player, 1, 0 FROM brought_decisions"
                         + " UNION ALL SELECT player, known, CASE WHEN known THEN stored ELSE 0 END FROM solo_players) GROUP BY player";

    // a row where Purge would drop something under a key for which no account has a stored hash: a `brought` decision, or a hash an account had and no delete as new is on record for
    const string Loses = $"SELECT 1 FROM ({Named}) n WHERE had = 1 AND (NOT EXISTS (SELECT 1 FROM decision_deletions d WHERE d.player = n.player AND d.deleted_at >= n.t)"
                         + " OR EXISTS (SELECT 1 FROM brought_decisions b WHERE b.player = n.player)) LIMIT 1";

    /// <summary>What `decision_key` holds where the operator says the key file is the one (the message of <see cref="OtherKey"/>).</summary>
    const string Accepted = "accept";

    /// <summary>Before a server serves the database, and before a command writes what is keyed. The stored hashes can be told apart only under the key that made them (`&lt;db&gt;.jwtkey`): under another one
    /// <see cref="Purge"/> would take every stored player for a deleted one, for good, and no solo-only limit would apply. InvalidOperationException then, with nothing written. With no hash stored any key goes, and no
    /// fingerprint outlives it. <paramref name="calls"/>: the service is called, so hashes may be stored from now on and the fingerprint is kept already. <paramref name="write"/> false: the check alone. Returns the
    /// line to log where the key is kept though no account proves it, else null.</summary>
    public static string? CheckKey(Store store, bool calls, bool write = true)
    {
        using var con = store.Open();
        if (!AnyStored(con))
        {
            if (!write) return null;
            if (calls) Keep(con, new SeamRefs(store.JwtKey));
            else con.Exec("DELETE FROM decision_key");
            return null;
        }
        // no key is made while hashes are stored: a new one would name none of them
        if (!store.HasKey) throw OtherKey(store);
        var refs = new SeamRefs(store.JwtKey);
        // a database no server of this version has started on has no table yet
        var kept = HasTable(con, "decision_key") ? con.Scalar("SELECT fingerprint FROM decision_key") as string : null;
        if (kept == refs.Fingerprint) return null;
        string? line = null;
        if (kept == Accepted)
            line = $"anti-cheat decisions: {store.KeyFile} is kept, as decision_key says; stored values that are no account's under it count as a deleted account's from now on";
        else if (kept is not null) throw OtherKey(store);
        else
        {
            // a database from before the fingerprint was kept: the key is the one when a stored hash is an account's under it
            var held = con.Rows("SELECT steam_id64 FROM accounts WHERE steam_id64 IS NOT NULL").Select(r => refs.Player((string)r[0])).ToHashSet();
            if (!con.Rows(Named).Any(r => held.Contains((string)r[0])))
            {
                if (con.Scalar(Loses) is not null) throw OtherKey(store);
                line = $"anti-cheat decisions: no account has a stored value, so nothing tells whether {store.KeyFile} made them; it is kept from now on, and nothing is dropped."
                       + " If it replaced another file: stop the server, put that one back and run DELETE FROM decision_key";
            }
        }
        if (write) Keep(con, refs);
        return line;
    }

    /// <summary>Before a key file is made (<see cref="Store.JwtKey"/>): InvalidOperationException while hashes are stored, as a new key names none of them.</summary>
    internal static void RequireNoneStored(Store store)
    {
        using var con = store.Open();
        if (AnyStored(con)) throw OtherKey(store);
    }

    static bool AnyStored(Db con) => Stored(con) && con.Scalar($"SELECT 1 FROM ({Named}) LIMIT 1") is not null;

    static void Keep(Db con, SeamRefs refs) => con.Exec("INSERT OR REPLACE INTO decision_key (id, fingerprint) VALUES (1, ?)", refs.Fingerprint);

    static InvalidOperationException OtherKey(Store store) => new(
        $"anti-cheat decisions are stored that {store.KeyFile} does not match (the file is missing or another one), so this stops before any of them is lost. Put back your own copy of the file that was there when they were stored"
        + " (the backups do not contain it; it is not the service's shared secret). If you know this is that file: INSERT OR REPLACE INTO decision_key VALUES (1, 'accept')."
        + " If it is lost for good: after a backup of the database, DELETE FROM solo_players; DELETE FROM brought_decisions; DELETE FROM decision_deletions; UPDATE brought_harvests SET player = NULL, hunt = NULL.");

    /// <summary>Every start, each step guarded by itself (`Store.Version` unchanged).</summary>
    public static void Migrate(Db con)
    {
        con.Script(Tables);
        // every column added to a table that may exist without it, each guarded by itself (`event_counts` is made later, with its column)
        foreach (var (table, column, type) in ((string, string, string)[])[("expeditions", "shadowed", "INTEGER"), ("expeditions", "shadowed_at", "INTEGER"), ("solo_players", "known", "INTEGER NOT NULL DEFAULT 0"),
                     ("solo_players", "stored", "INTEGER NOT NULL DEFAULT 0"), ("brought_harvests", "expedition", "INTEGER"), ("brought_harvests", "hunt_at", "INTEGER"), ("brought_harvests", "harvested", "TEXT"),
                     ("accounts", "shown_hunterscore", "INTEGER"), ("event_counts", "own", "INTEGER")])
            if ((long)con.Scalar($"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = ?", column)! == 0
                && (long)con.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = ?", table)! > 0)
                con.Script($"ALTER TABLE {table} ADD COLUMN {column} {type}");
        // the cap on rows of unknown players finds the oldest by this, not by reading them all
        con.Script("CREATE INDEX IF NOT EXISTS solo_players_unknown ON solo_players (stored DESC, at DESC) WHERE known = 0");
        // the shadowed hunts, few of many: read whole (the presents' community total, what is left out) and by account (State.Withholds)
        con.Script("CREATE INDEX IF NOT EXISTS expeditions_shadowed_account ON expeditions (account_id, id) WHERE shadowed = 1");
    }

    // Whether the brought row's harvest is that account's: the same kill, in the same hunt, made at the same time (a hunt id is used again after its hunt is deleted). A row from before `harvested` has no time.
    const string Same = "h.kill_id = brought_harvests.kill_id AND (brought_harvests.expedition IS NULL OR json_extract(h.body, '$.expedition_id') = brought_harvests.expedition)"
                        + " AND (brought_harvests.harvested IS NULL OR json_extract(h.body, '$.timestamp') IS brought_harvests.harvested)";
    const string Astray = "NOT EXISTS (SELECT 1 FROM harvests h WHERE h.account_id = brought_harvests.account_id AND " + Same + ")";

    /// <summary>After the schema step: an older server's restore that gave an account another user id left its brought rows behind, and they go to the owner of the hunt and the harvest. What names no harvest goes:
    /// the account was deleted, or an older server's `mp-harvests` moved the harvest on under a new kill id. Read first: with nothing astray no write lock is taken. ponytail: statements over several accounts' rows (`Unchecked`).</summary>
    public static void Repair(Db con)
    {
        if (con.UncheckedRows("SELECT 1 FROM brought_harvests WHERE " + Astray + " LIMIT 1").Count == 0) return;
        con.Begin();
        // taken aside first, so that no row is in another's way, whatever id it goes to
        con.Script("CREATE TEMP TABLE moved AS SELECT * FROM brought_harvests WHERE 0");
        con.Unchecked("INSERT INTO temp.moved SELECT * FROM brought_harvests WHERE " + Astray);
        var left = con.UncheckedRows("SELECT DISTINCT account_id FROM temp.moved");  // where the rows were: what they left out there counts again
        con.Unchecked("UPDATE temp.moved SET account_id = (SELECT h.account_id FROM expeditions e JOIN harvests h ON h.account_id = e.account_id AND "
                      + Same.Replace("brought_harvests.", "moved.") + " WHERE e.id = moved.expedition)" + " WHERE expedition IS NOT NULL");
        con.Unchecked("DELETE FROM brought_harvests WHERE " + Astray);
        var accounts = left.Concat(con.UncheckedRows("SELECT DISTINCT account_id FROM temp.moved WHERE account_id IS NOT NULL")).Select(r => (long)r[0]).Distinct().ToList();
        // a row without an owner keeps its old id, under which it names no harvest: not put back
        con.Unchecked("INSERT OR IGNORE INTO brought_harvests SELECT * FROM temp.moved WHERE EXISTS (SELECT 1 FROM harvests h WHERE h.account_id = moved.account_id AND " + Same.Replace("brought_harvests.", "moved.") + ")");
        con.Script("DROP TABLE temp.moved");
        if (con.Filtering)
            foreach (var account in accounts)
                Aggregates.Rebuild(con, account);
        con.Commit();
    }

    /// <summary>Whether decisions are applied to what others see (`boards_mark`, <see cref="Store.Filter"/>).</summary>
    public static bool Marked(Db con) => con.Scalar("SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'boards_mark'") is not null && con.Scalar("SELECT 1 FROM boards_mark") is not null;

    /// <summary>The accounts something of which is left out for others.</summary>
    internal static List<long> Withholding(Db con) =>
        [.. con.UncheckedRows("SELECT account_id FROM expeditions WHERE shadowed = 1 UNION SELECT account_id FROM brought_harvests WHERE hidden = 1").Select(r => (long)r[0])];

    /// <summary>The trophy posts of the account of <paramref name="con"/> whose harvest is left out are removed by the feed's loop (a removed post does not come back).</summary>
    internal static void Withdraw(Db con) =>
        con.Exec("UPDATE trophy_posts SET state = 'deleting', due_ts = 0, tries = 0 WHERE account_id = ?1 AND state = 'posted' AND -individual IN (SELECT h.kill_id FROM harvests h WHERE h.account_id = $a AND " + State.Withheld + ")", con.Account);

    static void Apply(Db con, IEnumerable<long> accounts)
    {
        if (!con.Filtering) return;
        foreach (var account in accounts)
            Aggregates.Rebuild(con, account);
    }

    /// <summary>The game of <paramref name="bringer"/>'s account brought <paramref name="kill"/> to <paramref name="shooter"/>, in the bringer's hunt <paramref name="huntId"/> (null: his latest). The row takes
    /// what was already decided: the hunt's mark, and a `brought` decision newer than the harvest and than the hunt's. A bringer without a Steam id has no hash: no row.</summary>
    public static void Bring(Db bringer, SeamRefs refs, long? huntId, long shooter, long kill, long ts)
    {
        if (bringer.Scalar("SELECT steam_id64 FROM accounts WHERE id = $a") is not string steam) return;
        var row = bringer.Rows("SELECT id, start_ts, shadowed, shadowed_at FROM expeditions WHERE account_id = $a AND (?1 IS NULL OR id = ?1) ORDER BY id DESC LIMIT 1", huntId).FirstOrDefault();
        var (player, hunt) = (refs.Player(steam), row is null ? null : refs.Hunt((long)row[0], Convert.ToDouble(row[1])));
        var marked = row?[2] is 1L;
        var (hidden, decidedAt) = (marked, row?[3] as long?);
        if (bringer.Rows("SELECT hidden, at FROM brought_decisions WHERE player = ?1 AND hunt IN ('', ?2) AND at > ?3 * 1000 ORDER BY at DESC, hidden LIMIT 1", player, hunt, ts).FirstOrDefault() is { } decision
            && (decidedAt is null || (long)decision[1] > decidedAt || (long)decision[1] == decidedAt && (long)decision[0] == 0))
            (hidden, decidedAt) = ((long)decision[0] != 0, (long)decision[1]);
        var harvest = bringer.Sharing(shooter).Rows("SELECT json_extract(body, '$.expedition_id'), json_extract(body, '$.timestamp') FROM harvests WHERE account_id = $a AND kill_id = ?", kill).FirstOrDefault();
        // a row that moved here with the kill keeps the game that brought it first
        var written = bringer.Exec("INSERT OR IGNORE INTO brought_harvests (account_id, kill_id, ts, expedition, player, hunt, marked, hunt_at, hidden, decided_at, harvested) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
            shooter, kill, ts, harvest?[0] as long?, player, hunt, marked, row?[3], hidden, decidedAt, harvest?[1] as string);
        if (written > 0 && hidden) Apply(bringer, [shooter]);
    }

    /// <summary>A hunt is shown (0), shadowed (1) or held (2). The mark goes on the hunt, found among the hunts of the account with Steam id <paramref name="steam"/> (null: no account), and on the harvests
    /// its game brought, which the stored hashes name, so also when that account or hunt is gone. <paramref name="hunts"/>: that account's <see cref="Hunts"/>, when the caller has them. A row's mark follows the newest hunt decision; whether it is left out follows the newest decision of any
    /// kind. True when anything was written.</summary>
    public static bool Shadow(Store store, SeamRefs refs, string? steam, string player, string hunt, long shadow, long at, IReadOnlyDictionary<string, long>? hunts = null)
    {
        if (steam is not null) hunts ??= Hunts(store, refs, steam);  // before the write lock is taken
        using var con = store.Open();
        Db? theirs = null;
        long? id = null;
        if (hunts is not null && hunts.TryGetValue(hunt, out var found) && con.Scalar("SELECT id FROM accounts WHERE steam_id64 = ?", steam) is long account)
            (theirs, id) = (con.Sharing(account), found);
        // older or sent again: nothing of it is written
        bool Stale() => id is not null && theirs!.Rows("SELECT shadowed_at, shadowed FROM expeditions WHERE account_id = $a AND id = ?", id).FirstOrDefault() is [long known, var mark]
            && (known > at || known == at && Strictness(shadow) >= Strictness((long)mark));
        const string Marks = "player = ?3 AND hunt = ?4 AND (hunt_at IS NULL OR hunt_at < ?2 OR hunt_at = ?2 AND marked > ?1)";
        const string Hides = "player = ?3 AND hunt = ?4 AND (decided_at IS NULL OR decided_at < ?2 OR decided_at = ?2 AND hidden > ?1)";
        // read first: a decision that writes nothing opens no write transaction
        if (Stale() || id is null && con.Scalar($"SELECT 1 FROM brought_harvests WHERE {Marks} OR {Hides} LIMIT 1", shadow == 1, at, player, hunt) is null)
            return false;
        con.Begin();
        if (Stale()) return false;
        var written = id is null ? 0 : theirs!.Exec("UPDATE expeditions SET shadowed = ?, shadowed_at = ? WHERE account_id = $a AND id = ?", shadow, at, id);
        written += con.Exec("UPDATE brought_harvests SET marked = ?1, hunt_at = ?2 WHERE " + Marks, shadow == 1, at, player, hunt);
        written += con.Exec("UPDATE brought_harvests SET hidden = ?1, decided_at = ?2 WHERE " + Hides, shadow == 1, at, player, hunt);
        if (written > 0 && con.Filtering)
        {
            var accounts = con.Rows("SELECT DISTINCT account_id FROM brought_harvests WHERE player = ?1 AND hunt = ?2", player, hunt).Select(r => (long)r[0]).ToHashSet();
            if (id is not null) accounts.Add(theirs!.Account!.Value);
            Apply(con, accounts);
        }
        con.Commit();
        return written > 0;
    }

    static int Strictness(long shadow) => shadow == 1 ? 2 : shadow == 2 ? 1 : 0;

    /// <summary>The hunts of the account with Steam id <paramref name="steam"/> by their value in the calls (one hash per hunt); none for no account.</summary>
    public static Dictionary<string, long> Hunts(Store store, SeamRefs refs, string steam)
    {
        using var con = store.Open();
        if (con.Scalar("SELECT id FROM accounts WHERE steam_id64 = ?", steam) is not long account) return [];
        return con.Sharing(account).Rows("SELECT id, start_ts FROM expeditions WHERE account_id = $a")
            .ToDictionary(r => refs.Hunt((long)r[0], Convert.ToDouble(r[1])), r => (long)r[0]);
    }

    /// <summary>Until when (Unix seconds, 0: free) the player may only play solo. Stored for a hash no account has too (<paramref name="known"/> false); of those at most <see cref="UnknownSolos"/> are kept,
    /// the one stored longest ago going first. <paramref name="stored"/>: Unix seconds, now.</summary>
    public static bool Solo(Store store, string player, long until, long at, bool known = true, long? stored = null)
    {
        using var con = store.Open();
        if (con.Scalar("SELECT 1 FROM solo_players WHERE player = ?1 AND NOT (at < ?3 OR at = ?3 AND until > ?2)", player, until, at) is not null) return false;
        con.Begin();
        var written = con.Exec("INSERT INTO solo_players (player, until, at, known, stored) VALUES (?1, ?2, ?3, ?4, ?5) ON CONFLICT (player) DO UPDATE SET until = ?2, at = ?3, known = ?4, stored = ?5 WHERE at < ?3 OR at = ?3 AND until > ?2",
            player, until, at, known, stored ?? Store.Now()) > 0;
        if (written && !known)
            con.Exec("DELETE FROM solo_players WHERE player IN (SELECT player FROM solo_players WHERE known = 0 AND player <> ?1 ORDER BY stored DESC, at DESC LIMIT -1 OFFSET ?2)", player, UnknownSolos - 1);
        con.Commit();
        return written;
    }

    /// <summary>A new account has this Steam id: a solo-only row stored before for its hash is a player's own, which the cap never drops.</summary>
    public static void Appeared(Db con, Store store, string steam)
    {
        if (con.Scalar("SELECT 1 FROM solo_players WHERE known = 0 LIMIT 1") is not null)
            con.Exec("UPDATE solo_players SET known = 1 WHERE player = ?", new SeamRefs(store.JwtKey).Player(steam));
    }

    /// <summary>Keeps a `brought` decision (hunt '': all of them) unless one as new covers it; an all-hunts one takes the place of the older ones of single hunts. 1 when it was stored.</summary>
    static int KeepDecision(Db con, string player, string hunt, bool hidden, long at)
    {
        var stored = con.Exec($"INSERT INTO brought_decisions (player, hunt, hidden, at) SELECT ?1, ?2, ?3, ?4 WHERE {Uncovered}"
                              + " ON CONFLICT (player, hunt) DO UPDATE SET hidden = ?3, at = ?4 WHERE at < ?4 OR at = ?4 AND hidden > ?3", player, hunt, hidden, at);
        if (stored > 0 && hunt.Length == 0) con.Exec("DELETE FROM brought_decisions WHERE player = ?1 AND hunt <> '' AND (at < ?2 OR at = ?2 AND hidden >= ?3)", player, at, hidden);
        return stored;
    }

    /// <summary>The harvests the player's game brought before <paramref name="at"/>, in one hunt or (null) all of them, are left out or shown. By the hashes alone. For a player an account has
    /// (<paramref name="keep"/>: an account has the player, and the hunt when one is named) the decision is kept, for harvests that get their row later.</summary>
    public static bool Brought(Store store, string player, string? hunt, bool hidden, long at, bool keep = true)
    {
        using var con = store.Open();
        const string Older = "player = ?3 AND (?4 IS NULL OR hunt = ?4) AND ts * 1000 < ?2 AND (decided_at IS NULL OR decided_at < ?2 OR decided_at = ?2 AND hidden > ?1)";
        // read first: a decision that writes nothing opens no write transaction
        if (con.Scalar($"SELECT 1 FROM brought_harvests WHERE {Older} LIMIT 1", hidden, at, player, hunt) is null
            && (!keep || con.Scalar($"SELECT 1 WHERE {Uncovered} AND NOT EXISTS (SELECT 1 FROM brought_decisions WHERE player = ?1 AND hunt = ?2 AND NOT (at < ?4 OR at = ?4 AND hidden > ?3))", player, hunt ?? "", hidden, at) is null))
            return false;
        con.Begin();
        var accounts = con.Filtering ? con.Rows("SELECT DISTINCT account_id FROM brought_harvests WHERE " + Older, hidden, at, player, hunt).Select(r => (long)r[0]).ToList() : [];
        var written = con.Exec("UPDATE brought_harvests SET hidden = ?1, decided_at = ?2 WHERE " + Older, hidden, at, player, hunt);
        if (keep) written += KeepDecision(con, player, hunt ?? "", hidden, at);
        Apply(con, accounts);
        con.Commit();
        return written > 0;
    }

    // no decision of all the player's harvests that is as new covers one of ?1 player, ?3 hidden, ?4 at
    const string Uncovered = "NOT EXISTS (SELECT 1 FROM brought_decisions WHERE player = ?1 AND hunt = '' AND (at > ?4 OR at = ?4 AND hidden <= ?3))";

    /// <summary>The harvests the player's game brought, newest first. Only reads; none in a database that has no such table yet.</summary>
    public static BroughtHarvest[] List(Db con, string player) => !Stored(con) ? [] :
    [
        .. con.Rows("SELECT b.account_id, a.handle, b.kill_id, b.ts, b.hunt, b.marked, b.hidden, b.decided_at FROM brought_harvests b JOIN accounts a ON a.id = b.account_id"
                    + " WHERE b.player = ? ORDER BY b.ts DESC, b.account_id, b.kill_id", player)
            .Select(r => new BroughtHarvest((long)r[0], (string)r[1], (long)r[2], (long)r[3], r[4] as string, (long)r[5] != 0, (long)r[6] != 0, r[7] as long?)),
    ];

    // the tables of the decisions are made together
    static bool Stored(Db con) => HasTable(con, "brought_harvests");

    static bool HasTable(Db con, string name) => con.Scalar("SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = ?", name) is not null;

    /// <summary>`admin restore-brought`, there because an honest shooter can lose a harvest when another player's game brought it to him: none of the harvests the player's game brought is left out any more, as of <paramref name="now"/> (Unix milliseconds) or of the latest decision stored about him when
    /// that lies ahead, so a decision made before does not leave them out again, also for a harvest that gets its row later. The rows as they were. Null, and nothing written, when there is nothing to
    /// restore: no brought row, no stored decision and no shadowed hunt of his.</summary>
    public static BroughtHarvest[]? Restore(Store store, string player, long now)
    {
        using var con = store.Open();
        // where no decision was ever stored, the key that makes the hashes is not read (reading makes one when there is none)
        if (!Stored(con) || con.UncheckedRows("SELECT 1 WHERE EXISTS (SELECT 1 FROM brought_harvests WHERE player IS NOT NULL) OR EXISTS (SELECT 1 FROM brought_decisions)"
                                              + " OR EXISTS (SELECT 1 FROM expeditions WHERE shadowed = 1)").Count == 0)
            return null;
        // a key made now would name no one
        if (!store.HasKey) throw new InvalidOperationException("the database has no key file (.jwtkey): the stored values cannot be told apart without it");
        CheckKey(store, calls: false, write: false);  // under another key the account is not found, and what is written names no one
        var refs = new SeamRefs(store.JwtKey);
        var account = con.Rows("SELECT id, steam_id64 FROM accounts WHERE steam_id64 IS NOT NULL").FirstOrDefault(r => refs.Player((string)r[1]) == player)?[0] as long?;
        con.Begin();
        var rows = List(con, player);
        var decided = con.Scalar("SELECT MAX(at) FROM brought_decisions WHERE player = ?", player) as long?;
        var hunts = account is { } id ? con.Sharing(id).Rows("SELECT MAX(shadowed_at), MAX(shadowed = 1) FROM expeditions WHERE account_id = $a")[0] : null;
        if (rows.Length == 0 && decided is null && hunts?[1] is not 1L) return null;
        long[] times = [now, decided ?? 0, hunts?[0] as long? ?? 0, .. rows.Select(r => r.DecidedAt ?? 0)];
        var at = times.Max();
        con.Exec("UPDATE brought_harvests SET hidden = 0, decided_at = ?1 WHERE player = ?2", at, player);
        con.Exec("DELETE FROM brought_decisions WHERE player = ?", player);
        con.Exec("INSERT INTO brought_decisions (player, hunt, hidden, at) VALUES (?, '', 0, ?)", player, at);
        Apply(con, rows.Where(r => r.Hidden).Select(r => r.Account).Distinct());
        con.Commit();
        return rows;
    }

    const string Clear = "UPDATE brought_harvests SET player = NULL, hunt = NULL WHERE ";
    const string Unmarked = "marked = 0 AND hidden = 0 AND ts <= ";

    /// <summary>Before the account is deleted, in its transaction: its own brought rows go with its kills, and its hashes leave the harvests its game brought that are old enough and neither marked nor left
    /// out. The time of the delete is kept for the rows that still name it (<see cref="Purge"/>). <paramref name="now"/>: Unix seconds.</summary>
    public static void Delete(Db con, Store store, long account, long now)
    {
        con.Exec("DELETE FROM brought_harvests WHERE account_id = ?", account);
        // the key is read only when there is something to find by it (none is made then: Store.JwtKey)
        if (con.Scalar("SELECT 1 WHERE EXISTS (SELECT 1 FROM brought_harvests WHERE player IS NOT NULL) OR EXISTS (SELECT 1 FROM solo_players) OR EXISTS (SELECT 1 FROM brought_decisions)") is null
            || con.Scalar("SELECT steam_id64 FROM accounts WHERE id = ?", account) is not string steam)
            return;
        var player = new SeamRefs(store.JwtKey).Player(steam);
        con.Exec("INSERT OR IGNORE INTO decision_deletions (player, deleted_at) SELECT ?1, ?2 WHERE EXISTS (SELECT 1 FROM brought_harvests WHERE player = ?1) OR EXISTS (SELECT 1 FROM solo_players WHERE player = ?1)", player, now);
        con.Exec("DELETE FROM brought_decisions WHERE player = ?", player);
        con.Exec(Clear + "player = ?1 AND " + Unmarked + "?2", player, now - HashDays * 86400L);
    }

    /// <summary>Hourly: a solo-only row whose end and decision are both <see cref="SoloDays"/> old goes. Of a deleted account: its hashes leave the harvests brought before the delete that are
    /// <see cref="HashDays"/> old and neither marked nor left out; <paramref name="keepDays"/> after the delete they leave all of them, and its solo-only row, stored before the delete, goes once its limit
    /// has ended. A player who signed in again is told apart by the times. <paramref name="now"/>: Unix seconds.</summary>
    // The solo-only row stays until its limit ended so that deleting the account and signing in again cannot end the limit.
    public static void Purge(Store store, long now, int keepDays = SeamSettings.DefaultKeepDays)
    {
        using var con = store.Open();
        con.Exec("DELETE FROM solo_players WHERE until < ?1 AND at < ?1 * 1000", now - SoloDays * 86400L);
        // an older server's delete (after a rollback) left no time of its own, so a stored hash an account had and no account has now counts as
        // deleted from now on, unless a delete already on record is as new as the newest thing it left (an earlier account of the same player)
        var named = con.Rows(Named);
        if (named.Count > 0)
        {
            var refs = new SeamRefs(store.JwtKey);
            var held = con.Rows("SELECT steam_id64 FROM accounts WHERE steam_id64 IS NOT NULL").Select(r => refs.Player((string)r[0])).ToHashSet();
            foreach (var r in named)
            {
                var (player, had) = ((string)r[0], (long)r[1] != 0);
                if (held.Contains(player))
                    con.Exec("UPDATE solo_players SET known = 1 WHERE player = ? AND known = 0", player);
                else if (had)
                {
                    con.Exec("INSERT OR IGNORE INTO decision_deletions (player, deleted_at) SELECT ?1, ?2 WHERE NOT EXISTS (SELECT 1 FROM decision_deletions WHERE player = ?1 AND deleted_at >= ?3)", player, now, r[2]);
                    con.Exec("DELETE FROM brought_decisions WHERE player = ?", player);
                }
            }
        }
        const string Deleted = "EXISTS (SELECT 1 FROM decision_deletions d WHERE d.player = brought_harvests.player AND brought_harvests.ts <= d.deleted_at";
        var expired = now - keepDays * 86400L;
        con.Exec(Clear + Unmarked + "?1 AND " + Deleted + ")", now - HashDays * 86400L);
        con.Exec(Clear + Deleted + " AND d.deleted_at <= ?1)", expired);
        con.Exec("DELETE FROM solo_players WHERE until <= ?2 AND EXISTS (SELECT 1 FROM decision_deletions d WHERE d.player = solo_players.player AND solo_players.stored <= d.deleted_at AND d.deleted_at <= ?1)", expired, now);
        // the time of a delete stays while a solo-only row from before it does: without it the row would count as deleted anew
        con.Exec("DELETE FROM decision_deletions WHERE deleted_at <= ? AND NOT EXISTS (SELECT 1 FROM solo_players s WHERE s.player = decision_deletions.player AND s.stored <= decision_deletions.deleted_at)", expired);
    }
}
