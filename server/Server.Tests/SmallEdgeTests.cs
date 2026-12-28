using System.Net;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Small edges of several files: what a settings, facts, sales or events file may not say, the lines of a diagnostics report, the shapes of a restored reply, a client list that cannot be read.</summary>
public class SmallEdgeTests : IDisposable
{
    readonly string tmp = Directory.CreateTempSubdirectory("smalledge").FullName;

    public void Dispose() => DeleteDir(tmp);

    Settings Load(Action<JsonObject> change)
    {
        var o = new JsonObject();
        foreach (var k in Replay.HostKeys) o[k] = k[..^"_host".Length] + ".test";
        o["install_dir"] = "game-copy";
        o["listeners"] = new JsonArray(new JsonObject { ["address"] = "127.0.0.1", ["port"] = 80 });
        change(o);
        var file = Path.Combine(tmp, "settings.json");
        File.WriteAllText(file, o.ToJsonString());
        return Settings.Load(file);
    }

    [Fact]
    public void ASettingsFileThatSaysFuelIsNeitherTrueNorFalseIsRefused() =>
        Assert.Contains("unlimited_fuel: true or false", Assert.Throws<InvalidDataException>(() => Load(o => o["unlimited_fuel"] = "maybe")).Message);

    [Theory]
    [InlineData("not-an-address", 80, "address is not an IP address")]
    [InlineData("127.0.0.1", 70000, "port is not a number from 1 to 65535")]
    [InlineData("127.0.0.1", 0, "port is not a number from 1 to 65535")]
    public void AListenerNeedsAnAddressAndAPort(string address, int port, string message) =>
        Assert.Contains(message, Assert.Throws<InvalidDataException>(() => Load(o => o["listeners"] = new JsonArray(new JsonObject { ["address"] = address, ["port"] = port }))).Message);

    const string Rule = """{"format": 1, "animals": ["a", "b", "c"], "species_rules": {"0": {"no_rule": "n"}, "1": {"no_rule": "n"}, "2": {"no_rule": "n"}}, "events": {"ev": EVENT}}""";

    [Theory]
    [InlineData("""{"creatures": [0]}""", "events.ev.ethical: missing")]
    [InlineData("""{"ethical": {"ammo": [9], "species": []}}""", "events.ev.ethical.species: empty")]
    [InlineData("""{"ethical": {"ammo": [9], "species": [0]}, "coats": [1]}""", "events.ev.coats: an object of species ids")]
    public void AnEventsRuleThatIsIncompleteIsRefusedAtLoadNamingTheEntry(string ev, string message) =>
        Assert.Contains(message, Assert.Throws<InvalidDataException>(() => Facts.Parse(Rule.Replace("EVENT", ev))).Message);

    [Fact]
    public void AnEventsFileThatIsNoJsonIsRefusedWithItsParseError() =>
        Assert.StartsWith("the events file is not JSON: ", Assert.Throws<InvalidDataException>(() => RewardEvents.ParseSpecs("[{")).Message);

    [Fact]
    public void ASaleWhoseNameIsNotTextIsRefusedAtItsPlace() =>
        Assert.Equal("store_sales[0].name: text", Assert.Throws<InvalidDataException>(() => StoreSale.Parse(JsonNode.Parse("""[{"name": 5, "from": "2026-11-27T00:00:00Z", "until": "2026-11-30T00:00:00Z", "percent": 10, "items": [5]}]"""))).Message);

    [Fact]
    public void ToastsDropTheZeroWidthSpaceAndTheInvertedQuestionMark()
    {
        Assert.Equal("Qué hora?", MissionTexts.ToastLetters("\u00BFQué\u200B hora?"));
        Assert.Equal("a 'b' \"c\"...", MissionTexts.ToastLetters("a \u2018b\u2019 \u201Cc\u201D\u2026"));
    }

    [Fact]
    public void TheDiagnosticsReportListsTheShortHuntsAndTheFailedConnections()
    {
        var at = new DateTimeOffset(2026, 12, 1, 8, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var report = new Diagnostics([], [new(4, at, 900)], [new(5, at + 60, 12), new(6, at + 120, 40)], 3, []).Lines().ToList();
        Assert.Equal(
        [
            "crash reports, last 30 days: 0",
            "hunts that ended without a disconnect: 1",
            "  hunt 4\t2026-12-01 08:30:00Z\t900 s",
            "hunts under 60 s: 2",
            "  hunt 5\t2026-12-01 08:31:00Z\t12 s",
            "  hunt 6\t2026-12-01 08:32:00Z\t40 s",
            "event 30 (the connection to the host failed): 3",
            "networks of the hunts, last 14 days (country, ASN, address; an address is cleared after 14 days): 0",
        ], report);
    }

    [Fact]
    public void TheDiagnosticsReportNamesTheLauncherThatStartedAHunt()
    {
        var at = new DateTimeOffset(2026, 12, 1, 8, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        Assert.Contains("  hunt 4\t2026-12-01 08:30:00Z\t900 s\tlauncher 0.50.1", new Diagnostics([], [new(4, at, 900, "0.50.1")], [], 0, []).Lines());
        Assert.Contains("  hunt 5\t2026-12-01 08:30:00Z\t900 s\tlauncher 0.50.1\tconnection kit (the player chose the old connection setup)", new Diagnostics([], [new(5, at, 900, "0.50.1", "kit", "the player chose the old connection setup")], [], 0, []).Lines());
        Assert.Contains("  hunt 6\t2026-12-01 08:30:00Z\t900 s\tconnection direct", new Diagnostics([], [new(6, at, 900, Connection: "direct")], [], 0, []).Lines());
    }

    [Fact]
    public void ARestoredReplyTakesEveryOtherKeyOfTheRecordedOneEmptyOfItsKind()
    {
        var recorded = O("""{"kept": 1, "list": [1], "flag": true, "off": false, "nothing": null, "map": {"x": 1}, "text": "t", "number": 4.5}""");
        var reply = RestoredReads.FillMissing(O("""{"kept": 7}"""), recorded);
        Eq("""{"kept": 7, "list": [], "flag": false, "off": false, "nothing": null, "map": {}, "text": "", "number": 0}""", reply);
    }

    [Fact]
    public void AnAccountWithoutARestoredProfileHasNoRestoredReads()
    {
        var state = new State(Path.Combine(tmp, "state.db"), Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES);
        using var con = state.Store.Open(ME);
        Assert.False(RestoredReads.Has(con));
        Assert.Null(RestoredReads.Me(con));
    }

    [Fact]
    public void AClientListHeldOpenByItsWriterKnowsNobodyUntilItCanBeReadAgain()
    {
        var file = Path.Combine(tmp, "clients");
        File.WriteAllText(file, "1 192.0.2.1 32303 5\n");
        var clients = new NatClients(file);
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Null(clients.Ipv4Of("1"));
        Assert.Equal("192.0.2.1", clients.Ipv4Of("1"));  // no change of the file in between: it is read at this look
    }

    [Fact]
    public void ANeutralHostAndAnApiHostFindTheSameRuleForAWebApiPath()
    {
        var game = new Replay.Game(new JsonObject(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test")))), null, tmp);
        Req Get(string host) => new("GET", host, "/v1/Recruit/get_recruits", "", _ => null, [], true);
        var viaApi = EmptyReplies.Find(game, Get("api.test"));
        Assert.NotNull(viaApi);
        Assert.Same(viaApi, EmptyReplies.Find(game, Get("web.test")));  // the website's /v1/ paths are the web API's
        Assert.Null(EmptyReplies.Find(game, Get("elsewhere.test")));
    }

    [Fact]
    public void ARequestLogWithoutAConsoleSaysNothingOfAFailedConnect()
    {
        var log = new RequestLog(false, null);
        var lines = ConsoleLines(() => log.ConnectFailed(new("POST", "gameserver.test", Replay.CONNECT, "", _ => null, [], true), new InvalidOperationException("boom"), TimeSpan.FromMilliseconds(5)), mayBeEmpty: true);
        Assert.Empty(lines);
    }

    [Fact]
    public void ARequestWithoutAnAddressLeavesNoSourceBehindAndAnotherSourceIsNamedByItsHashOnly()
    {
        var bursts = new PageBursts();
        var t = new DateTime(2026, 12, 3, 10, 36, 0, DateTimeKind.Utc);
        bursts.Seen(null, 1, t);
        Req Page(string ip) => new("GET", "web.test", "/client", "cb=1", _ => null, [], true, ip);
        for (var i = 0; i < 121; i++) bursts.Count(Page("203.0.113.9"), t.AddMilliseconds(i));
        var line = Assert.Single(bursts.Count(Page("203.0.113.9"), t.AddMinutes(1))!);
        Assert.Equal($"warning: in-game page opened 121 times in the minute 2026-12-03 10:36 UTC by address {PageBursts.Hash("203.0.113.9")}", line);
    }
}

/// <summary>A refresh token that this server signed but whose claims are not what it writes is no credential.</summary>
public class SignedButMalformedTokenTests : IDisposable
{
    readonly string tmp = Directory.CreateTempSubdirectory("tokens").FullName;

    public void Dispose() => DeleteDir(tmp);

    static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [Theory]
    [InlineData("not json at all")]
    [InlineData("""{"typ": "refresh"}""")]                   // no expiry
    public void ATokenSignedWithOurKeyButWithOddClaimsRefreshesNobody(string claims)
    {
        var store = new Store(Path.Combine(tmp, "state.db"));
        var tokens = new GameTokens(store, "web.test");
        var head = B64("""{"alg":"HS256","typ":"JWT"}"""u8.ToArray()) + "." + B64(System.Text.Encoding.UTF8.GetBytes(claims));
        var signature = B64(System.Security.Cryptography.HMACSHA256.HashData(store.JwtKey, System.Text.Encoding.ASCII.GetBytes(head)));
        Assert.Null(tokens.UseRefresh(head + "." + signature));
    }
}
