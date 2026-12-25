// Per-player aggregates (docs/server.md#per-player-aggregates): rows kept for each account in a table of their own, so that a board or a count is a query and not a scan of every player's data.
// One mechanism for all of them: a harvest updates them in its own transaction, whatever changes whether a harvest counts rebuilds the account's rows, and the schema step fills them once.
using System.Text.Json.Nodes;

namespace Resurgence.Server;

/// <summary>One per-player aggregate. The table is keyed by `account_id` but is not in <see cref="Store.PlayerTables"/> (its readers span accounts), so its SQL names the account itself and `$a` is not used on it.
/// A new aggregate is a class that implements this and a line in <see cref="Aggregates.All"/>: no hook point changes.</summary>
public interface IAggregate
{
    /// <summary>The table; the schema step runs <see cref="Schema"/> and fills the aggregate when it does not exist yet.</summary>
    string Table { get; }

    /// <summary>`CREATE TABLE` and `CREATE INDEX` statements, each with IF NOT EXISTS.</summary>
    string Schema { get; }

    /// <summary>A second table of the same columns, made by <see cref="Schema"/> and written by <see cref="Rebuild"/>: the rows an account sees of itself where they differ from what others see (Withheld.cs); null for none.</summary>
    string? Own => null;

    /// <summary>A text that changes when the rules that shape the rows change (a version constant of the code the rebuild reads, a table of facts it consults, the event setting): the start fills the table again when it differs from the one it was filled under.
    /// Null when this connection cannot tell (an aggregate that needs the server state, <see cref="Db.Campaign"/>, on a store opened without one): the table is then created if it is missing and otherwise left as it is.</summary>
    string? Fingerprint(Db con);

    /// <summary>Whether the rows filled under <paramref name="filledUnder"/> may be served until they are filled under <paramref name="fingerprint"/> (both without the `;counted` mark), so that the start can listen first
    /// (<see cref="Aggregates.Defer"/>): they must be the same board by the previous rule, not another one (a wider rule misses the harvests it adds until the swap). False (the default): filled before the server listens.</summary>
    bool StandsIn(string filledUnder, string fingerprint) => false;

    /// <summary>A harvest was stored as <paramref name="kill"/> of the account of <paramref name="con"/>, in the harvest's transaction: update the rows it changes. Cheaper than <see cref="Rebuild"/>, and equal to it.</summary>
    void OnHarvest(Db con, long kill);

    /// <summary>Write the account's rows again from its data, in the caller's transaction, replacing what it had: the one way to put right whatever changed whether a harvest counts. The account is that of <paramref name="con"/>;
    /// one that does not exist (deleted) or is banned has no rows. Its cost is the account's own data, once (no scan of the others').</summary>
    void Rebuild(Db con);
}

/// <summary>What an aggregate reads from the running server and cannot from the database: the event of the campaign that runs and how many of an account's harvests count for it (<see cref="State"/>, which judges their ammunition
/// by today's rule), and the competitions of settings.json. The store hands it to every connection it opens (<see cref="Db.Campaign"/>); a store opened by a tool with no server state has none, and then `event_counts` and
/// `competition_entries` get no rows.</summary>
public interface ICampaignCount
{
    /// <summary>The event of the campaign that runs (null: none).</summary>
    string? Event { get; }

    /// <summary>The rule that shapes the counts: the event, its window, the campaign's animal and its possessed coats, and the version of the counting code. A change of it refills the table at the next start.</summary>
    string Rule { get; }

    /// <summary>How many of the harvests of the account of <paramref name="con"/> count for <see cref="Event"/>: all of them, or only the kill <paramref name="kill"/>; with <paramref name="own"/> false without those left out for others.</summary>
    long Count(Db con, long? kill, bool own);

    /// <summary>The server's clock (Unix seconds): a competition before its `visible_from` is not told to the player.</summary>
    double Now { get; }

    /// <summary>The competitions of settings.json in force (<see cref="CompetitionEntriesTable"/>); null until the state has read them.</summary>
    IReadOnlyList<Competition>? Competitions { get; }

    /// <summary>Writes the hunterscore others see of the account of <paramref name="con"/> (Withheld.cs), in the caller's transaction.</summary>
    void StoreShownScore(Db con);

    /// <summary>The place of the account of <paramref name="con"/> on the board of <paramref name="c"/> as that account sees it, read in the caller's transaction; null when it is not on it.</summary>
    long? CompetitionPlace(Db con, Competition c);

    /// <summary>The text of the notice that a harvest counted for <paramref name="c"/> (and, when <paramref name="place"/> is set, that the account's place changed), in the account's language.</summary>
    string CountedToast(Db con, Competition c, long? place);

    /// <summary>The `update 3` notice of the game that shows <paramref name="text"/>.</summary>
    JsonObject Toast(string text);
}

/// <summary>The aggregates, and the entry every hook point calls (never an aggregate directly), in the caller's transaction.</summary>
public static class Aggregates
{
    /// <summary>In front of a mark: the table was left for after the start (<see cref="Defer"/>) and not filled since. No fingerprint starts with it, so every other read of the mark finds the table out of date.</summary>
    internal const string Pending = "pending;";

    public static readonly IReadOnlyList<IAggregate> All = [BestsTable.Instance, EventCountsTable.Instance, CompetitionEntriesTable.Instance];

    /// <summary>A harvest was stored: <see cref="State.StoreHarvest"/>, for the account that holds it (a harvest credited to the member who shot the animal is stored for him). A banned account has no rows
    /// (a member banned during a session is still credited): nothing is updated for it, as <see cref="Rebuild"/> would leave it none.</summary>
    public static void OnHarvest(Db con, long kill)
    {
        if (con.Scalar("SELECT banned FROM accounts WHERE id = ?", con.Account) is not 0L) return;
        Touched(con, con.Account!.Value);
        foreach (var aggregate in All)
            aggregate.OnHarvest(con, kill);
    }

    /// <summary>Whatever changes whether a harvest counts for <paramref name="account"/> (a rescore, a disqualification, hiding a harvest, a harvest moved to its shooter, a restore, a claim, a ban or its lifting, deleting the account):
    /// its rows of every aggregate are made again. <paramref name="con"/> may be any connection in the transaction, of this account or not.</summary>
    public static void Rebuild(Db con, long account)
    {
        var mine = con.Sharing(account);
        Touched(con, account);
        foreach (var aggregate in All)
            aggregate.Rebuild(mine);
        if (!mine.Filtering) return;
        mine.Campaign?.StoreShownScore(mine);
        Decisions.Withdraw(mine);
    }

    /// <summary>The schema step (every start, guarded by the tables and their fingerprints): an aggregate whose table does not exist, or whose <see cref="IAggregate.Fingerprint"/> differs from the one it was filled under
    /// (`aggregate_marks`), is created and filled for every account, from the data its rebuild reads. The harvests after it keep it right; a change of the rules that shape its rows refills it at the next start.</summary>
    public static void Migrate(Db con, List<IAggregate>? deferred = null)
    {
        con.Script("""
            CREATE TABLE IF NOT EXISTS aggregate_marks (name TEXT PRIMARY KEY, fingerprint TEXT NOT NULL) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS aggregate_touched (aggregate TEXT NOT NULL, account_id INTEGER NOT NULL, fill INTEGER, PRIMARY KEY (aggregate, account_id)) WITHOUT ROWID
            """);
        foreach (var aggregate in All)
        {
            if (deferred?.Contains(aggregate) == true) continue;  // filled after the start: its mark says so meanwhile
            var made = (long)con.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = ?", aggregate.Table)! > 0;
            var fingerprint = aggregate.Fingerprint(con);
            if (made) con.Script(aggregate.Schema);  // a table added to an aggregate that is there already
            if (made && (fingerprint is null || con.Scalar("SELECT fingerprint FROM aggregate_marks WHERE name = ?", aggregate.Table) is string mark && mark == fingerprint)) continue;
            if (fingerprint is null)
            {
                con.Script(aggregate.Schema);
                continue;
            }
            if (made && Defer(con, aggregate, fingerprint, deferred)) continue;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            Fill(con, aggregate, fingerprint);
            if (con.Scalar("SELECT 1 FROM accounts LIMIT 1") is not null)  // not on an empty database, so not on the one in memory Store.Expected reads: it would end up in a command's output
                Console.WriteLine($"{aggregate.Table}: filled from every account's data in {timer.ElapsedMilliseconds} ms (new table or new rule)");
        }
    }

    /// <summary>In the caller's transaction, at a start that may fill after it listens (<paramref name="deferred"/>: `serve`): a table that was filled whole under another rule, whose rows stand in under this one
    /// (<see cref="IAggregate.StandsIn"/>), is left as it is and added to <paramref name="deferred"/> for <see cref="Refill"/>. Its mark becomes <see cref="Pending"/> and the rule of this start, with this transaction (the next start compares with that rule, not the older one: what this one dropped may have lost rows since): after a server stopped
    /// before the refill, or a refill that failed, the next start listens and tries again, and a rollback to the previous server finds no mark of its own and fills the table before it listens. Never across a change of who is counted (`;counted`): those rows would show others what is left out for them.</summary>
    internal static bool Defer(Db con, IAggregate aggregate, string fingerprint, List<IAggregate>? deferred)
    {
        const string counted = ";counted";
        if (deferred is null || con.Scalar("SELECT fingerprint FROM aggregate_marks WHERE name = ?", aggregate.Table) is not string mark || mark == fingerprint) return false;
        var filled = mark.StartsWith(Pending, StringComparison.Ordinal) ? mark[Pending.Length..] : mark;
        if (filled.EndsWith(counted, StringComparison.Ordinal) != fingerprint.EndsWith(counted, StringComparison.Ordinal)
            || !aggregate.StandsIn(filled.Replace(counted, ""), fingerprint.Replace(counted, ""))) return false;
        con.Exec("UPDATE aggregate_marks SET fingerprint = ? WHERE name = ?", Pending + fingerprint, aggregate.Table);
        deferred.Add(aggregate);
        Console.WriteLine($"{aggregate.Table}: its rule changed: the rows of the previous one are served until it is filled again after the start");
        return true;
    }

    /// <summary>The fill a start left for after it (<see cref="Defer"/>): swapped in by <see cref="FillSwapped"/> under the rule of this moment, unless another process filled the table under it meanwhile.</summary>
    internal static void Refill(Store store, IAggregate aggregate)
    {
        lock (FillLock)  // the rule is read inside it: a settings edit's fill waits for this one, so the mark says what was filled
        {
            string fingerprint;
            using (var con = store.Open())
            {
                fingerprint = aggregate.Fingerprint(con)!;
                if (con.Scalar("SELECT fingerprint FROM aggregate_marks WHERE name = ?", aggregate.Table) is string mark && mark == fingerprint) return;
            }
            var timer = System.Diagnostics.Stopwatch.StartNew();
            if (FillSwapped(store, aggregate, fingerprint) is not null)  // null: another process took over, and writes the table and its mark
                Console.WriteLine($"{aggregate.Table}: filled from every account's data in {timer.ElapsedMilliseconds} ms after the start");
        }
    }

    /// <summary>The aggregate's table made and filled for every account from the data its rebuild reads, and marked with <paramref name="fingerprint"/>, in the caller's transaction. <see cref="Migrate"/> does it when the table is missing or was made under another rule;
    /// `admin campaign-check` times it.</summary>
    internal static void Fill(Db con, IAggregate aggregate, string fingerprint)
    {
        con.Script(aggregate.Schema);
        con.Exec($"DELETE FROM {aggregate.Table}");
        if (aggregate.Own is { } own) con.Exec($"DELETE FROM {own}");
        con.Exec("DELETE FROM aggregate_touched WHERE aggregate = ?", aggregate.Table);  // what a server killed during a swapped fill left
        foreach (var id in con.Rows("SELECT id FROM accounts ORDER BY id").Select(r => (long)r[0]).ToList())
            aggregate.Rebuild(con.Sharing(id));
        con.Exec("INSERT OR REPLACE INTO aggregate_marks (name, fingerprint) VALUES (?, ?)", aggregate.Table, fingerprint);
    }

    // `aggregate_touched`, shared by every process on the database: while a swapped fill of an aggregate builds, it holds one row (account 0, `fill` = that fill's number) and the accounts whose rows a harvest or a rebuild
    // wrote since the build read them. Empty otherwise (a fill that died leaves rows until the next fill of that aggregate, at most one per account).
    static void Touched(Db con, long account) =>
        con.Exec("INSERT OR IGNORE INTO aggregate_touched (aggregate, account_id) SELECT aggregate, ? FROM aggregate_touched WHERE account_id = 0", account);

    static readonly object FillLock = new();

    /// <summary><see cref="Fill"/> without the long write lock (#2055): the table's mark goes first (a fill that fails anywhere leaves none, so the next read or start fills again; a <see cref="Pending"/> mark stays, and says the same), the rows are built in a temporary table of the same name (SQLite reads an
    /// unqualified name from `temp` first, so the aggregate's own SQL builds there, in a read snapshot that takes no lock), the accounts a harvest or a rebuild of any process changed meanwhile (`aggregate_touched`) are built again there in a few
    /// rounds, and one write transaction replaces the table's rows, builds the last few of those accounts in the table itself and writes the new mark. A harvest that commits mid-build raises its notices against the old rows; the swap makes
    /// the table right. A newer fill of the same table (another process) takes over: this one then writes nothing, logs that and returns null. Own connection; else returns the milliseconds the write lock was held by the swap.</summary>
    internal static long? FillSwapped(Store store, IAggregate aggregate, string fingerprint, bool log = true)
    {
        var table = aggregate.Table;
        string[] tables = aggregate.Own is { } own ? [table, own] : [table];
        var fill = Random.Shared.NextInt64();
        lock (FillLock)
        {
            using var con = store.Open();
            try
            {
                con.Begin();
                con.Exec("DELETE FROM aggregate_marks WHERE name = ? AND fingerprint NOT LIKE ?", table, Pending + "%");
                con.Exec("DELETE FROM aggregate_touched WHERE aggregate = ?", table);
                con.Exec("INSERT INTO aggregate_touched (aggregate, account_id, fill) VALUES (?, 0, ?)", table, fill);
                con.Commit();
                con.Script(aggregate.Schema);
                foreach (var t in tables)
                    con.Script($"DROP TABLE IF EXISTS temp.{t}; CREATE TEMP TABLE {t} AS SELECT * FROM main.{t} WHERE 0; CREATE INDEX temp.fill_{t} ON {t} (account_id)");
                var accounts = con.Rows("SELECT id FROM accounts ORDER BY id").Select(r => (long)r[0]).ToList();
                // ponytail: at most CatchUpRounds rounds outside the lock, then what is still touched (more than CatchUpLeft only when harvests come faster than the rounds) is built again in the swap's write transaction
                for (var round = 0; ; round++)
                {
                    con.BeginRead();
                    foreach (var id in accounts)
                        aggregate.Rebuild(con.Sharing(id));
                    con.Commit();  // the temporary rows stay
                    con.Begin();
                    var held = System.Diagnostics.Stopwatch.StartNew();  // after the lock is ours
                    if (con.Scalar("SELECT fill FROM aggregate_touched WHERE aggregate = ? AND account_id = 0", table) is not long owner || owner != fill)
                    {
                        con.Rollback();
                        if (log) Console.WriteLine($"{table}: another refill took over, this one writes nothing");
                        return null;
                    }
                    accounts = con.Rows("SELECT account_id FROM aggregate_touched WHERE aggregate = ? AND account_id <> 0", table).Select(r => (long)r[0]).ToList();
                    if (accounts.Count > CatchUpLeft && round < CatchUpRounds)
                    {
                        con.Exec("DELETE FROM aggregate_touched WHERE aggregate = ? AND account_id <> 0", table);
                        con.Commit();
                        continue;
                    }
                    foreach (var t in tables)
                    {
                        con.Exec($"DELETE FROM main.{t}");
                        con.Exec($"INSERT INTO main.{t} SELECT * FROM temp.{t}");
                        con.Script($"DROP TABLE temp.{t}");
                    }
                    foreach (var id in accounts)
                        aggregate.Rebuild(con.Sharing(id));
                    con.Exec("DELETE FROM aggregate_touched WHERE aggregate = ?", table);
                    con.Exec("INSERT OR REPLACE INTO aggregate_marks (name, fingerprint) VALUES (?, ?)", table, fingerprint);
                    con.Commit();
                    if (log) Console.WriteLine($"{table}: write lock held {held.ElapsedMilliseconds} ms by the swap");
                    return held.ElapsedMilliseconds;
                }
            }
            finally  // a pooled connection keeps its temporary table: a failed fill must not leave it shadowing the real one
            {
                try { con.Rollback(); } catch (Microsoft.Data.Sqlite.SqliteException) { }  // none open after a good fill
                try
                {
                    foreach (var t in tables)
                        con.Script($"DROP TABLE IF EXISTS temp.{t}");
                    // stop the recording of a fill that failed; if the database stays locked the next fill of the table clears it
                    con.Exec("DELETE FROM aggregate_touched WHERE aggregate = ?1 AND EXISTS (SELECT 1 FROM aggregate_touched WHERE aggregate = ?1 AND account_id = 0 AND fill = ?2)", table, fill);
                }
                catch (Microsoft.Data.Sqlite.SqliteException) { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); }  // never hand a connection that shadows the table back to the pool
            }
        }
    }

    const int CatchUpRounds = 4, CatchUpLeft = 16;
}
