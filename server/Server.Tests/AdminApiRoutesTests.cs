using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The admin API on a server with player state and on one without: what every route answers when there is no state, no such account, no community server, and the routes the first tests do not reach.</summary>
[Trait("Category", "Integration")]
public class AdminApiRoutesTests : IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));

    readonly string tmp = Directory.CreateTempSubdirectory("adminroutes").FullName;
    State state = null!;
    Loopback server = null!, stateless = null!;
    Replay.Game game = null!;

    public async ValueTask InitializeAsync()
    {
        state = new State(Path.Combine(tmp, "state.db"), Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES);
        state.Clock = () => 1_800_000_000;
        server = await Loopback.StartAsync(game = new Replay.Game(Cfg, state, tmp), tmp);
        Directory.CreateDirectory(Path.Combine(tmp, "none"));
        stateless = await Loopback.StartAsync(new Replay.Game(Cfg, null, Path.Combine(tmp, "none")));
    }

    public async ValueTask DisposeAsync()
    {
        await server.DisposeAsync();
        await stateless.DisposeAsync();
        DeleteDir(tmp);
    }

    Task<HttpResponseMessage> Post(Loopback on, string path, object? body = null) =>
        body is null ? on.Http.PostAsync("http://localhost" + path, null) : on.Http.PostAsJsonAsync("http://localhost" + path, body);

    static async Task<(HttpStatusCode, string?, string)> Seen(HttpResponseMessage r) => (r.StatusCode, r.Content.Headers.ContentType?.MediaType, await r.Content.ReadAsStringAsync());

    [Fact]
    public async Task StatusSaysWhereTheStateIs()
    {
        var status = JsonNode.Parse(await server.Http.GetStringAsync("http://localhost/admin/status"))!;
        Assert.Equal(Path.Combine(tmp, "state.db"), (string)status["stateDb"]!);
        var without = JsonNode.Parse(await stateless.Http.GetStringAsync("http://localhost/admin/status"))!;
        Assert.Null(without["stateDb"]);
    }

    [Fact]
    public async Task WithoutPlayerStateEveryRouteThatNeedsItAnswers503AsAProblem()
    {
        (string Method, string Path, object? Body)[] routes =
        [
            ("GET", "/admin/closed-value", null), ("GET", "/admin/wallet", null), ("GET", "/admin/inventory", null), ("POST", "/admin/grants/items", new { itemId = 13 }), ("POST", "/admin/grants/currency", new { currency = "gm", amount = 1 }),
            ("POST", "/admin/rescore", null), ("POST", "/admin/season/start", null), ("GET", "/admin/taxidermies", null), ("POST", "/admin/taxidermies/1/undo", null),
            ("POST", "/admin/spawn", new { reserve = 2, animal = "mule_deer", males = 1 }), ("GET", "/admin/spawn", null), ("DELETE", "/admin/spawn", null),
            ("POST", "/admin/spawn/wake", new { populationId = 1, group = 1 }), ("GET", "/admin/diagnostics", null), ("GET", "/admin/hunting", null), ("GET", "/admin/hunting/daily", null),
            ("POST", "/admin/ban?who=x", null), ("POST", "/admin/unban?steam=x", null), ("POST", "/admin/ban-ip?target=203.0.113.7", null), ("POST", "/admin/unban-ip?target=203.0.113.7", null), ("GET", "/admin/ban-ip", null), ("GET", "/admin/ban-ip/preview?target=203.0.113.7", null), ("POST", "/admin/ban-ip/sync", null), ("POST", "/admin/accounts/x/message", new { text = "hello" }), ("POST", "/admin/message", new { text = "hello" }),
            ("POST", "/admin/accounts/x/rename?handle=newname", null), ("POST", "/admin/accounts/x/revoke", null), ("GET", "/admin/reports", null), ("GET", "/admin/reports/p1-abcd1234", null),
        ];
        foreach (var (method, path, body) in routes)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), "http://localhost" + path);
            if (body is not null) request.Content = JsonContent.Create(body);
            var (status, type, text) = await Seen(await stateless.Http.SendAsync(request));
            Assert.True((status, type) == (HttpStatusCode.ServiceUnavailable, "application/problem+json"), $"{method} {path}: {status} {type} {text}");
        }
    }

    [Fact]
    public async Task AnUnknownAccountIs404OnEveryRouteThatTakesOne()
    {
        (string Method, string Path, object? Body)[] routes =
        [
            ("GET", "/admin/wallet?account=nobody", null), ("GET", "/admin/inventory?account=nobody", null), ("POST", "/admin/grants/currency?account=nobody", new { currency = "gm", amount = 1 }),
            ("POST", "/admin/rescore?account=nobody", null), ("GET", "/admin/taxidermies?account=nobody", null), ("POST", "/admin/taxidermies/1/undo?account=nobody", null),
            ("GET", "/admin/spawn?account=nobody", null), ("POST", "/admin/spawn/wake?account=nobody", new { populationId = 1, group = 1 }), ("GET", "/admin/diagnostics?account=nobody", null),
            ("POST", "/admin/accounts/nobody/message", new { text = "hello" }), ("POST", "/admin/accounts/nobody/rename?handle=newname", null),
        ];
        foreach (var (method, path, body) in routes)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), "http://localhost" + path);
            if (body is not null) request.Content = JsonContent.Create(body);
            var (status, type, text) = await Seen(await server.Http.SendAsync(request));
            Assert.True((status, type) == (HttpStatusCode.NotFound, "application/problem+json"), $"{method} {path}: {status} {type} {text}");
        }
    }

    [Fact]
    public async Task TheInventoryOfAnAccountIsListedAndTheReportsAndRevocationNeedACommunityServer()
    {
        var inventory = JsonNode.Parse(await server.Http.GetStringAsync("http://localhost/admin/inventory"))!.AsArray();
        Assert.Equal(state.Inventory(ME).Count, inventory.Count);
        Assert.Contains(inventory, row => (long)row!["item_id"]! == 512);
        foreach (var (method, path) in new[] { ("GET", "/admin/reports"), ("GET", "/admin/reports/p7-abcd1234"), ("POST", "/admin/accounts/hunter/revoke") })
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), "http://localhost" + path);
            var (status, _, text) = await Seen(await server.Http.SendAsync(request));
            Assert.True(status == HttpStatusCode.ServiceUnavailable, $"{method} {path}: {status} {text}");
        }
    }

    [Fact]
    public async Task RescoreNeedsTheAccountForAKill()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(server, "/admin/rescore?kill=3")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Post(server, $"/admin/rescore?account={ME}&kill=3&dry_run=true")).StatusCode);
    }

    [Fact]
    public async Task ABareRescoreIsADryRunThatReportsTheStaleHarvestAndWritesNothingUntilItIsToldTo()
    {
        // a harvest made before the scoring fix: no score, no gm$
        state.NoteLaunch(ME, "start=101&reserve=2"u8.ToArray());
        var events = new JsonArray(
            O("""{"event": 7, "individual": 9, "species": 17, "gender": 1, "weight_grams": 700, "feature": 700000}"""),
            O("""{"event": 1, "individual": 9, "ammunition_id": 241, "weapon_id": 5, "animal_state": 3}"""),
            O("""{"event": 3, "individual": 9, "extended_species": 17}"""));
        state.HeartbeatReply(ME, System.Text.Encoding.ASCII.GetBytes(new JsonObject { ["events"] = events }.ToJsonString()));
        using (var con = state.Store.Open(ME))
        {
            Assert.Equal(1L, con.Scalar("SELECT COUNT(*) FROM harvests WHERE account_id = $a"));
            con.Exec("UPDATE harvests SET body = json_set(body, '$.score', 0, '$.score_type', '') WHERE account_id = $a");
            con.Exec("DELETE FROM wallet_log WHERE account_id = $a AND summary LIKE 'CSS Reward%'");
        }
        string Pages() { using var con = state.Store.Open(ME); return string.Join("|", con.Rows("SELECT body FROM harvests WHERE account_id = $a ORDER BY kill_id").Select(r => (string)r[0])); }
        var (pages, gm) = (Pages(), state.Wallet(ME)["gm"]!.GetValue<double>());

        var bare = JsonNode.Parse(await (await Post(server, "/admin/rescore")).Content.ReadAsStringAsync())!.AsArray();
        var mine = Assert.Single(bare, r => (long)r!["account"]! == ME)!;
        Assert.Equal((1, 1), ((int)mine["rescored"]!, (int)mine["paid"]!));
        Assert.True(pages == Pages() && gm == state.Wallet(ME)["gm"]!.GetValue<double>(), "a bare rescore wrote");

        var named = JsonNode.Parse(await (await Post(server, $"/admin/rescore?account=hunter")).Content.ReadAsStringAsync())!.AsArray();
        Assert.Equal(1, (int)Assert.Single(named)!["rescored"]!);
        Assert.True(pages == Pages() && gm == state.Wallet(ME)["gm"]!.GetValue<double>(), "a rescore of one account wrote");

        await Post(server, "/admin/rescore?dry_run=false");  // asked to write: now the page and the wallet change
        Assert.NotEqual(pages, Pages());
        Assert.True(state.Wallet(ME)["gm"]!.GetValue<double>() > gm);
    }

    [Fact]
    public async Task ASeasonStartsOnceASecondAndTheSameSecondIs409()
    {
        var first = await Post(server, "/admin/season/start");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var season = JsonNode.Parse(await first.Content.ReadAsStringAsync())!;
        Assert.Equal(1_800_000_000, (long)season["start"]!);
        Assert.Null(season["end"]);
        var again = await Seen(await Post(server, "/admin/season/start"));
        Assert.Equal((HttpStatusCode.Conflict, "application/problem+json"), (again.Item1, again.Item2));
        Assert.Equal(season["no"]!.GetValue<long>(), state.Store.Seasons().Last().No);
    }

    [Fact]
    public async Task RenamingIsADryRunUntilAppliedAndRefusesWhatSignUpRefuses()
    {
        state.CreateAccount(9, "second");
        var dry = await Post(server, "/admin/accounts/second/rename?handle=Renamed");
        Assert.Equal("""{"account":9,"old":"second","new":"Renamed","applied":false}""", await dry.Content.ReadAsStringAsync());
        Assert.Equal("second", state.Store.HandleOf(9));
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(server, "/admin/accounts/second/rename?handle=no%20good")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(server, "/admin/accounts/second/rename")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Post(server, "/admin/accounts/second/rename?handle=second")).StatusCode);  // already its handle
        Assert.Equal(HttpStatusCode.Conflict, (await Post(server, "/admin/accounts/second/rename?handle=hunter")).StatusCode);  // another player's
        var done = await Post(server, "/admin/accounts/9/rename?handle=Renamed&apply=true");
        Assert.Equal("""{"account":9,"old":"second","new":"Renamed","applied":true}""", await done.Content.ReadAsStringAsync());
        Assert.Equal("Renamed", state.Store.HandleOf(9));
        Assert.Equal(HttpStatusCode.Conflict, (await Post(server, "/admin/accounts/hunter/rename?handle=second")).StatusCode);  // the old handle is reserved for the player who left it
    }

    [Fact]
    public async Task AMessageReachesTheAccountItNamesAndABadOneIsRefused()
    {
        state.CreateAccount(9, "second");
        Assert.Equal("""{"sent":1}""", await (await Post(server, "/admin/accounts/second/message", new { text = "Hello second" })).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(server, "/admin/accounts/second/message", new { text = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(server, "/admin/message", new { text = new string('x', 2001) })).StatusCode);
        Assert.Equal("""{"sent":2}""", await (await Post(server, "/admin/message", new { text = "To all" })).Content.ReadAsStringAsync());
        var thread = (JsonNode.Parse(state.ConversationReply(9, System.Text.Encoding.UTF8.GetBytes($"user_id={State.SYSTEM_SENDER}")))!["messages"]!.AsArray()).Select(m => (string)m!["content"]!).ToList();
        Assert.Equal(["To all", "Hello second"], thread);  // newest first; the refused ones were never stored
        Assert.Equal(["To all"], JsonNode.Parse(state.ConversationReply(ME, System.Text.Encoding.UTF8.GetBytes($"user_id={State.SYSTEM_SENDER}")))!["messages"]!.AsArray().Select(m => (string)m!["content"]!));
    }

    [Fact]
    public async Task APostAskedForDiscordWithoutAWebhookIsSavedAndTheAnswerSaysItWasNotPosted()
    {
        var reply = await Seen(await Post(server, "/admin/news?discord=true", new { title = "Maintenance", body = "Tonight." }));
        Assert.Equal((HttpStatusCode.BadGateway, "application/problem+json"), (reply.Item1, reply.Item2));
        Assert.Contains("is saved, but not posted to Discord: news_webhook: not set", reply.Item3);
        var posts = JsonNode.Parse(await server.Http.GetStringAsync("http://localhost/admin/news"))!.AsArray();
        Assert.Single(posts, p => (string?)p!["texts"]!["en"]!["title"] == "Maintenance");

        // the settings in force at the post, not the start's: an edit of settings.json swaps them (GmBonusWatch)
        var edited = (JsonObject)game.Cfg.DeepClone();
        edited["news_webhook"] = "http://hooks.test/not-https";
        game.Cfg = edited;
        Assert.Contains("not an https URL", (await Seen(await Post(server, "/admin/news?discord=true", new { title = "Later", body = "Soon." }))).Item3);
    }
}
