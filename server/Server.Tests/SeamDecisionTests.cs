using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The anti-cheat service's side of a test of its decisions: the settings, its changes and the pages of a `sync` that carry them. All values are invented.</summary>
static class Decided
{
    public static Seam Seam(State state, FakeService service, string tmp, string mode = "observe", Action<string>? log = null)
    {
        var cfg = new JsonObject(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
        var secret = Path.Combine(tmp, "secret");
        File.WriteAllText(secret, Convert.ToBase64String(service.Key));
        cfg[SeamSettings.Mode] = mode;
        cfg[SeamSettings.Service] = "https://service.test";
        cfg[SeamSettings.SecretFile] = secret;
        return new Seam(state, cfg, new HttpClient(service), log: log ?? (_ => { }));
    }

    public static JsonObject Shadow(string player, string hunt, int shadow, long at) => new() { ["player"] = player, ["hunt"] = hunt, ["shadow"] = shadow, ["at"] = at };

    public static JsonObject Solo(string player, long until, long at) => new() { ["player"] = player, ["solo"] = until, ["at"] = at };

    public static JsonObject Brought(string player, string? hunt, int brought, long at) => new() { ["player"] = player, ["hunt"] = hunt, ["brought"] = brought, ["at"] = at };

    static int pages;

    public static Task<(int, JsonNode?)?> Page(JsonNode? cursor, bool more, params JsonObject[] changes) => Task.FromResult<(int, JsonNode?)?>((200, new JsonObject
    {
        ["changes"] = new JsonArray([.. changes.Select(c => c.DeepClone())]), ["cursor"] = cursor?.DeepClone(), ["more"] = more, ["prefixes"] = new JsonArray(),
    }));

    /// <summary>One `sync` that brings <paramref name="changes"/> and says more wait: true when none of them wrote anything.</summary>
    public static Task<bool> Deliver(this Seam seam, FakeService service, params JsonObject[] changes)
    {
        service.Answer = (_, _, _) => Page(Interlocked.Increment(ref pages), true, changes);
        return seam.SyncAsync();
    }
}

/// <summary>Storing the service's decisions: the schema, what is applied and refused, the cursor and the pages (docs/server.md#anti-cheat-service).</summary>
public class SeamDecisionTests : StateTestBase
{
    const long Player = 1001;
    const string Steam = "76561190000002001";  // invented

    readonly FakeService service = new();
    readonly ConcurrentQueue<string> log = new();
    double now = 1_800_000_000;
    readonly string player, hunt;

    public SeamDecisionTests()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Clock = () => now };
        state.CreateAccount(Player, "player_one", Steam);
        state.NoteLaunch(Player, "lodge_id=100&reserve=2"u8.ToArray());
        var refs = new SeamRefs(state.Store.JwtKey);
        player = refs.Player(Steam);
        using var con = state.Store.Open(Player);
        var row = con.Rows("SELECT id, start_ts FROM expeditions WHERE account_id = $a").Single();
        hunt = refs.Hunt((long)row[0], Convert.ToDouble(row[1]));
    }

    Seam NewSeam() => Decided.Seam(state, service, tmp, log: log.Enqueue);

    long At => (long)(now * 1000);

    static string Table(Store store, string sql)
    {
        using var con = store.Open();
        return string.Join("\n", con.UncheckedRows(sql).Select(r => string.Join("|", r)));
    }

    string Stored() => Table(state.Store, "SELECT 'hunt', account_id, shadowed, shadowed_at FROM expeditions")
                       + "\n" + Table(state.Store, "SELECT 'solo', * FROM solo_players ORDER BY player")
                       + "\n" + Table(state.Store, "SELECT 'brought', * FROM brought_harvests ORDER BY account_id, kill_id");

    void Row(long kill, long ts, string? bringer = null, string? of = null)
    {
        using var con = state.Store.Open();
        con.Exec("INSERT INTO brought_harvests (account_id, kill_id, ts, player, hunt) VALUES (?, ?, ?, ?, ?)", Player, kill, ts, bringer ?? player, of ?? hunt);
    }

    [Fact]
    public void ADatabaseWithoutTheSchemaObjectsGetsThemAtAStartAndKeepsItsVersionAndRows()
    {
        const string Schema = "SELECT name, type, sql FROM sqlite_master WHERE name LIKE 'brought_%' OR name IN ('solo_players', 'decision_deletions', 'expeditions_shadowed_account') UNION ALL"
                              + " SELECT name, type, \"notnull\" FROM pragma_table_info('expeditions') WHERE name LIKE 'shadowed%' ORDER BY 1";
        const string Rows = "SELECT * FROM accounts";
        var (schema, rows) = (Table(state.Store, Schema), Table(state.Store, Rows));
        foreach (var name in (string[])["brought_harvests|table", "brought_harvests_player|index", "brought_decisions|table", "decision_deletions|table", "solo_players|table", "expeditions_shadowed_account|index", "shadowed|INTEGER", "shadowed_at|INTEGER"])
            Assert.Contains(name, schema);
        var version = Table(state.Store, "PRAGMA user_version");
        using (var con = state.Store.Open())
            con.Unchecked("DROP INDEX expeditions_shadowed_account; ALTER TABLE expeditions DROP COLUMN shadowed; ALTER TABLE expeditions DROP COLUMN shadowed_at; DROP TABLE solo_players; DROP TABLE brought_harvests; DROP TABLE brought_decisions; DROP TABLE decision_deletions");
        var opened = new Store(Db);
        Assert.Equal((schema, rows, version), (Table(opened, Schema), Table(opened, Rows), Table(opened, "PRAGMA user_version")));
    }

    [Fact]
    public async Task AReplayedOrOlderChangeWritesNothingAlsoAfterARestart()
    {
        Row(1, (long)now - 100);
        var at = At;
        JsonObject[] page = [Decided.Shadow(player, hunt, 1, at), Decided.Solo(player, (long)now + 3600, at), Decided.Brought(player, null, 0, at + 1)];
        Assert.False(await NewSeam().Deliver(service, page));
        var stored = Stored();
        Assert.Contains($"hunt|{Player}|1|{at}", stored);
        Assert.Contains($"solo|{player}|{(long)now + 3600}|{at}", stored);
        Assert.Contains($"brought|{Player}|1|{(long)now - 100}||{player}|{hunt}|1|{at}|0|{at + 1}", stored);
        now += 60;
        var restarted = NewSeam();
        Assert.True(await restarted.Deliver(service, page));  // sent again
        Assert.True(await restarted.Deliver(service, Decided.Shadow(player, hunt, 0, at - 1), Decided.Solo(player, 0, at - 1), Decided.Brought(player, hunt, 1, at - 1)));
        Assert.Equal(stored, Stored());
        Assert.False(await restarted.Deliver(service, Decided.Shadow(player, hunt, 2, at + 2), Decided.Solo(player, 0, at + 2)));
        Assert.Contains($"hunt|{Player}|2|{at + 2}", Stored());
        Assert.Contains($"solo|{player}|0|{at + 2}", Stored());
    }

    [Fact]
    public async Task ChangesTooFarAheadAreRefusedAndLoggedUnknownOnesSkippedAndASoloWithoutAnAccountStored()
    {
        var seam = NewSeam();
        var nobody = new string('a', 32);
        var before = Stored();
        Assert.True(await seam.Deliver(service,
            Decided.Shadow(player, hunt, 1, At + 300_001), Decided.Solo(player, (long)now + 90 * 86400 + 1, At), Decided.Shadow(nobody, hunt, 1, At),
            Decided.Shadow(player, new string('b', 32), 1, At), Decided.Brought(nobody, null, 1, At),
            new JsonObject { ["player"] = player, ["at"] = At }, new JsonObject { ["player"] = player, ["hunt"] = hunt, ["shadow"] = 3, ["at"] = At },
            new JsonObject { ["player"] = player, ["brought"] = 1, ["at"] = At }));
        Assert.Equal(before, Stored());
        Assert.Equal("seam: sync changes refused: 1 with `at` more than 5 minutes ahead, 1 with `solo` more than 90 days ahead, 3 unreadable", Assert.Single(log, l => l.Contains("refused")));
        Assert.False(await seam.Deliver(service, Decided.Shadow(player, hunt, 1, At + 300_000), Decided.Solo(nobody, (long)now + 90 * 86400, At)));
        Assert.Contains($"hunt|{Player}|1|{At + 300_000}", Stored());
        Assert.Contains($"solo|{nobody}|{(long)now + 90 * 86400}|{At}", Stored());
    }

    [Fact]
    public async Task AnAccountMadeAfterTheHashesWereReadIsFound()
    {
        var seam = NewSeam();
        Assert.True(await seam.Deliver(service, Decided.Shadow(new string('a', 32), hunt, 1, At)));  // reads the accounts' hashes
        const string other = "76561190000002002";
        state.CreateAccount(1002, "player_two", other);
        state.NoteLaunch(1002, "lodge_id=100&reserve=2"u8.ToArray());
        var refs = new SeamRefs(state.Store.JwtKey);
        string theirs;
        using (var con = state.Store.Open(1002))
        {
            var row = con.Rows("SELECT id, start_ts FROM expeditions WHERE account_id = $a").Single();
            theirs = refs.Hunt((long)row[0], Convert.ToDouble(row[1]));
        }
        Assert.False(await seam.Deliver(service, Decided.Shadow(refs.Player(other), theirs, 1, At)));
        Assert.Contains($"hunt|1002|1|{At}", Stored());
    }

    [Fact]
    public async Task TheCursorIsSentBackAsItCameOnceItsPageWasAppliedAndEachChangeIsItsOwnTransaction()
    {
        var seam = NewSeam();
        var cursor = new JsonObject { ["any"] = new JsonArray(7, "x") };
        service.Answer = (_, _, _) => Decided.Page(cursor, false);
        await seam.SyncAsync();
        Assert.Null(service.Sent("sync")[^1]["cursor"]);  // null at the start
        using (var con = state.Store.Open())
            con.Unchecked("ALTER TABLE brought_harvests RENAME TO away");
        // the second change cannot be stored: the first stays, and the page's cursor is not taken
        service.Answer = (_, _, _) => Decided.Page("next", true, Decided.Solo(player, (long)now + 60, At), Decided.Brought(player, null, 1, At));
        Assert.False(await seam.SyncAsync());
        Assert.Equal(cursor.ToJsonString(), service.Sent("sync")[^1]["cursor"]!.ToJsonString());
        Assert.Contains(player, Table(state.Store, "SELECT player FROM solo_players"));
        using (var con = state.Store.Open())
            con.Unchecked("ALTER TABLE away RENAME TO brought_harvests");
        await seam.SyncAsync();
        Assert.Equal(cursor.ToJsonString(), service.Sent("sync")[^1]["cursor"]!.ToJsonString());  // asked again from the same place
        await seam.SyncAsync();
        Assert.Equal("next", (string)service.Sent("sync")[^1]["cursor"]!);
    }

    [Fact]
    public async Task APageThatWroteNothingIsFollowedAtOnceAndAnotherAfterTwoSeconds()
    {
        var times = new ConcurrentQueue<long>();
        var solo = Decided.Solo(player, (long)now + 60, At);
        service.Answer = (path, _, _) =>
        {
            if (path != "/v1/sync") return Task.FromResult<(int, JsonNode?)?>(null);
            times.Enqueue(Stopwatch.GetTimestamp());
            // the first writes, the second is the same again and writes nothing, the third ends the changes
            return Decided.Page(times.Count, times.Count < 3, solo);
        };
        var seam = NewSeam();
        await ((IHostedService)seam).StartAsync(TestContext.Current.CancellationToken);
        for (var i = 0; i < 1000 && times.Count < 3; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        await ((IHostedService)seam).StopAsync(TestContext.Current.CancellationToken);
        var at = times.ToArray();
        var (afterWriting, afterNothing) = (Stopwatch.GetElapsedTime(at[0], at[1]), Stopwatch.GetElapsedTime(at[1], at[2]));
        Assert.InRange(afterWriting.TotalSeconds, 1.8, 8);
        Assert.InRange(afterNothing.TotalSeconds, 0, 1.5);
    }

    [Fact]
    public async Task APageThatStaysAtOneCursorIsNotFollowedAtOnce()
    {
        var seam = NewSeam();
        service.Answer = (_, _, _) => Decided.Page("x", true);
        Assert.True(await seam.SyncAsync());
        Assert.False(await seam.SyncAsync());
    }

    [Fact]
    public async Task APlayerOrHuntThatIsNoValueOfTheCallsIsRefused()
    {
        await NewSeam().Deliver(service, Decided.Solo("Not-Hex", (long)now + 60, At), Decided.Solo(new string('a', 65), (long)now + 60, At),
            Decided.Shadow(player, "NOT-HEX", 1, At), Decided.Brought(player, "NOT-HEX", 1, At));
        Assert.Equal("", Table(state.Store, "SELECT * FROM solo_players"));
        Assert.Contains(log, l => l.EndsWith("4 unreadable"));
    }

    [Fact]
    public async Task AtTheCapTheUnknownSoloRowStoredLongestAgoGoesAndAPlayersOwnNever()
    {
        var seam = NewSeam();
        using (var con = state.Store.Open())
            con.Exec("WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < ?) INSERT INTO solo_players SELECT printf('%032x', i), 0, 0, 0, i FROM n", Decisions.UnknownSolos);
        var (later, newest) = (new SeamRefs(state.Store.JwtKey).Player("76561190000002009"), new string('e', 32));
        await seam.Deliver(service, Decided.Solo(later, (long)now + 60, At), Decided.Solo(player, (long)now + 60, At));
        state.CreateAccount(1002, "player_two", "76561190000002009");  // his row is a player's own from now on
        await seam.Deliver(service, Decided.Solo(newest, (long)now + 60, At), Decided.Solo(new string('f', 32), 0, At));
        Assert.Equal($"{(long)Decisions.UnknownSolos}|2", Table(state.Store, "SELECT SUM(known = 0), SUM(known = 1) FROM solo_players"));
        Assert.Equal($"{newest}\n{later}\n{player}".Split('\n').Order(), Table(state.Store, "SELECT player FROM solo_players WHERE until > 0 ORDER BY player").Split('\n'));
        Assert.Equal("", Table(state.Store, $"SELECT player FROM solo_players WHERE player IN ('{1:x32}', '{2:x32}')"));
    }

    [Fact]
    public async Task ABroughtDecisionForAHuntThePlayerNeverHadIsNotKept()
    {
        await NewSeam().Deliver(service, Decided.Brought(player, new string('b', 32), 1, At), Decided.Brought(player, hunt, 1, At));
        Assert.Equal(hunt, Table(state.Store, "SELECT hunt FROM brought_decisions"));
    }

    [Fact]
    public async Task ADeletedAccountIsNoLongerFoundByTheHashesReadBefore()
    {
        var seam = NewSeam();
        await seam.Deliver(service, Decided.Solo(player, (long)now + 60, At));
        state.Store.DeleteAccount(Player, (long)now);
        await seam.Deliver(service, Decided.Solo(player, (long)now + 60, At + 1), Decided.Brought(player, null, 1, At));
        Assert.Equal("0", Table(state.Store, "SELECT known FROM solo_players"));
        Assert.Equal("", Table(state.Store, "SELECT * FROM brought_decisions"));
    }

    [Fact]
    public void ARunningSoloLimitLastsPastADeleteAndADecisionAheadOfTheClockIsStillBounded()
    {
        const long Day = 86400;
        var t = (long)now;
        Decisions.Solo(state.Store, player, t + 80 * Day, At, stored: t);
        Decisions.Solo(state.Store, new string('c', 32), 0, (t + 200) * 1000, stored: t);
        using (var con = state.Store.Open())
            con.Exec("INSERT INTO decision_deletions VALUES (?, ?)", new string('c', 32), t);
        state.Store.DeleteAccount(Player, t);
        Decisions.Purge(state.Store, t + 7 * Day, keepDays: 7);
        Assert.Equal(player, Table(state.Store, "SELECT player FROM solo_players"));
        Decisions.Purge(state.Store, t + 79 * Day, keepDays: 7);
        Assert.Equal(player, Table(state.Store, "SELECT player FROM solo_players"));
        Decisions.Purge(state.Store, t + 80 * Day, keepDays: 7);
        Assert.Equal("", Table(state.Store, "SELECT player FROM solo_players"));
        Assert.Equal("", Table(state.Store, "SELECT * FROM decision_deletions"));
    }

    [Fact]
    public void ASoloOnlyPlayerAnOlderServerDeletedGetsATimeOfDeletion()
    {
        Decisions.Solo(state.Store, player, (long)now + 3600, At, stored: (long)now);
        using (var con = state.Store.Open())
            con.Exec("DELETE FROM accounts WHERE id = ?", Player);
        Decisions.Purge(state.Store, (long)now);
        Assert.Equal($"{player}|{(long)now}", Table(state.Store, "SELECT * FROM decision_deletions"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AtTheSameTimeTheMoreLenientDecisionCountsWhateverTheOrder(bool lenientFirst)
    {
        var seam = NewSeam();
        Row(1, (long)now - 100);
        JsonObject[] strict = [Decided.Shadow(player, hunt, 1, At), Decided.Solo(player, (long)now + 60, At), Decided.Brought(player, null, 1, At)];
        JsonObject[] lenient = [Decided.Shadow(player, hunt, 0, At), Decided.Solo(player, 0, At), Decided.Brought(player, null, 0, At)];
        foreach (var change in lenientFirst ? lenient.Concat(strict) : strict.Concat(lenient))
            await seam.Deliver(service, change);
        var stored = Stored();
        Assert.Contains($"hunt|{Player}|0|{At}", stored);
        Assert.Contains($"solo|{player}|0|{At}", stored);
        Assert.Equal("0|0", Table(state.Store, "SELECT marked, hidden FROM brought_harvests"));
        Assert.Equal("|0", Table(state.Store, "SELECT hunt, hidden FROM brought_decisions"));
        Assert.True(await seam.Deliver(service, [.. lenient, .. strict]));  // sent again: nothing is written
        Assert.Equal(stored, Stored());
    }

    [Fact]
    public void ADatabaseAnEarlierHeadOfTheTablesMadeGetsTheMissingColumns()
    {
        using (var con = state.Store.Open())
            con.Unchecked("DROP TABLE solo_players; DROP TABLE brought_harvests;"
                          + " CREATE TABLE solo_players (player TEXT PRIMARY KEY, until INTEGER NOT NULL, at INTEGER NOT NULL) WITHOUT ROWID;"
                          + " CREATE TABLE brought_harvests (account_id INTEGER NOT NULL, kill_id INTEGER NOT NULL, ts INTEGER NOT NULL, player TEXT, hunt TEXT, marked INTEGER NOT NULL DEFAULT 0,"
                          + " hidden INTEGER NOT NULL DEFAULT 0, decided_at INTEGER, PRIMARY KEY (account_id, kill_id)) WITHOUT ROWID;"
                          + " INSERT INTO solo_players VALUES ('aa', 0, 1)");
        var opened = new Store(Db);
        Assert.Equal("aa|0|1|0|0", Table(opened, "SELECT player, until, at, known, stored FROM solo_players"));
        Assert.Equal("", Table(opened, "SELECT expedition, hunt_at FROM brought_harvests"));
    }

    [Fact]
    public void AHeldHashWithABroughtRowIsKnownToTheCapAfterThePurge()
    {
        Row(1, (long)now - 100);
        Decisions.Solo(state.Store, player, (long)now + 60, At, known: false, stored: (long)now);
        Decisions.Purge(state.Store, (long)now);
        Assert.Equal("1", Table(state.Store, "SELECT known FROM solo_players"));
    }

    [Fact]
    public async Task AStopDuringThePauseBetweenPagesIsNoFailure()
    {
        var pages = 0;
        service.Answer = (path, _, _) => path == "/v1/sync" ? Decided.Page(Interlocked.Increment(ref pages), true) : Task.FromResult<(int, JsonNode?)?>(null);
        for (var i = 0; i < 5; i++)
        {
            var seam = NewSeam();
            var before = Volatile.Read(ref pages);
            await ((IHostedService)seam).StartAsync(TestContext.Current.CancellationToken);
            for (var n = 0; n < 1000 && Volatile.Read(ref pages) == before; n++) await Task.Delay(5, TestContext.Current.CancellationToken);
            await Task.Delay(30, TestContext.Current.CancellationToken);
            await ((IHostedService)seam).StopAsync(TestContext.Current.CancellationToken);
        }
        Assert.DoesNotContain(log, l => l.Contains("sync failed"));
    }

    [Fact]
    public async Task APageThatMovedTheCursorAndWroteNothingIsFollowedAfterAShortPause()
    {
        var times = new ConcurrentQueue<long>();
        service.Answer = (path, _, _) =>
        {
            if (path != "/v1/sync") return Task.FromResult<(int, JsonNode?)?>(null);
            times.Enqueue(Stopwatch.GetTimestamp());
            return Decided.Page(times.Count, times.Count < 4);
        };
        var seam = NewSeam();
        await ((IHostedService)seam).StartAsync(TestContext.Current.CancellationToken);
        for (var i = 0; i < 1000 && times.Count < 4; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        await ((IHostedService)seam).StopAsync(TestContext.Current.CancellationToken);
        var at = times.ToArray();
        for (var i = 1; i < 4; i++)
            Assert.InRange(Stopwatch.GetElapsedTime(at[i - 1], at[i]).TotalSeconds, 0.08, 1.5);
    }

    [Fact]
    public async Task ARowsMarkFollowsAnOlderHuntDecisionThatARestoreDoesNotUndo()
    {
        var seam = NewSeam();
        Row(1, (long)now - 100);
        await seam.Deliver(service, Decided.Shadow(player, hunt, 1, At - 5000));
        Decisions.Restore(state.Store, player, At);
        await seam.Deliver(service, Decided.Shadow(player, hunt, 0, At - 1000));
        Assert.Equal("0|0", Table(state.Store, "SELECT marked, hidden FROM brought_harvests"));
    }

    [Fact]
    public async Task ASoloRowGoesNinetyDaysAfterBothItsEndAndItsDecision()
    {
        var day = 86400L;
        var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Decisions.Solo(state.Store, "old", t - 91 * day, (t - 91 * day) * 1000);
        Decisions.Solo(state.Store, "freed-lately", 0, (t - 89 * day) * 1000);
        Decisions.Solo(state.Store, "ended-lately", t - 89 * day, (t - 100 * day) * 1000);
        var cfg = new JsonObject(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
        await using var server = await Loopback.StartAsync(new Replay.Game(cfg, state, tmp), tmp);  // the server purges when it has started, then hourly
        Assert.Equal("ended-lately\nfreed-lately", Table(state.Store, "SELECT player FROM solo_players ORDER BY player"));
    }

    [Fact]
    public void RestoringLeavesAnOlderDecisionWithoutEffectAndANewerOneStillApplies()
    {
        Row(1, (long)now - 100);
        var at = At;
        Assert.True(Decisions.Brought(state.Store, player, null, true, at + 200_000));  // decided a little ahead of the server's clock
        var rows = Decisions.Restore(state.Store, player, at);
        Assert.Equal((Player, "player_one", 1L, true), (rows.Single().Account, rows.Single().Handle, rows.Single().Kill, rows.Single().Hidden));
        Assert.False(Decisions.Brought(state.Store, player, null, true, at + 200_000));
        Assert.False(Decisions.Brought(state.Store, player, null, true, at - 1));
        Assert.True(Decisions.Brought(state.Store, player, null, true, at + 200_001));
    }

    [Theory]
    [InlineData("off")]
    [InlineData("observe")]
    public async Task TheAdminReadListsABringersHarvestsInEveryMode(string mode)
    {
        Row(1, 100);
        Row(2, 200);
        Row(3, 300, bringer: "another");
        var cfg = new JsonObject(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test")))) { [SeamSettings.Mode] = mode };
        await using var server = await Loopback.StartAsync(new Replay.Game(cfg, state, tmp), tmp);
        var rows = JsonNode.Parse(await server.Http.GetStringAsync("http://localhost/admin/brought-harvests?player=" + player, TestContext.Current.CancellationToken))!.AsArray();
        Assert.Equal([2L, 1L], rows.Select(r => (long)r!["kill"]!));
        Assert.Equal($$"""{"account":{{Player}},"handle":"player_one","kill":2,"ts":200,"hunt":"{{hunt}}","marked":false,"hidden":false,"decidedAt":null}""", rows[0]!.ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, (await server.Http.GetAsync("http://localhost/admin/brought-harvests", TestContext.Current.CancellationToken)).StatusCode);
    }
}

[Collection("ProcessState")]  // the entry point swaps the console, the exit hook and Scoring's config
public class SeamDecisionCommandTests : IDisposable
{
    readonly ProgramHost host = new();

    public void Dispose() => host.Dispose();

    [Fact]
    public void TheCommandsListAndRestoreABringersHarvests()
    {
        var state = host.Open();
        state.CreateAccount(1001, "player_one", "76561190000002001");  // invented
        Decisions.CheckKey(state.Store, calls: true);  // as a server with the service on leaves it: the key that made the stored hashes, its fingerprint kept
        using (var con = state.Store.Open())
        {
            con.Sharing(1001).Exec("INSERT INTO harvests (account_id, kill_id, body) VALUES ($a, 4, '{}')");  // a start keeps a row only with its harvest
            con.Exec("INSERT INTO brought_harvests (account_id, kill_id, ts, player, hunt, marked, hidden, decided_at) VALUES (1001, 4, 100, 'abc', 'def', 1, 1, 5)");
        }
        long Hidden() { using var con = state.Store.Open(); return (long)con.Scalar("SELECT hidden FROM brought_harvests")!; }
        var (code, listed, _) = host.Run(["admin", "brought-harvests", "abc"]);
        Assert.Equal(0, code);
        Assert.Contains("""{"account":1001,"handle":"player_one","kill":4,"ts":100,"hunt":"def","marked":true,"hidden":true,"decidedAt":5}""", listed);
        Assert.Equal(1, Hidden());
        var (restored, text, _) = host.Run(["admin", "restore-brought", "abc"]);
        Assert.Equal((0, 0L), (restored, Hidden()));
        Assert.Contains("restored 1 brought harvests, 1 of them were left out", text);
    }

    [Fact]
    public void RestoringWhereNothingIsStoredWritesNothingAndMakesNoKey()
    {
        var state = host.Open();
        state.CreateAccount(1001, "player_one", "76561190000002001");  // invented
        var path = Path.Combine(host.Root, "data", "state.db");
        File.Delete(path + ".jwtkey");
        var (code, text, _) = host.Run(["admin", "restore-brought", "abc"]);
        Assert.Equal(0, code);
        Assert.Contains("nothing to restore", text);
        Assert.False(File.Exists(path + ".jwtkey"));
        // something is stored about someone else: this account still has nothing to restore
        state.CreateAccount(1002, "player_two", "76561190000002002");
        var refs = new SeamRefs(new Store(path).JwtKey);  // the key, before anything is stored under it
        using (var con = state.Store.Open())
            con.Exec("INSERT INTO brought_decisions (player, hunt, hidden, at) VALUES (?, '', 1, 5)", refs.Player("76561190000002002"));
        var player = refs.Player("76561190000002001");
        Assert.Contains("nothing to restore", host.Run(["admin", "restore-brought", player]).Out);
        using var after = state.Store.Open();
        Assert.Equal(1L, after.Scalar("SELECT COUNT(*) FROM brought_decisions"));
    }

    State BroughtAndLeftOut()
    {
        var state = host.Open();
        state.CreateAccount(1001, "player_one", "76561190000002001");  // invented
        Decisions.CheckKey(state.Store, calls: true);
        using var con = state.Store.Open();
        con.Sharing(1001).Exec("INSERT INTO harvests (account_id, kill_id, body) VALUES ($a, 4, '{}')");
        con.Exec("INSERT INTO brought_harvests (account_id, kill_id, ts, player, hunt, marked, hidden, decided_at) VALUES (1001, 4, 100, 'abc', 'def', 1, 1, 5)");
        return state;
    }

    static long LeftOut(State state)
    {
        using var con = state.Store.Open();
        return (long)con.Scalar("SELECT hidden FROM brought_harvests")!;
    }

    [Fact]
    public void RestoreBroughtRefusesWithoutTheKeyFileAndMakesNone()
    {
        var state = BroughtAndLeftOut();
        var path = Path.Combine(host.Root, "data", "state.db.jwtkey");
        File.Delete(path);
        var (code, _, error) = host.Run(["admin", "restore-brought", "abc"]);
        Assert.Equal(1, code);
        Assert.Contains("no key file", error);
        Assert.False(File.Exists(path));
        Assert.Equal(1, LeftOut(state));
    }

    [Fact]
    public void RestoreBroughtInEnforceWithoutTheServersRulesWritesNothing()
    {
        var state = BroughtAndLeftOut();
        state.Store.Filter(true);
        using (var con = state.Store.Open())
            con.Exec("INSERT INTO competition_entries (account_id, competition, kill, value, ts) VALUES (1001, 1000001, 4, 1, 100)");
        File.Delete(host.SampleFile);
        Assert.Equal(1, host.Run(["admin", "restore-brought", "abc"]).Code);
        Assert.Equal(1, LeftOut(state));
        using var after = state.Store.Open();
        Assert.Equal(1L, after.Scalar("SELECT COUNT(*) FROM competition_entries"));
    }

    [Fact]
    public async Task ADeletionRecordIsKeptAsLongAsTheSettingSaidAtTheStart()
    {
        host.Config["attestation_keep_days"] = 90;
        var state = host.Open();
        using (var con = state.Store.Open())
            con.Exec("INSERT INTO decision_deletions (player, deleted_at) VALUES ('abc', ?), ('def', ?)", Store.Now() - 100 * 86400, Store.Now() - 80 * 86400);
        await using var serving = await host.ServeAsync();
        using var after = state.Store.Open();
        Assert.Equal("def", after.Scalar("SELECT group_concat(player) FROM decision_deletions"));
    }

    [Fact]
    public void TheReadCommandsMakeNoSchemaObjects()
    {
        var state = host.Open();
        state.CreateAccount(1001, "player_one", "76561190000002001");  // invented
        _ = state.Store.JwtKey;
        using (var con = state.Store.Open())
            con.Unchecked("DROP TABLE brought_harvests; ALTER TABLE expeditions DROP COLUMN shadowed_at");
        Assert.Equal(0, host.Run(["admin", "brought-harvests", "abc"]).Code);
        Assert.Equal(0, host.Run(["admin", "player-ref", "--account", "1001"]).Code);
        Assert.Contains("nothing to restore", host.Run(["admin", "restore-brought", "abc"]).Out);
        using var after = state.Store.Open();
        Assert.Equal(0L, after.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'brought_harvests'"));
        Assert.Equal(0L, after.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = 'shadowed_at'"));
        after.Exec("PRAGMA user_version = 1");  // older than this server's: neither command migrates it
        foreach (var words in (string[][])[["admin", "brought-harvests", "abc"], ["admin", "player-ref", "--account", "1001"]])
        {
            var (code, _, error) = host.Run(words);
            Assert.Equal(1, code);
            Assert.Contains("run `admin migrate`", error);
        }
        Assert.Equal(1L, after.Scalar("PRAGMA user_version"));
    }
}
