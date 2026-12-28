using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Where a hunt connected from (docs/server.md#network-logs): the columns, the 14 days of an address, the request line, `admin traffic` and `review diagnostics` (#1613).</summary>
[Collection("ProcessState")]  // the request line goes to the process-wide Console.Out
public class NetworkLogTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    const long Now = 1_900_000_000, Day = 86400;
    const string Gs = "gameserver.test";
    long player, other;
    readonly List<Loopback> servers = [];

    public ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        (player, other) = (Account("player"), Account("other"));
        return default;
    }

    protected override async ValueTask StopServersAsync()
    {
        foreach (var s in servers) await s.DisposeAsync();
    }

    long Account(string handle)
    {
        var id = state.Store.NextServerId();
        state.CreateAccount(id, handle, null);
        return id;
    }

    void Hunt(long account, long start, string? country, string? ip = null, string? asn = null, long? end = null, long? seen = null, string? connection = null, double? gap = null)
    {
        using var con = state.Store.Open(account);
        con.Exec("INSERT INTO expeditions (account_id, start_ts, end_ts, last_seen, connection, country, ip, asn, max_gap) VALUES ($a, ?, ?, ?, ?, ?, ?, ?, ?)", start, end, seen, connection, country, ip, asn, gap);
    }

    List<object[]> Rows(long account, string columns = "country, ip, asn")
    {
        using var con = state.Store.Open(account);
        return con.Rows($"SELECT {columns} FROM expeditions WHERE account_id = $a ORDER BY start_ts");
    }

    [Fact]
    public void AnAddressOlderThan13DaysIsClearedAndItsCountryAndNetworkStay()
    {
        Hunt(player, Now - 15 * Day, "DE", "203.0.113.7", "64496");
        Hunt(player, Now - 13 * Day - 1, "T1", "2001:db8::7");  // the purge runs daily: the cutoff is a day short of the 14 days, so none is older than 14 when it goes
        Hunt(player, Now - 13 * Day + 60, "XX", "203.0.113.8");  // just inside
        Hunt(other, Now - 20 * Day, "FR", "198.51.100.1");
        Hunt(other, Now - Day, null, "198.51.100.2");
        Hunt(other, Now - 30 * Day, "DE");  // no address to clear

        Assert.Equal(3, state.Store.ClearOldIps(Now));
        Assert.Equal(0, state.Store.ClearOldIps(Now));  // again: nothing left to clear

        Assert.Equal([["DE", DBNull.Value, "64496"], ["T1", DBNull.Value, DBNull.Value], ["XX", "203.0.113.8", DBNull.Value]], Rows(player));
        Assert.Equal([["DE", DBNull.Value, DBNull.Value], ["FR", DBNull.Value, DBNull.Value], [DBNull.Value, "198.51.100.2", DBNull.Value]], Rows(other));
    }

    [Fact]
    public void TheColumnsAreAddedAtEveryStartAndAStartThatFindsThemChangesNothing()
    {
        Hunt(player, Now, "DE", "203.0.113.7", "64496");
        foreach (var column in new[] { "country", "ip", "asn" })
            using (var con = state.Store.Open())
                con.Exec($"ALTER TABLE expeditions DROP COLUMN {column}");  // a database from before the columns
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => Rows(player));

        for (var start = 0; start < 2; start++)  // the second start finds the columns
        {
            var reopened = new Store(Db, upkeep: false);
            Assert.Equal([[DBNull.Value, DBNull.Value, DBNull.Value]], Rows(player));
            using var con = reopened.Open();
            Assert.Equal((long)Store.Version, con.Scalar("PRAGMA user_version"));
        }
    }

    [Fact]
    public void ADeletedAccountTakesItsHuntsNetworkWithIt()
    {
        Hunt(player, Now, "DE", "203.0.113.7", "64496");
        Hunt(other, Now, "FR", "198.51.100.2");
        state.Store.DeleteAccount(player);
        Assert.Empty(Rows(player));
        Assert.Single(Rows(other));
    }

    static string ConsoleLine(RequestLog log, Req r)
    {
        var (old, output) = (Console.Out, new StringWriter());
        Console.SetOut(output);
        try
        {
            log.Write(r, new Reply(200, [], "{}"u8.ToArray(), "state"));
            return output.ToString().TrimEnd();
        }
        finally
        {
            Console.SetOut(old);
        }
    }

    static Req Request(string path, string? session = null, string? cookie = null, string? country = null) =>
        new("GET", "signup.test", path, "", h => h switch { "X-Hun-Session" => session, "Cookie" => cookie, _ => null }, [], false, "203.0.113.5", Country: country);

    [Fact]
    public void ARequestLineNamesTheAccountOfItsGameTokenOrWebSessionAndTheCountryButNoAddress()
    {
        var log = new RequestLog(console: true, null, store: state.Store);
        var token = state.Store.CreateToken(player, Lifetimes.Session);
        var cookie = $"{SignIn.SessionCookie}={state.Store.CreateWebSession(other, TimeSpan.FromHours(1))}";

        Assert.Equal($"state  200 GET signup.test/v1/Inventory/list [account {player}, DE]", ConsoleLine(log, Request("/v1/Inventory/list", session: token, country: "DE")));
        Assert.Equal($"state  200 GET signup.test/v1/Inventory/list [account {other}]", ConsoleLine(log, Request("/v1/Inventory/list", cookie: cookie)));
        Assert.Equal("state  200 GET signup.test/v1/Inventory/list [T1]", ConsoleLine(log, Request("/v1/Inventory/list", session: "not a token", country: "T1")));
        Assert.Equal("state  200 GET signup.test/v1/Inventory/list", ConsoleLine(log, Request("/v1/Inventory/list")));
        Assert.DoesNotContain("203.0.113.5", ConsoleLine(log, Request("/v1/Inventory/list", session: token, country: "DE")));
        // only the first token is looked up: a good bearer behind a bad session header names nobody
        var second = new Req("GET", "signup.test", "/v1/Inventory/list", "", h => h switch { "X-Hun-Session" => "not a token", "Authorization" => "Bearer " + token, _ => null }, [], false);
        Assert.Equal("state  200 GET signup.test/v1/Inventory/list", ConsoleLine(log, second));
    }

    [Fact]
    public void ALongRequestLineIsNotCutAt110AndIsCappedAt512WithItsAccountAndCountryKept()
    {
        var log = new RequestLog(console: true, null, store: state.Store);
        var token = state.Store.CreateToken(player, Lifetimes.Session);
        var tail = $" [account {player}, DE]";

        var medium = "/v1/" + new string('a', 300);
        var line = ConsoleLine(log, Request(medium, session: token, country: "DE"));
        Assert.Equal($"state  200 GET signup.test{medium}{tail}", line);
        Assert.True(line.Length > 300);

        var huge = ConsoleLine(log, Request("/v1/" + new string('b', 5000), session: token, country: "DE"));
        Assert.Equal(RequestLog.MaxLine, huge.Length);
        Assert.EndsWith(tail, huge);
    }

    /// <summary>A server that believes the proxies of 127.0.0.0/8, like the one behind the reverse proxy (or one that believes none).</summary>
    async Task<Loopback> Server(bool proxied)
    {
        Settings.TryNetwork("127.0.0.0/8", out var loopback);
        var server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp, proxied ? [loopback] : null);
        servers.Add(server);
        return server;
    }

    Task Connect(Loopback server, params (string, string)[] headers) =>
        server.SendAsync("POST", Gs, Replay.CONNECT, [("X-Hun-Session", state.Store.CreateToken(player, Lifetimes.Session)), .. headers], "{}"u8.ToArray());

    [Fact]
    public async Task AConnectBehindATrustedProxyKeepsTheCountryAndTheForwardedAddressOnTheHunt()
    {
        await Connect(await Server(proxied: true), ("X-Forwarded-For", "198.51.100.9, 203.0.113.7"), ("CF-IPCountry", "DE"), ("X-Client-ASN", "64496"));
        Assert.Equal([["DE", "203.0.113.7", "64496"]], Rows(player));
    }

    [Fact]
    public async Task ACountryOrNetworkHeaderFromAnyoneButATrustedProxyOrOfAnotherShapeIsNotBelieved()
    {
        await Connect(await Server(proxied: false), ("CF-IPCountry", "FR"), ("X-Client-ASN", "64496"));  // the peer is no proxy: its address is the peer's, and the headers are anyone's
        Assert.Equal([[DBNull.Value, "127.0.0.1", DBNull.Value]], Rows(player));
        foreach (var bad in new[] { "de", "DEU", "D", "" })
        {
            await Connect(await Server(proxied: true), ("X-Forwarded-For", "203.0.113.7"), ("CF-IPCountry", bad));
            Assert.Equal(DBNull.Value, Rows(player, "country")[0][0]);
        }
        foreach (var bad in new[] { "AS64496", "64496x", "-1", "+1", "4294967296", "0", "6 4", "6.4", "" })
        {
            await Connect(await Server(proxied: true), ("X-Forwarded-For", "203.0.113.7"), ("X-Client-ASN", bad));
            Assert.Equal(DBNull.Value, Rows(player, "asn")[0][0]);
        }
        await Connect(await Server(proxied: true), ("X-Client-ASN", "4294967295"), ("X-Forwarded-For", "203.0.113.7"));  // the top of the 32-bit range
        Assert.Equal("4294967295", Rows(player, "asn")[0][0]);
    }

    [Fact]
    public async Task ALaunchRecordsTheNetworkAndTheGamesConnectKeepsOrReplacesIt()
    {
        var launch = Request("/v1/Launch/start") with { Ip = "203.0.113.7", Country = "XX", Asn = "64496" };
        state.NoteLaunch(player, "reserve=1&lodge_id=101"u8.ToArray(), launch);
        Assert.Equal([["XX", "203.0.113.7", "64496"]], Rows(player));
        await Connect(await Server(proxied: false));  // no trusted proxy: the connect knows no country and no network, the launch's stay; the address is the connect's
        Assert.Equal([["XX", "127.0.0.1", "64496"]], Rows(player));
        await Connect(await Server(proxied: true), ("X-Forwarded-For", "198.51.100.9"), ("CF-IPCountry", "FR"), ("X-Client-ASN", "64497"));
        Assert.Equal([["FR", "198.51.100.9", "64497"]], Rows(player));
        await Connect(await Server(proxied: true), ("X-Forwarded-For", "198.51.100.9"), ("CF-IPCountry", "FR"));  // a connect with no network number keeps the one it has
        Assert.Equal([["FR", "198.51.100.9", "64497"]], Rows(player));
    }

    static string[] Traffic(Store store, params string[] args)
    {
        StringWriter output = new(), error = new();
        var code = Resurgence.Server.Traffic.Run(args, () => store, Now, output, error);
        return [$"exit {code}", .. (code == 0 ? output.ToString() : error.ToString()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r'))];
    }

    void InventedTraffic()
    {
        // Germany: one hunt that went well, one launch that never connected (ended by the next launch), one connect that got no heartbeat
        Hunt(player, Now - 3 * Day, "DE", end: Now - 3 * Day + 1000, seen: Now - 3 * Day + 990, connection: "direct", gap: 61);  // one silence just over the threshold
        Hunt(player, Now - 2 * Day, "DE", end: Now - 2 * Day + 5);
        Hunt(other, Now - 2 * Day, "DE", end: Now - 2 * Day + 600, connection: "kit");
        // France: a hunt that ended at once after its connect (a disconnect), one that ended by silence, one that went well
        Hunt(player, Now - Day, "FR", end: Now - Day + 30, seen: Now - Day + 20, connection: "kit", gap: 300);
        Hunt(other, Now - Day, "FR", end: Now - Day + 900, seen: Now - Day + 900, connection: "kit", gap: 60);  // exactly the threshold: no gap
        Hunt(other, Now - 4 * Day, "FR", end: Now - 4 * Day + 1200, seen: Now - 4 * Day + 1100, connection: "direct");
        // a Tor hunt that started a minute ago and has not connected yet: no failure; a hunt with no country; and one before the window
        Hunt(player, Now - 60, "T1");
        Hunt(other, Now - 5 * Day, null, end: Now - 5 * Day + 300, seen: Now - 5 * Day + 280);  // from before the connection was kept: its heartbeat shows it connected
        Hunt(player, Now - 9 * Day, "DE", end: Now - 9 * Day + 5);
    }

    [Fact]
    public void AdminTrafficCountsTheHuntsOfEachCountryAndWhatWentWrongWithThem()
    {
        InventedTraffic();
        Assert.Equal(
        [
            "exit 0",
            "hunts since 2030-03-10 17:46:40Z, gap over 60 s",
            "country\thunts\tnever connected\tno heartbeat\tunder 60 s\tno disconnect\theartbeat gaps\tfailed %",
            "-\t1\t0\t0\t0\t0\t0\t0.0",
            "DE\t3\t1\t1\t0\t0\t1\t66.7",
            "FR\t3\t0\t0\t1\t1\t1\t0.0",
            "T1\t1\t0\t0\t0\t0\t0\t0.0",
            "all\t8\t1\t1\t1\t1\t2\t25.0",
        ], Traffic(state.Store));
    }

    [Fact]
    public void AdminTrafficCanBeNarrowedToOneCountryAndToATime()
    {
        InventedTraffic();
        Assert.Equal(
        [
            "exit 0",
            "hunts since 2030-03-10 17:46:40Z, country DE, gap over 60 s",
            "country\thunts\tnever connected\tno heartbeat\tunder 60 s\tno disconnect\theartbeat gaps\tfailed %",
            "DE\t3\t1\t1\t0\t0\t1\t66.7",
            "all\t3\t1\t1\t0\t0\t1\t66.7",
        ], Traffic(state.Store, "--country", "de"));
        // from a time: the launch of 9 days ago that never connected counts too
        var since = DateTimeOffset.FromUnixTimeSeconds(Now - 10 * Day).ToString("O");
        Assert.Equal(
        [
            "exit 0",
            "hunts since 2030-03-07 17:46:40Z, country DE, gap over 60 s",
            "country\thunts\tnever connected\tno heartbeat\tunder 60 s\tno disconnect\theartbeat gaps\tfailed %",
            "DE\t4\t2\t1\t0\t0\t1\t75.0",
            "all\t4\t2\t1\t0\t0\t1\t75.0",
        ], Traffic(state.Store, "--since", since, "--country", "DE"));
        // a shorter threshold counts the hunt whose longest silence was exactly 60 s too
        Assert.Equal(
        [
            "exit 0",
            "hunts since 2030-03-10 17:46:40Z, country FR, gap over 30 s",
            "country\thunts\tnever connected\tno heartbeat\tunder 60 s\tno disconnect\theartbeat gaps\tfailed %",
            "FR\t3\t0\t0\t1\t1\t2\t0.0",
            "all\t3\t0\t0\t1\t1\t2\t0.0",
        ], Traffic(state.Store, "--country", "FR", "--gap", "30"));
        Assert.Equal("exit 1", Traffic(state.Store, "--gap", "0")[0]);
        Assert.Equal("exit 1", Traffic(state.Store, "--country", "Germany")[0]);
        Assert.Equal("exit 1", Traffic(state.Store, "--since", "last week")[0]);
    }

    [Fact]
    public void AHeartbeatKeepsTheLongestSilenceOfItsHunt()
    {
        var clock = 1_900_000_000L;
        state.Clock = () => clock;
        state.ConnectReply(player);
        long? Gap() => Rows(player, "max_gap")[0][0] is double g ? (long)g : null;
        Assert.Null(Gap());  // no heartbeat yet
        foreach (var (at, gap) in new[] { (0L, 0L), (20L, 20L), (95L, 75L), (100L, 75L), (140L, 75L) })
        {
            clock = 1_900_000_000L + at;
            state.HeartbeatReply(player, "{\"events\": []}"u8.ToArray());
            Assert.Equal(gap, Gap());  // the first heartbeat has no silence before it; the longest silence stays when shorter ones follow
        }
    }

    [Fact]
    public void TheDiagnosticsOfAnAccountListTheNetworksOfItsHuntsOfTheLast14Days()
    {
        Hunt(player, Now - 3 * Day, "DE", "203.0.113.7", "64496");
        Hunt(player, Now - Day, "DE", "203.0.113.7", "64496");
        Hunt(player, Now - 2 * Day, "T1", "2001:db8::7");
        Hunt(player, Now - 20 * Day, "FR", "198.51.100.2");  // older than 14 days: not listed
        Hunt(player, Now - 5 * Day, null);  // a hunt with no network
        Hunt(other, Now - Day, "XX", "198.51.100.3");
        var d = Diagnostics.Of(state.Store, player, Now);
        Assert.Equal([new("DE", "64496", "203.0.113.7", 2, Now - Day), new("T1", null, "2001:db8::7", 1, Now - 2 * Day)], d.Networks);
        Assert.Contains($"  DE\t64496\t203.0.113.7\t2 hunts\tlast {DateTimeOffset.FromUnixTimeSeconds(Now - Day):u}", d.Lines());
        Assert.Contains($"  T1\t-\t2001:db8::7\t1 hunts\tlast {DateTimeOffset.FromUnixTimeSeconds(Now - 2 * Day):u}", d.Lines());
    }
}
