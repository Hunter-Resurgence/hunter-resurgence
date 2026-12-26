using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The start's purges run after the ports open (#2102): a start waits for none of them, what has expired is refused before they ran, and one that fails or is cut off is done later.</summary>
[Collection("ProcessState")]  // Console.Error is process-wide
public class StartPurgeTests : StateTestBase
{
    const string Api = "apiv2.test", Web = "game_web.test";

    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));

    readonly string expiredToken, expiredCookie, cookie;

    public StartPurgeTests()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        state.CreateAccount(5, "someone");
        expiredToken = state.Store.CreateToken(5, TimeSpan.FromMinutes(-1));
        expiredCookie = state.Store.CreateWebSession(5, TimeSpan.FromMinutes(-1));
        cookie = state.Store.CreateWebSession(5, TimeSpan.FromHours(1));
        Run("INSERT INTO account_ips (account_id, steam_id64, ip, first_ts, last_ts) VALUES (5, NULL, '2001:db8::7', 0, 0)");  // past its 14 days
    }

    void Run(string sql)
    {
        using var con = state.Store.Open();
        con.Script(sql);
    }

    (long Tokens, long Sessions, long Addresses) Stored()
    {
        using var con = state.Store.Open();
        return ((long)con.Scalar("SELECT COUNT(*) FROM tokens")!, (long)con.Scalar("SELECT COUNT(*) FROM web_sessions")!, (long)con.UncheckedRows("SELECT COUNT(*) FROM account_ips")[0][0]);
    }

    Task<Loopback> Start(bool awaitStartPurges = true, TimeSpan? purgeEvery = null) =>
        Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp, awaitStartPurges: awaitStartPurges, purgeEvery: purgeEvery);

    /// <summary>Another writer: the purges cannot write while it is held, reads go on (WAL).</summary>
    SqliteConnection WriteLock()
    {
        var con = new SqliteConnection($"Data Source={Db};Pooling=False");
        con.Open();
        using var begin = con.CreateCommand();
        begin.CommandText = "BEGIN IMMEDIATE";
        begin.ExecuteNonQuery();
        return con;
    }

    static async Task<int> Lodges(Loopback server, string token) =>
        (await server.SendAsync("GET", Api, "/game/user/lodges", [("Authorization", "Bearer " + token)])).Status;

    static async Task<int> Me(Loopback server, string session) =>
        (await server.SendAsync("GET", Web, "/auth/me", [("Cookie", "hr_session=" + session)])).Status;

    static async Task Until(Func<bool> done)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), "it did not happen");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheStartWaitsForNoPurgeAndAnExpiredTokenIsRefusedBeforeThem()
    {
        var held = WriteLock();
        var clock = Stopwatch.StartNew();
        await using var server = await Start(awaitStartPurges: false);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"the start waited {clock.Elapsed}");  // a purge before the ports would wait out the lock's 35 s
        Assert.Equal(401, await Lodges(server, expiredToken));
        Assert.Equal((1L, 2L, 1L), Stored());
        held.Dispose();
        await Until(() => Stored() == (0L, 1L, 0L));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AFailedClearingOfAddressesStopsNeitherTheStartNorTheOtherPurgesAndTheNextRoundTriesItAgain()
    {
        Run("CREATE TRIGGER stuck BEFORE DELETE ON account_ips BEGIN SELECT RAISE(ABORT, 'boom'); END");
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        Assert.Equal((1L, 2L, 1L), Stored());  // nothing before the ports deletes what has expired
        var (old, error) = (Console.Error, new StringWriter());
        Console.SetError(TextWriter.Synchronized(error));
        try
        {
            await using var server = await Start(purgeEvery: TimeSpan.FromSeconds(2));  // a day is 24 of these: 48 s
            Assert.Contains("clearing of old addresses: ", error.ToString());
            Assert.Contains("boom", error.ToString());
            Assert.Equal((0L, 1L, 1L), Stored());  // the later purges ran
            Assert.Equal(401, await Me(server, expiredCookie));
            Assert.Equal(200, await Me(server, cookie));
            state.Store.CreateWebSession(5, TimeSpan.FromMinutes(-1));
            await Until(() => Stored().Sessions == 1);  // so does the next round
            Run("DROP TRIGGER stuck");
            var clock = Stopwatch.StartNew();
            await Until(() => Stored().Addresses == 0);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"the address waited {clock.Elapsed}, as for the daily round");
        }
        finally { Console.SetError(old); }
    }

    [Fact]
    public void AnAccountBannedBetweenTheSearchAndTheClearingKeepsItsAddress()
    {
        state.CreateAccount(6, "banned", "99999999999999981");
        Run("INSERT INTO expeditions (account_id, start_ts, ip) VALUES (6, 0, '2001:db8::8'), (5, 0, '2001:db8::9')");
        Assert.Equal(1, state.Store.ClearOldIps(Store.Now(), found: () => state.Store.Ban("99999999999999981", "r", Store.Now())));
        using var con = state.Store.Open();
        Assert.Equal("2001:db8::8", Assert.Single(con.UncheckedRows("SELECT ip FROM expeditions WHERE ip IS NOT NULL"))[0]);
    }

    /// <summary>The game's session asks whether its launch is the latest one: a later launch whose tokens have all expired is none, though no purge has deleted them yet.</summary>
    [Fact]
    public void AnExpiredLaterLaunchIsNotTheLatest()
    {
        var running = state.Store.CreateToken(5, TimeSpan.FromHours(1), launch: "earlier");
        state.Store.CreateToken(5, TimeSpan.FromMinutes(-1), launch: "later");
        using var con = state.Store.Open(5);
        Assert.True(state.Store.IsLatestLaunch(con, 5, running));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AStopDoesNotWaitForTheStartsPurgesAndTheNextStartDoesThem()
    {
        var held = WriteLock();
        var server = await Start(awaitStartPurges: false);
        var clock = Stopwatch.StartNew();
        await server.DisposeAsync();
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"the stop waited {clock.Elapsed}");
        Assert.Equal((1L, 2L, 1L), Stored());
        held.Dispose();
        await using (var next = await Start())
            Assert.Equal((0L, 1L, 0L), Stored());
        await Until(() =>  // the step the first server's stop left behind has let the database go, so the test's folder can
        {
            SqliteConnection.ClearAllPools();
            try { File.Open(Db, FileMode.Open, FileAccess.Read, FileShare.None).Dispose(); return true; }
            catch (IOException) { return false; }
        });
    }
}
