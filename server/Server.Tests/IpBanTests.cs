using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Cloudflare's API as the server's IP bans use it (#1758), with the rules it holds: every call is kept; `Fail` answers a refusal. The list takes the filters Cloudflare documents (the notes, the mode, the match, the page) and refuses any other, as the real one does for an IPv6 target.</summary>
sealed class FakeCloudflare : HttpMessageHandler
{
    public readonly List<(HttpMethod Method, string Path, string? Auth, string Body)> Calls = [];
    public bool Fail, Echo, Drop, LoseCreate, FailPost, Throw;
    /// <summary>When set, every request is answered 200 with this text, whatever it asks.</summary>
    public string? Raw;
    /// <summary>The rules Cloudflare holds: id, target, value, notes.</summary>
    public readonly List<(string Id, string Target, string Value, string Notes)> Rules = [];
    /// <summary>Held at a create until the test sets it: the create is in flight.</summary>
    public TaskCompletionSource? HoldCreate;
    /// <summary>Set when a create arrives (before <see cref="HoldCreate"/> holds it): the create is in flight.</summary>
    public readonly TaskCompletionSource CreateStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int next;
    static readonly string[] ListFilters = ["notes", "mode", "match", "page", "per_page", "order", "direction"];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls.Add((request.Method, request.RequestUri!.AbsolutePath, request.Headers.Authorization?.ToString(), request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
        if (Throw) throw new InvalidOperationException("boom " + request.Headers.Authorization);
        if (Raw is not null) return new(HttpStatusCode.OK) { Content = new StringContent(Raw) };
        if (Drop) throw new HttpRequestException("connection lost, " + request.Headers.Authorization);  // the network's own text may echo anything
        if (Echo)  // a provider that writes the Authorization header back into its message and its code
            return new(HttpStatusCode.Forbidden) { Content = new StringContent($$"""{"success":false,"errors":[{"code":"{{request.Headers.Authorization}}","message":"bad {{request.Headers.Authorization}}"}],"result":null}""") };
        if (Fail)
            return new(HttpStatusCode.Forbidden) { Content = new StringContent("""{"success":false,"errors":[{"code":10000,"message":"Authentication error"}],"result":null}""") };
        string result;
        lock (Rules)
        {
            if (request.Method == HttpMethod.Get)
            {
                var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
                if (query.AllKeys.Any(k => !ListFilters.Contains(k)))
                    return new(HttpStatusCode.BadRequest) { Content = new StringContent("""{"success":false,"errors":[{"code":1004,"message":"unsupported"}],"result":null}""") };
                var matching = Rules.Where(r => r.Notes.Contains(query["notes"] ?? "")).ToList();
                var perPage = int.Parse(query["per_page"] ?? "20");
                var page = int.Parse(query["page"] ?? "1");
                result = "[" + string.Join(",", matching.Skip((page - 1) * perPage).Take(perPage).Select(r => $"{{\"id\":\"{r.Id}\",\"notes\":\"{r.Notes}\",\"mode\":\"block\",\"configuration\":{{\"target\":\"{r.Target}\",\"value\":\"{r.Value}\"}}}}")) + "]";
                return new(HttpStatusCode.OK) { Content = new StringContent($"{{\"success\":true,\"errors\":[],\"result\":{result},\"result_info\":{{\"page\":{page},\"per_page\":{perPage},\"count\":{matching.Skip((page - 1) * perPage).Take(perPage).Count()},\"total_count\":{Rules.Count}}}}}") };  // as documented: the total without the search parameters
            }
        }
        if (request.Method == HttpMethod.Post)
        {
            if (FailPost) return new(HttpStatusCode.Forbidden) { Content = new StringContent("""{"success":false,"errors":[{"code":10000,"message":"no"}],"result":null}""") };
            CreateStarted.TrySetResult();
            if (HoldCreate is { } hold) await hold.Task;
            var body = JsonNode.Parse(Calls[^1].Body)!;
            string id;
            lock (Rules) Rules.Add((id = $"rule{++next}", (string)body["configuration"]!["target"]!, (string)body["configuration"]!["value"]!, (string)body["notes"]!));
            if (LoseCreate) throw new TaskCanceledException("the answer never came");  // made at Cloudflare, no answer here
            result = $"{{\"id\":\"{id}\"}}";
        }
        else
        {
            var id = request.RequestUri.AbsolutePath[(request.RequestUri.AbsolutePath.LastIndexOf('/') + 1)..];
            lock (Rules)
                if (Rules.RemoveAll(r => r.Id == id) == 0)
                    return new(HttpStatusCode.NotFound) { Content = new StringContent("""{"success":false,"errors":[{"code":1003,"message":"gone"}],"result":null}""") };
            result = "{\"id\":\"" + id + "\"}";
        }
        return new(HttpStatusCode.OK) { Content = new StringContent($"{{\"success\":true,\"errors\":[],\"result\":{result}}}") };
    }
}

/// <summary>The addresses of the accounts, their 14 days, the bans of addresses and ranges, their enforcement and their Cloudflare mirror (#1758, docs/server.md#network-logs).</summary>
public class IpBanTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    const string Web = "web.test", Gs = "gameserver.test", Token = "cf-secret-token-0123456789", Zone = "0123456789abcdef0123456789abcdef";
    const string Steam1 = "99999999999999991", Steam2 = "99999999999999992";
    const long Day = 86400;
    double now = 1_900_000_000;
    long one, two;
    readonly FakeCloudflare cloudflare = new();
    readonly FakeSteam steam = new();
    readonly List<string> logs = [];
    SignIn signIn = null!;
    Loopback? server;
    readonly CancellationTokenSource stop = new();
    readonly List<Task> loops = [];

    public ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Clock = () => now };
        (one, two) = (Account("one", Steam1), Account("two", Steam2));
        signIn = new SignIn(state, new SteamOpenId(new HttpClient(steam), () => DateTimeOffset.FromUnixTimeSeconds((long)now)), () => DateTimeOffset.FromUnixTimeSeconds((long)now)) { Log = logs.Add };
        Ips(cloudflareOn: false);
        return default;
    }

    protected override async ValueTask StopServersAsync()
    {
        stop.Cancel();
        await Task.WhenAll(loops);  // a pass under way still reads the database
        if (server is not null) await server.DisposeAsync();
    }

    long Account(string handle, string? steamId = null)
    {
        var id = state.Store.NextServerId();
        state.CreateAccount(id, handle, steamId);
        return id;
    }

    /// <summary>The state's IpBans, with Cloudflare's API faked (or unset) and the log of the test.</summary>
    IpBans Ips(bool cloudflareOn, IReadOnlyList<IPNetwork>? proxies = null) => state.Ips = Instance(cloudflareOn, proxies);

    /// <summary>An IpBans of its own on the state's store. With Cloudflare on it is the running server's (<paramref name="server"/>, the default: it owns the loop; its timer is an hour, so a test drives the pass it queues with <see cref="IpBans.TickAsync"/> or <see cref="IpBans.Tick"/>) or, with <paramref name="server"/> false, a command line's: the same database, no loop, never a call to Cloudflare.
    /// <paramref name="perPage"/>: the size of the pages it asks Cloudflare for.</summary>
    IpBans Instance(bool cloudflareOn, IReadOnlyList<IPNetwork>? proxies = null, int perPage = 100, bool server = true)
    {
        var ips = new IpBans(state.Store, proxies ?? [], cloudflareOn ? new CloudflareRules(new HttpClient(cloudflare), Token, Zone) { PerPage = perPage } : null, () => (long)state.Clock(), logs.Add);
        if (cloudflareOn && server) loops.Add(ips.StartLoop(stop.Token, TimeSpan.FromHours(1)));  // the timer never fires in a test: TickAsync and Tick are the passes it queues
        return ips;
    }

    List<string> Of(long account) => [.. state.Store.AddressesOf(account).Select(a => a.Ip).Order()];

    async Task<Loopback> Server()
    {
        Settings.TryNetwork("127.0.0.1", out var proxy);
        return server ??= await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp, [proxy], steamHttp: new HttpClient(steam), cloudflareHttp: new HttpClient(cloudflare));
    }

    static Req Rq(string method, string path, string? ip, string query = "", string? cookie = null, string body = "") => new(method, Web, path, query,
        k => k == "Origin" ? "https://" + Web : k == "Cookie" ? cookie : k == "Content-Type" ? "application/x-www-form-urlencoded" : null, Encoding.UTF8.GetBytes(body), true, ip);

    string Cookie(long account) => "hr_session=" + state.Store.CreateWebSession(account, TimeSpan.FromDays(1));

    /// <summary>The sign-in of a browser at <paramref name="ip"/> to Steam's return (a launcher's `link` code goes with it): its login cookie and the reply to the return.</summary>
    async Task<(string Login, Reply Back)> BeginAndReturn(string ip, string steamId = Steam1, string query = "")
    {
        var start = signIn.Start(Rq("GET", "/auth/steam/login", ip, query));
        var login = start.Headers.Single(h => h.Name == "Set-Cookie" && h.Value.StartsWith("hr_login=")).Value.Split(';')[0]["hr_login=".Length..];
        var nonce = DateTimeOffset.FromUnixTimeSeconds((long)now).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") + "x" + Guid.NewGuid().ToString("N");
        var back = await signIn.Return(Rq("GET", "/auth/steam/return", ip, $"login={login}&" + FakeSteam.Assertion($"https://{Web}/auth/steam/return?login={login}", steamId, nonce), $"hr_login={login}"));
        return (login, back);
    }

    async Task<Reply> SignInFrom(string ip, string steamId = Steam1) => (await BeginAndReturn(ip, steamId)).Back;

    static string Location(Reply r) => r.Headers.Single(h => h.Name == "Location").Value;

    // ---- the ranges

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7/32")]  // an IPv4 address is itself
    [InlineData("::ffff:203.0.113.7", "203.0.113.7/32")]  // an IPv4-mapped one is IPv4
    [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64")]  // an IPv6 address is its /64
    [InlineData("2001:db8:1:2:3:4:5:6/128", "2001:db8:1:2:3:4:5:6/128")]  // a range by hand is exactly that range
    [InlineData("198.51.100.77/24", "198.51.100.0/24")]
    [InlineData("2001:db8:1:2::/48", "2001:db8:1::/48")]
    [InlineData(" 203.0.113.7 ", "203.0.113.7/32")]
    public void AnAddressOrARangeIsTheRangeTheOperatorMeans(string text, string range) => Assert.Equal(range, IpRange.Parse(text)!.Value.ToString());

    [Theory]
    [InlineData("")]
    [InlineData("nobody")]
    [InlineData("203.0.113")]
    [InlineData("203.0.113.7/33")]
    [InlineData("2001:db8::/129")]
    [InlineData("203.0.113.7/x")]
    public void SomethingThatIsNoAddressOrRangeIsNone(string text) => Assert.Null(IpRange.Parse(text));

    [Theory]
    [InlineData("10.1.2.3")]
    [InlineData("127.0.0.1")]
    [InlineData("192.168.0.0/16")]
    [InlineData("100.64.0.9")]  // shared (CGNAT)
    [InlineData("169.254.9.9")]  // link-local
    [InlineData("0.0.0.0/0")]  // holds them all
    [InlineData("160.0.0.0/3")]  // private ranges in its middle
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fd00::5")]
    [InlineData("::/0")]
    public async Task APrivateOrLoopbackOrLinkLocalRangeIsNeverBanned(string target)
    {
        var (done, error) = await state.Ips.BanAsync(target, "x");
        Assert.Null(done);
        Assert.Contains("not banned", error);
        Assert.False(state.Ips.Banned("203.0.113.7"));
        Assert.Empty(state.Ips.List());
    }

    [Theory]
    [InlineData("104.16.5.5")]  // Cloudflare's own addresses, in and around its ranges
    [InlineData("104.16.0.0/16")]
    [InlineData("162.158.0.0/16")]
    [InlineData("173.245.48.0/24")]
    [InlineData("2606:4700::1")]  // its /64
    [InlineData("2a06:98c0:1::/48")]
    [InlineData("198.41.200.0/24")]
    public async Task ARangeWithACloudflareAddressInItIsNeverBanned(string target)
    {
        var (done, error) = await state.Ips.BanAsync(target, "");
        Assert.Null(done);
        Assert.Contains("holds a Cloudflare address", error);
    }

    [Theory]
    [InlineData("172.63.255.1")]  // just below Cloudflare's 172.64.0.0/13
    [InlineData("104.15.255.255")]
    [InlineData("198.51.0.0/16")]  // the widest range that may be banned
    [InlineData("2001:db8::/32")]
    public async Task AnAddressBesideCloudflaresRangesAndTheWidestAllowedRangeAreBanned(string target) => Assert.NotNull((await state.Ips.BanAsync(target, "")).Done);

    [Theory]
    [InlineData("198.50.0.0/15")]  // a hand ban this wide is a typo
    [InlineData("198.0.0.0/8")]
    [InlineData("2001:db8::/31")]
    [InlineData("2001::/16")]
    public async Task ARangeWiderThanSlash16Ipv4OrSlash32Ipv6IsNeverBanned(string target)
    {
        var (done, error) = await state.Ips.BanAsync(target, "");
        Assert.Null(done);
        Assert.Contains("is wider than an IPv4 /16 or an IPv6 /32", error);
        Assert.Empty(state.Ips.List());
    }

    [Fact]
    public async Task AnotherProcessesBanIsSeenAfterTheReloadIntervalAndNotBefore()
    {
        long clock = 1_000_000;
        var seeing = new IpBans(state.Store, [], null, () => clock);  // the server
        var other = new IpBans(state.Store, [], null, () => clock);  // the command line, a process of its own
        Assert.False(seeing.Banned("203.0.113.7"));  // loaded now
        await other.BanAsync("203.0.113.7", "");
        clock += IpBans.Reload - 1;
        Assert.False(seeing.Banned("203.0.113.7"));
        clock += 1;
        Assert.True(seeing.Banned("203.0.113.7"));
        await other.UnbanAsync("203.0.113.7");
        Assert.True(seeing.Banned("203.0.113.7"));  // not yet
        clock += IpBans.Reload;
        Assert.False(seeing.Banned("203.0.113.7"));
        await seeing.BanAsync("203.0.113.9", "");
        Assert.True(seeing.Banned("203.0.113.9"));  // its own ban counts at once
    }

    [Fact]
    public async Task ACookieNobodyKnowsIsReadOncePerWindowAndABannedAddressEndsTheSessionAndClearsTheCookie()
    {
        long clock = 1_000_000;
        var ips = new IpBans(state.Store, [], null, () => clock);
        var cookie = state.Store.CreateWebSession(one, TimeSpan.FromDays(1));
        void Expire(long ts) { using var con = state.Store.Open(); con.Exec("UPDATE web_sessions SET expires_ts = ?", ts); }
        Expire(0);  // unknown to the server: a read finds nothing
        Assert.False(ips.WebRequest(cookie, "203.0.113.7"));
        Expire(long.MaxValue / 2);  // the session would be found now, but a cookie not known a moment ago is not asked for again in the window
        Assert.False(ips.WebRequest(cookie, "203.0.113.7"));
        Assert.Empty(Of(one));
        clock += IpBans.SeenEvery;
        Assert.False(ips.WebRequest(cookie, "203.0.113.7"));
        Assert.Equal(["203.0.113.7"], Of(one));

        await ips.BanAsync("203.0.113.0/24", "");
        Assert.True(ips.WebRequest(cookie, "203.0.113.7"));  // ended: the caller clears the cookie
        Assert.Null(state.Store.ResolveWebSession(cookie));
        Assert.True(ips.WebRequest(cookie, "203.0.113.7"));  // again, with no database read or write
        Assert.False(ips.WebRequest(cookie, "198.51.100.1"));
    }

    [Fact]
    public async Task ASessionEndedByABannedAddressGetsAClearingCookieInTheReply()
    {
        var game = await Server();
        await state.Ips.BanAsync("203.0.113.0/24", "");
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://" + Web + "/auth/me");
        request.Headers.Add("Cookie", Cookie(one));
        request.Headers.Add("X-Forwarded-For", "203.0.113.7");
        using var response = await game.Http.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith("hr_session=; Path=/; Max-Age=0"));
    }

    [Fact]
    public async Task TheTokenIsInNoAdminReplyLogOrErrorWhileItIsInTheRequestsHeader()
    {
        var game = await Server();
        Ips(cloudflareOn: true);  // the admin routes read the state's: this one logs to the test and has the token
        var seen = new List<string>();
        async Task Call(HttpMethod method, string path)
        {
            using var response = await game.Http.SendAsync(new HttpRequestMessage(method, "http://localhost" + path), TestContext.Current.CancellationToken);
            seen.Add($"{(int)response.StatusCode} {response.Headers} {await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)}");
        }
        cloudflare.Fail = true;
        await Call(HttpMethod.Post, "/admin/ban-ip?target=203.0.113.7&reason=x");
        await Call(HttpMethod.Get, "/admin/ban-ip");
        await Call(HttpMethod.Post, "/admin/ban-ip/sync");
        cloudflare.Fail = false;
        await Call(HttpMethod.Post, "/admin/ban-ip/sync");
        cloudflare.Fail = true;
        await Call(HttpMethod.Post, "/admin/unban-ip?target=203.0.113.7");
        await Call(HttpMethod.Post, "/admin/ban-ip?target=10.0.0.1");
        await Call(HttpMethod.Get, "/admin/status");
        Assert.Equal(7, seen.Count);
        Assert.DoesNotContain(seen, text => text.Contains(Token) || text.Contains(Zone));
        Assert.NotEmpty(logs);
        Assert.DoesNotContain(logs, line => line.Contains(Token));
        Assert.All(cloudflare.Calls, c => Assert.Equal("Bearer " + Token, c.Auth));  // it is in the header of each call, and only there
        Assert.All(cloudflare.Calls, c => Assert.DoesNotContain(Token, c.Body));

        var rules = CloudflareRules.FromCfg(new JsonObject { ["cloudflare_api_token"] = Token, ["cloudflare_zone_id"] = Zone }, new HttpClient(cloudflare))!;
        var refused = await Assert.ThrowsAsync<CloudflareError>(() => rules.CreateAsync(IPNetwork.Parse("203.0.113.7/32")));
        Assert.DoesNotContain(Token, refused.ToString());
    }

    [Fact]
    public async Task WhatAProviderOrTheNetworkWritesNeverReachesTheLogNotEvenAnEchoedAuthorizationHeader()
    {
        var ips = Ips(cloudflareOn: true);
        cloudflare.Echo = true;  // the message and the code echo "Bearer <token>"
        await ips.BanAsync("203.0.113.7", "");
        cloudflare.Echo = false;
        await ips.BanAsync("203.0.113.8", "");
        cloudflare.Drop = true;  // a transport failure whose own text holds the header
        await ips.BanAsync("203.0.113.9", "");
        await ips.UnbanAsync("203.0.113.8");
        Assert.Equal(3, logs.Count);
        Assert.DoesNotContain(logs, l => l.Contains(Token) || l.Contains("Bearer"));
        Assert.Contains("Cloudflare answered 403", logs[0]);
        Assert.All(logs.Skip(1), l => Assert.Contains("HttpRequestException", l));
        Assert.DoesNotContain("connection lost", string.Concat(logs));
    }

    [Fact]
    public async Task AnUnbanWhileTheRuleIsBeingMadeDeletesTheRuleWhenItArrivesInsteadOfLeavingItAtCloudflare()
    {
        var ips = Ips(cloudflareOn: true);
        cloudflare.HoldCreate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var ban = ips.BanAsync("203.0.113.7", "");
        await InFlight();
        var unban = ips.UnbanAsync("203.0.113.7");  // waits for its turn at Cloudflare
        cloudflare.HoldCreate.SetResult();
        Assert.True((await unban).Done);
        await ban;
        Assert.Empty(cloudflare.Rules);  // the rule that arrived is deleted by the unban, which reads Cloudflare once the create is over
        Assert.Empty(ips.List());
        Assert.False(ips.Banned("203.0.113.7"));
    }

    [Fact]
    public async Task ABanThatCloudflareMadeButNeverAnsweredIsUnbannedBeforeAnySyncAndTheRuleIsStillDeleted()
    {
        var ips = Ips(cloudflareOn: true);
        cloudflare.LoseCreate = true;
        Assert.False((await ips.BanAsync("203.0.113.7", "")).Done!.Mirrored);  // the answer was lost: no rule id here
        Assert.Single(cloudflare.Rules);
        cloudflare.LoseCreate = false;
        var (done, pending, _) = await ips.UnbanAsync("203.0.113.7");  // before any sync
        Assert.True(done && !pending);
        Assert.Empty(cloudflare.Rules);  // found by its range, not by an id
        Assert.Empty(ips.List());
    }

    [Fact]
    public async Task ABanThatCloudflareMadeButNeverAnsweredIsFoundAndUsedByTheNextTryNotMadeTwice()
    {
        var ips = Ips(cloudflareOn: true);
        cloudflare.LoseCreate = true;
        await ips.BanAsync("203.0.113.7", "");
        cloudflare.LoseCreate = false;
        Assert.Equal((0, 0, 0), await ips.SyncAsync());  // found: nothing is made or removed
        Assert.Single(cloudflare.Rules);
        Assert.True(ips.List().Single().Mirrored);
    }

    [Fact]
    public async Task ARuleDeletedByHandAtCloudflareIsMadeAgainByASyncAndAnUnknownRuleOfOursIsRemoved()
    {
        var ips = Ips(cloudflareOn: true);
        await ips.BanAsync("203.0.113.7", "");
        cloudflare.Rules.Clear();  // deleted in the dashboard: the row still has its id
        cloudflare.Rules.Add(("stray", "ip", "198.51.100.9", "server ban"));  // made by a run whose row is gone
        cloudflare.Rules.Add(("other", "ip", "198.51.100.10", "someone else's"));  // not ours: never touched
        Assert.Equal((1, 1, 0), await ips.SyncAsync());
        Assert.Equal(["198.51.100.10", "203.0.113.7"], cloudflare.Rules.Select(r => r.Value).Order());
    }

    [Fact]
    public async Task ABanAndAnUnbanOfOneRangeInAnyOrderEndAsTheLastOfThemSays()
    {
        var ips = Ips(cloudflareOn: true);
        await Task.WhenAll(Enumerable.Range(0, 6).Select(async i => { if (i % 2 == 0) await ips.BanAsync("203.0.113.7", ""); else await ips.UnbanAsync("203.0.113.7"); }));
        var banned = ips.List().Any(b => !b.Lifted);
        Assert.Equal(banned ? 1 : 0, cloudflare.Rules.Count);  // one rule if banned at the end, none if not, never two and never a stranded one
        await ips.UnbanAsync("203.0.113.7");
        Assert.Empty(cloudflare.Rules);
    }

    [Fact]
    public async Task AnIpv6RangeIsListedAndReusedWithoutAnyFilterCloudflareDoesNotTake()
    {
        var ips = Ips(cloudflareOn: true);
        Assert.True((await ips.BanAsync("2001:db8:1:2:3:4:5:6", "")).Done!.Mirrored);  // its /64
        Assert.True((await ips.BanAsync("2001:db8:1:2:3:4:5:6/128", "")).Done!.Mirrored);  // an ip6 target
        Assert.Equal(["ip6", "ip_range"], cloudflare.Rules.Select(r => r.Target).Order());
        Assert.Equal((0, 0, 0), await ips.SyncAsync());
        Assert.DoesNotContain(cloudflare.Calls, c => c.Method == HttpMethod.Get && c.Path.Contains("configuration"));
    }

    [Fact]
    public async Task ARuleOnTheSecondPageIsFoundWithTheDocumentedResultInfoAndAnUnbanDeletesIt()
    {
        var ips = state.Ips = Instance(cloudflareOn: true, perPage: 2);
        foreach (var last in new[] { 1, 2, 3 }) cloudflare.Rules.Add(($"other{last}", "ip", "198.51.100." + last, "someone else's"));  // counted in total_count, never listed by our filter
        foreach (var last in new[] { 1, 2, 3, 4, 5 }) await ips.BanAsync("203.0.113." + last, "");
        Assert.Equal(8, cloudflare.Rules.Count);
        Assert.Contains(cloudflare.Calls, c => c.Method == HttpMethod.Get && c.Path.EndsWith("/rules"));
        Assert.False((await ips.UnbanAsync("203.0.113.5")).Pending);  // the fifth rule is on page 3 of 2
        Assert.DoesNotContain(cloudflare.Rules, r => r.Value == "203.0.113.5");
        Assert.Equal((0, 0, 0), await ips.SyncAsync());  // every row found on its page: nothing made twice
        Assert.Equal(7, cloudflare.Rules.Count);
        await ips.UnbanAsync("203.0.113.3");
        await ips.UnbanAsync("203.0.113.4");  // four of ours left on two full pages: the empty third ends the list, not the zone's total of seven
        Assert.Equal((0, 0, 0), await ips.SyncAsync());
        Assert.Equal(5, cloudflare.Rules.Count);
    }

    [Fact]
    public async Task ARuleThatIsNotOursCountsInTheTotalButNeverStopsABanOrAnUnban()
    {
        var ips = Ips(cloudflareOn: true);
        cloudflare.Rules.Add(("other", "ip", "198.51.100.10", "someone else's"));  // there before the first ban: total_count 1, our list empty
        Assert.Equal((0, 0, 0), await ips.SyncAsync());
        Assert.True((await ips.BanAsync("203.0.113.7", "")).Done!.Mirrored);
        var (done, pending, error) = await ips.UnbanAsync("203.0.113.7");
        Assert.True(done && !pending && error is null);
        Assert.Empty(ips.List());
        Assert.Equal("other", Assert.Single(cloudflare.Rules).Id);
    }

    [Fact]
    public async Task AListLongerThanTheServerReadsFailsInsteadOfPassingForTheEndAndNoRowIsDropped()
    {
        var ips = state.Ips = Instance(cloudflareOn: true, perPage: 1);
        await ips.BanAsync("203.0.113.7", "");
        for (var i = 0; i < 100; i++) cloudflare.Rules.Add(($"x{i}", "ip", "198.51.100." + i, "server ban"));  // 101 rules, a page of one each: past the 100 pages read
        var (done, pending, _) = await ips.UnbanAsync("203.0.113.7");
        Assert.True(done && pending);  // the scan was incomplete: the row stays lifted, the rule is not claimed to be gone
        Assert.True(ips.List().Single().Lifted);
        Assert.Contains("longer than this server reads", string.Concat(logs));
    }

    [Fact]
    public async Task ACommandLinesBanOrUnbanOnlyWritesTheRowAndNeverCallsCloudflareTheServersPassSettlesItWithACreateInFlight()
    {
        var server = Instance(cloudflareOn: true);  // the running server
        var cli = Instance(cloudflareOn: true, server: false);  // the command line: the same database, no loop
        cloudflare.HoldCreate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var ban = server.BanAsync("203.0.113.7", "");
        await InFlight();  // the server's create
        var calls = cloudflare.Calls.Count;
        var (done, pending, _) = await cli.UnbanAsync("203.0.113.7");  // answers at once: it waits for nobody
        Assert.True(done && pending);
        Assert.Equal(calls, cloudflare.Calls.Count);
        cloudflare.HoldCreate.SetResult();
        await ban;
        Assert.Single(cloudflare.Rules);  // the rule the server made meanwhile...
        Assert.Equal((0, 1, 0), await server.TickAsync());  // ...is deleted by its next pass, which reads the row as the command line left it
        Assert.Empty(cloudflare.Rules);
        Assert.Empty(cli.List());
    }

    [Fact]
    public async Task ACommandLinesBanIsPendingAndTheServersPassMirrorsItAndAFailedPassKeepsTheErrorOnTheRowUntilTheNextOne()
    {
        var server = Instance(cloudflareOn: true);
        var cli = Instance(cloudflareOn: true, server: false);
        var (done, _) = await cli.BanAsync("203.0.113.7", "x");
        Assert.True(done!.Pending && !done.Mirrored);
        Assert.Equal("Cloudflare: pending, the running server mirrors it", done.Describe());
        Assert.Empty(cloudflare.Rules);
        Assert.True(cli.Banned("203.0.113.7"));  // the ban holds at once
        cloudflare.Fail = true;
        Assert.Equal((0, 0, 1), await server.TickAsync());
        var row = Assert.Single(cli.List());
        Assert.True(row.Pending && !row.Mirrored);
        Assert.NotNull(row.Error);
        Assert.DoesNotContain(Token, row.Error);
        Assert.StartsWith("Cloudflare: failed (", row.Describe());
        cloudflare.Fail = false;
        Assert.Equal((0, 0, 0), await server.TickAsync());  // the pass that failed backs off: nobody asked, it waits
        Assert.Empty(cloudflare.Rules);
        state.Clock = () => now + IpBans.BackoffSeconds + 1;
        Assert.Equal((1, 0, 0), await server.TickAsync());
        row = Assert.Single(cli.List());
        Assert.True(row.Mirrored && !row.Pending && row.Error is null);
        Assert.Equal("mirrored at Cloudflare", row.Describe());
        Assert.Single(cloudflare.Rules);
        Assert.Equal((0, 0, 0), await server.TickAsync(force: true));  // found, nothing made twice
    }

    [Fact]
    public async Task ACommandLinesSyncMarksEveryRowAndTheServerReconcilesTheZoneAtItsNextPass()
    {
        var server = Instance(cloudflareOn: true);
        var cli = Instance(cloudflareOn: true, server: false);
        await server.BanAsync("203.0.113.7", "");
        cloudflare.Rules.Add(("stray", "ip", "203.0.113.99", "server ban"));  // a rule of ours that no row names
        cloudflare.Rules.RemoveAll(r => r.Value == "203.0.113.7");  // and the ban's own rule deleted by hand
        Assert.Equal((0, 0, 0), await cli.SyncAsync());  // the command line marks and calls nothing
        Assert.Single(cloudflare.Rules);
        Assert.True(Assert.Single(cli.List()).Pending);
        Assert.Equal((1, 1, 0), await server.TickAsync());  // its pass reads the mark: the full reconcile
        Assert.Equal("203.0.113.7", Assert.Single(cloudflare.Rules).Value);
        Assert.False(Assert.Single(cli.List()).Pending);
    }

    [Fact]
    public async Task ARuleMissingAtCloudflareThatCannotBeMadeAgainIsNoLongerListedAsMirroredNorReportedSo()
    {
        var ips = Ips(cloudflareOn: true);
        Assert.True((await ips.BanAsync("203.0.113.7", "")).Done!.Mirrored);
        cloudflare.Rules.Clear();  // deleted by hand
        cloudflare.FailPost = true;
        Assert.Equal((0, 0, 1), await ips.SyncAsync());
        Assert.False(ips.List().Single().Mirrored);
        Assert.False((await ips.BanAsync("203.0.113.7", "again")).Done!.Mirrored);  // the stored id is stale and gone
    }

    [Theory]
    [InlineData("""{"success":true,"errors":[],"result":"none"}""")]  // no list
    [InlineData("""{"success":true,"errors":[]}""")]  // no result at all
    [InlineData("""{"success":true,"errors":[],"result":null,"result_info":{"total_count":0}}""")]
    [InlineData("""[]""")]  // not an object
    [InlineData("not json")]
    [InlineData("""{"success":"yes","result":[]}""")]  // success is no boolean
    [InlineData("""{"success":true,"result":[7]}""")]  // an item that is no object
    [InlineData("""{"success":true,"result":[{"id":5,"notes":"server ban"}]}""")]  // an id that is no text
    [InlineData("""{"success":true,"result":[{"id":"a","notes":"server ban","configuration":"x"}]}""")]  // a rule of ours with no readable configuration
    [InlineData("""{"success":true,"result":[{"id":"a","notes":"server ban","configuration":{"target":"ip","value":4}}]}""")]
    public async Task AnAnswerThatCannotBeReadIsAFailedPassNeverAnEmptyZoneSoAPendingUnbanStaysAndTheLoopGoesOn(string answer)
    {
        var server = Instance(cloudflareOn: true);
        var cli = Instance(cloudflareOn: true, server: false);
        await server.BanAsync("203.0.113.7", "");
        await cli.UnbanAsync("203.0.113.7");
        cloudflare.Raw = answer;
        var (_, _, failed) = await server.TickAsync(force: true);  // answered, not hung
        Assert.True(failed > 0);
        var row = Assert.Single(server.List());  // the row is not dropped on an answer that proves nothing
        Assert.True(row.Lifted && row.Pending && row.Error is not null);
        Assert.DoesNotContain(logs, l => l.Contains(Token));
        Assert.Single(cloudflare.Rules);
        cloudflare.Raw = null;
        Assert.Equal((0, 1, 0), await server.TickAsync(force: true));  // the loop is alive: the next pass settles it
        Assert.Empty(server.List());
        Assert.Empty(cloudflare.Rules);
    }

    [Fact]
    public async Task AnAnswerThatCannotBeReadIsAFailedBanForTheAdminRequestWaitingForItAndNotAHang()
    {
        var server = Instance(cloudflareOn: true);
        cloudflare.Raw = """{"success":true,"result":{"id":5}}""";  // a create with an id that is no text
        var (done, _) = await server.BanAsync("203.0.113.7", "").WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.True(done!.Pending && !done.Mirrored && done.Error is not null);
        Assert.True(server.Banned("203.0.113.7"));
    }

    [Fact]
    public async Task AnExceptionOfTheCallNobodyExpectedFailsTheRowWithItsTypeOnlyAndTheLoopGoesOn()
    {
        var server = Instance(cloudflareOn: true);
        cloudflare.Throw = true;
        var (done, _) = await server.BanAsync("203.0.113.7", "").WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal("InvalidOperationException", done!.Error);
        Assert.DoesNotContain(logs, l => l.Contains(Token) || l.Contains("boom"));
        cloudflare.Throw = false;
        Assert.Equal((1, 0, 0), await server.TickAsync(force: true));
        Assert.True(Assert.Single(server.List()).Mirrored);
    }

    [Fact]
    public async Task ARuleOfARangeThatMayNotBeBannedAnyMoreIsDeletedAndTheBanIsNoLongerMirrored()
    {
        var ips = Ips(cloudflareOn: true);
        await ips.BanAsync("198.51.100.0/24", "");
        Settings.TryNetwork("198.51.100.250", out var proxy);
        var later = state.Ips = Instance(cloudflareOn: true, [proxy]);  // the proxy was added to the settings since
        Assert.Equal((0, 1, 0), await later.SyncAsync());  // settled, not failed
        Assert.Empty(cloudflare.Rules);
        var row = later.List().Single();
        Assert.False(row.Mirrored || row.Pending);
        Assert.StartsWith("not mirrored (the range", row.Describe());
    }

    [Fact]
    public async Task ARangeWithATrustedProxyInItIsNeverBannedAndOneBesideItIs()
    {
        Settings.TryNetwork("198.51.100.250", out var proxy);
        var ips = Ips(cloudflareOn: false, [proxy]);
        Assert.Null((await ips.BanAsync("198.51.100.250", "")).Done);
        Assert.Null((await ips.BanAsync("198.51.100.0/24", "")).Done);  // holds it
        Assert.NotNull((await ips.BanAsync("198.51.100.251", "")).Done);
        Assert.False(ips.Banned("198.51.100.250"));
    }

    [Fact]
    public async Task AnIpv4AddressBansItselfAnIpv6AddressItsSlash64AndARangeExactlyItself()
    {
        var ips = state.Ips;
        await ips.BanAsync("203.0.113.7", "v4");
        await ips.BanAsync("2001:db8:aaaa:bbbb:1:2:3:4", "v6");
        await ips.BanAsync("198.51.100.0/24", "range");
        await ips.BanAsync("2001:db8:cccc::/48", "wide v6");

        Assert.True(ips.Banned("203.0.113.7"));
        Assert.True(ips.Banned("::ffff:203.0.113.7"));  // mapped, as the server records it
        Assert.False(ips.Banned("203.0.113.6"));  // IPv4 bans that address only
        Assert.False(ips.Banned("203.0.113.8"));
        Assert.True(ips.Banned("2001:db8:aaaa:bbbb:ffff:ffff:ffff:ffff"));  // the same /64
        Assert.True(ips.Banned("2001:db8:aaaa:bbbb::"));
        Assert.False(ips.Banned("2001:db8:aaaa:bbbc::1"));  // outside it
        Assert.False(ips.Banned("2001:db8:aaaa:bbba:ffff::1"));
        Assert.True(ips.Banned("198.51.100.0") && ips.Banned("198.51.100.255"));  // exactly the range
        Assert.False(ips.Banned("198.51.99.255") || ips.Banned("198.51.101.0"));
        Assert.True(ips.Banned("2001:db8:cccc:ffff::1"));
        Assert.False(ips.Banned("2001:db8:cccd::1"));
        Assert.False(ips.Banned(null) || ips.Banned("not an address"));
        Assert.Equal(["198.51.100.0/24", "2001:db8:aaaa:bbbb::/64", "2001:db8:cccc::/48", "203.0.113.7/32"], state.Ips.List().Select(b => b.Range).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AnUnbanOpensTheAddressAgainAndAnotherUnbanSaysItWasNotBanned()
    {
        await state.Ips.BanAsync("203.0.113.7", "why");
        Assert.True(state.Ips.Banned("203.0.113.7"));
        Assert.True((await state.Ips.UnbanAsync("203.0.113.7")).Done);
        Assert.False(state.Ips.Banned("203.0.113.7"));
        var (done, _, error) = await state.Ips.UnbanAsync("203.0.113.7");
        Assert.False(done);
        Assert.Equal("203.0.113.7/32 is not banned", error);
        Assert.Empty(state.Ips.List());
    }

    // ---- the addresses

    [Fact]
    public async Task ASignInRecordsTheAddressIpv4AndIpv6AndAFailedOneOrAPrivateOneNone()
    {
        Assert.Equal("/", Location(await SignInFrom("203.0.113.7")));
        Assert.Equal("/", Location(await SignInFrom("2001:db8:1:2::9")));
        await SignInFrom("10.0.0.5");  // behind a proxy that is not trusted, or on a LAN: no address of the player
        Assert.Equal(["2001:db8:1:2::9", "203.0.113.7"], Of(one));
        Assert.Empty(Of(two));
    }

    [Fact]
    public async Task ALaunchersSignInRecordsItsOwnAddressToo()
    {
        var code = (string)JsonNode.Parse(signIn.NewLink(Rq("POST", "/auth/link", "203.0.113.50")).Body)!["code"]!;
        var (login, _) = await BeginAndReturn("203.0.113.50", query: "link=" + code);
        Assert.Equal(["203.0.113.50"], Of(one));  // the browser's
        var confirm = signIn.Confirm(Rq("POST", "/auth/confirm", "203.0.113.50", cookie: $"hr_login={login}", body: "csrf=" + login));
        Assert.Equal(302, confirm.Status);
        var poll = signIn.PollLink(Rq("GET", "/auth/link/" + code, "198.51.100.60"));  // the launcher's, from another address
        Assert.Equal(200, poll.Status);
        Assert.Equal(["198.51.100.60", "203.0.113.50"], Of(one));
    }

    [Fact]
    public async Task ALaunchRecordsTheAddressAndRefusesABannedOneWithBanned()
    {
        var tokens = new GameTokens(state.Store, "gameserver.test");
        var cookie = Cookie(one);
        Assert.Equal(200, (await signIn.LaunchAsync(Rq("POST", "/auth/launch", "203.0.113.7", cookie: cookie), tokens)).Status);
        Assert.Equal(["203.0.113.7"], Of(one));
        await state.Ips.BanAsync("203.0.113.7", "");
        var refused = await signIn.LaunchAsync(Rq("POST", "/auth/launch", "203.0.113.7", cookie: cookie), tokens);
        Assert.Equal((403, "banned"), (refused.Status, (string)JsonNode.Parse(refused.Body)!["error"]!));
        Assert.Equal(200, (await signIn.LaunchAsync(Rq("POST", "/auth/launch", "203.0.113.8", cookie: cookie), tokens)).Status);  // another address works
        await state.Ips.UnbanAsync("203.0.113.7");
        Assert.Equal(200, (await signIn.LaunchAsync(Rq("POST", "/auth/launch", "203.0.113.7", cookie: cookie), tokens)).Status);
    }

    [Fact]
    public async Task AConnectRecordsTheAddressAndABannedAddressIsRefusedAsABannedAccountIs()
    {
        var game = await Server();
        var session = state.Store.CreateToken(one);
        Task<Reply> Connect(string ip) => game.SendAsync("POST", Gs, Replay.CONNECT, [("X-Hun-Session", session), ("X-Forwarded-For", ip)], "{}"u8.ToArray());

        Assert.Equal(200, (await Connect("203.0.113.7")).Status);
        Assert.Equal(200, (await Connect("2001:db8:7:7::1")).Status);
        Assert.Equal(["2001:db8:7:7::1", "203.0.113.7"], Of(one));

        await state.Ips.BanAsync("2001:db8:7:7::5", "");  // another address of the same /64
        var refused = await Connect("2001:db8:7:7::1");
        Assert.Equal((401, "denied"), (refused.Status, refused.Source));
        Assert.Equal(200, (await Connect("203.0.113.7")).Status);
        await state.Ips.UnbanAsync("2001:db8:7:7::5");
        Assert.Equal(200, (await Connect("2001:db8:7:7::1")).Status);
    }

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7", "203.0.113.8")]
    [InlineData("2001:db8:7:7::5", "2001:db8:7:7:abcd::1", "2001:db8:7:8::1")]  // an IPv6 ban holds its /64
    public async Task AGameTokenIssuedBeforeTheBanIsRefusedFromTheBannedAddressAsABannedAccountsIsAndWorksFromAnotherAndAfterTheUnban(string ban, string inside, string outside)
    {
        var game = await Server();
        var tokens = new GameTokens(state.Store, Gs);
        var launch = tokens.Launch(one);
        var (session, access, refresh) = ((string)launch["session"]!, (string)launch["access_token"]!, (string)launch["refresh_token"]!);
        var refreshJwt = tokens.Refresh(one, GameTokens.GameScope);
        const string Form = "application/x-www-form-urlencoded";
        // the game's routes behind a token: the heartbeat, a web API call, a game API v2 page, the JWT, the renew of the access token and of the access JWT; the source of the
        // reply when the token works and the status of the expired-token reply a banned account gets there
        var routes = new (string Name, string Ok, int Refused, Func<string, Task<Reply>> Send)[]
        {
            ("heartbeat", "state", 401, ip => game.SendAsync("POST", Gs, Replay.HEARTBEAT, [("X-Hun-Session", session), ("X-Forwarded-For", ip)], "{}"u8.ToArray())),
            ("Chat/conversations", "state", 200, ip => game.SendAsync("POST", "api.test", Replay.CHAT_CONVERSATIONS, [("Content-Type", Form), ("X-Forwarded-For", ip)], Encoding.ASCII.GetBytes("oauth_access_token=" + access))),
            ("loadouts", "state", 401, ip => game.SendAsync("GET", "apiv2.test", "/game/user/loadout", [("Authorization", "Bearer " + access), ("X-Forwarded-For", ip)])),
            ("User/jwt", "state", 401, ip => game.SendAsync("POST", Gs, Replay.JWT, [("Content-Type", "application/json"), ("X-Forwarded-For", ip)], Encoding.UTF8.GetBytes($$"""{"oauth_access_token": "{{access}}"}"""))),
            ("Oauth/token", "state", 200, ip => game.SendAsync("POST", "api.test", Replay.OAUTH_TOKEN, [("Content-Type", Form), ("X-Forwarded-For", ip)], Encoding.ASCII.GetBytes("oauth_refresh_token=" + refresh))),
            ("jwt/refresh", "auth", 401, ip => game.SendAsync("POST", "game_web.test", "/auth/jwt/refresh",
                [("Content-Type", "application/json"), ("Cookie", $"{ProtocolLiterals.RefreshCookie}={refreshJwt}"), ("X-App-Id", "client"), ("X-Forwarded-For", ip)], "{}"u8.ToArray())),
            // the photo uploader's fallback: its placeholder as the refresh token and the game's session, no JWT
            ("jwt/refresh uploader", "auth", 401, ip => game.SendAsync("POST", "game_web.test", "/auth/jwt/refresh",
                [("Content-Type", "application/json"), ("Cookie", $"{ProtocolLiterals.RefreshCookie}=refresh_token"), ("X-App-Id", "client"), ("X-Hun-Session", session), ("X-Forwarded-For", ip)], "{}"u8.ToArray())),
        };
        async Task Expect(string ip, bool refused)
        {
            foreach (var (name, ok, status, send) in routes)
            {
                var reply = await send(ip);
                Assert.Equal((name, refused ? "denied" : ok), (name, reply.Source));
                if (refused) Assert.Equal((name, status), (name, reply.Status));
            }
        }

        await Expect(inside, refused: false);
        await state.Ips.BanAsync(ban, "");
        await Expect(inside, refused: true);
        await Expect(outside, refused: false);  // the same tokens from another address
        await state.Ips.UnbanAsync(ban);
        await Expect(inside, refused: false);
    }

    [Fact]
    public async Task ASignedInWebsiteRequestRecordsTheAddressAndASecondOneOnlyMovesLastSeenAfterTheInterval()
    {
        var game = await Server();
        var cookie = ("Cookie", Cookie(one));
        Task<Reply> Me(string ip) => game.SendAsync("GET", Web, "/auth/me", [cookie, ("X-Forwarded-For", ip)]);

        Assert.Equal(200, (await Me("2001:db8:9::1")).Status);
        Assert.Equal(200, (await Me("203.0.113.7")).Status);
        var first = state.Store.AddressesOf(one).Single(a => a.Ip == "203.0.113.7");
        Assert.Equal((first.First, first.Last), ((long)now, (long)now));
        Assert.Equal(["2001:db8:9::1", "203.0.113.7"], Of(one));

        now += 60;  // inside the interval: nothing is written
        await Me("203.0.113.7");
        Assert.Equal((first.First, first.Last), state.Store.AddressesOf(one).Where(a => a.Ip == "203.0.113.7").Select(a => (a.First, a.Last)).Single());

        now += IpBans.SeenEvery;  // past it: the same row, last seen moved, first seen kept
        await Me("203.0.113.7");
        var again = state.Store.AddressesOf(one).Single(a => a.Ip == "203.0.113.7");
        Assert.Equal((first.First, (long)now), (again.First, again.Last));
        Assert.Equal(2, state.Store.AddressesOf(one).Count);  // one row per account and address
        await game.SendAsync("GET", Web, "/auth/me", [("X-Forwarded-For", "198.51.100.1")]);  // no session: no account to record it for
        Assert.Empty(Of(two));
    }

    [Fact]
    public async Task ASignedInRequestFromABannedAddressSignsThePlayerOutForGood()
    {
        var game = await Server();
        var cookie = ("Cookie", Cookie(one));
        Task<Reply> Me(string ip) => game.SendAsync("GET", Web, "/auth/me", [cookie, ("X-Forwarded-For", ip)]);
        Assert.Equal(200, (await Me("203.0.113.7")).Status);
        await state.Ips.BanAsync("203.0.113.0/24", "");
        Assert.Equal(401, (await Me("203.0.113.9")).Status);
        Assert.Equal(401, (await Me("198.51.100.1")).Status);  // the session is gone, whatever the address
    }

    // ---- sign-in

    [Fact]
    public async Task ABannedAddressGetsTheBannedPageAtSignInWithAnySteamIdAndAnUnbanLetsItIn()
    {
        await state.Ips.BanAsync("2001:db8:5:5::1", "evader");
        var (login, refused) = await BeginAndReturn("2001:db8:5:5::77");  // the same /64
        Assert.Equal("/signin/problem?reason=banned", Location(refused));
        Assert.Empty(Of(one));
        var pending = signIn.Pending(new Req("GET", Web, "/auth/pending", "", k => k == "X-Requested-With" ? "XMLHttpRequest" : k == "Cookie" ? $"hr_login={login}" : null, [], true));
        Assert.Equal(("banned", ""), (((string)JsonNode.Parse(pending.Body)!["step"]!), (string)JsonNode.Parse(pending.Body)!["reason"]!));  // no reason: the ban is of the network
        Assert.Single(logs);
        Assert.StartsWith("banned sign-in ", logs[0]);
        Assert.EndsWith($"steam {Steam1} account {one} route web address ban", logs[0]);
        Assert.DoesNotContain("2001:db8", logs[0]);  // never the address
        Assert.Equal("/signin/problem?reason=banned", Location(await SignInFrom("2001:db8:5:5::88", "99999999999999993")));  // a new Steam id too

        Assert.Equal("/", Location(await SignInFrom("2001:db8:5:6::1")));  // outside the /64
        await state.Ips.UnbanAsync("2001:db8:5:5::1");
        Assert.Equal("/", Location(await SignInFrom("2001:db8:5:5::77")));
    }

    [Fact]
    public async Task ABanRowEditedByHandIntoNoRangeIsSkippedSoSignInWorksAndTheOtherBansHold()
    {
        using (var con = state.Store.Open()) con.Exec("INSERT INTO banned_ips (cidr, ts, reason) VALUES ('not a range', 1, '')");
        await state.Ips.BanAsync("203.0.113.7", "");
        Assert.Equal("/", Location(await SignInFrom("198.51.100.1")));  // not a lock-out for everyone
        Assert.Equal("/signin/problem?reason=banned", Location(await SignInFrom("203.0.113.7")));
        Assert.Contains(logs, l => l.StartsWith("ip ban: 1 ban row(s) whose cidr is no range skipped") && !l.Contains("not a range"));
        Assert.Equal(["203.0.113.7/32", "not a range"], state.Ips.List().Select(b => b.Range).Order());  // the operator sees it to fix it
    }

    [Fact]
    public async Task ABannedAddressOfTheLauncherIsRefusedAtTheExchange()
    {
        await state.Ips.BanAsync("203.0.113.7", "");
        var code = (string)JsonNode.Parse(signIn.NewLink(Rq("POST", "/auth/link", "198.51.100.1")).Body)!["code"]!;
        var (login, _) = await BeginAndReturn("198.51.100.1", query: "link=" + code);
        signIn.Confirm(Rq("POST", "/auth/confirm", "198.51.100.1", cookie: $"hr_login={login}", body: "csrf=" + login));
        var poll = signIn.PollLink(Rq("GET", "/auth/link/" + code, "203.0.113.7"));  // the launcher is on the banned address
        Assert.Equal((403, "banned"), (poll.Status, (string)JsonNode.Parse(poll.Body)!["status"]!));
        Assert.DoesNotContain("203.0.113.7", Of(one));
    }

    [Fact]
    public async Task ARefusedSignInOfABannedAddressGoesNoFurtherAtTheNameStepForANewAccountAndABanBetweenTheStepsStopsIt()
    {
        const string Newcomer = "99999999999999993";
        await state.Ips.BanAsync("203.0.113.7", "");
        var (login, refused) = await BeginAndReturn("203.0.113.7", Newcomer);  // refused at Steam's return
        Assert.Equal("/signin/problem?reason=banned", Location(refused));
        var form = signIn.ChooseHandle(Rq("POST", "/auth/handle", "198.51.100.1", cookie: $"hr_login={login}", body: $"csrf={login}&handle=Newcomer"));  // the same login, from an address that is not banned
        Assert.Equal("/signin/problem?reason=banned", Location(form));
        Assert.Null(state.Store.AccountBySteam(Newcomer));

        var (second, back) = await BeginAndReturn("198.51.100.2", Newcomer);  // not banned: on to the name
        Assert.Equal("/signin/handle", Location(back));
        await state.Ips.BanAsync("198.51.100.2", "");  // banned between the steps
        var late = signIn.ChooseHandle(Rq("POST", "/auth/handle", "198.51.100.2", cookie: $"hr_login={second}", body: $"csrf={second}&handle=Newcomer"));
        Assert.Equal("/signin/problem?reason=banned", Location(late));
        Assert.Null(state.Store.AccountBySteam(Newcomer));
    }

    [Fact]
    public async Task ARefusedSignInOfAKnownAccountGetsNoSessionFromTheNameStepEither()
    {
        await state.Ips.BanAsync("203.0.113.7", "");
        var (login, refused) = await BeginAndReturn("203.0.113.7", Steam1);
        Assert.Equal("/signin/problem?reason=banned", Location(refused));
        var form = signIn.ChooseHandle(Rq("POST", "/auth/handle", "198.51.100.1", cookie: $"hr_login={login}", body: $"csrf={login}&handle=anything"));
        Assert.Equal("/signin/problem?reason=banned", Location(form));
        Assert.DoesNotContain(form.Headers, h => h.Name == "Set-Cookie" && h.Value.StartsWith("hr_session="));
        Assert.Empty(Of(one));
    }

    [Fact]
    public async Task AnAddressBannedBetweenSteamsReturnAndTheLaunchersConfirmationIsRefusedAtTheConfirmation()
    {
        var code = (string)JsonNode.Parse(signIn.NewLink(Rq("POST", "/auth/link", "198.51.100.1")).Body)!["code"]!;
        var (login, _) = await BeginAndReturn("198.51.100.1", query: "link=" + code);
        await state.Ips.BanAsync("198.51.100.1", "");
        var confirm = signIn.Confirm(Rq("POST", "/auth/confirm", "198.51.100.1", cookie: $"hr_login={login}", body: "csrf=" + login));
        Assert.Equal("/signin/problem?reason=banned", Location(confirm));
        var again = signIn.Confirm(Rq("POST", "/auth/confirm", "203.0.113.50", cookie: $"hr_login={login}", body: "csrf=" + login));  // the same login from an allowed address
        Assert.Equal("/signin/problem?reason=banned", Location(again));
        Assert.Equal(200, signIn.PollLink(Rq("GET", "/auth/link/" + code, "203.0.113.50")).Status);  // still pending: nobody was confirmed
        Assert.Contains("pending", Encoding.UTF8.GetString(signIn.PollLink(Rq("GET", "/auth/link/" + code, "203.0.113.50")).Body));
    }

    [Fact]
    public async Task ARequestFromABannedAddressGoesOnWithoutTheSessionWhateverTheMemoryAndTheDatabaseSay()
    {
        var game = await Server();
        var session = Cookie(one);
        await state.Ips.BanAsync("203.0.113.0/24", "");
        Task<Reply> Me() => game.SendAsync("GET", Web, "/auth/me", [("Cookie", session), ("X-Forwarded-For", "203.0.113.7")]);
        Assert.Equal(401, (await Me()).Status);  // ends the session and remembers it
        using (var con = state.Store.Open())  // a parallel request's view: the session row is there again, the memory says "ended"
            con.Exec("INSERT INTO web_sessions (hash, account_id, expires_ts) VALUES (?, ?, ?)", Store.Hash(session["hr_session=".Length..]), one, Store.Now() + 1000);
        Assert.Equal(401, (await Me()).Status);  // it never reaches the endpoint with the session
    }

    // ---- retention

    [Fact]
    public void AnAddressOlderThan13DaysIsClearedByThePurgeAndTheNewerStays()
    {
        var seen = state.Ips;
        seen.Seen(one, "203.0.113.7");
        now += 12 * Day;
        seen.Seen(one, "203.0.113.8");
        now += 2 * Day;  // the first is 14 days old, the second 2
        state.Store.ClearOldIps((long)now);
        Assert.Equal(["203.0.113.8"], Of(one));
        now += 12 * Day;
        state.Store.ClearOldIps((long)now);
        Assert.Empty(Of(one));
    }

    [Fact]
    public void TheAddressesOfABannedAccountStayWhileItsBanLastsAndTheNextPurgeAfterTheUnbanClearsThem()
    {
        state.Ips.Seen(one, "203.0.113.7");
        using (var con = state.Store.Open(one))
            con.Exec("INSERT INTO expeditions (account_id, start_ts, ip) VALUES ($a, ?, '203.0.113.7')", (long)now);
        state.Ips.Seen(two, "203.0.113.9");
        AdminApi.Ban(state, "one", "r");
        now += 40 * Day;
        state.Store.ClearOldIps((long)now);
        Assert.Equal(["203.0.113.7"], Of(one));  // kept: its ban lasts
        Assert.Empty(Of(two));  // not banned: cleared
        using (var con = state.Store.Open(one))
            Assert.Equal("203.0.113.7", con.Scalar("SELECT ip FROM expeditions WHERE account_id = $a"));  // the hunt's address too

        AdminApi.Unban(state, Steam1);
        state.Store.ClearOldIps((long)now);
        Assert.Empty(Of(one));
        using (var con = state.Store.Open(one))
            Assert.Equal(DBNull.Value, con.Scalar("SELECT ip FROM expeditions WHERE account_id = $a"));
    }

    [Fact]
    public void TheAddressesOfAHeldAccountStayWhileTheHoldLastsAndTheNextPurgeAfterTheUnholdClearsThem()
    {
        state.Ips.Seen(one, "203.0.113.7");
        using (var con = state.Store.Open(one))
            con.Exec("INSERT INTO expeditions (account_id, start_ts, ip) VALUES ($a, ?, '203.0.113.7')", (long)now);
        state.Ips.Seen(two, "203.0.113.9");
        state.Store.HoldAccount(Steam1, "r");
        now += 40 * Day;
        state.Store.ClearOldIps((long)now);
        Assert.Equal(["203.0.113.7"], Of(one));  // kept: held now
        Assert.Empty(Of(two));  // neither held nor banned: cleared as before
        using (var con = state.Store.Open(one))
            Assert.Equal("203.0.113.7", con.Scalar("SELECT ip FROM expeditions WHERE account_id = $a"));  // the hunt's address too

        Assert.True(state.Store.UnholdAccount(Steam1));
        state.Store.ClearOldIps((long)now);
        Assert.Empty(Of(one));
        using (var con = state.Store.Open(one))
            Assert.Equal(DBNull.Value, con.Scalar("SELECT ip FROM expeditions WHERE account_id = $a"));
    }

    [Fact]
    public void DeletingAnAccountRemovesItsAddressesExceptForAnActiveBanThatTheNextPurgeAfterTheUnbanClears()
    {
        state.Ips.Seen(one, "203.0.113.7");
        state.Ips.Seen(two, "203.0.113.9");
        state.Store.DeleteAccount(two);
        Assert.Empty(Of(two));  // not banned: gone with the account

        AdminApi.Ban(state, Steam1, "r");
        state.Store.DeleteAccount(one);  // the ban stays when the account goes, so do its addresses, kept apart from the user id (a restore may take it)
        Assert.Empty(Of(one));
        Assert.Equal(["203.0.113.7"], Of(-one));
        now += 40 * Day;
        state.Store.ClearOldIps((long)now);
        Assert.Equal(["203.0.113.7"], Of(-one));
        AdminApi.Unban(state, Steam1);
        state.Store.ClearOldIps((long)now);
        Assert.Empty(Of(-one));
    }

    [Fact]
    public async Task TheAddressesKeptForADeletedAccountsShortBanGoAtTheFirstPurgeAfterTheBanEndsWhateverTheirAge()
    {
        state.Ips.Seen(one, "203.0.113.7");
        await AdminApi.BanAsync(state, "one", "r", withIps: false);
        state.Store.DeleteAccount(one);
        now += Day;  // a one-day ban: the evidence is a day old
        state.Store.ClearOldIps((long)now);
        Assert.Equal(["203.0.113.7"], Of(-one));  // the ban lasts
        AdminApi.Unban(state, Steam1);
        state.Store.ClearOldIps((long)now);  // the first purge after
        Assert.Empty(Of(-one));
        using var con = state.Store.Open();
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM account_ips WHERE account_id < 0"));
    }

    [Fact]
    public async Task BanWithIpsOfADeletedAccountsSteamIdReachesTheRowsItsEarlierBanKept()
    {
        state.Ips.Seen(one, "203.0.113.7");
        await AdminApi.BanAsync(state, "one", "r", withIps: false);
        state.Store.DeleteAccount(one);
        var (done, _, _) = await AdminApi.BanAsync(state, Steam1, "again", withIps: true);
        Assert.Null(done!.Account);
        Assert.Equal(["203.0.113.7/32"], done.Addresses!.Banned.Select(b => b.Range));
        Assert.True(state.Ips.Banned("203.0.113.7"));
    }

    [Fact]
    public void TheMemoriesNeverHoldMoreThanTheirCapAFullOneStopsRememberingAndASweepFreesRoom()
    {
        long clock = 1_000_000;
        var ips = new IpBans(state.Store, [], null, () => clock) { Cap = 50 };
        for (var i = 0; i < 200; i++) ips.WebRequest("unknown-" + i, "203.0.113." + (i % 250));  // unknown cookies, public addresses: each is one read
        Assert.True(ips.Remembered <= 100, "two memories of 50: " + ips.Remembered);
        clock += IpBans.SeenEvery;
        ips.WebRequest("a-new-cookie", "198.51.100.1");  // the next call sweeps what is five minutes old
        Assert.True(ips.Remembered <= 2, "after the sweep: " + ips.Remembered);
    }

    [Fact]
    public async Task AnAccountThatTakesTheUserIdOfADeletedBannedOneInheritsNoAddressAndNoSteamId()
    {
        state.Ips.Seen(one, "203.0.113.7");
        await AdminApi.BanAsync(state, "one", "r", withIps: false);
        state.Store.DeleteAccount(one);
        state.CreateAccount(one, "newcomer", "99999999999999994");  // a restore gave a stranger the same user id
        Assert.Empty(Of(one));
        Assert.Empty(state.Ips.List().SelectMany(b => b.Accounts));
        var (done, _, _) = await AdminApi.BanAsync(state, "99999999999999994", "r", withIps: true);
        Assert.Empty(done!.Addresses!.Banned);  // nothing of the earlier owner is banned with the newcomer
        now += IpBans.SeenEvery;  // the memory of the earlier write has expired
        state.Ips.Seen(one, "203.0.113.7");  // the newcomer's own use of the same address is its own row
        Assert.Equal(["203.0.113.7"], Of(one));
        Assert.Equal(["203.0.113.7"], Of(-one));
        using var con = state.Store.Open();
        Assert.Equal(["99999999999999994", Steam1], con.Rows("SELECT steam_id64 FROM account_ips ORDER BY account_id DESC").Select(r => (string)r[0]).ToList());
    }

    [Fact]
    public void ARequestThatReadItsSessionBeforeTheAccountWasDeletedMakesNoRowForItAfterwards()
    {
        state.Store.DeleteAccount(two);
        state.Ips.Seen(two, "203.0.113.9");
        Assert.Empty(Of(two));
        using var con = state.Store.Open();
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM account_ips WHERE ip = '203.0.113.9'"));
    }

    [Fact]
    public void ARestoreThatGivesTheAccountAnotherUserIdTakesItsAddressesAlong()
    {
        state.Ips.Seen(one, "203.0.113.7");
        using (var con = state.Store.Open(one))
        {
            con.Begin();
            Restorer.Adopt(con, one, 4_000_000_001);
            con.Commit();
        }
        Assert.Empty(Of(one));
        Assert.Equal(["203.0.113.7"], Of(4_000_000_001));
    }

    // ---- ban <account> --with-ips

    [Fact]
    public async Task BanWithIpsBansTheSteamIdAndEveryStoredAddressOfTheAccount()
    {
        state.Ips.Seen(one, "203.0.113.7");
        state.Ips.Seen(one, "2001:db8:1:2:3:4:5:6");
        state.Ips.Seen(two, "198.51.100.9");  // another player's
        using (var con = state.Store.Open(one))
        {
            con.Exec("INSERT INTO expeditions (account_id, start_ts, ip) VALUES ($a, ?, '203.0.113.99')", (long)now);  // a hunt from before the record
            con.Exec("INSERT INTO expeditions (account_id, start_ts, ip) VALUES ($a, ?, '10.1.2.3')", (long)now);  // a LAN host: may not be banned
        }
        var (done, status, _) = await AdminApi.BanAsync(state, "one", "evader", withIps: true);
        Assert.Equal(200, status);
        Assert.Equal((Steam1, one), (done!.Steam, done.Account));
        Assert.True(state.Store.IsBanned(Steam1));
        Assert.Equal(["2001:db8:1:2::/64", "203.0.113.7/32", "203.0.113.99/32"], done.Addresses!.Banned.Select(b => b.Range).Order().ToList());
        Assert.Single(done.Addresses.Skipped);
        Assert.Contains("10.1.2.3/32", done.Addresses.Skipped[0]);
        Assert.True(state.Ips.Banned("2001:db8:1:2:ffff::1"));  // the /64
        Assert.True(state.Ips.Banned("203.0.113.99"));
        Assert.False(state.Ips.Banned("198.51.100.9"));
        Assert.False(state.Ips.Banned("203.0.113.8"));
        Assert.Equal([one], state.Ips.List().Single(b => b.Range == "203.0.113.99/32").Accounts);  // the account of a hunt-only address is listed too

        var (without, _, _) = await AdminApi.BanAsync(state, "two", "", withIps: false);  // without the flag: the Steam id only
        Assert.Null(without!.Addresses);
        Assert.False(state.Ips.Banned("198.51.100.9"));
    }

    [Fact]
    public void ThePreviewNamesTheAccountsASharedAddressHoldsBeforeAnythingIsBanned()
    {
        state.Ips.Seen(one, "2001:db8:1:2:3:4:5:6");
        state.Ips.Seen(two, "203.0.113.7");
        using (var con = state.Store.Open(two)) con.Exec("INSERT INTO expeditions (account_id, start_ts, ip) VALUES ($a, ?, '2001:db8:1:2:ffff::1')", (long)now);  // a hunt in the same /64
        Assert.Equal($"2001:db8:1:2::/64 {one},{two} ", Preview("2001:db8:1:2::9"));  // an unbanned IPv6 address: its /64, both accounts
        Assert.Equal($"203.0.113.7/32 {two} ", Preview("203.0.113.7"));
        Assert.Equal($"203.0.113.0/24 {two} ", Preview("203.0.113.0/24"));
        Assert.Equal("198.51.100.9/32  ", Preview("198.51.100.9"));
        Assert.Equal("10.0.0.1/32  holds a private, loopback, link-local or shared address", Preview("10.0.0.1"));
        Assert.Null(state.Ips.Preview("nobody").Done);
        Assert.Empty(state.Ips.List());  // nothing was banned
        Assert.False(state.Ips.Banned("203.0.113.7"));

        string Preview(string target) => state.Ips.Preview(target).Done is { } p ? $"{p.Range} {string.Join(',', p.Accounts)} {p.Refusal}" : "none";
    }

    // ---- Cloudflare

    [Fact]
    public async Task WithTokenAndZoneABanCreatesTheRuleAndAnUnbanDeletesIt()
    {
        var ips = Ips(cloudflareOn: true);
        var (v4, _) = await ips.BanAsync("203.0.113.7", "private reason");
        var (v6, _) = await ips.BanAsync("2001:db8:1:2:3:4:5:6", "");
        var (range, _) = await ips.BanAsync("198.51.100.0/24", "");
        Assert.All([v4!, v6!, range!], b => Assert.True(b.Mirrored));
        Assert.All(cloudflare.Calls.Where(c => c.Method == HttpMethod.Post), c => Assert.Equal(("POST", $"/client/v4/zones/{Zone}/firewall/access_rules/rules", "Bearer " + Token), (c.Method.Method, c.Path, c.Auth)));
        Assert.All(cloudflare.Calls.Where(c => c.Method == HttpMethod.Get), c => Assert.Equal($"/client/v4/zones/{Zone}/firewall/access_rules/rules", c.Path));  // the lookup before each create
        var bodies = cloudflare.Calls.Where(c => c.Method == HttpMethod.Post).Select(c => JsonNode.Parse(c.Body)!).ToList();
        Assert.Equal(["block ip 203.0.113.7", "block ip_range 2001:db8:1:2::/64", "block ip_range 198.51.100.0/24"],
            bodies.Select(b => $"{b["mode"]} {b["configuration"]!["target"]} {b["configuration"]!["value"]}"));
        Assert.DoesNotContain("private reason", string.Concat(cloudflare.Calls.Select(c => c.Body)));  // the reason stays here
        Assert.All(ips.List(), b => Assert.True(b.Mirrored));

        cloudflare.Calls.Clear();
        Assert.False((await ips.UnbanAsync("203.0.113.7")).Pending);
        var call = Assert.Single(cloudflare.Calls, c => c.Method == HttpMethod.Delete);  // after the list that finds it
        Assert.Equal(("DELETE", $"/client/v4/zones/{Zone}/firewall/access_rules/rules/rule1"), (call.Method.Method, call.Path));
        Assert.DoesNotContain(ips.List(), b => b.Range == "203.0.113.7/32");
    }

    [Fact]
    public async Task AnIpv6HostRangeAndASingleIpv6AddressGoToCloudflareAsItsTwoTargets()
    {
        var ips = Ips(cloudflareOn: true);
        await ips.BanAsync("2001:db8:1:2:3:4:5:6/128", "");
        var rule = JsonNode.Parse(cloudflare.Calls.First(c => c.Method == HttpMethod.Post).Body)!["configuration"]!;
        Assert.Equal("ip6 2001:db8:1:2:3:4:5:6", $"{rule["target"]} {rule["value"]}");
    }

    [Fact]
    public async Task WithoutTokenAndZoneNothingIsCalledAndTheServerBanHoldsListedAsNotMirrored()
    {
        var ips = Ips(cloudflareOn: false);
        var (done, _) = await ips.BanAsync("203.0.113.7", "");
        Assert.False(done!.Mirrored);
        Assert.True(ips.Banned("203.0.113.7"));
        Assert.False(ips.List().Single().Mirrored);
        Assert.True((await ips.UnbanAsync("203.0.113.7")).Done);
        Assert.Empty(cloudflare.Calls);
        var e = await Assert.ThrowsAsync<InvalidOperationException>(ips.SyncAsync);
        Assert.Contains("cloudflare_api_token", e.Message);
        Assert.Empty(cloudflare.Calls);
    }

    [Fact]
    public async Task ARefusedRuleIsLoggedWithoutTheTokenTheBanHoldsAndASyncMakesTheRuleLater()
    {
        var ips = Ips(cloudflareOn: true);
        cloudflare.Fail = true;
        var (done, _) = await ips.BanAsync("203.0.113.7", "");
        Assert.False(done!.Mirrored);
        Assert.True(ips.Banned("203.0.113.7"));  // the server ban holds
        Assert.False(ips.List().Single().Mirrored);  // and says so
        var line = Assert.Single(logs);
        Assert.Contains("203.0.113.7/32", line);
        Assert.Contains("Cloudflare answered 403 (code 10000)", line);
        Assert.DoesNotContain(Token, line);

        Assert.Equal((0, 0, 1), await ips.SyncAsync());  // still refused
        cloudflare.Fail = false;
        Assert.Equal((1, 0, 0), await ips.SyncAsync());
        Assert.True(ips.List().Single().Mirrored);
        Assert.Equal((0, 0, 0), await ips.SyncAsync());  // nothing left to do
        Assert.DoesNotContain(logs, l => l.Contains(Token));
    }

    [Fact]
    public async Task ARuleThatCouldNotBeDeletedIsListedAsLiftedUntilASyncRemovesIt()
    {
        var ips = Ips(cloudflareOn: true);
        await ips.BanAsync("203.0.113.7", "");
        cloudflare.Fail = true;
        var (done, pending, _) = await ips.UnbanAsync("203.0.113.7");
        Assert.True(done && pending);
        Assert.False(ips.Banned("203.0.113.7"));  // the server's ban is lifted anyway
        Assert.True(ips.List().Single().Lifted);
        cloudflare.Fail = false;
        Assert.Equal((0, 1, 0), await ips.SyncAsync());
        Assert.Empty(ips.List());
        // banning it again while its rule is still there reuses the rule
        await ips.BanAsync("203.0.113.8", "");
        cloudflare.Fail = true;
        await ips.UnbanAsync("203.0.113.8");
        cloudflare.Fail = false;
        cloudflare.Calls.Clear();
        Assert.True((await ips.BanAsync("203.0.113.8", "")).Done!.Mirrored);
        Assert.DoesNotContain(cloudflare.Calls, c => c.Method == HttpMethod.Post);  // the rule is still there: it is the ban's again
    }

    [Fact]
    public async Task ARangeCloudflareHasNoRuleForIsNotMirroredAndNotCalled()
    {
        var ips = Ips(cloudflareOn: true);
        Assert.False((await ips.BanAsync("198.51.96.0/20", "")).Done!.Mirrored);
        Assert.DoesNotContain(cloudflare.Calls, c => c.Method == HttpMethod.Post);
        Assert.Contains("not mirrored at Cloudflare, Cloudflare has no rule for this range", Assert.Single(logs));
        Assert.True(ips.Banned("198.51.100.1"));
    }

    [Fact]
    public async Task ARangeCloudflareCanNeverMirrorIsSettledNotFailedSoLaterPassesCallNothingAndLogNothing()
    {
        var server = Instance(cloudflareOn: true);
        await Instance(cloudflareOn: true, server: false).BanAsync("198.51.96.0/20", "");
        Assert.Equal((0, 0, 0), await server.TickAsync(force: true));  // the first pass: reasoned once
        var row = Assert.Single(server.List());
        Assert.False(row.Pending || row.Mirrored);
        Assert.StartsWith("not mirrored (Cloudflare has no rule for this range", row.Describe());
        var (calls, lines) = (cloudflare.Calls.Count, logs.Count);
        Assert.Equal((0, 0, 0), await server.TickAsync());  // nothing waits: no call
        Assert.Equal(calls, cloudflare.Calls.Count);
        Assert.Equal((0, 0, 0), await server.TickAsync(force: true));  // a full pass reads the zone and settles it again, quietly and with no failure
        Assert.Equal(lines, logs.Count);
        calls = cloudflare.Calls.Count;
        Assert.Equal((0, 0, 0), await server.TickAsync());  // and it does not keep the passes full or backed off: no listing again
        Assert.Equal(calls, cloudflare.Calls.Count);
    }

    [Fact]
    public async Task TheTimersTicksAreDroppedWhileAPassRunsInsteadOfQueuingUp()
    {
        await Instance(cloudflareOn: true, server: false).BanAsync("203.0.113.7", "");  // waits for the server
        cloudflare.HoldCreate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Instance(cloudflareOn: true);  // its timer is an hour: the test ticks
        var pass = server.Tick();
        Assert.NotNull(pass);
        await InFlight();  // the tick's pass is in its create
        for (var i = 0; i < 3; i++) Assert.Null(server.Tick());  // ticks meanwhile are dropped, not queued
        Assert.Equal(3, server.SkippedTicks);
        cloudflare.HoldCreate.SetResult();
        Assert.Equal((1, 0, 0), await pass);
        Assert.False(server.List().Single().Pending);
        Assert.Single(cloudflare.Rules);
        Assert.Equal((0, 0, 0), await server.Tick()!);  // the pass is over: the next tick runs again
        Assert.Equal(3, server.SkippedTicks);
    }

    /// <summary>Waits until a create reaches the fake Cloudflare (held there by <see cref="FakeCloudflare.HoldCreate"/>); the limit only keeps a broken test from hanging.</summary>
    Task InFlight() => cloudflare.CreateStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

    // ---- the admin API and what it shows

    [Fact]
    public async Task TheAdminApiBansListsSyncsAndUnbansAndNeverReturnsTheToken()
    {
        var game = await Server();
        var http = game.Http;
        var banned = await http.PostAsync("http://localhost/admin/ban-ip?target=203.0.113.7&reason=leak", null);
        Assert.Equal(HttpStatusCode.OK, banned.StatusCode);
        Assert.Equal("""{"range":"203.0.113.7/32","mirrored":false,"pending":false}""", await banned.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync("http://localhost/admin/ban-ip?target=10.0.0.1", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync("http://localhost/admin/ban-ip?target=nobody", null)).StatusCode);
        var list = await http.GetStringAsync("http://localhost/admin/ban-ip");
        Assert.Contains("\"range\":\"203.0.113.7/32\"", list);
        Assert.Contains("\"reason\":\"leak\"", list);
        Assert.Equal("""{"range":"2001:db8:5::/64","accounts":[]}""", await http.GetStringAsync("http://localhost/admin/ban-ip/preview?target=2001:db8:5::1"));
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync("http://localhost/admin/ban-ip/preview?target=nobody")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsync("http://localhost/admin/ban-ip/sync", null)).StatusCode);  // no Cloudflare settings
        var lifted = await http.PostAsync("http://localhost/admin/unban-ip?target=203.0.113.7", null);
        Assert.Equal("""{"range":"203.0.113.7/32","pending":false}""", await lifted.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync("http://localhost/admin/unban-ip?target=203.0.113.7", null)).StatusCode);

        var withIps = await http.PostAsync($"http://localhost/admin/ban?who={Steam2}&withIps=true", null);  // its account has no address yet: nothing more to ban
        Assert.Equal($$$"""{"steam":"{{{Steam2}}}","account":{{{two}}},"addresses":{"banned":[],"skipped":[]}}""", await withIps.Content.ReadAsStringAsync());
        var plain = await http.PostAsync($"http://localhost/admin/ban?who={Steam1}", null);  // without withIps the reply is as before
        Assert.Equal($$$"""{"steam":"{{{Steam1}}}","account":{{{one}}}}""", await plain.Content.ReadAsStringAsync());
    }

    [Fact]
    public void ReviewDiagnosticsListsTheAddressesOfTheAccount()
    {
        state.Ips.Seen(one, "203.0.113.7");
        now += 100;
        state.Ips.Seen(one, "2001:db8::1");
        var lines = Diagnostics.Of(state.Store, one, (long)now).Lines().ToList();
        var at = lines.FindIndex(l => l.StartsWith("addresses of the account"));
        Assert.Equal(2, lines.Count - at - 1);
        Assert.EndsWith(": 2", lines[at]);
        Assert.StartsWith("  2001:db8::1\tfirst ", lines[at + 1]);
        Assert.StartsWith("  203.0.113.7\tfirst ", lines[at + 2]);
    }

    [Fact]
    public void TheCloudflareSettingsComeTogetherAndTheZoneIs32HexDigits()
    {
        var dir = Directory.CreateTempSubdirectory("cfsettings").FullName;
        try
        {
            JsonObject Minimal()
            {
                var o = new JsonObject();
                foreach (var k in Replay.HostKeys) o[k] = k[..^"_host".Length] + ".test";
                o["install_dir"] = "game-copy";
                o["listeners"] = new JsonArray(new JsonObject { ["address"] = "127.0.0.1", ["port"] = 80 });
                return o;
            }
            Settings Load(JsonObject o)
            {
                var file = Path.Combine(dir, "settings.json");
                File.WriteAllText(file, o.ToJsonString());
                return Settings.Load(file);
            }
            Assert.Null(Load(Minimal()).Cfg["cloudflare_api_token"]);
            var both = Minimal();
            (both["cloudflare_api_token"], both["cloudflare_zone_id"]) = (Token, Zone);
            Assert.Equal((Token, Zone), ((string?)Load(both).Cfg["cloudflare_api_token"], (string?)Load(both).Cfg["cloudflare_zone_id"]));
            var only = Minimal();
            only["cloudflare_api_token"] = Token;
            Assert.Throws<InvalidDataException>(() => Load(only));
            var bad = Minimal();
            (bad["cloudflare_api_token"], bad["cloudflare_zone_id"]) = (Token, "not-a-zone");
            Assert.Throws<InvalidDataException>(() => Load(bad));
        }
        finally { Directory.Delete(dir, true); }
    }
}
