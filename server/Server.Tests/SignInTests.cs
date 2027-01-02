using System.Buffers.Text;
using System.Security.Cryptography;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using Microsoft.Data.Sqlite;
using Resurgence.Server;
using static Resurgence.Server.Replay;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Steam's answer to check_authentication, and what it was sent.</summary>
sealed class FakeSteam : HttpMessageHandler
{
    public string Answer = "ns:http://specs.openid.net/auth/2.0\nis_valid:true\n";
    public bool Down;
    public readonly List<Dictionary<string, string>> Asked = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Assert.Equal(SteamOpenId.Endpoint, request.RequestUri!.ToString());
        if (Down) throw new HttpRequestException("down");
        Asked.Add(HttpUtility.ParseQueryString(request.Content!.ReadAsStringAsync(cancellationToken).Result).AllKeys.ToDictionary(k => k!,
            k => HttpUtility.ParseQueryString(request.Content!.ReadAsStringAsync(cancellationToken).Result)[k]!));
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Answer) });
    }

    /// <summary>What Steam sends the browser back with: a query string for this return_to.</summary>
    public static string Assertion(string returnTo, string steamId = "99999999999999991", string? nonce = null, string? claimed = null,
        string signed = "signed,op_endpoint,claimed_id,identity,return_to,response_nonce,assoc_handle", string? endpoint = null)
    {
        claimed ??= $"https://steamcommunity.com/openid/id/{steamId}";
        nonce ??= DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") + Guid.NewGuid().ToString("N");
        (string, string)[] p =
        [
            ("openid.ns", "http://specs.openid.net/auth/2.0"), ("openid.mode", "id_res"),
            ("openid.op_endpoint", endpoint ?? SteamOpenId.Endpoint), ("openid.claimed_id", claimed), ("openid.identity", claimed),
            ("openid.return_to", returnTo), ("openid.response_nonce", nonce), ("openid.assoc_handle", "1234567890"),
            ("openid.signed", signed), ("openid.sig", "c2ln+/="),
        ];
        return string.Join('&', p.Select(x => x.Item1 + "=" + Uri.EscapeDataString(x.Item2)));
    }
}

public class SteamOpenIdTests
{
    const string ReturnTo = "https://web.test/auth/steam/return?login=abc";
    readonly FakeSteam fake = new();
    DateTimeOffset clock = DateTimeOffset.UtcNow;
    readonly SteamOpenId steam;

    public SteamOpenIdTests() => steam = new SteamOpenId(new HttpClient(fake), () => clock);

    string Query(string? nonce = null, string? claimed = null, string? signed = null, string? endpoint = null, string? returnTo = null) =>
        "login=abc&" + FakeSteam.Assertion(returnTo ?? ReturnTo, nonce: nonce ?? clock.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") + "x" + Guid.NewGuid().ToString("N"),
            claimed: claimed, signed: signed ?? "signed,op_endpoint,claimed_id,identity,return_to,response_nonce,assoc_handle", endpoint: endpoint);

    [Fact]
    public async Task TestAGoodAssertionGivesTheSteamIdAfterSteamConfirmedIt()
    {
        Assert.Equal("99999999999999991", await steam.VerifyAsync(Query(), ReturnTo));
        var asked = Assert.Single(fake.Asked);
        Assert.Equal("check_authentication", asked["openid.mode"]);  // what was signed goes back unchanged, only the mode differs
        Assert.Equal("c2ln+/=", asked["openid.sig"]);
        Assert.Equal(ReturnTo, asked["openid.return_to"]);
    }

    [Fact]
    public async Task TestOnlyASteamCommunityIdOf17DigitsIsAccepted()
    {
        foreach (var claimed in new[]
        {
            "https://steamcommunity.com/openid/id/9999999999999999",       // 16 digits
            "https://steamcommunity.com/openid/id/999999999999999912",     // 18
            "https://steamcommunity.com/openid/id/99999999999999991/x",
            "http://steamcommunity.com/openid/id/99999999999999991",
            "https://steamcommunity.com.evil.test/openid/id/99999999999999991",
            "https://evil.test/https://steamcommunity.com/openid/id/99999999999999991",
            "https://steamcommunity.com/openid/id/9999999999999999a",
        })
            Assert.Null(await steam.VerifyAsync(Query(claimed: claimed), ReturnTo));
        Assert.Empty(fake.Asked);  // refused before Steam is asked
    }

    [Fact]
    public async Task TestTheAssertionMustBeForThisServersReturnUrlAndSteamsEndpoint()
    {
        Assert.Null(await steam.VerifyAsync(Query(returnTo: "https://evil.test/auth/steam/return?login=abc"), ReturnTo));
        Assert.Null(await steam.VerifyAsync(Query(), "https://web.test/auth/steam/return?login=other"));
        Assert.Null(await steam.VerifyAsync(Query(endpoint: "https://evil.test/openid/login"), ReturnTo));
        Assert.Empty(fake.Asked);
    }

    [Fact]
    public async Task TestTheSignatureMustCoverTheIdentityAndTheNonce()
    {
        foreach (var missing in new[] { "claimed_id", "identity", "return_to", "response_nonce", "op_endpoint", "assoc_handle" })
            Assert.Null(await steam.VerifyAsync(Query(signed: "signed," + string.Join(',',
                new[] { "op_endpoint", "claimed_id", "identity", "return_to", "response_nonce", "assoc_handle" }.Where(f => f != missing))), ReturnTo));
    }

    [Fact]
    public async Task TestARepeatedFieldIsRefused()
    {
        Assert.Null(await steam.VerifyAsync(Query() + "&openid.claimed_id=" + Uri.EscapeDataString("https://steamcommunity.com/openid/id/99999999999999992"), ReturnTo));
    }

    [Fact]
    public async Task TestANonceIsAcceptedOnceAndOnlyWhileFresh()
    {
        var nonce = clock.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") + "salt";
        Assert.NotNull(await steam.VerifyAsync(Query(nonce), ReturnTo));
        Assert.Null(await steam.VerifyAsync(Query(nonce), ReturnTo));  // the replay: Steam would say valid again, the server does not
        Assert.Null(await steam.VerifyAsync(Query(clock.AddMinutes(-6).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") + "old"), ReturnTo));
        Assert.Null(await steam.VerifyAsync(Query(clock.AddMinutes(6).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") + "future"), ReturnTo));
        Assert.Null(await steam.VerifyAsync(Query("not a time"), ReturnTo));
    }

    [Fact]
    public async Task TestSteamSayingNoOrBeingDownMeansNoSignIn()
    {
        fake.Answer = "ns:http://specs.openid.net/auth/2.0\nis_valid:false\n";
        Assert.Null(await steam.VerifyAsync(Query(), ReturnTo));
        fake.Down = true;
        Assert.Null(await steam.VerifyAsync(Query(), ReturnTo));
    }

    [Fact]
    public void TestTheLoginUrlAsksSteamToPickTheIdentityAndReturnHere()
    {
        var url = new Uri(SteamOpenId.LoginUrl(ReturnTo, "https://web.test/"));
        var q = HttpUtility.ParseQueryString(url.Query);
        Assert.Equal(SteamOpenId.Endpoint, url.GetLeftPart(UriPartial.Path));
        Assert.Equal((ReturnTo, "https://web.test/", "checkid_setup"), (q["openid.return_to"], q["openid.realm"], q["openid.mode"]));
    }
}

public class HandleTests
{
    [Theory]
    [InlineData("Hunter_One")]
    [InlineData("abc")]
    [InlineData("a-b")]
    [InlineData("123456789012345678901234567890")]
    public void TestGoodHandles(string handle) => Assert.Null(Handles.Problem(handle));

    [Theory]
    [InlineData("")]
    [InlineData("ab")]
    [InlineData("1234567890123456789012345678901")]
    [InlineData("_abc")]
    [InlineData("-abc")]
    [InlineData("two words")]
    [InlineData("naïve")]
    [InlineData("a<b>c")]
    [InlineData("abc\n")]
    [InlineData("Server")]
    [InlineData("sERVER")]
    [InlineData("Doc")]
    [InlineData("dOC")]
    public void TestBadHandles(string handle) => Assert.NotNull(Handles.Problem(handle));
}

/// <summary>The sign-in, the start page and the tokens through the real HTTP pipeline, with Steam faked.</summary>
public partial class SignInFlowTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    static readonly (string, string)[] Form = [("Content-Type", "application/x-www-form-urlencoded")];
    static readonly (string, string)[] Json = [("Content-Type", "application/json")];
    const string Default = "https://gameserver.test/media/avatar/256/1000000.png";  // a new account's picture: the first of the list below, on this server's game host (the list names another)
    const string DefaultSite = "https://web.test/images/avatars/256/1000000.png";  // the same picture for a website reply: the website's own copy
    static JsonArray AvatarList() => (JsonArray)JsonNode.Parse("""[{"id": 1000000, "url": "https://avatar.test/256/1000000.png", "gender": "m"}, {"id": 1000001, "url": "https://avatar.test/256/1000001.png", "gender": "f"}]""")!;
    readonly FakeSteam fake = new();
    Loopback server = null!;

    public async ValueTask InitializeAsync() => await StartAsync(offline: false);

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    async Task StartAsync(bool offline) => await StartAsync(offline, Cfg, null);

    async Task StartAsync(bool offline, JsonObject cfg, HttpClient? licenceHttp)
    {
        if (server is not null) await server.DisposeAsync();
        state = new State(Db, Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: offline, avatars: AvatarList());
        server = await Loopback.StartAsync(new Game(cfg, state, tmp), tmp, steamHttp: new HttpClient(fake), licenceHttp: licenceHttp);
    }

    // ---- helpers

    static string? Cookie(Reply r, string name) =>
        r.Headers.Where(h => h.Name == "Set-Cookie" && h.Value.StartsWith(name + "=")).Select(h => h.Value.Split(';')[0][(name.Length + 1)..]).FirstOrDefault();

    static string Location(Reply r) => r.Headers.Single(h => h.Name == "Location").Value;

    static string Body(Reply r) => Encoding.UTF8.GetString(r.Body);

    static (string, string) Ck(string name, string? value) => ("Cookie", $"{name}={value}");

    /// <summary>A GET; a read of players (<c>/hunters</c>, the score page) without a cookie goes as a signed-in visitor (<see cref="Visitor"/>): they are for signed-in players only.</summary>
    Task<Reply> Get(string host, string path, params (string, string)[] headers) => server.SendAsync("GET", host, path,
        (path.StartsWith("/hunters", StringComparison.Ordinal) || path.StartsWith("/user/", StringComparison.Ordinal)) && !headers.Any(h => h.Item1 == "Cookie") && Visitor() is { } v ? [.. headers, v] : headers);

    /// <summary>The session cookie of the first account that is not banned; null without one.</summary>
    (string, string)? Visitor()
    {
        using var con = state.Store.Open();
        return con.Scalar("SELECT id FROM accounts WHERE banned = 0 ORDER BY id LIMIT 1") is long id ? Ck("hr_session", state.Store.CreateWebSession(id, TimeSpan.FromHours(1))) : null;
    }

    Task<Reply> PostForm(string host, string path, string body, params (string, string)[] headers) =>
        server.SendAsync("POST", host, path, [.. Form, ("Origin", "https://" + host), .. headers], Encoding.UTF8.GetBytes(body));

    Task<Reply> Xhr(string method, string host, string path, params (string, string)[] headers) =>
        server.SendAsync(method, host, path, [("X-Requested-With", "XMLHttpRequest"), .. headers], method == "POST" ? [] : null);

    /// <summary>What the website's page of a step reads: the sign-in in progress in this browser.</summary>
    Task<Reply> Pending(string host, string login) => Xhr("GET", host, "/auth/pending", Ck("hr_login", login));

    /// <summary>The refusal of a read for signed-in players to a request without a session.</summary>
    static void SignedOut(Reply r)
    {
        Assert.Equal(401, r.Status);
        Assert.Equal("signed_out", (string)JsonNode.Parse(r.Body)!["status"]!);
    }

    /// <summary>A refused request of the player's browser is sent to the website's problem page, with the key of its reason.</summary>
    static void Problem(Reply r, string reason)
    {
        Assert.Equal(302, r.Status);
        Assert.Equal("/signin/problem?reason=" + reason, Location(r));
    }

    /// <summary>The first half: the browser at /auth/steam/login, and Steam's return URL (path and query on the host) it will come back to.</summary>
    async Task<(string Login, string ReturnPath)> Begin(string host, string query = "", string path = "/auth/steam/login")
    {
        var start = await Get(host, path + query);
        Assert.Equal(302, start.Status);
        Assert.StartsWith(SteamOpenId.Endpoint + "?", Location(start));
        var returnTo = HttpUtility.ParseQueryString(new Uri(Location(start)).Query)["openid.return_to"]!;
        Assert.StartsWith($"https://{host}/auth/steam/return?login=", returnTo);
        return (Cookie(start, "hr_login")!, returnTo[("https://" + host).Length..]);
    }

    /// <summary>The second half: Steam confirms steamId and the browser comes back.</summary>
    Task<Reply> Return(string host, (string Login, string ReturnPath) begun, string steamId = "99999999999999991", string? nonce = null) =>
        Get(host, begun.ReturnPath + "&" + FakeSteam.Assertion("https://" + host + begun.ReturnPath, steamId, nonce), Ck("hr_login", begun.Login));

    /// <summary>A whole sign-in on the host: the session cookie of the browser (the handle is asked for at the first one).</summary>
    async Task<string> SignIn(string steamId = "99999999999999991", string handle = "Hunter_One", string host = "web.test", string query = "")
    {
        var begun = await Begin(host, query);
        var back = await Return(host, begun, steamId);
        Assert.Equal(302, back.Status);
        if (Location(back) == "/signin/handle")
        {
            Assert.Equal("handle", (string)JsonNode.Parse((await Pending(host, begun.Login)).Body)!["step"]!);
            back = await PostForm(host, "/auth/handle", $"csrf={begun.Login}&handle={handle}", Ck("hr_login", begun.Login));
        }
        return Cookie(back, "hr_session") ?? throw new InvalidOperationException($"no session: {Location(back)}");
    }

    async Task<JsonNode?> Me(string cookie, string host = "web.test")
    {
        var me = await Get(host, "/auth/me", Ck("hr_session", cookie));
        return me.Status == 200 ? JsonNode.Parse(me.Body) : null;
    }

    // ---- the Steam sign-in

    [Fact]
    public async Task TestMeSaysUnknownWithoutTheSteamKeyAndNeverCallsSteam()
    {
        var steamApi = new FakeSteamApi();
        await StartAsync(false, Cfg, new HttpClient(steamApi));  // no steam_web_api_key in Cfg: the check is off
        Assert.Equal("unknown", (string)(await Me(await SignIn()))!["steamLicence"]!);
        Assert.Empty(steamApi.Asked);
    }

    [Fact]
    public async Task TestMeSaysTheSteamLicenceOfTheSignedInAccountAndAsksSteamOncePerDay()
    {
        var steamApi = new FakeSteamApi();
        var cfg = (JsonObject)Cfg.DeepClone();
        (cfg["steam_web_api_key"], cfg["steam_app_id"]) = ("a-key", "12345");
        await StartAsync(false, cfg, new HttpClient(steamApi));
        var cookie = await SignIn("99999999999999991");

        Assert.Equal("owned", (string)(await Me(cookie))!["steamLicence"]!);
        steamApi.Body = FakeSteamApi.NotOwned;
        Assert.Equal("owned", (string)(await Me(cookie))!["steamLicence"]!);  // today's answer is kept
        var asked = Assert.Single(Licence(steamApi));
        Assert.Equal("99999999999999991", HttpUtility.ParseQueryString(asked.Query)["steamid"]);  // the signed-in account's Steam id
    }

    [Fact]
    public async Task TestMeDoesNotWaitLongForASlowSteamAndNeverShowsTheKey()
    {
        var gate = new TaskCompletionSource();
        var steamApi = new FakeSteamApi { Gate = gate.Task };
        var cfg = (JsonObject)Cfg.DeepClone();
        (cfg["steam_web_api_key"], cfg["steam_app_id"]) = ("a-secret-key", "12345");
        await StartAsync(false, cfg, new HttpClient(steamApi));
        var cookie = await SignIn("99999999999999991");

        var started = DateTime.UtcNow;
        var me = await Get("web.test", "/auth/me", Ck("hr_session", cookie));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(4), "the website and the launcher give up on /auth/me after 5 seconds");
        Assert.Equal(200, me.Status);
        Assert.Equal("unknown", (string)JsonNode.Parse(me.Body)!["steamLicence"]!);
        Assert.DoesNotContain("a-secret-key", Body(me));

        gate.SetResult();  // Steam answers late: the next read has it
        await Task.Delay(300);
        var later = await Get("web.test", "/auth/me", Ck("hr_session", cookie));
        Assert.Equal("owned", (string)JsonNode.Parse(later.Body)!["steamLicence"]!);
        Assert.DoesNotContain("a-secret-key", Body(later));
        Assert.Single(Licence(steamApi));
    }

    /// <summary>The licence check's calls to Steam (the sign-in also asks for the persona name).</summary>
    static List<Uri> Licence(FakeSteamApi api) => [.. api.Asked.Where(u => u.AbsolutePath.Contains("GetOwnedGames"))];

    static string Persona(string name) => new JsonObject { ["response"] = new JsonObject { ["players"] = new JsonArray(new JsonObject { ["personaname"] = name }) } }.ToJsonString();

    [Theory]
    [InlineData("down")]
    [InlineData("refused")]
    [InlineData("slow")]
    [InlineData("not json")]
    public async Task TestASteamThatDoesNotAnswerForThePersonaStillReachesTheNameStepWithNoSuggestion(string how)
    {
        var gate = new TaskCompletionSource();
        var steamApi = new FakeSteamApi();
        if (how == "down") steamApi.Down = true;
        else if (how == "refused") steamApi.Status = System.Net.HttpStatusCode.Forbidden;
        else if (how == "slow") steamApi.Gate = gate.Task;
        else steamApi.Body = "not json";
        var cfg = (JsonObject)Cfg.DeepClone();
        (cfg["steam_web_api_key"], cfg["steam_app_id"]) = ("a-secret-key", "12345");
        await StartAsync(false, cfg, new HttpClient(steamApi));

        var begun = await Begin("web.test");
        var back = await Return("web.test", begun, "99999999999999994");

        Assert.Equal("/signin/handle", Location(back));
        var step = JsonNode.Parse((await Pending("web.test", begun.Login)).Body)!;
        Assert.Equal(("handle", ""), ((string)step["step"]!, (string)step["handle"]!));
        gate.SetResult();
    }

    [Theory]
    [InlineData("Big Hunter", "Big_Hunter")]  // spaces become underscores
    [InlineData("Hunter_One", "")]  // an account has the name
    [InlineData("Ünïcode", "")]  // not a handle
    [InlineData("", "")]
    public async Task TestTheNameStepSuggestsTheSteamPersonaOnlyWhenItIsAFreeName(string persona, string suggested)
    {
        var steamApi = new FakeSteamApi { Body = Persona(persona) };
        var cfg = (JsonObject)Cfg.DeepClone();
        (cfg["steam_web_api_key"], cfg["steam_app_id"]) = ("a-key", "12345");
        await StartAsync(false, cfg, new HttpClient(steamApi));
        await SignIn("99999999999999992");  // the account that holds Hunter_One
        steamApi.Asked.Clear();

        var begun = await Begin("web.test");
        Assert.Equal("/signin/handle", Location(await Return("web.test", begun, "99999999999999993")));
        Assert.Equal(suggested, (string)JsonNode.Parse((await Pending("web.test", begun.Login)).Body)!["handle"]!);
        var asked = Assert.Single(steamApi.Asked);
        Assert.Equal(("/ISteamUser/GetPlayerSummaries/v2/", "99999999999999993"), (asked.AbsolutePath, HttpUtility.ParseQueryString(asked.Query)["steamids"]));

        steamApi.Asked.Clear();
        Assert.Equal("/", Location(await Return("web.test", await Begin("web.test"), "99999999999999992")));  // an account that exists signs in: Steam is not asked for a name
        Assert.Empty(steamApi.Asked);
    }

    [Fact]
    public async Task TestTheFirstSignInCreatesOneAccountAndTheSecondReusesIt()
    {
        var first = await SignIn();
        var me = await Me(first);
        Assert.Equal((Store.FirstServerId, "Hunter_One"), ((long)me!["userId"]!, (string)me["handle"]!));
        Assert.Equal((0L, 1L), ((long)me["hunterscore"]!, (long)me["rank"]!));  // the board leaves out the local account
        Assert.Equal(Store.FirstServerId, state.Store.AccountBySteam("99999999999999991"));
        Assert.Equal(Store.FirstServerId, state.Store.AccountByHandle("hunter_one"));
        // a new account starts with the server's starting data
        Eq("182.0", state.Wallet(Store.FirstServerId)["em"]);
        Assert.Equal((182L, 33L), ((long)me["ems"]!, (long)me["gms"]!));  // /auth/me carries the starting wallet in whole numbers

        var begun = await Begin("web.test", "?next=%2Ffeed");
        var again = await Return("web.test", begun);
        Assert.Equal(("/feed", 302), (Location(again), again.Status));  // no name is asked for again
        Assert.Equal(Store.FirstServerId, await Me(Cookie(again, "hr_session")!) is { } m ? (long)m["userId"]! : -1);
        Assert.Equal(Store.FirstServerId, state.Store.AccountBySteam("99999999999999991"));
        using var con = state.Store.Open();
        Assert.Equal(2L, con.Scalar("SELECT COUNT(*) FROM accounts"));  // the local account and this one
    }

    [Fact]
    public async Task TestTheBoardListsHuntersByHunterscore()
    {
        await SignIn("99999999999999991", "one");
        await SignIn("99999999999999992", "two");
        state.CreateAccount(9, "third");
        state.CreateAccount(10, "banned");
        using (var con = state.Store.Open())
        {
            foreach (var (handle, score) in new[] { ("one", 50), ("two", 50), ("third", 70), ("banned", 900) })
                con.Exec("UPDATE accounts SET account = json_set(account, '$.hunterscore', ?) WHERE handle = ?", score, handle);
            con.Exec("UPDATE accounts SET banned = 1 WHERE handle = 'banned'");
        }
        var third = Ck("hr_session", state.Store.CreateWebSession(9, TimeSpan.FromHours(1)));  // the board is for a signed-in player
        Assert.Equal(401, (await server.SendAsync("GET", "web.test", "/hunters", [])).Status);
        var board = JsonNode.Parse((await Get("web.test", "/hunters", third)).Body)!;
        // equal hunterscores: the lower account id first
        Eq($$"""{"page": 1, "pages": 1, "rows": [{"rank": 1, "handle": "third", "hunterscore": 70, "avatar": "{{DefaultSite}}"}, {"rank": 2, "handle": "one", "hunterscore": 50, "avatar": "{{DefaultSite}}"}, {"rank": 3, "handle": "two", "hunterscore": 50, "avatar": "{{DefaultSite}}"}], "around": []}""", board);
        Eq("1", JsonNode.Parse((await Get("web.test", "/hunters?page=9", third)).Body)!["page"]);
        var two = JsonNode.Parse((await Get("web.test", "/hunters/TWO")).Body)!;
        Eq("""["two", 50, 3, "Hunter"]""", T(two["handle"], two["hunterscore"], two["rank"], two["membership"]));
        Assert.EndsWith($"/256/{State.DefaultAvatar}.png", (string)two["avatar"]!);  // a new account's picture
        Assert.True(two.AsObject().ContainsKey("background") && two["background"] is null);  // and no header picture
        Assert.Equal(404, (await Get("web.test", "/hunters/nobody")).Status);
        Assert.Equal(404, (await Get("web.test", "/hunters/banned")).Status);
    }

    [Fact]
    public async Task TestTheStatisticsTabIsAnyAccountsStatisticsByHandle()
    {
        state.CreateAccount(9, "third");
        state.CreateAccount(10, "banned");
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET banned = 1 WHERE handle = 'banned'");
        using (var con = state.Store.Open(9))
            PlayerRows.SetStatistics(con, O("""
                {"collectables": {"7": {"collected": 2, "max": 4.5, "sum": "6.250"}}, "daily_missions": {}, "animal": {"1": {"spots": 3, "tracks": 2, "kills": 1}, "99": {"kills": 4}},
                 "weapon": {"5": {"10": {"hits": 3, "misses": 1, "kills": 1, "distance": 123000}}}}
                """), 5000, 7200, null, null);
        var reply = await Get("web.test", "/hunters/THIRD/statistics");
        Assert.Equal(200, reply.Status);
        var page = JsonNode.Parse(reply.Body)!;
        var w = page["weapons"]!.AsArray().Single()!;
        Assert.Equal(("Test Rifle", "Test Bullet", 4L, 75.0, 1L, 33.3, 123.0), ((string)w["weapon"]!, (string)w["ammo"]!, (long)w["shots"]!, (double)w["accuracy"]!, (long)w["kills"]!, (double)w["killsPerHit"]!, (double)w["longest"]!));
        // species the catalogue does not know are named by their id; the page sorts the rows, the reply has no set order
        Assert.Equal([("#99", 0L, 0L, 4L), ("Test Deer (Typical)", 3L, 2L, 1L)],
            page["animals"]!.AsArray().Select(a => ((string)a!["name"]!, (long)a["spotted"]!, (long)a["tracked"]!, (long)a["harvested"]!)).OrderBy(a => a.Item1, StringComparer.Ordinal));
        Assert.Equal((5.0, 7200L, 0), ((double)page["distanceKm"]!, (long)page["huntSeconds"]!, page["collectables"]!.AsArray().Count));  // the rows only for a client that asks: an older launcher cannot read a decimal
        var rows = JsonNode.Parse((await Get("web.test", "/hunters/third/statistics?collectables=1")).Body)!["collectables"]!.AsArray().Single()!;
        Assert.Equal(("#7", 2L, 6.25, 4.5), ((string)rows["name"]!, (long)rows["collected"]!, (double)rows["total"]!, (double)rows["max"]!));
        Assert.Equal(404, (await Get("web.test", "/hunters/nobody/statistics")).Status);
        Assert.Equal(404, (await Get("web.test", "/hunters/banned/statistics")).Status);
    }

    // a restore keeps the backup's statistics as they are: members of another type or counters of any size must not fail the tab
    [Fact]
    public async Task TestTheStatisticsTabSurvivesOddRestoredStatistics()
    {
        state.CreateAccount(9, "odd");
        using (var con = state.Store.Open(9))
            PlayerRows.SetStatistics(con, O("""
                {"collectables": [], "daily_missions": {}, "animal": {"1": 5, "2": {"kills": 99999999999, "spots": -3}}, "weapon": {"5": 3, "6": [], "7": {"10": {"hits": 1e30, "misses": "x"}}}}
                """), 5000, 1e30, null, null);
        var reply = await Get("web.test", "/hunters/odd/statistics");
        Assert.Equal(200, reply.Status);
        var page = JsonNode.Parse(reply.Body)!;
        Assert.Equal(int.MaxValue, (int)page["huntSeconds"]!);
        Assert.Equal([("#2", 0, 0, int.MaxValue), ("Test Deer (Typical)", 0, 0, 0)],  // a negative counter is 0, a member that is no object counts nothing
                     page["animals"]!.AsArray().Select(a => ((string)a!["name"]!, (int)a["spotted"]!, (int)a["tracked"]!, (int)a["harvested"]!)).OrderBy(a => a.Item1, StringComparer.Ordinal));
        Assert.Equal(int.MaxValue, (int)page["weapons"]!.AsArray().Single()!["shots"]!);
    }

    [Fact]
    public async Task TestTheHuntsTabsAreAnyAccountsHuntsAndScoreSheetsByHandle()
    {
        state.CreateAccount(9, "third");
        state.CreateAccount(10, "banned");
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET banned = 1 WHERE handle = 'banned'");
        state.NoteLaunch(9, "start=101&reserve=2"u8.ToArray());
        state.HeartbeatReply(9, Events([.. AccountIsolationTests.Harvest(81, 72270), O("""{"event": 36, "collectable_id": 78, "species_id": 1, "double_antler": 1, "x": 1, "y": 2, "z": 3}""")]));
        state.Disconnect(9, """{"distance_travelled": 466}"""u8.ToArray());

        var list = await Get("web.test", "/hunters/THIRD/hunts");
        Assert.Equal(200, list.Status);
        var page = JsonNode.Parse(list.Body)!;
        var row = page["rows"]!.AsArray().Single()!;
        Eq("""[1, 1, 1, "Test Reserve", "Lodge 1", 1]""", T(page["page"], page["pages"], page["total"], row["reserve"], row["lodge"], row["kills"]));
        Eq("1", JsonNode.Parse((await Get("web.test", "/hunters/third/hunts?page=7")).Body)!["page"]);  // a page past the last is the last

        var id = (long)row["id"]!;
        var hunt = JsonNode.Parse((await Get("web.test", $"/hunters/third/hunts/{id}")).Body)!;
        Assert.Equal(id, (long)hunt["id"]!);
        var kill = hunt["kills"]!.AsArray().Single()!;
        Eq("""["Test Deer (Typical)", "Test Rifle", "Test Bullet", 96.14, 72.27, true]""", T(kill["species"], kill["weapon"], kill["ammo"], kill["distanceM"], kill["weightKg"], kill["sheet"]));
        Assert.Equal(id, (long)JsonNode.Parse((await Get("web.test", "/hunters/third/hunts/latest")).Body)!["id"]!);
        var antler = await Get("web.test", $"/hunters/THIRD/antler/{(long)hunt["antlers"]!.AsArray().Single()!["id"]!}");
        Assert.Equal(200, antler.Status);
        var shed = JsonNode.Parse(antler.Body)!;
        Eq($$"""["Test Deer (Typical)", true, {{id}}]""", T(shed["species"], shed["double"], shed["expeditionId"]));

        var sheet = await Get("web.test", $"/hunters/THIRD/score/{(long)kill["id"]!}");
        Assert.Equal(200, sheet.Status);
        var s = JsonNode.Parse(sheet.Body)!;
        Eq("""["Test Deer (Typical)", "Test Rifle", true, "Idle", "Prone", 1]""", T(s["species"], s["weapon"], s["scope"], s["state"], s["stance"], s["shots"]));
        Eq("""[96.14, 72.27, 97, "Test Reserve (-9593, 8198)"]""", T(s["distanceM"], s["weightKg"], s["integrity"], s["shotLocation"]));

        foreach (var path in new[] { "/hunters/nobody/hunts", "/hunters/banned/hunts", "/hunters/third/hunts/999", "/hunters/third/hunts/x", "/hunters/banned/hunts/1", "/hunters/nobody/score/1",
                                     "/hunters/banned/score/1", "/hunters/third/score/999", "/hunters/third/score/x", "/hunters/nobody/antler/1", "/hunters/banned/antler/1", "/hunters/third/antler/999", "/hunters/third/antler/x" })
            Assert.Equal((404, path), ((await Get("web.test", path)).Status, path));
    }

    [Fact]
    public async Task TestAnyAccountsSkillsAreServedToEveryone()
    {
        await SignIn("99999999999999991", "one");
        state.CreateAccount(9, "third");
        state.CreateAccount(10, "banned");
        using (var con = state.Store.Open(9))
        {  // the fixture's connect has no skills: a new account has the rows its hunts earn (species 0 and 1)
            PlayerRows.AddItem(con, 900, 99, 0, null, new JsonObject());  // the player owns the item the catalogue lacks: only then is its row shown
            foreach (var weapon in new[] { 5, 99 })
                con.Exec("INSERT OR REPLACE INTO skills (account_id, kind, key, xp) VALUES ($a, 'weapon', ?, ?)", weapon, Skills.Xp(1.14));
            foreach (var kind in new[] { "spotting", "tracking" })
                for (var key = 0; key < 60; key++)
                    con.Exec("INSERT OR REPLACE INTO skills (account_id, kind, key, xp) VALUES ($a, ?, ?, ?)", kind, key, kind == "spotting" && key == 1 ? Skills.Threshold(3) : Skills.FRESH_XP);
        }
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET banned = 1 WHERE handle = 'banned'");
        var third = JsonNode.Parse((await Get("web.test", "/hunters/third/skills")).Body)!;
        Assert.Contains(third["species"]!.AsArray(), s => (double)s!["spotting"]! == 3 && (double)s["tracking"]! > 1);
        Assert.Equal(["mule_deer", "cottontail_rabbit", "werewolf"], third["species"]!.AsArray().Select(s => (string)s!["image"]!));  // the dog species, species 56 and the sasquatch (31, also named Werewolf) are left out
        Assert.Equal("""[{"id": 5, "name": "Test Rifle", "variation": null, "group": null, "value": 1.14, "finishes": []}, {"id": 99, "name": "#99", "variation": null, "group": null, "value": 1.14, "finishes": []}]""", Py.Dumps(third["weapons"]));  // an owned item the catalogue lacks is named by its id
        Assert.Equal(404, (await Get("web.test", "/hunters/nobody/skills")).Status);
        Assert.Equal(404, (await Get("web.test", "/hunters/banned/skills")).Status);
        // Skill/list of another account's user id: its numbers, not the empty reply
        var own = Store.FirstServerId;
        Assert.Equal(3.0, (double)JsonNode.Parse(state.SkillListReply(own, "user_id=9"u8.ToArray())!)!["spotting"]![1]!);
        Assert.Null(state.SkillListReply(own, "user_id=10"u8.ToArray()));  // banned
        Assert.Null(state.SkillListReply(own, "user_id=424242"u8.ToArray()));  // unknown
    }

    [Fact]
    public async Task TestAnyAccountsDogsAreServedToEveryone()
    {
        await SignIn("99999999999999991", "one");
        state.CreateAccount(9, "third");
        state.CreateAccount(10, "banned");
        using (var con = state.Store.Open(9))
        {
            PlayerRows.AddItem(con, 1, 700, 0, null, O("""{"dog_name": "Rex", "experience": 150.5}"""));
            PlayerRows.AddItem(con, 2, 700, 0, null, O("""{}"""));
            PlayerRows.AddItem(con, 3, 700, 0, null, O("""{"dog_name": "Old", "experience": 300}"""));
            PlayerRows.AddItem(con, 6, 700, 0, null, O("""{"dog_name": "Max", "experience": 900}"""));
            PlayerRows.AddItem(con, 4, 701, 0, null, O("""{"experience": 999}"""));  // not a dog
            PlayerRows.AddItem(con, 5, 5, 0, null, O("""{}"""));
        }
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET banned = 1 WHERE handle = 'banned'");
        var dogs = JsonNode.Parse((await Get("web.test", "/hunters/third/dogs")).Body)!;
        // 150.5 of 100..300: level 2 and a quarter of the way; no experience: level 1; 300 starts the span to the row that is level 5 (its lvl, not the fourth row's number)
        // 700 is in no breed group: its unlocked skills, each once at the number of unlocks
        Eq("""
            {"dogs": [{"id": 700, "name": "Rex", "type": "Test Hound", "variation": null, "level": 2, "percent": 25, "ribbons": 1,
                       "skills": [{"skill": "LOYALTY_ONE", "title": "Loyalty One", "type": "loyalty", "level": 1}, {"skill": "POINT_TWO", "title": "Point Two", "type": "pointing", "level": 1}]},
                      {"id": 700, "name": "", "type": "Test Hound", "variation": null, "level": 1, "percent": 0, "ribbons": 0, "skills": [{"skill": "LOYALTY_ONE", "title": "Loyalty One", "type": "loyalty", "level": 1}]},
                      {"id": 700, "name": "Old", "type": "Test Hound", "variation": null, "level": 3, "percent": 0, "ribbons": 1,
                       "skills": [{"skill": "LOYALTY_ONE", "title": "Loyalty One", "type": "loyalty", "level": 1}, {"skill": "POINT_TWO", "title": "Point Two", "type": "pointing", "level": 1}]},
                      {"id": 700, "name": "Max", "type": "Test Hound", "variation": null, "level": 5, "percent": 100, "ribbons": 1,
                       "skills": [{"skill": "LOYALTY_ONE", "title": "Loyalty One", "type": "loyalty", "level": 1}, {"skill": "POINT_TWO", "title": "Point Two", "type": "pointing", "level": 1}]}]}
            """, dogs);
        Eq("""{"dogs": []}""", JsonNode.Parse((await Get("web.test", "/hunters/one/dogs")).Body));  // an account without a dog
        Assert.Equal(404, (await Get("web.test", "/hunters/nobody/dogs")).Status);
        Assert.Equal(404, (await Get("web.test", "/hunters/banned/dogs")).Status);
    }

    [Fact]
    public async Task TestAPlayersRanksAreServedToAnotherPlayer()
    {
        await SignIn("99999999999999991", "one");
        var bearer = ("Authorization", "Bearer " + state.Store.CreateToken(state.Store.Listed("one", null)!.Value));
        state.CreateAccount(9, "third");
        state.CreateAccount(10, "banned");
        using (var con = state.Store.Open(9))  // the species 19 (and its variant 119): the first rank row; the weapon 369: row 41; a count counts before the cap
            PlayerRows.SetStatistics(con, O("""{"animal": {"19": {"ethical_kills": 1500}, "119": {"ethical_kills": 4}}, "weapon": {"369": {"10": {"ethical_kills": 7}}}}"""), 0, 0, null, null);
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET banned = 1 WHERE handle = 'banned'");

        var game = await Get("apiv2.test", "/game/user/9/ranks", bearer);
        Assert.Equal("application/vnd.game_data.user.rank+json; type=collection", game.Headers.Single(h => h.Name == "Content-Type").Value);
        var rows = JsonNode.Parse(game.Body)!.AsArray();
        Assert.Equal(Facts.Default.Ranks.Length - Facts.Default.Addons.Count, rows.Count);  // an add-on's rank is listed only while it is on offer
        Eq("""{"id": 1, "category_id": 1, "value": 1504}""", rows.Single(r => (long)r!["id"]! == 1));
        Eq("""{"id": 41, "category_id": 2, "value": 7}""", rows.Single(r => (long)r!["id"]! == 41));
        Eq("""{"id": 38, "category_id": 3, "value": 0}""", rows.Single(r => (long)r!["id"]! == 38));
        foreach (var id in new[] { 7, 10, 99 })  // the recorded player's, a banned and an unknown user id
            Assert.Equal(404, (await Get("apiv2.test", $"/game/user/{id}/ranks", bearer)).Status);
        Assert.Equal(404, (await Get("apiv2.test", "/game/user/9/ranks")).Status);  // without a token

        var site = JsonNode.Parse((await Get("web.test", "/hunters/third/ranks")).Body)!;
        Assert.Equal(1000, (long)site["cap"]!);
        Eq("""{"id": 1, "category": "animals", "name": "Alpine Ibex", "value": 1504}""", site["ranks"]!.AsArray().Single(r => (long)r!["id"]! == 1));
        Assert.Equal(rows.Count, site["ranks"]!.AsArray().Count);
        Assert.IsType<JsonArray>(site["milestones"]);
        Assert.Equal(404, (await Get("web.test", "/hunters/nobody/ranks")).Status);
        Assert.Equal(404, (await Get("web.test", "/hunters/banned/ranks")).Status);
    }

    [Fact]
    public async Task TestAnyAccountsAchievementsAreServedToEveryone()
    {
        await SignIn("99999999999999991", "one");
        state.CreateAccount(10, "banned");
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET banned = 1 WHERE handle = 'banned'");
        Eq("""{"categories": [], "unlocked": 0, "recent": []}""", JsonNode.Parse((await Get("web.test", "/hunters/one/achievements")).Body));  // no definitions in the sample connect
        Assert.Equal(404, (await Get("web.test", "/hunters/nobody/achievements")).Status);
        Assert.Equal(404, (await Get("web.test", "/hunters/banned/achievements")).Status);
        Eq("""{"rows": []}""", JsonNode.Parse((await Get("web.test", "/hunters/one/challenges")).Body));  // no definitions in the sample connect
        Assert.Equal(404, (await Get("web.test", "/hunters/nobody/challenges")).Status);
        Assert.Equal(404, (await Get("web.test", "/hunters/banned/challenges")).Status);
    }

    [Fact]
    public async Task TestTheRestoredMessagesAreReadOnlyByTheirOwner()
    {
        var ck = Ck("hr_session", await SignIn("99999999999999991", "one"));
        var me = state.Store.Listed("one", null)!.Value;
        state.CreateAccount(9, "Other");
        state.CreateAccount(501, "Fern");  // the partners are players here: a conversation of a partner who is not is hidden
        state.CreateAccount(502, "Moss");
        const string List = """[{"handle": "Fern", "user_id": 501, "read": 0, "ts": 1700000200, "preview": "see you"}, {"handle": "Moss", "user_id": "502", "read": 1, "ts": 1700000100, "preview": "hello"}]""";
        const string Fern = """{"total": 2, "messages": [{"handle": "Fern", "user_id": 501, "content": "see you", "ts": 1700000200}, {"handle": "one", "user_id": 7, "content": "where?", "ts": 1700000150}]}""";
        using (var con = state.Store.Open(me))
        {
            PlayerRows.SetExtra(con, "Chat_conversations.json", JsonNode.Parse(List));
            PlayerRows.SetExtra(con, "Chat_conversation__user_id=501.json", O(Fern));
        }
        // the game's own replies: the restored conversations as saved, a thread as saved (reading marks nothing)
        static JsonNode Parse(byte[] body) => JsonNode.Parse(body)!;
        Eq("""["Fern", "Moss"]""", T(Parse(state.ConversationsReply(me))[0]!["handle"], Parse(state.ConversationsReply(me))[1]!["handle"]));
        Eq(Fern, Parse(state.ConversationReply(me, "user_id=501"u8.ToArray())));
        Eq("""{"total": 0, "messages": []}""", Parse(state.ConversationReply(me, "user_id=502"u8.ToArray())));  // a conversation whose thread was not saved
        Eq("[]", Parse(state.ConversationsReply(9)));  // another account sees none of them
        Eq("""{"total": 0, "messages": []}""", Parse(state.ConversationReply(9, "user_id=501"u8.ToArray())));

        // a restored conversation saved unread is sent as read: nothing could ever mark it read, and the game's unread_messages does not count it (the status bar shows no dot for it)
        var all = JsonNode.Parse((await Get("web.test", "/account/messages", ck)).Body)!["conversations"]!.AsArray();
        Eq("""[["Fern", "see you", 1700000200, false], ["Moss", "hello", 1700000100, false]]""", new JsonArray([.. all.Select(c => (JsonNode?)new JsonArray(c!["handle"]!.DeepClone(), c["preview"]!.DeepClone(), c["ts"]!.DeepClone(), c["unread"]!.DeepClone()))]));
        var thread = await Get("web.test", "/account/messages/thread?handle=fern", ck);
        Assert.Equal(200, thread.Status);
        Eq("""{"messages": [{"mine": false, "content": "see you", "ts": 1700000200}, {"mine": true, "content": "where?", "ts": 1700000150}]}""", JsonNode.Parse(thread.Body));
        Assert.Equal(200, (await Get("web.test", "/account/messages/thread?handle=Moss", ck)).Status);
        Assert.Equal(404, (await Get("web.test", "/account/messages/thread?handle=nobody", ck)).Status);
        Assert.Equal(401, (await Get("web.test", "/account/messages")).Status);
        Assert.Equal(401, (await Get("web.test", "/account/messages/thread?handle=Fern")).Status);
    }

    // the pictures of the conversations: the notice sender's own and the partner's own; a partner with no account here is not listed
    [Fact]
    public async Task TestTheConversationsCarryTheirPictures()
    {
        var ck = Ck("hr_session", await SignIn("99999999999999991", "one"));
        var me = state.Store.Listed("one", null)!.Value;
        state.CreateAccount(9, "Third");
        state.Store.SetAvatar(9, Picked, 1000001);
        using (var con = state.Store.Open(me))
        {
            con.Exec("INSERT INTO messages (account_id, sender, content, ts) VALUES ($a, ?, 'welcome', 1)", State.SYSTEM_SENDER);
            PlayerRows.SetExtra(con, "Chat_conversations.json", JsonNode.Parse("""
                [{"handle": "Third", "user_id": 9, "read": 1, "ts": 5, "preview": "a", "avatar": "https://gameserver.test/media/avatar/256/1000000.png"},
                 {"handle": "Listed", "user_id": 501, "read": 1, "ts": 4, "preview": "b", "avatar": "https://avatar.test/256/1000001.png"},
                 {"handle": "Advisor", "user_id": 10000000, "read": 1, "ts": 3, "preview": "c", "avatar": "https://avatar.test/256/10000000.png"},
                 {"handle": "Uploaded", "user_id": 502, "read": 1, "ts": 2, "preview": "d", "avatar": "https://avatar.test/uploads/thumb/242x242/502.jpg?x=1"},
                 {"handle": "Grey", "user_id": 503, "read": 1, "ts": 1, "preview": "e", "avatar": "https://avatar.test/256/avatar_grey.jpg"}]
                """));
        }
        var all = JsonNode.Parse((await Get("web.test", "/account/messages", ck)).Body)!["conversations"]!.AsArray();
        Eq($$"""[["Doc", "https://web.test/images/avatars/256/10000000.png", false], ["Third", "{{PickedSite}}", true]]""",
            new JsonArray([.. all.Select(c => (JsonNode?)new JsonArray(c!["handle"]!.DeepClone(), c["avatar"]?.DeepClone(), c["profile"]!.DeepClone()))]));  // the others are no players of this server: not listed; a profile to link to for every partner
    }

    // the launcher and the website mark a thread read when the player opens it, as the game's read does: the status bar's dot and the game's counter go; reading it alone (the page's poll) marks nothing
    [Fact]
    public async Task TestOpeningTheNoticeThreadOnTheWebsiteMarksItRead()
    {
        var ck = Ck("hr_session", await SignIn("99999999999999991", "one"));
        var me = state.Store.Listed("one", null)!.Value;
        using (var con = state.Store.Open(me)) con.Exec("INSERT INTO messages (account_id, sender, content, ts) VALUES ($a, ?, 'welcome', 1)", State.SYSTEM_SENDER);
        static JsonNode? Unread(Reply list) => JsonNode.Parse(list.Body)!["conversations"]![0]!["unread"];
        Task<Reply> MarkRead(string form, params (string, string)[] headers) =>
            server.SendAsync("POST", "web.test", "/account/messages/read", [("Content-Type", "application/x-www-form-urlencoded"), .. headers], Encoding.UTF8.GetBytes(form));
        var xhr = new[] { ck, ("X-Requested-With", "XMLHttpRequest") };
        Eq("true", Unread(await Get("web.test", "/account/messages", ck)));

        Assert.Equal(200, (await Get("web.test", "/account/messages/thread?handle=@notice", ck)).Status);
        Assert.Equal(1, state.Unread(me));  // read only
        Assert.Equal(400, (await MarkRead("handle=@notice", ck)).Status);  // not from a page of this server
        Assert.Equal(401, (await MarkRead("handle=@notice", ("X-Requested-With", "XMLHttpRequest"))).Status);
        Assert.Equal(404, (await MarkRead("handle=nobody", xhr)).Status);
        Assert.Equal(1, state.Unread(me));

        Assert.Equal(200, (await MarkRead("handle=@notice", xhr)).Status);

        Eq("false", Unread(await Get("web.test", "/account/messages", ck)));
        Assert.Equal(0, state.Unread(me));  // Me/poll's unread_messages
    }

    const string Picked = "https://gameserver.test/media/avatar/256/1000001.png";
    const string PickedSite = "https://web.test/images/avatars/256/1000001.png";  // the website's copy: a browser cannot reach the game host

    Task<Reply> ChooseAvatar(string form, params (string, string)[] headers) =>
        server.SendAsync("POST", "web.test", "/account/avatar", [("Content-Type", "application/x-www-form-urlencoded"), .. headers], Encoding.UTF8.GetBytes(form));

    [Fact]
    public async Task TestThePlayerChoosesAnAvatarOfTheGamesList()
    {
        var cookie = await SignIn("99999999999999991", "one");
        var ck = Ck("hr_session", cookie);
        var me = state.Store.Listed("one", null)!.Value;
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET account = json_set(account, '$.avatar', 1000000, '$.avatar_id', 1000000) WHERE id = ?", me);  // an account that has these copies of its avatar
        var xhr = new[] { ck, ("X-Requested-With", "XMLHttpRequest") };
        Eq($$"""{"current": "{{DefaultSite}}", "ids": [1000000, 1000001], "locked": [], "imported": null, "ingame": null, "ingame_ts": null, "face": null, "own": false}""", JsonNode.Parse((await Get("web.test", "/account/avatars", ck)).Body));  // this account has no face yet
        Assert.Equal(401, (await Get("web.test", "/account/avatars")).Status);
        Assert.Equal(400, (await ChooseAvatar("id=1000001", ck)).Status);  // not from a page of this server
        Assert.Equal(401, (await ChooseAvatar("id=1000001", ("X-Requested-With", "XMLHttpRequest"))).Status);
        foreach (var refused in new[] { "id=5", "id=imported", "id=", "id=-1000001", "" })  // none of the list; no imported picture
            Assert.Equal(404, (await ChooseAvatar(refused, xhr)).Status);
        Assert.Equal(Default, state.Store.AvatarUrl(me));  // nothing changed
        Assert.Equal(1L, (long)state.Store.AccountJson(me)["gender"]!);  // a new account with the male default avatar is male

        var picked = await ChooseAvatar("id=1000001", xhr);
        Assert.Equal(200, picked.Status);
        Eq($$"""{"current": "{{PickedSite}}", "ids": [1000000, 1000001], "locked": [], "imported": null, "ingame": null, "ingame_ts": null, "face": 1000001, "own": false}""", JsonNode.Parse(picked.Body));
        // what the game reads at its next connect, and what the pages show right away
        var account = state.Store.AccountJson(me);
        Eq($$"""["{{Picked}}", 1000001, 1000001, 1000001]""", T(account["avatar_url"], account["face"], account["avatar"], account["avatar_id"]));
        Assert.Equal(PickedSite, (string)JsonNode.Parse((await Get("web.test", "/hunters/one")).Body)!["avatar"]!);
        Assert.Equal(PickedSite, (string)(await Me(cookie))!["avatar"]!);
        Assert.Equal(0L, (long)account["gender"]!);  // the female avatar gives a female body
        Assert.Equal(200, (await ChooseAvatar("id=1000000", xhr)).Status);
        Assert.Equal(1L, (long)state.Store.AccountJson(me)["gender"]!);  // and the male one a male body
    }

    [Fact]
    public async Task TestTheImportedPictureKeepsTheGenderAndTheStartFixesOnlyAccountsThatNeverRestored()
    {
        var cookie = await SignIn("99999999999999991", "one");
        var me = state.Store.Listed("one", null)!.Value;
        Directory.CreateDirectory(Path.Combine(tmp, "photos", me.ToString()));
        File.WriteAllBytes(Path.Combine(tmp, "photos", me.ToString(), State.ImportedAvatar), [1]);
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET account = json_set(account, '$.gender', 0) WHERE id = ?", me);
        Assert.Equal(200, (await ChooseAvatar("id=imported", Ck("hr_session", cookie), ("X-Requested-With", "XMLHttpRequest"))).Status);
        Assert.Equal(0L, (long)state.Store.AccountJson(me)["gender"]!);  // the imported picture leaves it

        state.CreateAccount(61, "never");
        state.CreateAccount(62, "restored");
        foreach (var id in new long[] { 61, 62 })
            using (var con = state.Store.Open())
                con.Exec("UPDATE accounts SET account = json_set(account, '$.gender', 0) WHERE id = ?", id);
        using (var con = state.Store.Open(62))
            con.Exec("INSERT INTO restore_audit (account_id, ts, zip_sha256, mode, report) VALUES ($a, 0, 'x', 'import', '')");
        state.CreateAccount(63, "ids");
        state.CreateAccount(64, "claim");
        using (var con = state.Store.Open())
        {
            con.Exec("UPDATE accounts SET account = json_set(account, '$.gender', 0) WHERE id IN (63, 64)");
            con.Exec("INSERT INTO restored_ids (user_id, account_id, ts) VALUES (5, 63, 0)");
            con.Exec("INSERT INTO claims (account_id, archived_uid, handle, hunterscore, state, ts, note, keep_handle) VALUES (64, 6, 'claim', 0, 'pending', 0, '', 0)");
        }
        state.MigrateAvatarGenders();
        state.MigrateAvatarGenders();  // idempotent
        Assert.Equal(1L, (long)state.Store.AccountJson(61)["gender"]!);  // the male default avatar
        Assert.Equal(0L, (long)state.Store.AccountJson(62)["gender"]!);  // restored: its own
        Assert.Equal(0L, (long)state.Store.AccountJson(63)["gender"]!);
        Assert.Equal(0L, (long)state.Store.AccountJson(64)["gender"]!);
        Assert.Equal(0L, (long)state.Store.AccountJson(me)["gender"]!);  // an imported picture is no listed avatar
    }

    [Fact]
    public async Task TestTheImportedPictureIsAnAvatarTheGameAndTheWebsiteShow()
    {
        var cookie = await SignIn("99999999999999991", "one");
        var ck = Ck("hr_session", cookie);
        var me = state.Store.Listed("one", null)!.Value;
        var picture = "the picture the player uploaded"u8.ToArray();
        Restorer.Import(state, TestZip.Own(handle: "one").Media("images/avatars.example_a.png", picture).Write(tmp), me, tmp);
        var link = $"https://web.test/photos/{me}/avatar.jpg";
        var xhr = new[] { ck, ("X-Requested-With", "XMLHttpRequest") };
        Eq($$"""{"current": "{{link}}", "ids": [1000000, 1000001], "locked": [], "imported": "{{link}}", "ingame": null, "ingame_ts": null, "face": 1000000, "own": true}""", JsonNode.Parse((await Get("web.test", "/account/avatars", ck)).Body));
        var photo = await Get("web.test", $"/photos/{me}/avatar.jpg");  // the stable link, on the website's host
        Assert.Equal(200, photo.Status);
        Assert.Equal(picture, photo.Body);
        Assert.Contains(("Cache-Control", "public, max-age=14400"), photo.Headers);  // everyone's picture, drawn on every page: kept 4 hours, what the CDN gives a picture file anyway (a gallery picture is `no-store`)
        Assert.Equal(link, (string)JsonNode.Parse((await Get("web.test", "/hunters/one")).Body)!["avatar"]!);
        Assert.Equal(link, (string)(await Me(cookie))!["avatar"]!);
        Assert.Equal($"{BASE}/photos/{me}/avatar.jpg", (string)state.Store.AccountJson(me)["avatar_url"]!);  // the game's link, on its host

        // a game avatar replaces it; the imported picture stays a choice
        Assert.Equal(200, (await ChooseAvatar("id=1000001", xhr)).Status);
        Eq($$"""{"current": "{{PickedSite}}", "ids": [1000000, 1000001], "locked": [], "imported": "{{link}}", "ingame": null, "ingame_ts": null, "face": 1000001, "own": false}""", JsonNode.Parse((await Get("web.test", "/account/avatars", ck)).Body));
        Assert.Equal(200, (await ChooseAvatar("id=imported", xhr)).Status);
        var account = state.Store.AccountJson(me);
        Eq($$"""["{{BASE}}/photos/{{me}}/avatar.jpg", 1000001]""", T(account["avatar_url"], account["face"]));  // the head chosen before stays (a female one: the body keeps the avatar's gender)
        Eq($$"""{"current": "{{link}}", "ids": [1000000, 1000001], "locked": [], "imported": "{{link}}", "ingame": null, "ingame_ts": null, "face": 1000001, "own": true}""", JsonNode.Parse((await Get("web.test", "/account/avatars", ck)).Body));
    }

    [Fact]
    public async Task TestThePictureTakenInGameIsAChoiceTheWebsiteServesToEveryone()  // #1782
    {
        var cookie = await SignIn("99999999999999991", "one");
        var ck = Ck("hr_session", cookie);
        var me = state.Store.Listed("one", null)!.Value;
        var xhr = new[] { ck, ("X-Requested-With", "XMLHttpRequest") };
        Assert.Equal(404, (await ChooseAvatar("id=ingame", xhr)).Status);  // none yet
        var picture = "a look-at-self picture"u8.ToArray();
        File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(Path.Combine(tmp, "photos", me.ToString())).FullName, "avatar-game-5.jpg"), picture);
        var link = $"https://web.test/photos/{me}/avatar-game-5.jpg";
        Assert.Equal(200, (await ChooseAvatar("id=ingame", xhr)).Status);
        var choices = JsonNode.Parse((await Get("web.test", "/account/avatars", ck)).Body)!;
        Assert.Equal((link, link, true), ((string)choices["current"]!, (string)choices["ingame"]!, (bool)choices["own"]!));
        Assert.Null(choices["imported"]);
        var photo = await Get("web.test", $"/photos/{me}/avatar-game-5.jpg");  // signed out too
        Assert.Equal(200, photo.Status);
        Assert.Equal(picture, photo.Body);
        Assert.Contains(("Cache-Control", "public, max-age=14400"), photo.Headers);
        Assert.Equal(link, (string)JsonNode.Parse((await Get("web.test", "/hunters/one")).Body)!["avatar"]!);
        Assert.Equal(200, (await ChooseAvatar("id=1000001", xhr)).Status);
        Assert.Equal(200, (await ChooseAvatar("id=ingame", xhr)).Status);  // and back
    }

    [Fact]
    public async Task TestEveryListThatNamesPlayersCarriesTheirAvatars()
    {
        var ck = Ck("hr_session", await SignIn("99999999999999991", "one"));
        var me = state.Store.Listed("one", null)!.Value;
        state.CreateAccount(9, "Third");
        state.CreateAccount(10, "Fourth");
        state.Store.SetAvatar(9, Picked, 1000001);
        state.Store.SetAvatar(10, "https://avatar.test/256/1.png", null);  // an address that is none of the list
        foreach (var friend in new long[] { 9, 10 }) { state.Store.AddFriend(friend, me); state.Store.AddFriend(me, friend); }
        const string List = """[{"handle": "Third", "user_id": 9, "read": 0, "ts": 1700000200, "preview": "see you"}, {"handle": "Gone", "user_id": 501, "read": 1, "ts": 1700000100, "preview": "hello"}]""";
        using (var con = state.Store.Open(me))
            PlayerRows.SetExtra(con, "Chat_conversations.json", JsonNode.Parse(List));
        string?[] Avatars(JsonNode? list) => [.. list!.AsArray().Select(r => (string?)r!["avatar"])];
        async Task<JsonNode?> Read(string path, params (string, string)[] headers) => JsonNode.Parse((await Get("web.test", path, headers)).Body);

        Assert.Equal([null, PickedSite], Avatars((await Read("/account/friends", ck))!["friends"]));  // by handle: Fourth, Third
        Assert.Equal([PickedSite], Avatars((await Read("/account/friends/search?text=thir", ck))!["hunters"]));
        Assert.Equal([null, PickedSite], Avatars((await Read("/hunters/one/friends", ck))!["rows"]));
        Assert.Equal([PickedSite, null, DefaultSite], Avatars((await Read("/hunters", ck))!["rows"]));  // by account id: Third, Fourth, one
        Assert.Equal([PickedSite], Avatars((await Read("/account/messages", ck))!["conversations"]));  // a partner without an account here is not listed
        Assert.Null((await Read("/hunters/fourth"))!["avatar"]);
    }

    [Fact]
    public async Task TestTheWebsitesFriendsAreReadAndChangedByTheSignedInPlayer()
    {
        var ck = Ck("hr_session", await SignIn("99999999999999991", "one"));
        state.CreateAccount(9, "Third");
        state.CreateAccount(10, "banned");
        state.CreateAccount(11, "Fourth");
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET banned = 1 WHERE handle = 'banned'");
        var me = state.Store.Listed("one", null)!.Value;
        async Task<string[]> Handles(string path, string key)
        {
            var reply = await Get("web.test", path, ck);
            return [.. JsonNode.Parse(reply.Body)![key]!.AsArray().Select(h => (string)h!["handle"]!)];
        }
        Task<Reply> Act(string action, string handle, params (string, string)[] headers) => server.SendAsync("POST", "web.test", "/account/friends/" + action,
            [("Content-Type", "application/x-www-form-urlencoded"), .. headers], Encoding.UTF8.GetBytes("handle=" + handle));
        var xhr = new[] { ck, ("X-Requested-With", "XMLHttpRequest") };

        Assert.Equal(200, (await Act("add", "third", xhr)).Status);  // any case
        Assert.Equal(["Third"], await Handles("/account/friends", "pending"));
        state.Store.AddFriend(11, me);
        Assert.Equal(["Fourth"], await Handles("/account/friends", "requests"));
        Assert.Equal(200, (await Act("add", "Fourth", xhr)).Status);  // accepts
        Assert.Empty(await Handles("/account/friends", "requests"));
        Assert.Equal(["Fourth"], await Handles("/account/friends", "friends"));
        Assert.Equal(["Fourth"], await Handles("/hunters/one/friends", "rows"));
        Assert.Equal(403, (await Get("web.test", "/hunters/fourth/friends", ck)).Status);  // a player sees only his own friends
        var past = JsonNode.Parse((await Get("web.test", "/hunters/one/friends?page=9", ck)).Body)!;  // a page past the end is the last
        Assert.Equal((1, 1, 1), ((int)past["page"]!, (int)past["pages"]!, (int)past["total"]!));
        Assert.Equal(["Fourth"], await Handles("/account/friends/search?text=RTH", "hunters"));  // any part, any case
        Assert.Equal(["Third"], await Handles("/account/friends/search?text=hir", "hunters"));
        Assert.Empty(await Handles("/account/friends/search?text=r", "hunters"));  // under 3 characters: nothing
        Assert.Empty(await Handles("/account/friends/search?text=%20th%20", "hunters"));
        Assert.Empty(await Handles("/account/friends/search?text=banned", "hunters"));
        Assert.Empty(await Handles("/account/friends/search?text=one", "hunters"));  // never the player itself
        Assert.Equal(200, (await Act("remove", "FOURTH", xhr)).Status);
        Assert.Empty(await Handles("/account/friends", "friends"));
        Assert.Empty(await Handles("/hunters/one/friends", "rows"));
        Assert.Equal(200, (await Act("remove", "Third", xhr)).Status);  // cancels the request
        Assert.Empty(await Handles("/account/friends", "pending"));
        // not another player: the own handle, a banned or an unknown one
        foreach (var handle in new[] { "one", "banned", "nobody", "" })
            Assert.Equal(404, (await Act("add", handle, xhr)).Status);
        // signed out, or not from a page of this server
        Assert.Equal(401, (await Get("web.test", "/account/friends")).Status);
        Assert.Equal(401, (await Get("web.test", "/account/friends/search?text=r")).Status);
        Assert.Equal(401, (await Act("add", "Third", ("X-Requested-With", "XMLHttpRequest"))).Status);
        Assert.Equal(400, (await Act("add", "Third", ck)).Status);
        Assert.Empty(await Handles("/account/friends", "pending"));
        foreach (var handle in new[] { "banned", "nobody", "third" })
            Assert.Equal(403, (await Get("web.test", $"/hunters/{handle}/friends", ck)).Status);
        Assert.Equal(403, (await Get("web.test", "/hunters/one/friends")).Status);  // another signed-in player (Get's visitor)
    }

    [Fact]
    public async Task TestTheWebsiteListsAndLiftsTheSignedInPlayersOwnMultiplayerBansOnly()
    {
        var ck = Ck("hr_session", await SignIn("99999999999999991", "one"));
        var me = state.Store.Listed("one", null)!.Value;
        state.CreateAccount(9, "Third");
        state.CreateAccount(10, "Fourth");
        state.CreateAccount(11, "Fifth");
        foreach (var (host, banned) in new[] { (me, 10L), (me, 11L), (9L, 11L), (9L, me) })
            state.Store.BanFromGames(host, banned);
        using (var con = state.Store.Open())
            con.Exec("UPDATE host_bans SET ts = 1700000000 + banned_id WHERE host_id = ?", me);
        async Task<string[]> Bans() => [.. JsonNode.Parse((await Get("web.test", "/account/bans", ck)).Body)!["bans"]!.AsArray().Select(b => $"{b!["handle"]}:{b["ts"]}")];
        Task<Reply> Unban(string handle, params (string, string)[] headers) => server.SendAsync("POST", "web.test", "/account/bans/unban",
            [("Content-Type", "application/x-www-form-urlencoded"), .. headers], Encoding.UTF8.GetBytes("handle=" + handle));
        var xhr = new[] { ck, ("X-Requested-With", "XMLHttpRequest") };

        Assert.Equal(["Fifth:1700000011", "Fourth:1700000010"], await Bans());  // the latest first; Third's ban of Fifth is not here
        Assert.Equal(200, (await Unban("Fifth", xhr)).Status);
        Assert.Equal(["Fourth:1700000010"], await Bans());
        Assert.Equal(404, (await Unban("Fifth", xhr)).Status);  // lifted already
        Assert.Equal(404, (await Unban("Third", xhr)).Status);  // Third banned this player, not the other way round: that ban stays
        Assert.Equal(404, (await Unban("nobody", xhr)).Status);
        Assert.Equal([11L, me], state.Store.GameBansOf(9).Select(b => b.Account).Order());  // another host's bans are not touched
        Assert.Equal(401, (await Get("web.test", "/account/bans")).Status);
        Assert.Equal(401, (await Unban("Fourth", ("X-Requested-With", "XMLHttpRequest"))).Status);
        Assert.Equal(400, (await Unban("Fourth", ck)).Status);  // not from a page of this server
        Assert.Equal(["Fourth:1700000010"], await Bans());
    }

    [Fact]
    public async Task TestTheFriendSearchFindsTenHandlesExactFirstAndThirtyTimesAnHour()
    {
        var ck = Ck("hr_session", await SignIn("99999999999999991", "one"));
        for (var i = 1; i <= 12; i++) state.CreateAccount(100 + i, $"a_xyz{i:00}");
        state.CreateAccount(200, "XYZ");  // the exact handle, last by handle
        var alerts = new List<(long, string)>();
        state.ReadAlert = (account, limit) => alerts.Add((account, limit));
        Task<Reply> Search(string text) => Get("web.test", "/account/friends/search?text=" + text, ck);
        static string[] Handles(Reply r) => [.. JsonNode.Parse(r.Body)!["hunters"]!.AsArray().Select(h => (string)h!["handle"]!)];

        var found = Handles(await Search("xyz"));
        string[] expected = ["XYZ", .. Enumerable.Range(1, 9).Select(i => $"a_xyz{i:00}")];  // the exact handle first, then by handle; at most 10
        Assert.Equal(expected, found);
        Assert.Empty(Handles(await Search("xy")));  // under 3 characters: nothing, not counted
        for (var i = 2; i <= State.SearchesPerHour; i++)
            Assert.Equal(200, (await Search("abc")).Status);
        var refused = await Search("xyz");  // the 31st in the hour
        Assert.Equal((429, "rate_limited"), (refused.Status, (string)JsonNode.Parse(refused.Body)!["status"]!));
        Assert.Equal([(state.Store.Listed("one", null)!.Value, "30 friend searches an hour")], alerts);  // an alert to the review channel
        Assert.Equal(429, (await Search("xyz")).Status);
        Assert.Single(alerts);  // at most one an hour
        Assert.Empty(Handles(await Search("xy")));  // a short text is still answered: nothing
    }

    [Fact]
    public async Task TestProfileReadsOfASignedInPlayerStopAtTheReadLimitAndRaiseOneAlert()
    {
        var ck = Ck("hr_session", await SignIn("99999999999999991", "one"));
        state.CreateAccount(9, "Third");
        var now = 1_000_000.0;
        state.Clock = () => now;
        var alerts = new List<(long, string)>();
        state.ReadAlert = (account, limit) => alerts.Add((account, limit));
        for (var i = 0; i < State.ReadsPerMinute; i++)
            Assert.Equal(200, (await Get("web.test", i % 2 == 0 ? "/hunters/third" : "/hunters/third/statistics", ck)).Status);
        var refused = await Get("web.test", "/hunters/third/hunts", ck);
        Assert.Equal((429, "rate_limited"), (refused.Status, (string)JsonNode.Parse(refused.Body)!["status"]!));
        Assert.Equal(429, (await Get("web.test", "/hunters/third", ck)).Status);
        Assert.Equal("60 profile or hunt reads a minute (alert only)", Assert.Single(alerts).Item2);  // the 60th read alerted; the refusal at 120 adds none (one an hour per account)
        now += 60;  // a minute later
        Assert.Equal(200, (await Get("web.test", "/hunters/third", ck)).Status);
    }

    [Fact]
    public void TestTheReadLimitAlertNamesTheCapThatWasHit()
    {
        var now = 1_000_000.0;
        state.Clock = () => now;
        var alerts = new List<(long, string)>();
        state.ReadAlert = (account, limit) => alerts.Add((account, limit));
        (string Limit, Func<long, bool> Take, int Max, string? Early)[] caps =
        [
            ("120 profile or hunt reads a minute", state.ReadAllowed, State.ReadsPerMinute, "60 profile or hunt reads a minute (alert only)"),  // the reads alert at 60, so the refusal at 120 is the hour's second
            ("600 pictures a minute", state.PictureAllowed, State.PicturesPerMinute, null),
            ("30 friend searches an hour", state.SearchAllowed, State.SearchesPerHour, null),
            ("60 renames an hour", state.RenameAllowed, State.RenamesPerHour, null),
            ("30 messages in 10 minutes", state.MessageAllowed, State.MessagesPerWindow, null),
        ];
        var account = 500L;
        foreach (var (limit, take, max, early) in caps)
        {
            account++;
            for (var i = 0; i < max; i++) Assert.True(take(account));
            Assert.Equal(early is null ? Array.Empty<(long, string)>() : new[] { (account, early) }, alerts.Where(a => a.Item1 == account));  // the cap itself is no alert
            Assert.False(take(account));
            Assert.Equal([(account, early ?? limit)], alerts.Where(a => a.Item1 == account));
        }
        // one alert an hour per account, shared by the caps: the second cap of the same account is not alerted
        for (var i = 0; i < State.RenamesPerHour; i++) Assert.True(state.RenameAllowed(501));
        Assert.False(state.RenameAllowed(501));
        Assert.Equal(5, alerts.Count);
    }

    [Fact]
    public async Task TestThePlayerDeletesAndDownloadsItsOwnGalleryOnTheWebsite()
    {
        var ck = Ck("hr_session", await SignIn("99999999999999991", "one"));
        state.CreateAccount(9, "Third");
        var me = state.Store.Listed("one", null)!.Value;
        long Add(long account, string file)
        {
            Directory.CreateDirectory(Path.Combine(tmp, "photos", account.ToString()));
            File.WriteAllText(Path.Combine(tmp, "photos", account.ToString(), file), "jpeg " + file);
            using var con = state.Store.Open(account);
            con.Begin();
            var id = con.Insert("INSERT INTO photos (account_id, hash, photo_type, file) VALUES ($a, 1, 2, ?)", file);
            con.Commit();
            return id;
        }
        var (first, second, foreign) = (Add(me, "1-2.jpg"), Add(me, "2-2.jpg"), Add(9, "3-2.jpg"));
        Task<Reply> Delete(long id, params (string, string)[] headers) => server.SendAsync("POST", "web.test", "/account/gallery/delete",
            [("Content-Type", "application/x-www-form-urlencoded"), .. headers], Encoding.UTF8.GetBytes("id=" + id));
        var xhr = new[] { ck, ("X-Requested-With", "XMLHttpRequest") };

        // the zip holds the player's pictures at full size, no one else's
        var zip = await Get("web.test", "/account/gallery/zip", ck);
        Assert.Equal(("application/zip", 200), (zip.Headers.Single(h => h.Name == "Content-Type").Value, zip.Status));
        using (var archive = new System.IO.Compression.ZipArchive(new MemoryStream(zip.Body)))
            Assert.Equal(["1-2.jpg", "2-2.jpg"], archive.Entries.Select(e => e.FullName).Order());

        Assert.Equal(404, (await Delete(foreign, xhr)).Status);  // another player's photo
        Assert.Equal(404, (await Delete(99999, xhr)).Status);
        Assert.True(File.Exists(Path.Combine(tmp, "photos", "9", "3-2.jpg")));
        Assert.Equal(200, (await Delete(first, xhr)).Status);
        Assert.False(File.Exists(Path.Combine(tmp, "photos", me.ToString(), "1-2.jpg")));
        Assert.Equal(404, (await Delete(first, xhr)).Status);
        Assert.Equal([second], JsonNode.Parse((await Get("web.test", "/hunters/one/gallery", ck)).Body)!["rows"]!.AsArray().Select(r => (long)r!["id"]!));

        // signed out, or not from a page of this server
        Assert.Equal(401, (await Get("web.test", "/account/gallery/zip")).Status);
        Assert.Equal(401, (await Delete(second, ("X-Requested-With", "XMLHttpRequest"))).Status);
        Assert.Equal(400, (await Delete(second, ck)).Status);
        Assert.Equal(1, (int)JsonNode.Parse((await Get("web.test", "/hunters/one/gallery", ck)).Body)!["total"]!);
    }

    [Fact]
    public async Task TestTheMinigameBoardsListTheBestScores()
    {
        state.CreateAccount(9, "third");
        state.CreateAccount(10, "fourth");
        state.CreateAccount(11, "nogame");
        state.CreateAccount(13, "fifth");
        state.CreateAccount(12, "banned");
        foreach (var (id, lane, bust) in new (long, long?, long?)[] { (9, 300, null), (10, 300, 40), (12, 900, 900) })
        {
            using var con = state.Store.Open(id);
            PlayerRows.SetStatistics(con, new JsonObject(), 0, 0, bust, lane);
        }
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET banned = 1 WHERE handle = 'banned'");
        // event 17 scores: higher than the restored one wins (third, Lane Bandit 500), lower does not (fourth, Bust Through 10), and a
        // player who never restored is listed (nogame's Bust Through 70); the connect reply's best follows
        foreach (var (id, game, score) in new (long, int, int)[] { (9, 1, 500), (9, 1, 20), (10, 0, 10), (11, 0, 70), (13, 1, 300), (11, 1, 0), (10, 1, 999) })
        {
            using var con = state.Store.Open(id);
            con.Exec("INSERT INTO events (account_id, event, body) VALUES ($a, 17, ?)", $$"""{"event": 17, "game_id": {{game}}, "score": {{(score == 999 ? "12.5" : score)}}}""");
        }
        var reply = new JsonObject();
        using (var con = state.Store.Open(11))
            RestoredReads.Connect(con, reply, new JsonObject(), null);
        Eq("[70, 0]", T(reply["user_stats"]!["bust_through_score"], reply["user_stats"]!["lane_bandit_score"]));
        // equal scores: the lower account id first (fourth restored 300, fifth played 300); a 0, no score and a banned account are not on it
        Eq($$"""{"page": 1, "pages": 1, "rows": [{"rank": 1, "handle": "third", "value": 500, "avatar": "{{DefaultSite}}"}, {"rank": 2, "handle": "fourth", "value": 300, "avatar": "{{DefaultSite}}"}, {"rank": 3, "handle": "fifth", "value": 300, "avatar": "{{DefaultSite}}"}], "around": []}""",
            JsonNode.Parse((await Get("web.test", "/leaderboards/lanebandit", Ck("hr_session", state.Store.CreateWebSession(9, TimeSpan.FromHours(1))))).Body));
        Eq($$"""{"page": 1, "pages": 1, "rows": [{"rank": 1, "handle": "nogame", "value": 70, "avatar": "{{DefaultSite}}"}, {"rank": 2, "handle": "fourth", "value": 40, "avatar": "{{DefaultSite}}"}], "around": []}""",
            JsonNode.Parse((await Get("web.test", "/leaderboards/bustthrough?page=5", Ck("hr_session", state.Store.CreateWebSession(9, TimeSpan.FromHours(1))))).Body));
        Assert.Equal(404, (await Get("web.test", "/leaderboards/antlers", Ck("hr_session", state.Store.CreateWebSession(9, TimeSpan.FromHours(1))))).Status);
    }

    [Fact]
    public async Task TestEveryNewAccountGetsTheNextIdOfTheServersRange()
    {
        await SignIn("99999999999999991", "one");
        await SignIn("99999999999999992", "two");
        Assert.Equal(Store.FirstServerId + 1, state.Store.AccountBySteam("99999999999999992"));
        Assert.Equal(Store.FirstServerId + 2, state.Store.NextServerId());  // handing a number out uses it up
        Assert.True(Store.FirstServerId + 1 < int.MaxValue && Fixtures.ME < Store.FirstServerId);  // the local account and a restored id sit below the range
        state.CreateAccount(1234567, "restored");  // an id from a backup does not move the allocator
        Assert.Equal(Store.FirstServerId + 3, state.Store.NextServerId());
    }

    [Fact]
    public async Task TestAHandleIsCheckedAndUniqueWhateverTheCase()
    {
        await SignIn("99999999999999991", "Hunter_One");
        var begun = await Begin("web.test");
        await Return("web.test", begun, "99999999999999992");
        foreach (var (handle, error) in new[] { ("hunter_one", "taken"), ("HUNTER_ONE", "taken"), ("x", "invalid"), ("two words", "invalid") })
        {
            var again = await PostForm("web.test", "/auth/handle", $"csrf={begun.Login}&handle={HttpUtility.UrlEncode(handle)}", Ck("hr_login", begun.Login));
            Assert.Equal("/signin/handle", Location(again));  // the website's page shows the form again, with the reason
            var shown = JsonNode.Parse((await Pending("web.test", begun.Login)).Body)!;
            Assert.Equal((error, handle), ((string)shown["error"]!, (string)shown["handle"]!));
        }
        Assert.Null(state.Store.AccountBySteam("99999999999999992"));
        var ok = await PostForm("web.test", "/auth/handle", $"csrf={begun.Login}&handle=Second", Ck("hr_login", begun.Login));
        Assert.Equal(302, ok.Status);
        Assert.NotNull(state.Store.AccountBySteam("99999999999999992"));
    }

    // #1268: the handle a player left is his for the cooldown, so a new account cannot take it
    [Fact]
    public async Task TestAHandleAPlayerLeftByARenameIsReservedAtSignUpForTheCooldown()
    {
        await SignIn("99999999999999991", "Hunter_One");
        Assert.Equal("ok", Handles.Own(state, state.Store.AccountBySteam("99999999999999991")!.Value, "Renamed", apply: true).Status);
        var begun = await Begin("web.test");
        await Return("web.test", begun, "99999999999999992");
        var refused = await PostForm("web.test", "/auth/handle", $"csrf={begun.Login}&handle=hunter_one", Ck("hr_login", begun.Login));
        Assert.Equal("/signin/handle", Location(refused));
        Assert.Equal("taken", (string)JsonNode.Parse((await Pending("web.test", begun.Login)).Body)!["error"]!);
        Assert.Null(state.Store.AccountBySteam("99999999999999992"));
        state.Clock = () => Py.Now() + 31 * 86400.0;  // the period is over
        var ok = await PostForm("web.test", "/auth/handle", $"csrf={begun.Login}&handle=hunter_one", Ck("hr_login", begun.Login));
        Assert.Equal(302, ok.Status);
        Assert.Equal("hunter_one", state.Store.HandleOf(state.Store.AccountBySteam("99999999999999992")!.Value));
    }

    [Fact]
    public async Task TestTheReturnIsBoundToTheBrowserThatStartedIt()
    {
        var begun = await Begin("web.test");
        var url = begun.ReturnPath + "&" + FakeSteam.Assertion("https://web.test" + begun.ReturnPath);
        Problem(await Get("web.test", url), "expired");                                  // no cookie: another browser
        Problem(await Get("web.test", url, Ck("hr_login", "0000")), "expired");          // not its login
        Assert.Empty(fake.Asked);
        Assert.Equal(302, (await Get("web.test", url, Ck("hr_login", begun.Login))).Status);
        Problem(await Get("web.test", url, Ck("hr_login", begun.Login)), "expired");     // the same URL again
        // an assertion for the other host's return URL is not this one's
        var other = await Begin("web.test");
        var wrong = await Get("web.test", other.ReturnPath + "&" + FakeSteam.Assertion("https://signup.test" + other.ReturnPath), Ck("hr_login", other.Login));
        Problem(wrong, "steam");
    }

    [Fact]
    public async Task TestSteamNotConfirmingMeansNoAccountAndNoCookie()
    {
        fake.Answer = "is_valid:false\n";
        var back = await Return("web.test", await Begin("web.test"));
        Problem(back, "steam");
        Assert.Null(Cookie(back, "hr_session"));
        Assert.Null(state.Store.AccountBySteam("99999999999999991"));
    }

    [Fact]
    public async Task TestTheStartPageAndTheStateCarryTheirSecurityHeaders()
    {
        var begun = await Begin("web.test");
        await Return("web.test", begun);
        var start = await Get("signup.test", "/");
        Assert.Equal(200, start.Status);
        foreach (var header in new[] { ("Referrer-Policy", "same-origin"), ("X-Frame-Options", "DENY"), ("Cache-Control", "no-store"),
                                       ("X-Content-Type-Options", "nosniff"), ("Content-Type", "text/html; charset=utf-8") })
            Assert.Contains(header, start.Headers);
        var pending = await Pending("web.test", begun.Login);  // the csrf token is in it: never cached, never sniffed into a script
        Assert.Equal(200, pending.Status);
        foreach (var header in new[] { ("Cache-Control", "no-store"), ("X-Content-Type-Options", "nosniff"), ("Content-Type", "application/json") })
            Assert.Contains(header, pending.Headers);
        Assert.Contains(("Cache-Control", "no-store"), (await Get("web.test", "/auth/confirm", Ck("hr_login", begun.Login))).Headers);
    }

    [Fact]
    public async Task TestATypedHandleComesBackAsDataNotMarkup()
    {
        var begun = await Begin("web.test");
        await Return("web.test", begun);
        const string Hostile = "\"><script>alert(1)</script>0123456789";
        var again = await PostForm("web.test", "/auth/handle", $"csrf={begun.Login}&handle={HttpUtility.UrlEncode(Hostile)}", Ck("hr_login", begun.Login));
        Assert.Equal("/signin/handle", Location(again));
        var shown = await Pending("web.test", begun.Login);
        Assert.Equal(Hostile[..30], (string)JsonNode.Parse(shown.Body)!["handle"]!);  // data for the website's page, which encodes it; cut to the 30 characters a name has
        Assert.Contains(("Content-Type", "application/json"), shown.Headers);
    }

    [Fact]
    public async Task TestTheStepsStateNeedsTheBrowsersOwnLoginAndAPageOfThisSite()
    {
        var begun = await Begin("web.test");
        Assert.Equal(404, (await Pending("web.test", begun.Login)).Status);   // Steam has not confirmed yet
        await Return("web.test", begun);
        Assert.Equal(404, (await Xhr("GET", "web.test", "/auth/pending")).Status);                       // another browser: no cookie
        Assert.Equal(404, (await Pending("web.test", "0000")).Status);
        Assert.Equal(400, (await server.SendAsync("GET", "web.test", "/auth/pending", [Ck("hr_login", begun.Login)])).Status);  // not a page of ours: no X-Requested-With
        var step = JsonNode.Parse((await Pending("web.test", begun.Login)).Body)!;
        Assert.Equal(("handle", begun.Login), ((string)step["step"]!, (string)step["csrf"]!));
    }

    [Fact]
    public async Task TestOnePlayersJourneyFromSignInToTheBoard()
    {
        var cookie = await SignIn();
        var launch = await Xhr("POST", "signup.test", "/auth/launch", Ck("hr_session", cookie));
        var session = System.Text.RegularExpressions.Regex.Match((string)JsonNode.Parse(launch.Body)!["url"]!, @"game_web\.test/([0-9a-f]{40})/").Groups[1].Value;
        Assert.NotEmpty(session);
        Func<string, byte[], Task<Reply>> game = (path, body) => server.SendAsync("POST", "gameserver.test", path, [("X-Hun-Session", session)], body);

        var connect = await game(Replay.CONNECT, "{}"u8.ToArray());
        Assert.Equal((200, "state"), (connect.Status, connect.Source));
        Assert.Equal("Hunter_One", (string)JsonNode.Parse(connect.Body)!["account"]!["handle"]!);
        var start = await server.SendAsync("POST", "api.test", LAUNCH_START, Form, Encoding.ASCII.GetBytes($"start=100&reserve=2&oauth_access_token={session}"));
        Assert.Equal("state", start.Source);
        var beat = await game(HEARTBEAT, Events([.. AccountIsolationTests.Harvest(81, 72270), O("""{"event": 36, "collectable_id": 78, "species_id": 1, "double_antler": 1, "x": 1, "y": 2, "z": 3}""")]));
        Assert.Equal("state", beat.Source);
        Eq("""{"err": 0}""", JsonNode.Parse((await game(DISCONNECT, "{}"u8.ToArray())).Body));

        var page = await Get("web.test", "/user/Hunter_One/score/?id=1");
        Assert.Equal(200, page.Status);
        Assert.Contains("text/html", page.Headers.Single(h => h.Name == "Content-Type").Value);
        // signed out the score sheet is refused; the game's token and the player's cookie read it (docs/server.md#public-reads)
        SignedOut(await server.SendAsync("GET", "web.test", "/user/Hunter_One/score/?id=1", []));
        Assert.Equal(200, (await server.SendAsync("GET", "web.test", "/user/Hunter_One/score/?id=1", [("X-Hun-Session", session)])).Status);
        Assert.Equal(200, (await server.SendAsync("GET", "web.test", "/user/Hunter_One/score/?id=1&oauth_access_token=" + session, [])).Status);
        Assert.Equal(200, (await server.SendAsync("GET", "web.test", "/user/Hunter_One/score/?id=1", [Ck("hr_session", cookie)])).Status);
        var latest = await server.SendAsync("GET", "web.test", "/hunters/Hunter_One/hunts/latest", [Ck("hr_session", cookie)]);
        var antlerId = (long)JsonNode.Parse(latest.Body)!["antlers"]!.AsArray().Single()!["id"]!;
        foreach (var path in new[] { "/hunters/Hunter_One", "/hunters/Hunter_One/statistics", "/hunters/Hunter_One/skills", "/hunters/Hunter_One/trophies", "/hunters/Hunter_One/dogs",
                                     "/hunters/Hunter_One/ranks", "/hunters/Hunter_One/achievements", "/hunters/Hunter_One/challenges", "/hunters/Hunter_One/best", "/hunters/Hunter_One/hunts", "/hunters/Hunter_One/hunts/latest",
                                     "/hunters/Hunter_One/score/1", $"/hunters/Hunter_One/antler/{antlerId}", "/hunters/nobody" })
        {
            SignedOut(await server.SendAsync("GET", "web.test", path, []));
            SignedOut(await server.SendAsync("GET", "web.test", path, [Ck("hr_session", "0000")]));  // a cookie the server does not know
            Assert.Equal((path.EndsWith("nobody") ? 404 : 200, path), ((await server.SendAsync("GET", "web.test", path, [Ck("hr_session", cookie)])).Status, path));
        }
        var hunter = JsonNode.Parse((await Get("web.test", "/hunters/Hunter_One")).Body)!;
        var me = (await Me(cookie, "signup.test"))!;
        var earned = (long)hunter["hunterscore"]!;
        Assert.True(earned > 0);
        Assert.Equal(earned, (long)me["hunterscore"]!);
        Assert.Equal(earned, Py.L(state.Store.AccountJson(Store.FirstServerId)["hunterscore"]));
    }

    /// <summary>Sends a service's requests through the loopback server, whatever host they name.</summary>
    sealed class Via(HttpClient server) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var copy = new HttpRequestMessage(request.Method, request.RequestUri);
            foreach (var h in request.Headers) copy.Headers.TryAddWithoutValidation(h.Key, h.Value);
            return server.SendAsync(copy, ct);
        }
    }

    [Fact]
    public async Task TestTheWebsitesServicesReadTheServersOwnReplies()
    {
        var cookie = await SignIn("99999999999999991", "Hunter_One", "web.test");
        state.NoteLaunch(Store.FirstServerId, "start=100&reserve=2"u8.ToArray());
        state.HeartbeatReply(Store.FirstServerId, Events(AccountIsolationTests.Harvest(81, 72270)));
        state.Disconnect(Store.FirstServerId, "{}"u8.ToArray());
        var served = (long)JsonNode.Parse((await Get("web.test", "/hunters/Hunter_One")).Body)!["hunterscore"]!;
        Assert.True(served > 0);

        var http = new HttpClient(new Via(server.Http)) { BaseAddress = new Uri("http://web.test/") };
        var browser = new Resurgence.Services.ServerCookie { Value = cookie, Host = "web.test" };
        var sessions = new Resurgence.Services.ServerSessionService(http, browser, Microsoft.Extensions.Logging.Abstractions.NullLogger<Resurgence.Services.ServerSessionService>.Instance);
        var session = await sessions.CurrentAsync();
        Assert.True(session!.UserId > 0);
        Assert.Equal(new Resurgence.Services.Session("Hunter_One", (int)served, Avatar: "avatar-1000000", SteamLicence: "unknown", DateFormat: "yyyy-MM-dd", TimeFormat: "HH:mm", UserId: session.UserId), session);

        var boards = new Resurgence.Services.ServerLeaderboardsService(http, browser, Microsoft.Extensions.Logging.Abstractions.NullLogger<Resurgence.Services.ServerLeaderboardsService>.Instance);
        var row = Assert.Single((await boards.RowsAsync("hunterscore", 0, 1, 0)).Rows);
        Assert.Equal(new Resurgence.Services.Ranked(1, "Hunter_One", served, Avatar: "avatar-1000000"), row);

        var profiles = new Resurgence.Services.ServerProfileService(http, http, browser, sessions, new Resurgence.Services.Mocks.MockProfileService(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Resurgence.Services.ServerProfileService>.Instance);
        var profile = await profiles.ProfileAsync("Hunter_One");
        Assert.True(profile!.Own);
        Assert.Equal((int)served, profile.HunterScore);
    }

    [Fact]
    public async Task TestTheNextAddressStaysOnThisSite()
    {
        await SignIn("99999999999999999", "nine");
        foreach (var next in new[] { "https://evil.test/", "//evil.test/x", "/\\evil.test", "feed", "/a\nb" })
            Assert.Equal("/", Location(await Return("web.test", await Begin("web.test", "?next=" + HttpUtility.UrlEncode(next)), "99999999999999999")));
        Assert.Equal("/store", Location(await Return("web.test", await Begin("web.test", "?next=%2Fstore"), "99999999999999999")));
    }

    [Fact]
    public async Task TestMeOfASessionWithoutItsAccountIsSignedOutAndTheSessionGoes()
    {
        var cookie = await SignIn();
        var account = (long)(await Me(cookie))!["userId"]!;
        using (var con = state.Store.Open())
        {
            con.Script("PRAGMA foreign_keys = OFF");  // the state the cascade normally prevents: the session row stays, its account is gone
            con.Exec("DELETE FROM accounts WHERE id = ?", account);
        }
        Assert.Equal(401, (await Get("web.test", "/auth/me", Ck("hr_session", cookie))).Status);  // not signed in, no exception
        using var check = state.Store.Open();
        Assert.Equal(0L, check.Scalar("SELECT COUNT(*) FROM web_sessions WHERE account_id = ?", account));
    }

    [Fact]
    public async Task TestMeOfABannedAccountKeepsItsSessionForTheUnban()
    {
        var cookie = await SignIn("99999999999999991");
        state.Store.Ban("99999999999999991", "test", 1);
        Assert.Null(await Me(cookie));
        state.Store.Unban("99999999999999991", 2);
        Assert.NotNull(await Me(cookie));
    }

    [Fact]
    public async Task TestACookieIsTheSessionUntilSignOut()
    {
        var cookie = await SignIn();
        Assert.Equal(401, (await Get("web.test", "/auth/me")).Status);
        Assert.Equal(401, (await Get("web.test", "/auth/me", Ck("hr_session", "0000"))).Status);
        // sign-out is for pages of this site: no Origin and no XHR header, or another origin, is refused
        Assert.Equal(400, (await server.SendAsync("POST", "web.test", "/auth/signout", [Ck("hr_session", cookie)], [])).Status);
        Assert.Equal(400, (await server.SendAsync("POST", "web.test", "/auth/signout", [Ck("hr_session", cookie), ("Origin", "https://evil.test")], [])).Status);
        Assert.NotNull(await Me(cookie));
        var out_ = await Xhr("POST", "web.test", "/auth/signout", Ck("hr_session", cookie));
        Assert.Equal(204, out_.Status);
        Assert.Contains(out_.Headers, h => h.Name == "Set-Cookie" && h.Value.StartsWith("hr_session=; ") && h.Value.Contains("Max-Age=0"));
        Assert.Null(await Me(cookie));
    }

    [Fact]
    public async Task TestTheSessionCookieIsHttpOnlySecureAndAGameTokenIsNotACookie()
    {
        var begun = await Begin("web.test");
        var back = await Return("web.test", begun);
        var named = await PostForm("web.test", "/auth/handle", $"csrf={begun.Login}&handle=four", Ck("hr_login", begun.Login));
        var set = named.Headers.Single(h => h.Name == "Set-Cookie" && h.Value.StartsWith("hr_session=")).Value;
        Assert.Contains("HttpOnly", set);
        Assert.Contains("Secure", set);
        Assert.Contains("SameSite=Lax", set);
        Assert.Contains("Path=/;", set);
        var cookie = Cookie(named, "hr_session")!;
        // a game token is no session, and a session no game token
        Assert.Null(await Me(state.Store.CreateToken(state.Store.AccountBySteam("99999999999999991")!.Value)));
        Assert.Null(state.Store.ResolveToken(cookie));
        Assert.Equal("/signin/handle", Location(back));
    }

    [Fact]
    public async Task TestABannedAccountGetsNoSession()
    {
        await SignIn();
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET banned = 1 WHERE steam_id64 = ?", "99999999999999991");
        var begun = await Begin("web.test");
        var back = await Return("web.test", begun);
        Problem(back, "banned");
        Assert.Null(Cookie(back, "hr_session"));
        var shown = JsonNode.Parse((await Pending("web.test", begun.Login)).Body)!;  // the account's flag without a ban row: the page shows no reason
        Assert.Equal(("banned", ""), ((string)shown["step"]!, (string)shown["reason"]!));
    }

    [Fact]
    public async Task TestABannedSteamIdSignsInNoMoreAfterItsAccountIsDeletedAndMakesNoAccount()
    {
        await SignIn();
        var account = state.Store.AccountBySteam("99999999999999991")!.Value;
        var banned = AdminApi.Ban(state, "Hunter_One", "test reason");  // by handle: the Steam id is banned and the account carries the flag
        Assert.Equal((200, "99999999999999991", (long?)account), (banned.Status, banned.Done!.Steam, banned.Done.Account));
        Assert.True(state.Store.IsBanned("99999999999999991"));
        new Uploads(state, tmp).Delete(account);  // POST /account/delete: the account and its flag go, the ban does not
        Assert.Null(state.Store.AccountBySteam("99999999999999991"));

        var begun = await Begin("web.test");
        var back = await Return("web.test", begun);
        Problem(back, "banned");
        var shown = JsonNode.Parse((await Pending("web.test", begun.Login)).Body)!;  // this browser's sign-in knows it is banned, never why
        Assert.Equal(("banned", ""), ((string)shown["step"]!, (string)shown["reason"]!));
        Assert.Equal(404, (await Pending("web.test", "0000")).Status);  // another browser gets none
        Assert.Null(Cookie(back, "hr_session"));
        Assert.Null(state.Store.AccountBySteam("99999999999999991"));  // no account was made

        Assert.Equal(200, AdminApi.Unban(state, "99999999999999991").Status);
        Assert.Equal(404, AdminApi.Unban(state, "99999999999999991").Status);
        Assert.Equal("/signin/handle", Location(await Return("web.test", await Begin("web.test"))));  // allowed again: a new account, as for any new Steam id
    }

    [Fact]
    public async Task TestABanByAnAccountIdOrByASteamIdNamesTheSameSteamIdAndBansItsAccountAndUnbanLiftsBoth()
    {
        await SignIn();
        var account = state.Store.AccountBySteam("99999999999999991")!.Value;
        Assert.Equal(404, AdminApi.Ban(state, "nobody", null).Status);
        Assert.Equal(account, AdminApi.Ban(state, account.ToString(), null).Done!.Account);
        using (var con = state.Store.Open())
            Assert.Equal(1L, con.Scalar("SELECT banned FROM accounts WHERE id = ?", account));
        Assert.Null(state.Store.ResolveToken(state.Store.CreateToken(account)));  // a banned account's tokens do not resolve
        Assert.Null(AdminApi.Ban(state, "88888888888888889", "no account yet").Done!.Account);  // a Steam id nobody has signed in with yet
        Assert.Equal(account, AdminApi.Unban(state, "99999999999999991").Done!.Account);
        using (var con = state.Store.Open())
            Assert.Equal(0L, con.Scalar("SELECT banned FROM accounts WHERE id = ?", account));
        Problem(await Return("web.test", await Begin("web.test"), "88888888888888889"), "banned");
        Assert.Equal(302, (await Return("web.test", await Begin("web.test"))).Status);  // the first one signs in again
    }

    // ---- the launcher's start page

    [Fact]
    public async Task TestTheStartPageOffersSteamSignedOutAndPlaySignedIn()
    {
        var page = await Get("signup.test", "/");
        Assert.Equal(200, page.Status);
        Assert.Contains("Sign in with Steam", Body(page));
        Assert.DoesNotContain("id=\"play\"", Body(page));
        AssertNewLauncherLinks(Body(page));
        var cookie = await SignIn();
        page = await Get("signup.test", "/", Ck("hr_session", cookie));
        Assert.Contains("Hello, Hunter_One", Body(page));
        Assert.Contains("id=\"play\"", Body(page));
        AssertNewLauncherLinks(Body(page));
        Assert.DoesNotContain("=>", Body(page));   // ES5 only: the launcher's browser is Chromium 25
        Assert.DoesNotContain("let ", Body(page));
        Assert.DoesNotContain("const ", Body(page));
        foreach (var modern in new[] { "grid", "var(", "--", "gap" })  // no grid, no CSS variables, no flex gap: the launcher's browser is Chromium 25
            Assert.DoesNotContain(modern, Body(page));
    }

    [Fact]
    public void TestTheStartPageLinksTheDiscordOnlyWhenSet()
    {
        const string Url = "https://discord.test/invite";
        Assert.Contains($"href=\"{Url}\" target=\"_blank\" rel=\"noopener\"", AuthPages.Start("Hunter_One", Url));
        Assert.DoesNotContain("discord", AuthPages.Start("Hunter_One"), StringComparison.OrdinalIgnoreCase);
    }

    // #1320: the start page's Play sends the browser's language as `lang`, so the old launcher's players get a game in their language too
    [Theory]
    [InlineData("fr-FR,fr;q=0.9,en;q=0.8", "fr_FR")]
    [InlineData("pt-PT", "pt_PT")]
    [InlineData("pt", "pt_BR")]
    [InlineData("nn,en", "nb_NO")]
    [InlineData("se_SV", "sv_SE")]                // the game's own spellings
    [InlineData("si-si", "sl_SI")]
    [InlineData("et-EE", "et_EE")]                // the game has Estonian, the launcher does not
    [InlineData("ja,de-AT;q=0.8", "de_DE")]       // the first language the game has
    [InlineData("ja,zh", "en_US")]
    [InlineData("*", "en_US")]
    [InlineData("", "en_US")]
    [InlineData(null, "en_US")]
    public void TestTheStartPagePlaySendsTheBrowsersLanguage(string? acceptLanguage, string code)
    {
        Assert.Equal(code, GameTokens.FromAcceptLanguage(acceptLanguage));
        var page = AuthPages.Start("Hunter_One", null, code);
        Assert.Contains($"var LANG='{code}';", page);
        Assert.Contains("'lang='+LANG", page);
    }

    static void AssertNewLauncherLinks(string html)
    {
        Assert.Contains("Open the new launcher", html);
        Assert.Contains("Open this page in the original launcher to open the new one.", html);
        Assert.Contains("ewlauncher.openURL('hunter-resurgence://open');ewlauncher.exitLauncher()", html);
        Assert.Contains("href=\"https://hunter-resurgence.com/download\">Download it", html);
    }

    [Fact]
    public async Task TestTheStartPageGivesALaunchUrlWhoseTokensAreThePlayers()
    {
        var cookie = await SignIn();
        Assert.Equal(401, (await Xhr("POST", "signup.test", "/auth/launch")).Status);
        Assert.Equal(400, (await server.SendAsync("POST", "signup.test", "/auth/launch", [Ck("hr_session", cookie)], [])).Status);
        var reply = await Xhr("POST", "signup.test", "/auth/launch", Ck("hr_session", cookie));
        Assert.Equal(200, reply.Status);
        var url = (string)JsonNode.Parse(reply.Body)!["url"]!;
        var m = System.Text.RegularExpressions.Regex.Match(url,
            $@"\A{ProtocolLiterals.LaunchScheme}://game_web\.test/([0-9a-f]{{40}})/lang/en_US/access_token/([\w-]+\.[\w-]+\.[\w-]+)/refresh_token/([\w-]+\.[\w-]+\.[\w-]+)\z");
        Assert.True(m.Success, url);
        foreach (var token in new[] { m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value })
            Assert.Equal(Store.FirstServerId, state.Store.ResolveToken(token));
        // the session is what the game server reads
        var hb = await server.SendAsync("POST", "gameserver.test", HEARTBEAT, [("X-Hun-Session", m.Groups[1].Value)], "{}"u8.ToArray());
        Assert.Equal("state", hb.Source);
        Assert.NotEqual(m.Groups[1].Value, JsonNode.Parse((await Xhr("POST", "signup.test", "/auth/launch", Ck("hr_session", cookie))).Body)!["url"]!.ToString());
    }

    [Fact]
    public async Task TestTheLauncherSignsInThroughThePlayersBrowser()
    {
        var link = await Xhr("POST", "signup.test", "/auth/link");
        var j = JsonNode.Parse(link.Body)!;
        var (code, userCode) = ((string)j["code"]!, (string)j["userCode"]!);
        Assert.Matches("^[0-9A-F]{4}-[0-9A-F]{4}$", userCode);
        Assert.Equal($"https://web.test/auth/steam/login?link={code}", (string)j["url"]!);  // the player's browser signs in on our site, whose pages it sees
        Assert.Equal("pending", (string)JsonNode.Parse((await Get("signup.test", "/auth/link/" + code)).Body)!["status"]!);
        // another host does not start a sign-in: it sends the browser to our site, with the same fixed path and query
        var moved = await Get("signup.test", "/auth/steam/login?link=" + code);
        Assert.Equal($"https://web.test/auth/steam/login?link={code}", Location(moved));
        Assert.Null(Cookie(moved, "hr_login"));

        // in the player's browser, on our site: Steam, the first sign-in's name, then the confirmation of the code
        var begun = await Begin("web.test", "?link=" + code);
        var back = await Return("web.test", begun);
        Assert.Equal("/signin/handle", Location(back));
        var named = await PostForm("web.test", "/auth/handle", $"csrf={begun.Login}&handle=Launched", Ck("hr_login", begun.Login));
        Assert.Equal("/signin/confirm", Location(named));
        Assert.Null(Cookie(named, "hr_session"));  // this browser is not signed in on the start page: the launcher is
        Assert.Equal("/signin/confirm", Location(await Get("web.test", "/auth/confirm", Ck("hr_login", begun.Login))));
        var ask = JsonNode.Parse((await Pending("web.test", begun.Login)).Body)!;
        Assert.Equal(("confirm", userCode, "Launched", begun.Login), ((string)ask["step"]!, (string)ask["code"]!, (string)ask["handle"]!, (string)ask["csrf"]!));
        Assert.Equal("pending", (string)JsonNode.Parse((await Get("signup.test", "/auth/link/" + code)).Body)!["status"]!);  // not before the player says yes
        Problem(await PostForm("web.test", "/auth/confirm", "csrf=0", Ck("hr_login", begun.Login)), "form");
        var done = await PostForm("web.test", "/auth/confirm", "csrf=" + begun.Login, Ck("hr_login", begun.Login));
        Assert.Equal("/signin/done", Location(done));
        Assert.Equal(404, (await Pending("web.test", begun.Login)).Status);  // the sign-in is over: nothing to confirm again

        var poll = await Get("signup.test", "/auth/link/" + code);
        Assert.Equal("ok", (string)JsonNode.Parse(poll.Body)!["status"]!);
        var cookie = Cookie(poll, "hr_session");
        Assert.Equal("Launched", (string?)(await Me(cookie!, "signup.test"))!["handle"]);
        Assert.Equal(404, (await Get("signup.test", "/auth/link/" + code)).Status);  // the code works once
        Assert.Equal(404, (await Get("signup.test", "/auth/link/" + new string('0', 32))).Status);
    }

    [Fact]
    public async Task TestALinkNeedsALiveCode()
    {
        Problem(await Get("web.test", "/auth/steam/login?link=" + new string('a', 32)), "link");
        Assert.Equal(400, (await server.SendAsync("POST", "signup.test", "/auth/link", [], [])).Status);
    }

    // ---- an app on the player's PC (loopback redirect and PKCE)

    const string AppState = "abcdefghijklmnop0123456789";

    static (string Verifier, string Challenge) Pkce()
    {
        var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        return (verifier, Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }

    Task<Reply> Exchange(string code, string verifier, params (string, string)[] headers) =>
        server.SendAsync("POST", "web.test", "/auth/app/exchange", [.. Form, .. headers], Encoding.UTF8.GetBytes($"code={code}&verifier={verifier}"));

    /// <summary>The browser's half of an app's sign-in up to the confirmation: the reply to the confirming POST (the redirect to the app).</summary>
    async Task<Reply> AppConfirm(string challenge, string handle = "Looper", string host = "web.test")
    {
        var begun = await Begin(host, $"?challenge={challenge}&port=51234&state={AppState}", "/auth/app/start");
        var back = await Return(host, begun);
        if (Location(back) == "/signin/handle") back = await PostForm(host, "/auth/handle", $"csrf={begun.Login}&handle={handle}", Ck("hr_login", begun.Login));
        Assert.Equal("/signin/confirm", Location(back));
        return await PostForm(host, "/auth/confirm", "csrf=" + begun.Login, Ck("hr_login", begun.Login));
    }

    static string CodeOf(Reply redirect) => HttpUtility.ParseQueryString(new Uri(Location(redirect)).Query)["code"]!;

    [Fact]
    public async Task TestAnAppSignsInThroughTheLoopbackRedirectAndPkce()
    {
        var (verifier, challenge) = Pkce();
        var begun = await Begin("web.test", $"?challenge={challenge}&port=51234&state={AppState}", "/auth/app/start");
        Assert.Equal("/signin/handle", Location(await Return("web.test", begun)));
        var named = await PostForm("web.test", "/auth/handle", $"csrf={begun.Login}&handle=Looper", Ck("hr_login", begun.Login));
        Assert.Equal("/signin/confirm", Location(named));
        Assert.Null(Cookie(named, "hr_session"));  // this browser is not signed in: the app is
        var ask = JsonNode.Parse((await Pending("web.test", begun.Login)).Body)!;
        Assert.Equal(("app", "Looper", null), ((string)ask["step"]!, (string)ask["handle"]!, (string?)ask["code"]));
        Problem(await PostForm("web.test", "/auth/confirm", "csrf=0", Ck("hr_login", begun.Login)), "form");
        Problem(await server.SendAsync("POST", "web.test", "/auth/confirm", [.. Form, Ck("hr_login", begun.Login)], Encoding.UTF8.GetBytes("csrf=" + begun.Login)), "form");  // a cross-site form carries no Origin and no header
        Problem(await server.SendAsync("POST", "web.test", "/auth/confirm", [.. Form, ("Origin", "https://evil.test"), Ck("hr_login", begun.Login)], Encoding.UTF8.GetBytes("csrf=" + begun.Login)), "form");
        Problem(await server.SendAsync("POST", "web.test", "/auth/handle", [.. Form, ("Origin", "https://evil.test"), Ck("hr_login", begun.Login)], Encoding.UTF8.GetBytes("csrf=" + begun.Login + "&handle=Another")), "expired");  // the name was chosen: nothing to choose again

        var sent = await PostForm("web.test", "/auth/confirm", "csrf=" + begun.Login, Ck("hr_login", begun.Login));
        Assert.Equal(302, sent.Status);
        var redirect = System.Text.RegularExpressions.Regex.Match(Location(sent), $@"\Ahttp://127\.0\.0\.1:51234/\?code=([0-9a-f]{{64}})&state={AppState}\z");
        Assert.True(redirect.Success, Location(sent));
        Problem(await PostForm("web.test", "/auth/confirm", "csrf=" + begun.Login, Ck("hr_login", begun.Login)), "expired");  // one confirmation, one code

        var code = redirect.Groups[1].Value;
        Assert.Equal(400, (await Exchange(code, verifier)).Status);  // not from our own page: no X-Requested-With
        var ok = await Exchange(code, verifier, ("X-Requested-With", "launcher"));
        Assert.Equal(200, ok.Status);
        Assert.Equal("Looper", (string?)(await Me(Cookie(ok, "hr_session")!))!["handle"]);
        Assert.Equal(400, (await Exchange(code, verifier, ("X-Requested-With", "launcher"))).Status);  // the code works once
    }

    [Fact]
    public async Task TestNoWaySignsInToAnAccountThatIsBeingDeleted()
    {
        var account = state.Store.ResolveWebSession(await SignIn())!.Value;
        var (verifier, challenge) = Pkce();
        var code = CodeOf(await AppConfirm(challenge));
        var waiting = await Begin("web.test", $"?challenge={challenge}&port=51234&state={AppState}", "/auth/app/start");
        Assert.Equal("/signin/confirm", Location(await Return("web.test", waiting)));
        var link = JsonNode.Parse((await Xhr("POST", "signup.test", "/auth/link")).Body)!["code"]!.ToString();
        var launcher = await Begin("web.test", "?link=" + link);
        Assert.Equal("/signin/confirm", Location(await Return("web.test", launcher)));
        Assert.Equal(302, (await PostForm("web.test", "/auth/confirm", "csrf=" + launcher.Login, Ck("hr_login", launcher.Login))).Status);

        Assert.True(state.Store.OrderDelete(account, 1_800_000_000));

        Assert.Equal(400, (await Exchange(code, verifier, ("X-Requested-With", "launcher"))).Status);
        Problem(await PostForm("web.test", "/auth/confirm", "csrf=" + waiting.Login, Ck("hr_login", waiting.Login)), "deleting");
        var poll = await Get("signup.test", "/auth/link/" + link);
        Assert.Equal(404, poll.Status);
        Assert.Null(Cookie(poll, "hr_session"));
        Problem(await Return("web.test", await Begin("web.test")), "deleting");
    }

    [Fact]
    public async Task TestAWrongVerifierSignsNothingInAndSpendsTheCode()
    {
        var (verifier, challenge) = Pkce();
        var xhr = ("X-Requested-With", "launcher");
        var code = CodeOf(await AppConfirm(challenge));
        var wrong = await Exchange(code, Pkce().Verifier, xhr);
        Assert.Equal(400, wrong.Status);
        Assert.Null(Cookie(wrong, "hr_session"));
        Assert.Equal(400, (await Exchange(code, verifier, xhr)).Status);  // a guess costs the code

        var again = CodeOf(await AppConfirm(challenge));
        Assert.Equal(400, (await Exchange(again, challenge, xhr)).Status);  // the challenge is not the verifier
        Assert.Equal(400, (await Exchange(CodeOf(await AppConfirm(challenge)), "short", xhr)).Status);
        Assert.Equal(400, (await Exchange(new string('0', 64), verifier, xhr)).Status);
        Assert.Equal(400, (await Exchange("", "", xhr)).Status);
    }

    // ---- the launcher's device key (docs/server/sign-in.md#device-key)

    static string Jwk(ECDsa key)
    {
        var p = key.ExportParameters(false);
        return new JsonObject { ["crv"] = "P-256", ["kty"] = "EC", ["x"] = Base64Url.EncodeToString(p.Q.X), ["y"] = Base64Url.EncodeToString(p.Q.Y) }.ToJsonString();
    }

    static string Sig(ECDsa key, string text) => Base64Url.EncodeToString(key.SignData(Encoding.UTF8.GetBytes(text), HashAlgorithmName.SHA256));

    /// <summary>A launcher's sign-in; with <paramref name="key"/>, the exchange carries it (<paramref name="sig"/>: another signature than the key's).</summary>
    async Task<string> SignInWith(ECDsa? key, string? sig = null, string? agent = null)
    {
        var (verifier, challenge) = Pkce();
        var code = CodeOf(await AppConfirm(challenge));
        var form = $"code={code}&verifier={verifier}" + (key is null ? "" : $"&key={Uri.EscapeDataString(Jwk(key))}&kind=tpm&sig={sig ?? Sig(key, "hr-exchange\n" + code)}");
        var ok = await server.SendAsync("POST", "web.test", "/auth/app/exchange", [.. Form, ("X-Requested-With", "launcher"), .. (agent is null ? [] : new[] { ("User-Agent", agent) })], Encoding.UTF8.GetBytes(form));
        Assert.Equal(200, ok.Status);
        return Cookie(ok, "hr_session")!;
    }

    const string Launcher068 = "HunterResurgence-Launcher/0.68.0", Launcher064 = "HunterResurgence-Launcher/0.64.1";

    Task<Reply> DevicePost(string cookie, string path, string form = "", string? agent = null) =>
        server.SendAsync("POST", "web.test", path, [.. Form, ("X-Requested-With", "launcher"), Ck("hr_session", cookie), .. (agent is null ? [] : new[] { ("User-Agent", agent) })], Encoding.UTF8.GetBytes(form));

    /// <summary>What the launcher does for its proof: a nonce, signed with <paramref name="key"/>, posted to <paramref name="path"/>; the form, to post it again.</summary>
    async Task<(Reply Reply, string Form)> Prove(string cookie, ECDsa key, string path = "/auth/device/refresh", string? agent = null)
    {
        var nonce = (string)JsonNode.Parse(Body(await DevicePost(cookie, "/auth/device/refresh", agent: agent)))!["nonce"]!;
        var form = $"key={Uri.EscapeDataString(Jwk(key))}&kind=soft&nonce={Uri.EscapeDataString(nonce)}&sig={Sig(key, "hr-device\n" + nonce)}";
        return (await DevicePost(cookie, path, form, agent), form);
    }

    /// <summary>A request of the launcher with its session (`GET /auth/me`): the cookie <c>hr_bound</c> it carries on every request, the User-Agent it names.</summary>
    Task<Reply> Use(string cookie, string? bound, string agent = Launcher068) =>
        server.SendAsync("GET", "web.test", "/auth/me", [("Cookie", bound is null ? $"hr_session={cookie}" : $"hr_session={cookie}; hr_bound={bound}"), ("User-Agent", agent)]);

    static string ProofOf(Reply r) => (string)JsonNode.Parse(r.Body)!["bound"]!;

    static string Status(Reply r) => (string)JsonNode.Parse(r.Body)!["status"]!;

    [Fact]
    public async Task TestALaunchersSignInWithItsKeyBindsTheSessionAndEachSignedNonceGivesAProofOnce()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var cookie = await SignInWith(key);
        var session = state.Store.FindWebSession(cookie)!;
        Assert.Equal("tpm", session.KeyKind);
        Assert.NotNull(session.KeyJkt);
        Assert.Equal([(session.KeyJkt!, "tpm")], state.Store.DeviceKeysOf(session.Account).Select(d => (d.Jkt, d.Kind)));

        var (ok, form) = await Prove(cookie, key);
        Assert.Equal(200, ok.Status);
        var answer = JsonNode.Parse(ok.Body)!;
        Assert.Equal(("ok", 900), ((string)answer["status"]!, (int)answer["expires"]!));
        Assert.Equal(DeviceKeys.Proof.Valid, DeviceKeys.Check(state.Store, (string)answer["bound"]!, session.Hash, session.KeyJkt!, (long)state.Clock()));
        Assert.Equal(400, (await DevicePost(cookie, "/auth/device/refresh", form)).Status);  // a nonce signs once
        Assert.Equal(400, (await DevicePost(cookie, "/auth/device/refresh", form.Replace("&sig=", "&sig=A"))).Status);
        Assert.Equal(401, (await DevicePost("not-a-session", "/auth/device/refresh")).Status);
        Assert.Equal(400, (await server.SendAsync("POST", "web.test", "/auth/device/refresh", [.. Form, Ck("hr_session", cookie)], [])).Status);  // not the launcher's own request
    }

    [Fact]
    public async Task TestAKeyThatDoesNotSignTheCodeAndAnOlderLaunchersSignInLeaveTheSessionUnboundUntilItBinds()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var forged = await SignInWith(key, sig: Sig(key, "hr-exchange\nanother code"));
        Assert.Null(state.Store.FindWebSession(forged)!.KeyJkt);
        var old = await SignInWith(null);
        Assert.Null(state.Store.FindWebSession(old)!.KeyJkt);

        var (taken, _) = await Prove(old, key);
        Assert.Equal((200, "ok"), (taken.Status, Status(taken)));  // an unbound session binds with its first signed fetch: no 409 first
        Assert.NotNull(state.Store.FindWebSession(old)!.KeyJkt);
        Assert.Equal(200, (await Prove(old, key)).Reply.Status);

        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (elsewhere, form) = await Prove(old, other);  // another key than the bound one is the bind route's
        Assert.Equal((409, "bind"), (elsewhere.Status, Status(elsewhere)));  // the nonce stays good for the bind
        var rebound = await DevicePost(old, "/auth/device/bind", form);
        Assert.Equal((200, "ok"), (rebound.Status, Status(rebound)));
    }

    [Fact]
    public async Task TestALauncherSessionMadeByAnOlderLauncherThatUpdatesBindsWithoutA409AndItsRestartsRaiseNoAlert()
    {
        var now = state.Clock();
        state.Clock = () => now;
        var alerts = new List<string>();
        state.Guard.Post = alerts.Add;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var cookie = await SignInWith(null, agent: Launcher064);  // signed in by 0.64.1, which has no key: the launcher's own session (rule D holds it to the launcher User-Agent)
        Assert.True(state.Store.FindWebSession(cookie)!.Launcher);
        for (var i = 0; i < 4; i++, now += 30) Assert.Equal(200, (await Use(cookie, null, Launcher064)).Status);  // it sends no `hr_bound`, and the session is unbound

        for (var run = 0; run < 3; run++)  // the first start of 0.68.0 after the update, and two restarts within 7 minutes
        {
            Assert.Equal(200, (await Use(cookie, "pending", Launcher068)).Status);
            now += 1;
            var fetched = (await Prove(cookie, key, agent: Launcher068)).Reply;
            Assert.Equal((200, "ok"), (fetched.Status, Status(fetched)));  // never a 409 `bind` first
            var proof = ProofOf(fetched);
            for (var i = 0; i < 12; i++, now += 30) Assert.Equal(200, (await Use(cookie, proof)).Status);
        }
        Assert.NotNull(state.Store.FindWebSession(cookie)!.KeyJkt);  // bound, and still signed in: no 🔑, no E revoke
        Assert.Empty(alerts);
    }

    [Theory]
    [InlineData(true)]   // signed in by 0.64.1, bound 13 s later by the 0.68.0 it updated to
    [InlineData(false)]  // made before the kinds, bound by the launcher's first proof fetch (#1821)
    public async Task TestRestartsOfTheNewLauncherOnASessionItBoundAfterAnOlderOneRaiseNoKeyAlert(bool signedInByTheOldOne)
    {
        var now = state.Clock();
        state.Clock = () => now;
        var alerts = new List<string>();
        state.Guard.Post = alerts.Add;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string cookie;
        if (signedInByTheOldOne) cookie = await SignInWith(null, agent: Launcher064);
        else
        {
            var account = state.Store.NextServerId();
            state.CreateAccount(account, "Old", null);
            cookie = state.Store.CreateWebSession(account, TimeSpan.FromDays(30));
        }
        for (var i = 0; i < 3; i++, now += 30) Assert.Equal(200, (await Use(cookie, null, Launcher064)).Status);
        now += 13;
        foreach (var minutes in new[] { 0, 3, 4 })  // the first start of the new launcher after the update, two restarts a few minutes later
        {
            Assert.Equal(200, (await Use(cookie, "pending", Launcher068)).Status);
            now += 1;
            var proof = ProofOf((await Prove(cookie, key, agent: Launcher068)).Reply);
            Assert.Equal(200, (await Use(cookie, proof)).Status);
            Assert.Equal(200, (await Use(cookie, "pending", Launcher068)).Status);  // sent before the proof, reaches the server after a request that carries it
            for (var i = 0; i < minutes * 2 + 2; i++, now += 30) Assert.Equal(200, (await Use(cookie, proof)).Status);
        }
        Assert.NotNull(state.Store.FindWebSession(cookie)!.KeyJkt);
        Assert.Empty(alerts);
    }

    [Fact]
    public async Task TestAFreshSignInWithItsKeyGetsItsProofInBackgroundWithoutA409OrAnAlert()
    {
        var now = state.Clock();
        state.Clock = () => now;
        var alerts = new List<string>();
        state.Guard.Post = alerts.Add;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var cookie = await SignInWith(key, agent: Launcher068);  // bound at the exchange
        for (var i = 0; i < 3; i++, now += 2) Assert.Equal(200, (await Use(cookie, "pending")).Status);  // the pages load while the proof is fetched
        var fetched = (await Prove(cookie, key, agent: Launcher068)).Reply;
        Assert.Equal((200, "ok"), (fetched.Status, Status(fetched)));
        var proof = ProofOf(fetched);
        for (var i = 0; i < 24; i++, now += 30) Assert.Equal(200, (await Use(cookie, proof)).Status);
        Assert.Equal(200, (await Prove(cookie, key, agent: Launcher068)).Reply.Status);  // the 10 minute fetch
        Assert.Empty(alerts);
        Assert.NotNull(state.Store.FindWebSession(cookie));
    }

    [Fact]
    public async Task TestASessionMadeBeforeTheKindsBindsForTheLauncherOnItsFirstProofFetchAndOnlyWhenNoWebsitePageUsedIt()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var account = state.Store.NextServerId();
        state.CreateAccount(account, "Old", null);
        var old = state.Store.CreateWebSession(account, TimeSpan.FromDays(30));  // before #1772: no kind
        Assert.Null(state.Store.FindWebSession(old)!.Kind);

        var (ok, _) = await Prove(old, key, agent: Launcher068);
        Assert.Equal((200, "ok"), (ok.Status, Status(ok)));
        var bound = state.Store.FindWebSession(old)!;
        Assert.Equal(("app", true, "0.68.0"), (bound.Kind, bound.Launcher, bound.Label));
        Assert.NotNull(bound.KeyJkt);
        var proof = ProofOf((await Prove(old, key, agent: Launcher068)).Reply);  // from then on an `app` session, held to the guard's rules like one
        for (var i = 0; i < 4; i++) Assert.Equal(200, (await Use(old, proof)).Status);
        Assert.Equal(200, (await Use(old, "pending")).Status);
        Assert.Equal(401, (await Use(old, "pending", "curl/8.5.0")).Status);  // rule D now holds it to the launcher User-Agent
        Assert.Null(state.Store.ResolveWebSession(old));

        var site = state.Store.CreateWebSession(account, TimeSpan.FromDays(30));  // before #1772, and the website served it
        state.Store.SetBrowser(Store.Hash(site), "Chrome|Windows|d", "Chrome 144 \u00b7 Windows", "en");
        Assert.Equal(404, (await DevicePost(site, "/auth/device/refresh", agent: Launcher068)).Status);  // the launcher's User-Agent does not bind a session the website served
        Assert.Equal(404, (await DevicePost(site, "/auth/device/refresh", agent: "curl/8.5.0")).Status);
        Assert.Equal(404, (await DevicePost(site, "/auth/device/bind")).Status);
        Assert.Null(state.Store.FindWebSession(site)!.KeyJkt);

        var unseen = state.Store.CreateWebSession(account, TimeSpan.FromDays(30));  // no kind, never served by the website, but not the launcher's own request
        Assert.Equal(404, (await DevicePost(unseen, "/auth/device/refresh")).Status);
        Assert.Equal(404, (await DevicePost(unseen, "/auth/device/refresh", agent: "HunterResurgence-Launcher/0.67.0")).Status);
        Assert.Null(state.Store.FindWebSession(unseen)!.Kind);

        var web = state.Store.CreateWebSession(account, TimeSpan.FromDays(30), "web");
        Assert.Equal(404, (await DevicePost(web, "/auth/device/refresh", agent: Launcher068)).Status);
    }

    [Fact]
    public async Task TestALauncherAskingToBindASessionTheWebsiteServedGetsThe404AndTheSessionRaisesOneAlertADay()
    {
        var now = state.Clock();
        state.Clock = () => now;
        var alerts = new List<string>();
        state.Guard.Post = alerts.Add;
        var account = state.Store.NextServerId();
        state.CreateAccount(account, "Old", null);
        var stolen = state.Store.CreateWebSession(account, TimeSpan.FromDays(30));  // an old launcher session, then a copier loaded one website page with it
        state.Store.SetBrowser(Store.Hash(stolen), "Chrome|Windows|d", "Chrome 144 \u00b7 Windows", "en");

        Assert.Equal(404, (await DevicePost(stolen, "/auth/device/refresh", agent: "curl/8.5.0")).Status);  // not a launcher: nothing to say
        Assert.Empty(alerts);
        for (var i = 0; i < 3; i++, now += 3700) Assert.Equal(404, (await DevicePost(stolen, "/auth/device/refresh", agent: Launcher068)).Status);  // the owner's launcher, every hour
        var alert = Assert.Single(alerts);
        Assert.Contains("Launcher asks to bind a session the website served", alert);
        Assert.Contains("0.68.0", alert);  // every alert that names a route names the launcher version
        now += 86400;
        Assert.Equal(404, (await DevicePost(stolen, "/auth/device/refresh", agent: Launcher068)).Status);
        Assert.Equal(2, alerts.Count);
    }

    [Fact]
    public async Task TestASessionTakesANewKeyOnceIn30DaysWithTheAlertAndRefusesTheNext()
    {
        var now = state.Clock();
        state.Clock = () => now;
        var alerts = new List<string>();
        state.Guard.Post = alerts.Add;
        using var first = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var second = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var third = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var cookie = await SignInWith(first);

        Assert.Equal(200, (await Prove(cookie, second, "/auth/device/bind", Launcher068)).Reply.Status);  // the key was lost (a new PC, a reset TPM): taken once
        Assert.Contains(alerts, a => a.Contains("\U0001F511") && a.Contains("Session bound from two devices \u2014 new key taken (once in 30 days)") && a.Contains("0.68.0"));
        now += 3700;  // the account's alert of the hour is over
        for (var i = 0; i < 3; i++)  // a launcher asking again with its refused key: one alert a day
        {
            var refused = (await Prove(cookie, third, "/auth/device/bind", Launcher068)).Reply;
            Assert.Equal((409, "refused"), (refused.Status, Status(refused)));
            now += 3700;
        }
        Assert.Single(alerts, a => a.Contains("new key refused") && a.Contains("0.68.0"));
        Assert.Equal(200, (await Prove(cookie, second)).Reply.Status);  // the session keeps the key it took
        Assert.Equal(409, (await Prove(cookie, first)).Reply.Status);

        now += 31 * 86400;
        Assert.Equal(200, (await Prove(cookie, third, "/auth/device/bind")).Reply.Status);
    }

    [Fact]
    public async Task TestTwoAccountsBindingOneKeyAlertAndTheKeysGoAfter90DaysOrWithTheAccount()
    {
        var alerts = new List<string>();
        state.Guard.Post = alerts.Add;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var cookie = await SignInWith(key);
        var account = state.Store.FindWebSession(cookie)!.Account;
        var other = state.Store.NextServerId();
        state.CreateAccount(other, "Other", null);
        var second = state.Store.CreateWebSession(other, TimeSpan.FromDays(30), "app", "0.70.0", false);
        Assert.Equal(200, (await Prove(second, key, "/auth/device/bind")).Reply.Status);
        var alert = Assert.Single(alerts, a => a.Contains("\U0001F465"));
        Assert.Contains("Two accounts on one device", alert);
        Assert.Contains($"other accounts: {account}", alert);

        Assert.Equal(0, state.Store.PurgeDevices((long)state.Clock() + 89 * 86400));
        Assert.NotNull(state.Store.FindWebSession(cookie)!.KeyJkt);
        state.Store.DeleteAccount(other);
        Assert.Empty(state.Store.DeviceKeysOf(other));
        Assert.Equal(1, state.Store.PurgeDevices((long)state.Clock() + 91 * 86400));  // 91 days after the key's last proof, the session still in use
        Assert.Empty(state.Store.DeviceKeysOf(account));
        var session = state.Store.FindWebSession(cookie)!;  // the session goes on, its thumbprint gone with the row
        Assert.Equal((null, null), (session.KeyJkt, session.KeyKind));
    }

    [Fact]
    public async Task TestWithBindingOffTheExchangeIgnoresTheKeyAndTheDeviceRoutesAnswer404()
    {
        state.Guard.Modes = new(Bind: false);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var cookie = await SignInWith(key);
        Assert.Null(state.Store.FindWebSession(cookie)!.KeyJkt);
        var off = await DevicePost(cookie, "/auth/device/refresh");
        Assert.Equal((404, "off"), (off.Status, Status(off)));
        Assert.Equal(404, (await DevicePost(cookie, "/auth/device/bind")).Status);
    }

    [Fact]
    public async Task TestAWebsiteSessionIsNeverBound()
    {
        var account = state.Store.NextServerId();
        state.CreateAccount(account, "Site", null);
        var site = state.Store.CreateWebSession(account, TimeSpan.FromDays(30), "web");  // a browser that sends the launcher's headers
        var off = await DevicePost(site, "/auth/device/refresh");
        Assert.Equal((404, "off"), (off.Status, Status(off)));
        Assert.Equal(404, (await DevicePost(site, "/auth/device/bind")).Status);
        Assert.Null(state.Store.FindWebSession(site)!.KeyJkt);
    }

    [Fact]
    public void TestTheThumbprintIsRfc7638sAndOnlyP256AndRsaKeysAreTaken()
    {
        // RFC 7638, section 3.1: the example RSA key and its thumbprint; the members' order and the others (alg, kid) change nothing
        const string n = "0vx7agoebGcQSuuPiLJXZptN9nndrQmbXEps2aiAFbWhM78LhWx4cbbfAAtVT86zwu1RK7aPFFxuhDR1L6tSoc_BJECPebWKRXjBZCiFV4n3oknjhMstn64tZ_2W-5JsGY4Hc5n9yBXArwl93lqt7_RN5w6Cf0h4QyQ5v-65YGjQR0_FDW2QvzqY368QQMicAtaSqzs8KJZgnYb9c7d0zgdAZHzu6qMQvRL5hajrn1n91CbOpbISD08qNLyrdkt-bFTWhAI4vMQFh6WeZu0fM4lFd2NcRwr3XPksINHaQ-G_xBniIqbw0Ls1jF44-csFCur-kEgU8awapJzKnqDKgw";
        Assert.Equal("NzbLsXh8uDCcd-6MNwXF4W_7noWXFZAfHkxZsRGC9Xs", DeviceKeys.Parse($$"""{"kid": "2011-04-29", "n": "{{n}}", "alg": "RS256", "e": "AQAB", "kty": "RSA"}""")!.Jkt);

        using var rsa = RSA.Create(2048);
        var p = rsa.ExportParameters(false);
        var rsaKey = DeviceKeys.Parse(new JsonObject { ["e"] = Base64Url.EncodeToString(p.Exponent!), ["kty"] = "RSA", ["n"] = Base64Url.EncodeToString(p.Modulus!) }.ToJsonString())!;
        Assert.True(DeviceKeys.Verify(rsaKey, "hr-device\nx", Base64Url.EncodeToString(rsa.SignData("hr-device\nx"u8.ToArray(), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))));
        Assert.False(DeviceKeys.Verify(rsaKey, "hr-device\ny", Base64Url.EncodeToString(rsa.SignData("hr-device\nx"u8.ToArray(), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))));
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var ecKey = DeviceKeys.Parse(Jwk(ec))!;
        Assert.True(DeviceKeys.Verify(ecKey, "hr-device\nx", Sig(ec, "hr-device\nx")));
        Assert.False(DeviceKeys.Verify(ecKey, "hr-device\nx", Sig(ec, "hr-device\ny")));
        Assert.False(DeviceKeys.Verify(ecKey, "hr-device\nx", "not base64url!"));

        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var q = p384.ExportParameters(false).Q;
        using var small = RSA.Create(1024);
        var s = small.ExportParameters(false);
        var short2047 = (byte[])p.Modulus!.Clone();
        short2047[0] = 127;  // 256 bytes, 2047 bits
        foreach (var bad in new[]
        {
            new JsonObject { ["crv"] = "P-384", ["kty"] = "EC", ["x"] = Base64Url.EncodeToString(q.X), ["y"] = Base64Url.EncodeToString(q.Y) }.ToJsonString(),
            new JsonObject { ["e"] = Base64Url.EncodeToString(p.Exponent!), ["kty"] = "RSA", ["n"] = Base64Url.EncodeToString(short2047) }.ToJsonString(),
            new JsonObject { ["e"] = Base64Url.EncodeToString(s.Exponent!), ["kty"] = "RSA", ["n"] = Base64Url.EncodeToString(s.Modulus!) }.ToJsonString(),
            """{"kty": "oct", "k": "AAAA"}""", "{", "", "[]",
        })
            Assert.Null(DeviceKeys.Parse(bad));
    }

    [Fact]
    public async Task TestAnAppSignInOnlyStartsWithAValidChallengePortAndState()
    {
        var (_, challenge) = Pkce();
        foreach (var query in new[]
        {
            "", $"?port=51234&state={AppState}", $"?challenge={challenge}&state={AppState}", $"?challenge={challenge}&port=51234",
            $"?challenge={challenge[..42]}&port=51234&state={AppState}", $"?challenge={challenge}A&port=51234&state={AppState}",
            $"?challenge={challenge[..42]}%2B&port=51234&state={AppState}",
            $"?challenge={challenge}&port=1023&state={AppState}", $"?challenge={challenge}&port=65536&state={AppState}", $"?challenge={challenge}&port=http&state={AppState}",
            $"?challenge={challenge}&port=-5&state={AppState}", $"?challenge={challenge}&port=51234.evil.test&state={AppState}",
            $"?challenge={challenge}&port=51234&state=short", $"?challenge={challenge}&port=51234&state={AppState}%26code%3Dx",
            $"?challenge={challenge}&port=51234&state={AppState}/%2F@evil.test", $"?challenge={challenge}&port=51234&state={new string('a', 129)}",
        })
        {
            var start = await Get("web.test", "/auth/app/start" + query);
            Problem(start, "app");
            Assert.Null(Cookie(start, "hr_login"));
        }
        Assert.Equal(302, (await Get("web.test", $"/auth/app/start?challenge={challenge}&port=1024&state={AppState}")).Status);
        Assert.Equal(302, (await Get("web.test", $"/auth/app/start?challenge={challenge}&port=65535&state={AppState}")).Status);
    }

    [Fact]
    public async Task TestALinkCodeIsNotAnAppCode()
    {
        var (verifier, challenge) = Pkce();
        var code = CodeOf(await AppConfirm(challenge));
        Assert.Equal(404, (await Get("web.test", "/auth/link/" + code)).Status);
        var link = (string)JsonNode.Parse((await Xhr("POST", "web.test", "/auth/link")).Body)!["code"]!;
        Assert.Equal(400, (await Exchange(link, verifier, ("X-Requested-With", "launcher"))).Status);
        Assert.Equal(200, (await Exchange(code, verifier, ("X-Requested-With", "launcher"))).Status);
    }

    // ---- the tokens the game is given

    [Fact]
    public async Task TestLaunchStartIssuesTheTokensOfTheRequestsAccount()
    {
        var cookie = await SignIn();
        var player = state.Store.AccountBySteam("99999999999999991")!.Value;
        var token = state.Store.CreateToken(player, TimeSpan.FromHours(1));
        var reply = await server.SendAsync("POST", "api.test", LAUNCH_START, Form, Encoding.ASCII.GetBytes($"start=100&reserve=2&loctype=LODGE&oauth_access_token={token}"));
        Assert.Equal((200, "state"), (reply.Status, reply.Source));
        var tokens = JsonNode.Parse(reply.Body)!;
        Assert.Equal("ok", (string)tokens["status"]!);
        foreach (var key in new[] { "session", "access_token", "refresh_token" })
            Assert.Equal(player, state.Store.ResolveToken((string)tokens[key]!));
        Assert.Equal(3, new[] { "session", "access_token", "refresh_token" }.Select(k => (string)tokens[k]!).Distinct().Count());
        // the launch is noted as before, for this account
        Assert.Equal("denied", (await server.SendAsync("POST", "api.test", LAUNCH_START, Form, "start=100&reserve=2"u8.ToArray())).Source);
        Assert.NotNull(cookie);
    }

    [Fact]
    public async Task TestTheJwtIsThreePartsWithAnExpiryAndResolvesToTheAccount()
    {
        state.CreateAccount(Store.FirstServerId, "jwtuser");
        var access = state.Store.CreateToken(Store.FirstServerId, Lifetimes.Access);
        foreach (var (host, headers, body) in new[]
        {
            ("gameserver.test", Json, $$"""{"oauth_access_token": "{{access}}"}"""),
            ("api.test", Form, $"oauth_access_token={access}"),
        })
        {
            var reply = await server.SendAsync("POST", host, JWT, headers, Encoding.ASCII.GetBytes(body));
            Assert.Equal((200, "state"), (reply.Status, reply.Source));
            var jwt = (string)JsonNode.Parse(reply.Body)!["token"]!;
            var parts = jwt.Split('.');
            Assert.Equal(3, parts.Length);
            var payload = JsonNode.Parse(Convert.FromBase64String(parts[1].Replace('-', '+').Replace('_', '/').PadRight((parts[1].Length + 3) / 4 * 4, '=')))!;
            var left = (long)payload["exp"]! - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Assert.InRange(left, 29 * 60, 30 * 60);
            Assert.Equal("2000000000", (string)payload["sub"]!);
            Assert.Equal(Store.FirstServerId, state.Store.ResolveToken(jwt));
            // and the game API v2 takes it as the Bearer token
            Assert.NotEqual("denied", (await server.SendAsync("GET", "apiv2.test", "/game/user/harvest/1", [("Authorization", "Bearer " + jwt)])).Source);
        }
        Assert.Equal("denied", (await server.SendAsync("POST", "gameserver.test", JWT, Json, """{"oauth_access_token": "nope"}"""u8.ToArray())).Source);
        Assert.Equal("denied", (await server.SendAsync("POST", "gameserver.test", JWT, Json, "{}"u8.ToArray())).Source);
    }

    [Fact]
    public async Task TestARefreshTokenRenewsTheAccessToken()
    {
        state.CreateAccount(Store.FirstServerId, "renewer");
        var refresh = state.Store.CreateToken(Store.FirstServerId, Lifetimes.Refresh, Lifetimes.RefreshPrefix);
        var reply = await server.SendAsync("POST", "api.test", OAUTH_TOKEN, Form, Encoding.ASCII.GetBytes($"oauth_consumer_key=k&oauth_refresh_token={refresh}"));
        var renewed = JsonNode.Parse(reply.Body)!;
        Assert.Equal(Store.FirstServerId, state.Store.ResolveToken((string)renewed["access_token"]!));
        Assert.Equal((refresh, Store.FirstServerId), ((string)renewed["refresh_token"]!, (long)renewed["user_id"]!));
        var bad = await server.SendAsync("POST", "api.test", OAUTH_TOKEN, Form, "oauth_refresh_token=nope"u8.ToArray());
        Assert.Equal("denied", bad.Source);
        // the r token a launch makes: the same one comes back, its idle time moves on, and the new access token has its launch
        var made = new GameTokens(state.Store, "game.test").Launch(Store.FirstServerId);
        var launched = (string)made["refresh_token"]!;
        using (var con = state.Store.Open()) con.Exec("UPDATE tokens SET expires_ts = ? WHERE hash = ?", Store.Now() + 60, Store.Hash(launched));
        var again = JsonNode.Parse((await server.SendAsync("POST", "api.test", OAUTH_TOKEN, Form, Encoding.ASCII.GetBytes($"oauth_refresh_token={launched}"))).Body)!;
        Assert.Equal(launched, (string)again["refresh_token"]!);
        using (var con = state.Store.Open())
            Assert.InRange((long)con.Scalar("SELECT expires_ts FROM tokens WHERE hash = ?", Store.Hash(launched))!, Store.Now() + 86400 - 5, Store.Now() + 86400 + 5);
        Assert.Equal(state.Store.LaunchOf(launched), state.Store.LaunchOf((string)again["access_token"]!));
        Assert.NotNull(state.Store.LaunchOf(launched));
        // an access token or a JWT is not a refresh token
        foreach (var other in new[] { state.Store.CreateToken(Store.FirstServerId, Lifetimes.Access), state.Store.CreateToken(Store.FirstServerId, Lifetimes.Jwt, "eyJ.x.") })
            Assert.Equal("denied", (await server.SendAsync("POST", "api.test", OAUTH_TOKEN, Form, Encoding.ASCII.GetBytes("oauth_refresh_token=" + other))).Source);
    }

    [Fact]
    public async Task TestTheJwtTakesAccountAndLaunchFromTheSameCredential()
    {
        state.CreateAccount(Store.FirstServerId, "jwtmixed");
        state.CreateAccount(Store.FirstServerId + 1, "jwtother");
        var (a, b) = ("aaaaaaaaaaaaaaaa", "bbbbbbbbbbbbbbbb");
        string Jwt(string bearer, string body) => (string)JsonNode.Parse(server.SendAsync("POST", "gameserver.test", JWT, [.. Json, ("Authorization", "Bearer " + bearer)], Encoding.ASCII.GetBytes($$"""{"oauth_access_token": "{{body}}"}""")).Result.Body)!["token"]!;
        // an expired bearer of launch A, then a live token of launch B: the JWT is B's
        var expired = state.Store.CreateToken(Store.FirstServerId, TimeSpan.FromSeconds(-5), launch: a);
        var live = state.Store.CreateToken(Store.FirstServerId, TimeSpan.FromHours(1), launch: b);
        Assert.Equal(b, state.Store.LaunchOf(Jwt(expired, live)));
        // a live token with no launch, then another of a launch: no launch is made up from the later one
        var legacy = state.Store.CreateToken(Store.FirstServerId + 1, TimeSpan.FromHours(1));
        var later = state.Store.CreateToken(Store.FirstServerId + 1, TimeSpan.FromHours(1), launch: a);
        var jwt = Jwt(legacy, later);
        Assert.Null(state.Store.LaunchOf(jwt));
        Assert.Equal(Store.FirstServerId + 1, state.Store.ResolveToken(jwt));
    }

    [Fact]
    public async Task TestTheLaunchersOwnCallsAreAnsweredWithoutRecordings()
    {
        string P(string name) => ProtocolLiterals.LauncherBase + "/" + name;
        var token = await server.SendAsync("GET", "gameserver.test", P("token/") + "?session_ticket=AB12", []);
        Assert.Equal("state", token.Source);
        var t = JsonNode.Parse(token.Body)!;
        Assert.Equal((0, "none"), ((int)t["err"]!, (string)t["access_token"]!));  // not "0": the launcher's pages take it as signed in
        Assert.Equal(0, (int)JsonNode.Parse((await server.SendAsync("GET", "gameserver.test", P("initialise/") + "?session_id=0&appname=x&fetch_file_list=1", [])).Body)!["err"]!);
        var compat = await server.SendAsync("POST", "gameserver.test", P("compatibleHardware/") + "?appname=x&client_version=1", Form, "hardware=%7B%7D"u8.ToArray());
        Assert.Equal(1, (int)JsonNode.Parse(compat.Body)!["compatible"]!);
        Assert.Equal(0, (int)JsonNode.Parse((await server.SendAsync("GET", "gameserver.test", P("ping/sid/abc/") + "?ping_data=256", [])).Body)!["err"]!);
        Assert.Equal("miss", (await server.SendAsync("GET", "gameserver.test", P("other/"), [])).Source);
    }

    // ---- offline and online

    [Fact]
    public async Task TestOnlineNothingWorksWithoutASignedInAccount()
    {
        foreach (var (host, path) in new[] { ("gameserver.test", HEARTBEAT), ("gameserver.test", JWT), ("api.test", LAUNCH_START), ("api.test", BUY) })
            Assert.Equal("denied", (await server.SendAsync("POST", host, path, Form, "start=1&reserve=2"u8.ToArray())).Source);
        Assert.Equal("denied", (await server.SendAsync("POST", "gameserver.test", Replay.CONNECT, [], [])).Source);
    }

    [Fact]
    public async Task TestOfflineTheSignInAndTokenFlowsAreNotAnswered()
    {
        await StartAsync(offline: true);
        Assert.Equal("miss", (await server.SendAsync("POST", "api.test", LAUNCH_START, Form, "start=100&reserve=2"u8.ToArray())).Source);
        Assert.Equal("miss", (await server.SendAsync("POST", "gameserver.test", JWT, Json, "{}"u8.ToArray())).Source);
        Assert.Equal("miss", (await server.SendAsync("POST", "gameserver.test", ProtocolLiterals.LauncherBase + "/token/", [], [])).Source);
        Assert.Equal("miss", (await Get("signup.test", "/")).Source);  // no start page: the local player needs no sign-in
        Assert.Equal("state", (await server.SendAsync("POST", "gameserver.test", HEARTBEAT, [], "{}"u8.ToArray())).Source);  // the local account
        Assert.Equal("miss", (await Get("web.test", "/auth/me")).Source);  // no sign-in on a local server
        Assert.Equal("miss", (await Get("web.test", "/hunters")).Source);
        Assert.Equal("miss", (await server.SendAsync("POST", "signup.test", "/auth/link", [("X-Requested-With", "x")], [])).Source);
    }

    [Fact]
    public async Task TestAnAccountIdIsReplaceableUntilItPlays()
    {
        // the rule the restore follows (docs/adr/0009-restore-a-zip-onto-an-account-that-has-played.md): the account of a first sign-in has only the starting rows, no hunt
        await SignIn();
        var id = state.Store.AccountBySteam("99999999999999991")!.Value;
        using var con = state.Store.Open(id);
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM expeditions WHERE account_id = $a"));
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM events WHERE account_id = $a"));
    }

    [Fact]
    public void TestTheSchemaOfVersion1IsMigratedToTheWebSessionsTable()
    {
        var file = Path.Combine(tmp, "old.db");
        var old = new Store(file);
        using (var con = old.Open())
        {
            con.Exec("DROP TABLE web_sessions");
            con.Exec("DROP TABLE uploads");
            con.Exec("DROP TABLE restored_ids");
            con.Exec("DROP TABLE upload_results");
            con.Exec("ALTER TABLE expeditions DROP COLUMN stats");
            con.Exec("DROP TABLE friends");
            con.Exec("ALTER TABLE harvests DROP COLUMN hidden");
            con.Exec("DROP TABLE loadouts");
            con.Exec("DROP TABLE wallet_log");
            con.Exec("DROP TABLE missions");
            con.Exec("DROP TABLE mission_prefs");
            con.Exec("DROP TABLE daily_missions");
            con.Exec("DROP TABLE claim_lookups");
            con.Exec("DROP TABLE claims");
            con.Exec("PRAGMA user_version = 1");
        }
        var migrated = new Store(file);
        migrated.CreateAccount(5, "five", new JsonObject());
        Assert.Equal(5L, migrated.ResolveWebSession(migrated.CreateWebSession(5, TimeSpan.FromDays(1))));
        using var check = migrated.Open();
        Assert.Equal((long)Store.Version, check.Scalar("PRAGMA user_version"));
    }

    [Fact]
    public void TestExpiredTokensAndCookiesArePurged()
    {
        state.CreateAccount(9, "nine");
        var (live, dead) = (state.Store.CreateToken(9, TimeSpan.FromHours(1)), state.Store.CreateToken(9, TimeSpan.FromSeconds(-5)));
        var cookie = state.Store.CreateWebSession(9, TimeSpan.FromSeconds(-5));
        state.Store.PurgeExpired();
        using var con = state.Store.Open();
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM web_sessions"));
        Assert.Equal(9L, state.Store.ResolveToken(live));
        Assert.Null(state.Store.ResolveToken(dead));
        Assert.Null(state.Store.ResolveWebSession(cookie));
        Assert.Equal(1L, con.Scalar("SELECT COUNT(*) FROM tokens WHERE account_id = 9"));  // only the live one is left
    }
}

/// <summary>The lifetimes of a sign-in and of a launcher's code, and what a flood of them does, on SignIn with a clock the test sets.</summary>
public class SignInClockTests : StateTestBase
{
    const string Host = "web.test";
    readonly FakeSteam fake = new();
    DateTimeOffset clock = DateTimeOffset.UtcNow;
    readonly SignIn signIn;

    public SignInClockTests()
    {
        state = new State(Db, Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        signIn = new SignIn(state, new SteamOpenId(new HttpClient(fake), () => clock), () => clock);
    }

    static Req Rq(string method, string path, string query = "", string? cookie = null) => new(method, Host, path, query,
        k => k == "Origin" ? "https://" + Host : k == "Cookie" ? cookie : null, [], true);

    static string LoginOf(Reply start) => start.Headers.Single(h => h.Name == "Set-Cookie" && h.Value.StartsWith("hr_login=")).Value.Split(';')[0]["hr_login=".Length..];

    Task<Reply> Return(string login)
    {
        var returnTo = $"https://{Host}/auth/steam/return?login={login}";
        var nonce = clock.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") + "x" + Guid.NewGuid().ToString("N");
        return signIn.Return(Rq("GET", "/auth/steam/return", $"login={login}&" + FakeSteam.Assertion(returnTo, nonce: nonce), $"hr_login={login}"));
    }

    [Fact]
    public async Task TestALoginLivesFifteenMinutes()
    {
        var early = LoginOf(signIn.Start(Rq("GET", "/auth/steam/login")));
        var late = LoginOf(signIn.Start(Rq("GET", "/auth/steam/login")));
        clock += TimeSpan.FromMinutes(14);
        Assert.Equal(302, (await Return(early)).Status);
        clock += TimeSpan.FromMinutes(2);
        Assert.Equal("/signin/problem?reason=expired", (await Return(late)).Headers.Single(h => h.Name == "Location").Value);
    }

    [Fact]
    public void TestALinkCodeLivesTenMinutes()
    {
        var code = (string)JsonNode.Parse(signIn.NewLink(Rq("POST", "/auth/link")).Body)!["code"]!;
        clock += TimeSpan.FromMinutes(9);
        Assert.Equal(200, signIn.PollLink(Rq("GET", "/auth/link/" + code)).Status);
        clock += TimeSpan.FromMinutes(2);
        var expired = signIn.PollLink(Rq("GET", "/auth/link/" + code));
        Assert.Equal(404, expired.Status);
        Eq("""{"status": "expired"}""", JsonNode.Parse(expired.Body));
    }

    [Fact]
    public async Task TestAnAppCodeLivesThreeMinutes()
    {
        state.CreateAccount(state.Store.NextServerId(), "clock_one", "99999999999999991");
        var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        async Task<string> Code()
        {
            var login = LoginOf(signIn.StartApp(Rq("GET", "/auth/app/start", $"challenge={challenge}&port=51234&state=abcdefghijklmnop0123456789")));
            Assert.Equal(302, (await Return(login)).Status);
            var confirm = signIn.Confirm(new("POST", Host, "/auth/confirm", "", k => k == "Origin" ? "https://" + Host : k == "Cookie" ? "hr_login=" + login : null, Encoding.UTF8.GetBytes("csrf=" + login), true));
            return System.Web.HttpUtility.ParseQueryString(new Uri(confirm.Headers.Single(h => h.Name == "Location").Value).Query)["code"]!;
        }
        Reply Exchange(string code) => signIn.ExchangeApp(new("POST", Host, "/auth/app/exchange", "", k => k == "X-Requested-With" ? "test" : null, Encoding.UTF8.GetBytes($"code={code}&verifier={verifier}"), true));

        var (live, stale) = (await Code(), await Code());
        clock += TimeSpan.FromMinutes(2.9);
        Assert.Equal(200, Exchange(live).Status);
        clock += TimeSpan.FromMinutes(0.2);
        Assert.Equal(400, Exchange(stale).Status);
    }

    [Fact]
    public async Task TestAFloodOfLoginsEvictsTheOldestNotTheNewcomer()
    {
        var ids = new List<string>();
        for (var i = 0; i < 10_001; i++)
        {
            clock += TimeSpan.FromMilliseconds(1);
            var start = signIn.Start(Rq("GET", "/auth/steam/login"));
            Assert.Equal(302, start.Status);
            ids.Add(LoginOf(start));
        }
        Assert.Equal("/signin/problem?reason=expired", (await Return(ids[0])).Headers.Single(h => h.Name == "Location").Value);
        Assert.Equal(302, (await Return(ids[^1])).Status);
    }

    [Fact]
    public void TestAFloodOfLinkCodesEvictsTheOldestNotTheNewcomer()
    {
        var codes = new List<string>();
        for (var i = 0; i < 10_001; i++)
        {
            clock += TimeSpan.FromMilliseconds(1);
            var made = signIn.NewLink(Rq("POST", "/auth/link"));
            Assert.Equal(200, made.Status);
            codes.Add((string)JsonNode.Parse(made.Body)!["code"]!);
        }
        Assert.Equal(404, signIn.PollLink(Rq("GET", "/auth/link/" + codes[0])).Status);
        Assert.Equal(200, signIn.PollLink(Rq("GET", "/auth/link/" + codes[^1])).Status);
    }
}

public class DogsWithoutATableTests : StateTestBase
{
    [Fact]
    public void TestWithoutDogSkillsADogIsLevelZeroAndItsRingIsEmpty()
    {
        var connect = Fixtures.CONNECT;
        connect.Remove("dog_skills");
        state = new State(Db, Py.DumpBytes(connect), BASE, ICON, APP, LOCALE, TEXTURES);
        state.CreateAccount(9, "third");
        using (var con = state.Store.Open(9))
            PlayerRows.AddItem(con, 1, 700, 0, null, O("""{"dog_name": "Rex", "experience": 150}"""));
        Eq("""{"dogs": [{"id": 700, "name": "Rex", "type": "Test Hound", "variation": null, "level": 0, "percent": 0, "skills": [], "ribbons": 0}]}""", state.PublicDogs(9));
    }

    [Fact]
    public void TestABreedGroupDogListsItsTwelveSkillsOnceEachAtOnePlusItsUnlocks()
    {
        var connect = Fixtures.CONNECT;
        connect["dog_skills"] = JsonNode.Parse("""
            [{"lvl": 1, "xp": 0, "unlocks": [{"type": "loyalty", "skill": "DOG_SKILL_LOYALTY_STAMINA"}, {"type": "retrieving", "skill": "DOG_SKILL_RETRIEVE_RABBIT"}, {"type": "trophy", "define": "RIBBON"}]},
             {"lvl": 2, "xp": 100, "unlocks": [{"type": "retrieving", "skill": "DOG_SKILL_RETRIEVE_RABBIT"}, {"type": "pointing", "skill": "DOG_SKILL_DETECTION"}, {"type": "trophy", "define": "RIBBON"}]},
             {"lvl": 3, "xp": 200, "unlocks": [{"type": "retrieving", "skill": "DOG_SKILL_RETRIEVE_RABBIT"}, {"type": "trophy", "define": "RIBBON"}]}]
            """);
        state = new State(Db, Py.DumpBytes(connect), BASE, ICON, APP, LOCALE, TEXTURES);
        state.CreateAccount(9, "third");
        using (var con = state.Store.Open(9))
            PlayerRows.AddItem(con, 1, 501, 0, null, O("""{"dog_name": "Bo", "experience": 150}"""));
        // 150 reaches two rows: stamina 1 + 1, rabbit 1 + 2, the pointing skill and the third row's unlocks do not count, two ribbons
        var skills = new (string Type, string Skill, int Level)[]
        {
            ("loyalty", "LOYALTY_STAMINA", 2), ("loyalty", "LOYALTY_FOLLOW_OWNER", 1), ("loyalty", "LOYALTY_CMD", 1), ("loyalty", "LOYALTY_FOLLOW_STANCE", 1), ("loyalty", "LOYALTY_FOCUS", 1), ("loyalty", "LOYALTY_STOICISM", 1),
            ("retrieving", "RETRIEVE_RABBIT", 3), ("retrieving", "RETRIEVE_WATERFOWL", 1), ("retrieving", "RETRIEVE_BLIND", 1), ("retrieving", "RETRIEVE_SOFT_MOUTH", 1), ("retrieving", "RETRIEVE_MARK_BIRD", 1), ("retrieving", "RETRIEVE_HONORING", 1),
        };
        var title = (string s) => string.Join(' ', s.Split('_').Select(w => w[0] + w[1..].ToLowerInvariant()));
        Eq(new JsonObject
        {
            ["dogs"] = new JsonArray(new JsonObject
            {
                ["id"] = 501, ["name"] = "Bo", ["type"] = "Test Retriever", ["variation"] = "Black", ["level"] = 2, ["percent"] = 50, ["ribbons"] = 2,
                ["skills"] = new JsonArray([.. skills.Select(x => (JsonNode?)new JsonObject { ["skill"] = x.Skill, ["title"] = title(x.Skill), ["type"] = x.Type, ["level"] = x.Level })]),
            }),
        }, state.PublicDogs(9));
    }
}
