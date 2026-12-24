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
        const string Schema = "SELECT name, type, sql FROM sqlite_master WHERE name LIKE 'brought_harvests%' OR name = 'solo_players' UNION ALL"
                              + " SELECT name, type, \"notnull\" FROM pragma_table_info('expeditions') WHERE name LIKE 'shadowed%' ORDER BY 1";
        const string Rows = "SELECT * FROM accounts";
        var (schema, rows) = (Table(state.Store, Schema), Table(state.Store, Rows));
        foreach (var name in (string[])["brought_harvests|table", "brought_harvests_player|index", "solo_players|table", "shadowed|INTEGER", "shadowed_at|INTEGER"])
            Assert.Contains(name, schema);
        var version = Table(state.Store, "PRAGMA user_version");
        using (var con = state.Store.Open())
            con.Unchecked("ALTER TABLE expeditions DROP COLUMN shadowed; ALTER TABLE expeditions DROP COLUMN shadowed_at; DROP TABLE solo_players; DROP TABLE brought_harvests");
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
    public async Task APlayerOrHuntThatIsNoValueOfTheCallsIsRefusedAndSoloRowsForUnknownPlayersAreCapped()
    {
        var seam = NewSeam();
        await seam.Deliver(service, Decided.Solo("Not-Hex", (long)now + 60, At), Decided.Solo(new string('a', 65), (long)now + 60, At),
            Decided.Shadow(player, "NOT-HEX", 1, At), Decided.Brought(player, "NOT-HEX", 1, At));
        Assert.Equal("", Table(state.Store, "SELECT * FROM solo_players"));
        Assert.Contains(log, l => l.EndsWith("4 unreadable"));
        using (var con = state.Store.Open())
            con.Exec("WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < ?) INSERT INTO solo_players SELECT printf('%032x', i), 0, 0, 0 FROM n", Decisions.UnknownSolos);
        await seam.Deliver(service, Decided.Solo(new string('e', 32), (long)now + 60, At), Decided.Solo(player, (long)now + 60, At), Decided.Solo(1.ToString("x32"), (long)now + 60, At));
        Assert.Equal((long)Decisions.UnknownSolos + 1, long.Parse(Table(state.Store, "SELECT COUNT(*) FROM solo_players")));  // the player an account has, not the unknown one past the cap
        Assert.Contains(log, l => l.Contains("1 `solo` for players no account has"));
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
        await using var server = await Loopback.StartAsync(new Replay.Game(cfg, state, tmp), tmp);  // the server purges at its start, then hourly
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
}
