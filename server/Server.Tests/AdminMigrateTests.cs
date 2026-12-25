using Resurgence.Server;

namespace Resurgence.Server.Tests;

// #2201: admin commands open the database without migrating it, and `admin migrate` is how a database that is behind gets there while no server may run on it (docs/deploy.md, "Restore for real")
[Collection("ProcessState")]
public class AdminMigrateTests : IDisposable
{
    readonly ProgramHost host = new();

    public void Dispose() => host.Dispose();

    /// <summary>What the runbook of a restored copy runs before the first server start.</summary>
    static readonly string[][] Runbook =
    [
        ["ban-ip", "--list"],
        ["card-copies"],
        ["ban-ip", "203.0.113.9", "test"],
        ["unban-ip", "203.0.113.9"],
    ];

    string Database => Path.Combine(host.Data, "state.db");

    [Theory]
    [InlineData(true)]   // the oldest released schema (server-1.0.0, version 22): every upgrade step since
    [InlineData(false)]  // this schema number, without a column a later start adds
    public void TheRunbooksCommandsRefuseADatabaseThatIsBehindUntilAdminMigrate(bool oldSchema)
    {
        if (oldSchema)
        {
            Directory.CreateDirectory(host.Data);
            using var con = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Database};Pooling=False");
            con.Open();
            using var command = con.CreateCommand();
            command.CommandText = Schema22 + "PRAGMA user_version = 22;";
            command.ExecuteNonQuery();
        }
        else
        {
            var state = host.Open();
            using var con = state.Store.Open();
            con.Unchecked("ALTER TABLE accounts DROP COLUMN launch_language");
        }

        foreach (var words in Runbook)
        {
            var (code, _, error) = host.Run(["admin", .. words]);
            Assert.Equal(1, code);
            Assert.Contains("run `admin migrate`", error);
        }
        var (migrated, _, failure) = host.Run(["admin", "migrate"]);
        Assert.True(migrated == 0, failure);
        // `event list` too: after the upgrade steps nothing this server makes is missing
        foreach (var words in (string[][])[.. Runbook, ["event", "list"]])
        {
            var (code, _, error) = host.Run(["admin", .. words]);
            Assert.True(code == 0, $"{string.Join(' ', words)}: {error}");
        }
    }

    [Theory]
    [InlineData("", "not a database of this server")]
    [InlineData("not a database, a text file that lies where the copy should", "file is not a database")]
    public void AdminMigrateRefusesAFileThatIsNoDatabaseAndLeavesItAsItIs(string content, string reason)
    {
        Directory.CreateDirectory(host.Data);
        File.WriteAllText(Database, content);

        var (code, _, error) = host.Run(["admin", "migrate"]);

        Assert.Equal(1, code);
        Assert.Contains(reason, error);
        Assert.Equal(content, File.ReadAllText(Database));
        Assert.Equal([Database], Directory.GetFiles(host.Data, "state.db*"));
    }

    [Fact]
    public void AdminMigrateSaysThatALockedDatabaseCannotBeReadAndWhy()
    {
        Directory.CreateDirectory(host.Data);
        using var other = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Database};Pooling=False");
        other.Open();
        using var command = other.CreateCommand();
        command.CommandText = "CREATE TABLE accounts (id); BEGIN EXCLUSIVE";
        command.ExecuteNonQuery();

        var (code, _, error) = host.Run(["admin", "migrate"]);

        Assert.Equal(1, code);
        Assert.Contains("cannot be opened or read", error);
        Assert.Contains("database is locked", error);
    }

    [Theory]
    [InlineData("event-prizes", "--apply")]
    [InlineData("mp-harvests", "--apply")]
    [InlineData("backfill-rewards", "--events", "events.json", "--apply")]
    public void ACommandThatMigratesMakesNoDatabaseWhereThereIsNone(params string[] words)
    {
        File.WriteAllText(Path.Combine(host.Root, "events.json"), "[]");
        words = [.. words.Select(w => w == "events.json" ? Path.Combine(host.Root, w) : w)];

        var (code, _, error) = host.Run(["admin", .. words]);

        Assert.Equal(1, code);
        Assert.Contains("no database at", error);
        Assert.False(File.Exists(Database));
    }

    [Fact]
    public void ANewerDatabaseIsRefusedWithTheTextTheRollOutLooksFor()
    {
        var state = host.Open();
        using (var con = state.Store.Open())
            con.Exec($"PRAGMA user_version = {Store.Version + 1}");
        // deploy/rollout.sh greps the probe's `admin news list` for this text
        foreach (var words in (string[][])[["news", "list"], ["migrate"]])
        {
            var (code, output, error) = host.Run(["admin", .. words]);
            Assert.NotEqual(0, code);
            Assert.Contains("the database is from a newer server", output + error);
        }
    }

    [Theory]
    [InlineData("evidence", "--help", "usage: admin evidence list")]
    [InlineData("migrate", "--help", "admin migrate")]
    public void HelpPrintsTheCommandsUsageAndOpensNothing(string command, string option, string usage)
    {
        var (code, output, error) = host.Run(["admin", command, option]);
        Assert.Equal(1, code);
        Assert.Contains(usage, output + error);
        Assert.False(File.Exists(Database));
    }

    [Fact]
    public void ClaimHelpOpensNothing()
    {
        var (code, output, error) = host.Run(["claim", "alice", "--help"]);
        Assert.Equal(1, code);
        Assert.Contains("claim <account", output + error);
        Assert.False(File.Exists(Database));
    }

    // the tables of a new database of server-1.0.0, as that release made them
    const string Schema22 = """
        CREATE TABLE accounts ( id INTEGER PRIMARY KEY, steam_id64 TEXT UNIQUE, handle TEXT NOT NULL UNIQUE COLLATE NOCASE, created_ts INTEGER NOT NULL, claimed_ts INTEGER, banned INTEGER NOT NULL DEFAULT 0, seasonal_events INTEGER NOT NULL DEFAULT 1, discord_invited INTEGER NOT NULL DEFAULT 0, start_kit INTEGER NOT NULL DEFAULT 0, account TEXT NOT NULL);
        CREATE TABLE tokens ( hash TEXT PRIMARY KEY, account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, created_ts INTEGER NOT NULL, expires_ts INTEGER);
        CREATE INDEX tokens_account ON tokens (account_id);
        CREATE TABLE friends ( account_id INTEGER NOT NULL, other_id INTEGER NOT NULL, state TEXT NOT NULL, PRIMARY KEY (account_id, other_id)) WITHOUT ROWID;
        CREATE INDEX friends_other ON friends (other_id);
        CREATE TABLE web_sessions ( hash TEXT PRIMARY KEY, account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, expires_ts INTEGER NOT NULL);
        CREATE TABLE uploads ( id INTEGER PRIMARY KEY, account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, ts INTEGER NOT NULL, zip_sha256 TEXT NOT NULL, user_id INTEGER, note TEXT NOT NULL);
        CREATE INDEX uploads_account ON uploads (account_id, id);
        CREATE TABLE restored_ids ( user_id INTEGER PRIMARY KEY, account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, ts INTEGER NOT NULL);
        CREATE INDEX restored_ids_account ON restored_ids (account_id);
        CREATE TABLE upload_results ( id INTEGER PRIMARY KEY, account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, ts INTEGER NOT NULL, kind TEXT NOT NULL, user_id INTEGER, handle TEXT, handle_kept INTEGER NOT NULL, reason TEXT NOT NULL);
        CREATE INDEX upload_results_account ON upload_results (account_id, id);
        CREATE TABLE wallet_log ( n INTEGER PRIMARY KEY, account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, ts INTEGER NOT NULL, currency TEXT NOT NULL, amount REAL NOT NULL, after REAL NOT NULL, summary TEXT NOT NULL, item_ids TEXT NOT NULL);
        CREATE INDEX wallet_log_account ON wallet_log (account_id, currency, n);
        CREATE TABLE missions ( account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, mission_id INTEGER NOT NULL, state INTEGER NOT NULL, objectives TEXT NOT NULL, PRIMARY KEY (account_id, mission_id)) WITHOUT ROWID;
        CREATE TABLE mission_prefs (account_id INTEGER PRIMARY KEY REFERENCES accounts (id) ON DELETE CASCADE, body TEXT NOT NULL);
        CREATE TABLE challenges ( id INTEGER PRIMARY KEY, account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, challenge_id INTEGER NOT NULL, objectives TEXT NOT NULL, objectives_hash TEXT NOT NULL, challenge_date TEXT, UNIQUE (account_id, challenge_id));
        CREATE TABLE daily_missions (account_id INTEGER PRIMARY KEY REFERENCES accounts (id) ON DELETE CASCADE, body TEXT NOT NULL);
        CREATE TABLE claims ( id INTEGER PRIMARY KEY, account_id INTEGER NOT NULL UNIQUE REFERENCES accounts (id) ON DELETE CASCADE, archived_uid INTEGER NOT NULL, handle TEXT NOT NULL, hunterscore INTEGER NOT NULL, state TEXT NOT NULL, ts INTEGER NOT NULL, decided_ts INTEGER, note TEXT NOT NULL, keep_handle INTEGER NOT NULL);
        CREATE INDEX claims_uid ON claims (archived_uid);
        CREATE TABLE claim_lookups ( account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, day INTEGER NOT NULL, n INTEGER NOT NULL, PRIMARY KEY (account_id, day)) WITHOUT ROWID;
        CREATE TABLE community_progress ( event TEXT NOT NULL, mission_id INTEGER NOT NULL, account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, count INTEGER NOT NULL, paid INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (event, mission_id, account_id)) WITHOUT ROWID;
        CREATE TABLE loadouts ( id INTEGER PRIMARY KEY, account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, name TEXT NOT NULL, color INTEGER NOT NULL, entries TEXT NOT NULL);
        CREATE INDEX loadouts_account ON loadouts (account_id, id);
        CREATE TABLE items ( account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, guid INTEGER NOT NULL, item_id INTEGER NOT NULL, slot INTEGER NOT NULL, metadata TEXT NOT NULL, units INTEGER, PRIMARY KEY (account_id, guid)) WITHOUT ROWID;
        CREATE TABLE wallet ( account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, currency TEXT NOT NULL, amount REAL NOT NULL, PRIMARY KEY (account_id, currency)) WITHOUT ROWID;
        CREATE TABLE skills ( account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, kind TEXT NOT NULL, key INTEGER NOT NULL, xp REAL NOT NULL, PRIMARY KEY (account_id, kind, key)) WITHOUT ROWID;
        CREATE TABLE kills ( account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, kill_id INTEGER NOT NULL, individual INTEGER, species INTEGER, harvest TEXT NOT NULL, PRIMARY KEY (account_id, kill_id));
        CREATE INDEX kills_individual ON kills (account_id, individual);
        CREATE TABLE harvests ( account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, kill_id INTEGER NOT NULL, body TEXT NOT NULL, hidden INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (account_id, kill_id));
        CREATE TABLE expeditions ( id INTEGER PRIMARY KEY, account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, reserve INTEGER, location_id INTEGER, start_ts REAL NOT NULL, end_ts REAL, first_event INTEGER, distance INTEGER, last_seen REAL, stats TEXT, start_time INTEGER, tent INTEGER);
        CREATE INDEX expeditions_account ON expeditions (account_id, end_ts);
        CREATE TABLE events ( id INTEGER PRIMARY KEY, account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, event INTEGER, body TEXT NOT NULL, ts REAL, individual GENERATED ALWAYS AS (json_extract(body, '$.individual')) VIRTUAL);
        CREATE INDEX events_account ON events (account_id, id);
        CREATE INDEX events_individual ON events (account_id, event, individual, id);
        CREATE TABLE pending (id INTEGER PRIMARY KEY, account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, body TEXT NOT NULL);
        CREATE INDEX pending_account ON pending (account_id, id);
        CREATE TABLE photos ( id INTEGER PRIMARY KEY, account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, hash INTEGER, photo_type INTEGER, shot_id INTEGER, individual INTEGER, file TEXT, spawn INTEGER, saved TEXT);
        CREATE INDEX photos_account ON photos (account_id);
        CREATE TABLE messages ( id INTEGER PRIMARY KEY, account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, sender INTEGER NOT NULL, content TEXT NOT NULL, ts INTEGER NOT NULL, read INTEGER NOT NULL DEFAULT 0);
        CREATE INDEX messages_unread ON messages (account_id, read);
        CREATE INDEX messages_sender ON messages (account_id, sender, id);
        CREATE TABLE profile (account_id INTEGER PRIMARY KEY REFERENCES accounts (id) ON DELETE CASCADE, body TEXT NOT NULL);
        CREATE TABLE statistics ( account_id INTEGER PRIMARY KEY REFERENCES accounts (id) ON DELETE CASCADE, user_stats TEXT NOT NULL, distance REAL NOT NULL, duration REAL NOT NULL, bust_through_score INTEGER, lane_bandit_score INTEGER);
        CREATE TABLE achievements ( account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, id INTEGER NOT NULL, category_id INTEGER NOT NULL, group_id INTEGER NOT NULL, value TEXT NOT NULL, triggers TEXT NOT NULL, PRIMARY KEY (account_id, id));
        CREATE TABLE trophies (n INTEGER PRIMARY KEY, account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, source TEXT NOT NULL, id TEXT NOT NULL, node TEXT NOT NULL);
        CREATE INDEX trophies_account ON trophies (account_id, source, id);
        CREATE TABLE lodges (n INTEGER PRIMARY KEY, account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, source TEXT NOT NULL, id TEXT NOT NULL, node TEXT NOT NULL);
        CREATE INDEX lodges_account ON lodges (account_id, source, id);
        CREATE TABLE extras ( account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, path TEXT NOT NULL, body TEXT NOT NULL, PRIMARY KEY (account_id, path));
        CREATE TABLE restore_audit ( id INTEGER PRIMARY KEY, account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE, ts INTEGER NOT NULL, zip_sha256 TEXT NOT NULL, mode TEXT NOT NULL, report TEXT NOT NULL);
        CREATE INDEX restore_audit_account ON restore_audit (account_id, ts);
        """;
}
