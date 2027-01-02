// One sqlite connection, scoped to one account. `$a` in SQL is the account id; SQL that touches a per-player table
// without it is refused, so a missed filter fails in the tests instead of leaking another player's rows.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Resurgence.Server;

/// <summary>One sqlite connection (from the pool) plus the transaction of a Python `with con:` block (Begin … Commit;
/// Dispose rolls back). Plain `?` placeholders bind in order like sqlite3's; `?N` ones by number; `$a` is the account.
/// Begin is BEGIN IMMEDIATE, for a transaction that may write (a read that upgrades later can fail with SQLITE_BUSY);
/// BeginRead is a deferred BEGIN, for a read that needs one snapshot and must not wait for a writer.</summary>
public sealed class Db : IDisposable
{
    // each reference to a per-player table (FROM, JOIN, INTO, UPDATE, comma join) needs its own `$a` in the statement
    // ponytail: a text check, not a parser; an `$a` that is bound but not used as a filter is not caught
    static readonly Regex PlayerTable = new(
        @"(?:\b(?:FROM|JOIN|INTO|UPDATE)\s+|,\s*)(?:" + string.Join('|', Store.PlayerTables) + @")\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex AccountParam = new(@"\$a\b", RegexOptions.Compiled);

    readonly SqliteConnection con;
    readonly long? account;
    readonly bool owns = true;
    bool inTx;
    long lockedAt;  // when Begin took the write lock (Stopwatch ticks)
    string? lockedBy, lockedFile;  // who took the write lock (the method, its source file); lockedBy is null in a read transaction

    // by database file: how many of this process's connections are asking for the write lock now (YieldToWriters)
    static readonly ConcurrentDictionary<string, StrongBox<int>> Askers = new();

    readonly StrongBox<int> asking;

    /// <summary>The queries made since <see cref="Note"/> began, each with what it returned; null: none are noted.</summary>
    List<(string Sql, object?[] Args, List<object[]> Rows)>? noted;

    /// <summary>A write transaction that holds the lock longer than this is logged (#1159): the heartbeats and harvests queue behind it.</summary>
    const double LongWriteMs = 500;

    /// <summary>Where the long write's line goes; the tests catch it.</summary>
    public static Action<string> LogLongWrite = Console.Error.WriteLine;

    /// <summary>The account this connection serves, null for the shared tables only (accounts, tokens).</summary>
    public long? Account => account;

    /// <summary>What the store was given to count the campaign's harvests (<see cref="EventCountsTable"/>); null for a store opened without a server state.</summary>
    internal ICampaignCount? Campaign { get; init; }

    /// <summary>The store applies the anti-cheat service's decisions to what others see (<see cref="Store.Filtering"/>).</summary>
    internal bool Filtering { get; set; }

    /// <summary>While a harvest's missions are counted (<see cref="State.CountedBy"/>): what they counted the kill for, one object per mission, daily or community mission (null: not collecting). Recording only.</summary>
    internal System.Text.Json.Nodes.JsonArray? Counted { get; set; }

    /// <summary>The kill the event campaign counted last, and its event (<see cref="EventCountsTable.OnHarvest"/>): the context of the kill records it without counting again. Recording only.</summary>
    internal (long Kill, string Event)? Campaigned { get; set; }

    internal Db(string connectionString, long? account)
    {
        this.account = account;
        con = new SqliteConnection(connectionString);
        con.Open();
        asking = Askers.GetOrAdd(con.DataSource, _ => new());
        try
        {
            // per connection, unlike journal_mode=WAL, which is set once with the schema
            Script("PRAGMA synchronous = NORMAL; PRAGMA busy_timeout = 5000; PRAGMA foreign_keys = ON");
        }
        catch
        {
            con.Dispose();
            throw;
        }
    }

    Db(SqliteConnection shared, long account)
    {
        con = shared;
        this.account = account;
        owns = false;
        asking = Askers.GetOrAdd(con.DataSource, _ => new());
    }

    /// <summary>This connection, and the transaction it is in, as another account's: `$a` is `other` in what is run through the result, which is the one way a change spans two accounts in one transaction.
    /// It must not outlive this Db, which owns the connection and the transaction (a view's Begin and Commit throw).</summary>
    public Db Sharing(long other) => Unnoted(new Db(con, other) { Campaign = Campaign, Filtering = Filtering });

    // what a noted read does past Rows and Scalar is not checked again, so it is refused (Note)
    T Unnoted<T>(T passed) => noted is null ? passed : throw Refused();

    bool refused;  // the read half catches what a player's data throws, so a refusal is also kept for Note to throw

    InvalidOperationException Refused()
    {
        refused = true;
        return new("a noted read goes through Rows and Scalar only");
    }

    /// <summary>Run statements as written, no account check: the schema and the pragmas.</summary>
    internal void Script(string sql)
    {
        using var c = con.CreateCommand();
        c.CommandText = sql;
        c.ExecuteNonQuery();
    }

    /// <summary>A query as written, no account check, no parameters (it may read the per-player tables of every account): its rows.</summary>
    internal List<object[]> UncheckedRows(string sql)
    {
        using var c = Unnoted(con).CreateCommand();
        c.CommandText = sql;
        using var r = c.ExecuteReader();
        var rows = new List<object[]>();
        while (r.Read())
        {
            var row = new object[r.FieldCount];
            r.GetValues(row);
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>One statement as written, no account check, no parameters; the rows it changed.</summary>
    internal int Unchecked(string sql)
    {
        using var c = Unnoted(con).CreateCommand();
        c.CommandText = sql;
        return c.ExecuteNonQuery();
    }

    /// <summary>A transaction that only reads (BEGIN, deferred): one snapshot, and it never takes the write lock, so it does not wait for a writer (WAL). A write in it may fail with SQLITE_BUSY: end it with Commit before writing.</summary>
    public void BeginRead()
    {
        if (!owns) throw new InvalidOperationException("a shared view takes part in its owner's transaction");
        Script("BEGIN");
        inTx = true;
    }

    /// <summary>`Begin` for a transaction that writes, `BeginRead` for one that does not: a dry run reads with the second, so it never holds the write lock a player's heartbeat waits for (#1199).</summary>
    public void Begin(bool writes, [CallerMemberName] string? by = null, [CallerFilePath] string? file = null)
    {
        if (writes) Begin(by, file);
        else BeginRead();
    }

    /// <summary>Take the write lock. `by` and `file` are the compiler's (the caller's name): the line that says who held the lock longer than <see cref="LongWriteMs"/>.</summary>
    public void Begin([CallerMemberName] string? by = null, [CallerFilePath] string? file = null)
    {
        if (!owns) throw new InvalidOperationException("a shared view takes part in its owner's transaction");
        Interlocked.Increment(ref asking.Value);
        try { Script("BEGIN IMMEDIATE"); }
        finally { Interlocked.Decrement(ref asking.Value); }
        inTx = true;
        lockedAt = Stopwatch.GetTimestamp();
        (lockedBy, lockedFile) = (by, file);
    }

    /// <summary>Other connections of this process that are in <see cref="Begin(string?, string?)"/> on this database now.</summary>
    internal int WritersWaiting => Volatile.Read(ref asking.Value);

    /// <summary>For a pass that takes the write lock in a loop, before it takes it again: those waiting for it go first. SQLite's busy wait is no queue: a waiter looks again only after a sleep of up to 100 ms, so
    /// a loop that asks again at once keeps winning (#2080). At most <paramref name="atMost"/>, so that steady traffic does not stop the pass. Returns how long it waited.</summary>
    internal TimeSpan YieldToWriters(TimeSpan atMost)
    {
        var since = Stopwatch.GetTimestamp();
        while (WritersWaiting > 0 && Stopwatch.GetElapsedTime(since) < atMost)
            Thread.Sleep(1);
        return Stopwatch.GetElapsedTime(since);
    }

    /// <summary>Runs <paramref name="read"/> and returns every query it made here with its rows, for <see cref="Unchanged"/>. It must read only, and through this connection.</summary>
    internal List<(string Sql, object?[] Args, List<object[]> Rows)> Note(Action read)
    {
        var made = noted = [];
        refused = false;
        try { read(); }
        finally { noted = null; }
        return refused ? throw Refused() : made;
    }

    /// <summary>Whether every noted query still returns the rows it returned: what was worked out from them is what would be worked out now.</summary>
    internal bool Unchanged(List<(string Sql, object?[] Args, List<object[]> Rows)> reads)
    {
        static bool Same(object a, object b) => a is byte[] x ? b is byte[] y && x.AsSpan().SequenceEqual(y) : a.Equals(b);
        foreach (var (sql, args, rows) in reads)
        {
            var now = Rows(sql, args);
            if (now.Count != rows.Count)
                return false;
            for (var i = 0; i < now.Count; i++)
                for (var j = 0; j < now[i].Length; j++)
                    if (!Same(now[i][j], rows[i][j]))
                        return false;
        }
        return true;
    }

    public void Commit()
    {
        if (!owns) throw new InvalidOperationException("a shared view takes part in its owner's transaction");
        Script("COMMIT");
        Release();
    }

    public void Rollback()
    {
        if (!owns) throw new InvalidOperationException("a shared view takes part in its owner's transaction");
        Script("ROLLBACK");
        Release();
    }

    void Release()
    {
        inTx = false;
        if (lockedBy is not { } by)
            return;
        lockedBy = null;
        var ms = Stopwatch.GetElapsedTime(lockedAt).TotalMilliseconds;
        if (ms > LongWriteMs)
            LogLongWrite($"write lock held {ms:0} ms by {Path.GetFileNameWithoutExtension(lockedFile)}.{by}");
    }

    SqliteCommand Cmd(string sql, object?[] args)
    {
        var tables = PlayerTable.Count(sql);
        var bound = AccountParam.Count(sql);
        if (tables > bound)
            throw new InvalidOperationException($"SQL touches a per-player table {tables}x but binds $a {bound}x: {sql}");
        if (bound > 0 && account is null)
            throw new InvalidOperationException($"SQL uses $a but this connection has no account: {sql}");
        var cmd = con.CreateCommand();
        var sb = new StringBuilder(sql.Length + 8);
        var n = 0;
        for (var i = 0; i < sql.Length; i++)
        {
            sb.Append(sql[i]);
            if (sql[i] == '?' && (i + 1 == sql.Length || !char.IsAsciiDigit(sql[i + 1]))) sb.Append(++n);
        }
        // `$a` becomes the parameter after the caller's: a named parameter would share the number of the first `?N`
        cmd.CommandText = AccountParam.Replace(sb.ToString(), $"?{args.Length + 1}");
        if (bound > 0)
            cmd.Parameters.AddWithValue($"?{args.Length + 1}", account);
        for (var i = 0; i < args.Length; i++)
            cmd.Parameters.AddWithValue($"?{i + 1}", args[i] switch
            {
                null => DBNull.Value,
                JsonNode j => Py.Sql(j),
                bool b => b ? 1L : 0L,
                var v => v,
            });
        return cmd;
    }

    public int Exec(string sql, params object?[] args)
    {
        using var c = Unnoted(Cmd(sql, args));
        return c.ExecuteNonQuery();
    }

    public List<object[]> Rows(string sql, params object?[] args)
    {
        using var c = Cmd(sql, args);
        using var r = c.ExecuteReader();
        var rows = new List<object[]>();
        while (r.Read())
        {
            var row = new object[r.FieldCount];
            r.GetValues(row);
            rows.Add(row);
        }
        noted?.Add((sql, args, rows));
        return rows;
    }

    public object? Scalar(string sql, params object?[] args)
    {
        if (noted is not null)
            return Rows(sql, args) is [var first, ..] ? first[0] : null;
        using var c = Cmd(sql, args);
        return c.ExecuteScalar();
    }

    public long Insert(string sql, params object?[] args)
    {
        Exec(sql, args);
        return (long)Scalar("SELECT last_insert_rowid()")!;
    }

    public void Dispose()
    {
        if (!owns)
            return;
        if (inTx)
        {
            try { Script("ROLLBACK"); }
            catch (SqliteException) { }  // the connection is closed below either way
            Release();
        }
        con.Dispose();
    }
}
