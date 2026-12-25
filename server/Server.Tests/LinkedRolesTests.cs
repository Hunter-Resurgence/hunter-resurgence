using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Discord's API as the server calls it (the token endpoint, the user, the role connection, the guild's members and their roles): what it was asked, and the answers a test sets.</summary>
sealed class FakeDiscord : HttpMessageHandler
{
    public string UserId = "111111111111111111";
    public string Scope = "identify role_connections.write";
    public int PutStatus = 200;
    public int RefreshStatus = 200;
    public int RevokeStatus = 200;
    public string RefreshError = "invalid_grant";
    public bool Down;
    public Action? OnRefresh;  // runs when a refresh token is traded, before Discord answers: what happens meanwhile
    public readonly Dictionary<string, HashSet<string>> Members = [];  // the guild's members by Discord id, with their role ids; anyone else is 404
    public int RoleStatus = 204;  // the answer to a role given or taken away
    public int Limited;  // how many guild calls get a 429 first
    public readonly Dictionary<string, JsonObject> Channels = [];  // the guild's channels and forum posts by id (a channel object as Discord sends it); anyone else is 404
    public Action? OnChannelRead;  // runs when a channel is read, before Discord answers: what happens meanwhile
    public int ChannelStatus = 200;  // the answer to a channel read; another than 200 is an error body
    public TimeSpan PatchDelay;  // how long a channel edit takes
    public int PatchStatus = 200;  // the answer to a channel's edit (the forum post's tags); another than 200 changes nothing
    public TimeSpan MessageDelay;  // how long a message post takes
    public int MessageStatus = 200;  // the answer to a message posted in a forum post (a locked post or a missing permission is a 403); another than 200 posts nothing
    public readonly List<Call> Asked = [];
    int issued;

    public sealed record Call(string Method, string Path, string? Bearer, Dictionary<string, string> Form, JsonNode? Json, string? Scheme)
    {
        public string Line => Method + " " + Path;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Assert.Equal("discord.com", request.RequestUri!.Host);
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = request.RequestUri.AbsolutePath;
        var isForm = request.Content?.Headers.ContentType?.MediaType == "application/x-www-form-urlencoded";
        var form = isForm ? HttpUtility.ParseQueryString(body).AllKeys.ToDictionary(k => k!, k => HttpUtility.ParseQueryString(body)[k]!) : [];
        lock (Asked)
            Asked.Add(new(request.Method.Method, path, request.Headers.Authorization?.Parameter, form, body.StartsWith('{') ? JsonNode.Parse(body) : null, request.Headers.Authorization?.Scheme));
        if (Down) throw new HttpRequestException("down");
        static HttpResponseMessage Json(int status, string json) => new((HttpStatusCode)status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (path == "/api/v10/oauth2/token/revoke") return Json(RevokeStatus, "{}");
        if (path == "/api/v10/oauth2/token")
        {
            if (form.GetValueOrDefault("grant_type") == "refresh_token") OnRefresh?.Invoke();
            if (form.GetValueOrDefault("grant_type") == "refresh_token" && RefreshStatus != 200)
                return Json(RefreshStatus, $$"""{"error": "{{RefreshError}}"}""");
            var n = Interlocked.Increment(ref issued);
            return Json(200, $$"""{"token_type": "Bearer", "access_token": "access-{{n}}", "refresh_token": "refresh-{{n}}", "expires_in": 604800, "scope": "{{Scope}}"}""");
        }
        if (path == "/api/v10/users/@me") return Json(200, $$"""{"id": "{{UserId}}", "username": "someone"}""");
        if (path.EndsWith("/role-connection", StringComparison.Ordinal) && request.Method == HttpMethod.Put) return Json(PutStatus, "{}");
        if (path.EndsWith("/role-connection", StringComparison.Ordinal) && request.Method == HttpMethod.Delete) return new(HttpStatusCode.NoContent);
        if (request.Method == HttpMethod.Post && path.StartsWith("/api/v10/channels/", StringComparison.Ordinal) && path.EndsWith("/messages", StringComparison.Ordinal))  // /api/v10/channels/<id>/messages
        {
            if (MessageDelay > TimeSpan.Zero) await Task.Delay(MessageDelay, cancellationToken);
            if (MessageStatus != 200) return Json(MessageStatus, """{"message": "Missing Permissions", "code": 50013}""");
            lock (Channels)
            {
                if (!Channels.TryGetValue(path["/api/v10/channels/".Length..^"/messages".Length], out var channel)) return Json(404, """{"message": "Unknown Channel", "code": 10003}""");
                if (channel["thread_metadata"] is JsonObject meta) meta["archived"] = false;  // Discord unarchives a thread a message is posted in
            }
            return Json(200, """{"id": "910000000000000099", "type": 0}""");
        }
        if (path.StartsWith("/api/v10/channels/", StringComparison.Ordinal))  // /api/v10/channels/<id>
        {
            if (request.Method == HttpMethod.Get) OnChannelRead?.Invoke();
            if (ChannelStatus != 200) return Json(ChannelStatus, """{"message": "error", "code": 0, "retry_after": 0.01}""");
            if (request.Method == HttpMethod.Patch && PatchDelay > TimeSpan.Zero) await Task.Delay(PatchDelay, cancellationToken);
            lock (Channels)
            {
                if (!Channels.TryGetValue(path["/api/v10/channels/".Length..], out var channel)) return Json(404, """{"message": "Unknown Channel", "code": 10003}""");
                if (request.Method == HttpMethod.Patch)
                {
                    if (PatchStatus != 200) return Json(PatchStatus, """{"message": "Missing Permissions", "code": 50013}""");
                    var patch = JsonNode.Parse(body)!.AsObject();
                    var meta = channel["thread_metadata"] as JsonObject;
                    if (meta?["archived"]?.GetValue<bool>() == true && patch["archived"]?.GetValue<bool>() != false) return Json(400, """{"message": "Thread is archived", "code": 50083}""");  // an archived thread is edited only while the request unarchives it
                    if (patch["applied_tags"] is { } tags) channel["applied_tags"] = tags.DeepClone();
                    if (patch["archived"] is { } archived && meta is not null) meta["archived"] = archived.DeepClone();
                }
                return Json(200, channel.ToJsonString());
            }
        }
        if (path.StartsWith("/api/v10/guilds/", StringComparison.Ordinal))  // /api/v10/guilds/<guild>/members/<user>[/roles/<role>]
        {
            if (Limited > 0 && Limited-- > 0) return Json(429, """{"message": "You are being rate limited.", "retry_after": 0.01, "global": false}""");
            var part = path.Split('/');
            lock (Members)
            {
                if (!Members.TryGetValue(part[6], out var roles)) return Json(404, """{"message": "Unknown Member", "code": 10007}""");
                if (part.Length == 7) return Json(200, new JsonObject { ["user"] = new JsonObject { ["id"] = part[6] }, ["roles"] = new JsonArray([.. roles.Select(r => (JsonNode?)r)]) }.ToJsonString());
                if (RoleStatus is < 200 or >= 300) return Json(RoleStatus, """{"message": "Missing Permissions", "code": 50013}""");
                if (request.Method == HttpMethod.Put) roles.Add(part[8]);
                else roles.Remove(part[8]);
                return new(HttpStatusCode.NoContent);
            }
        }
        return Json(404, "{}");
    }

    public IEnumerable<Call> Puts => Asked.Where(c => c.Method == "PUT");
    public IEnumerable<Call> Revokes => Asked.Where(c => c.Path == "/api/v10/oauth2/token/revoke");
}

/// <summary>Discord Linked Roles (docs/server.md#discord-linked-roles) through the real HTTP pipeline, with Discord faked.</summary>
public class LinkedRolesTests : StateTestBase, IAsyncLifetime
{
    const string AppId = "123456789012345678";
    const string Redirect = "/signin/discord?result=";
    readonly FakeDiscord discord = new();
    Loopback server = null!;

    LinkedRoles Roles => server.Services.GetRequiredService<LinkedRoles>();

    public async ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        state.CreateAccount(8, "second");
        state.CreateAccount(9, "third");
        var cfg = new JsonObject(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))))
        {
            ["discord_client_id"] = AppId, ["discord_client_secret"] = "test-secret",
        };
        server = await Loopback.StartAsync(new Replay.Game(cfg, state, tmp), tmp, discordHttp: new HttpClient(discord));
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    [Fact]
    public async Task ARestoreThatStartsBeforeTheDiscordStepOfAHeldAccountsDeleteTellsTheOperator()
    {
        var steam = "76561190000000909";
        state.CreateAccount(10, "held", steam);
        state.Store.HoldAccount(steam, null);
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var restore = new Thread(() =>
        {
            using (state.RestoreLock(10).Enter()) { entered.Set(); release.Wait(); }
        });
        state.BeforeDiscordStep = () => { restore.Start(); entered.Wait(); };
        var reply = await server.SendAsync("POST", "web.test", "/account/delete",
            [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "x"), ("Cookie", "hr_session=" + SessionOf(10))], "confirm=delete"u8.ToArray());
        release.Set();
        restore.Join();
        Assert.Equal(429, reply.Status);
        Assert.True(state.Store.AccountExists(10));
        Assert.False(state.AlertDue(10, "evidence not deleted"));  // the line went
    }

    // ---- helpers

    string SessionOf(long account) => state.Store.CreateWebSession(account, TimeSpan.FromHours(1));

    Task<Reply> Get(string path, string? cookie = null) => server.SendAsync("GET", "web.test", path, cookie is null ? [] : [("Cookie", "hr_session=" + cookie)]);

    static string Location(Reply r) => r.Headers.Single(h => h.Name == "Location").Value;

    /// <summary>Discord's redirect back to the callback, with the state this session was given (or another) and a code.</summary>
    async Task<string> Callback(string cookie, string? stateOf = null, string code = "code-1") =>
        Location(await Get($"/discord/callback?code={code}&state={Uri.EscapeDataString(stateOf ?? Roles.StateFor(cookie))}", cookie));

    double Gm(long account) => Py.D(state.Wallet(account)["gm"]);

    double Em(long account) => Py.D(state.Wallet(account)["em"]);

    void SetHunterscore(long account, long score)
    {
        using var con = state.Store.Open();
        con.Exec("UPDATE accounts SET account = json_set(account, '$.hunterscore', ?) WHERE id = ?", score, account);
    }

    void Unlink(long account)
    {
        using var con = state.Store.Open();
        con.Exec("DELETE FROM discord_links WHERE account_id = ?", account);
    }

    void Expire(long account)
    {
        using var con = state.Store.Open();
        con.Exec("UPDATE discord_links SET expires_ts = 1 WHERE account_id = ?", account);
    }

    object?[] LinkRow(long account)
    {
        using var con = state.Store.Open();
        return con.Rows("SELECT discord_id, access_token, refresh_token, expires_ts, pushed_score FROM discord_links WHERE account_id = ?", account).SingleOrDefault() ?? [];
    }

    long Count(string table, string where = "1")
    {
        using var con = state.Store.Open();
        return (long)con.Scalar($"SELECT COUNT(*) FROM {table} WHERE {where}")!;
    }

    /// <summary>The reward's `wallet_log` rows of the account: 2 once it was paid (a gm$ and an em$ row), 0 before.</summary>
    long Paid(long account)
    {
        using var con = state.Store.Open(account);
        return (long)con.Scalar("SELECT COUNT(*) FROM wallet_log WHERE account_id = $a AND summary = ?", LinkedRoles.RewardSummary)!;
    }

    /// <summary>The texts of the account's notice thread, newest first.</summary>
    string[] Inbox(long account) =>
        [.. JsonNode.Parse(state.ConversationReply(account, Encoding.UTF8.GetBytes($"user_id={State.SYSTEM_SENDER}")))!["messages"]!.AsArray().Select(m => (string)m!["content"]!)];

    // ---- the verification URL and the state

    [Fact]
    public async Task TestTheVerificationUrlSendsASignedOutPlayerToSteamAndASignedInOneToDiscord()
    {
        var signedOut = await Get("/discord/link");
        Assert.Equal(("/auth/steam/login?next=/discord/link", 302), (Location(signedOut), signedOut.Status));
        var cookie = SessionOf(8);
        var url = new Uri(Location(await Get("/discord/link", cookie)));
        Assert.Equal("https://discord.com/oauth2/authorize", url.GetLeftPart(UriPartial.Path));
        var q = HttpUtility.ParseQueryString(url.Query);
        Assert.Equal((AppId, "code", "identify role_connections.write", "consent", "https://web.test/discord/callback"), (q["client_id"], q["response_type"], q["scope"], q["prompt"], q["redirect_uri"]));
        Assert.Contains("scope=identify%20role_connections.write", url.Query);
        var ends = long.Parse(q["state"]![..q["state"]!.IndexOf('.')]);
        Assert.Equal(Roles.StateFor(cookie, ends), q["state"]);  // bound to this session ...
        Assert.NotEqual(Roles.StateFor(SessionOf(9), ends), q["state"]);  // ... and to no other
        Assert.InRange(ends - DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 500, 600);  // ten minutes
        Assert.Empty(discord.Asked);
    }

    [Fact]
    public async Task TestTheCallbackNeedsTheSessionAndTheStateOfThatSession()
    {
        var cookie = SessionOf(8);
        var good = Roles.StateFor(cookie);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.Equal("/auth/steam/login?next=/discord/link", Location(await Get($"/discord/callback?code=c&state={good}")));  // no session: sign in and start again
        Assert.Equal("/auth/steam/login?next=/discord/link", Location(await Get($"/discord/callback?code=c&state={good}", "0000")));
        foreach (var bad in new[]
        {
            Roles.StateFor(SessionOf(9)),                       // another session's state
            Roles.StateFor(cookie, now - 1),                    // ended
            good[..^1] + (good[^1] == '0' ? '1' : '0'),         // changed
            good.Replace(good[..good.IndexOf('.')], (now + 99999).ToString()),  // a later end the HMAC does not cover
            "", "x", ".", "1.2", good + "0",
        })
            Assert.Equal(Redirect + "error", await Callback(cookie, bad));
        Assert.Equal(Redirect + "error", Location(await Get("/discord/callback?code=c", cookie)));  // no state
        Assert.Equal(Redirect + "error", Location(await Get($"/discord/callback?state={good}", cookie)));  // no code
        Assert.Equal(Redirect + "error", Location(await Get($"/discord/callback?error=access_denied&state={good}", cookie)));  // the player said no
        Assert.Equal(Redirect + "error", Location(await Get($"/discord/callback?code=a&code=b&state={good}", cookie)));  // a repeated field
        Assert.Empty(discord.Asked);  // none of it reached Discord
        Assert.Equal((0L, 0L, 33.0), (Count("discord_links"), Count("discord_rewards"), Gm(8)));
        Assert.Equal(Redirect + "linked", await Callback(cookie));  // the right one does
    }

    [Fact]
    public async Task TestADiscordAnswerWithoutBothScopesOrAUserIsAnErrorAndLinksNothing()
    {
        var cookie = SessionOf(8);
        foreach (var scope in new[] { "identify", "role_connections.write", "" })
        {
            discord.Scope = scope;
            Assert.Equal(Redirect + "error", await Callback(cookie));  // both scopes, or no link
        }
        discord.Scope = "identify role_connections.write";
        discord.UserId = "not-a-snowflake";
        Assert.Equal(Redirect + "error", await Callback(cookie));
        discord.Down = true;
        Assert.Equal(Redirect + "error", await Callback(cookie));
        Assert.Equal((0L, 33.0), (Count("discord_links"), Gm(8)));
    }

    // ---- the link, the reward and the role data

    [Fact]
    public async Task TestALinkPaysOnceAndPushesTheScoreAndKeepsOnlySealedTokens()
    {
        SetHunterscore(8, 20500);
        Assert.Equal(Redirect + "linked", await Callback(SessionOf(8)));
        // Discord was asked, in order: the token, the user, then the role connection with the user's own token
        Assert.Equal(["POST /api/v10/oauth2/token", "GET /api/v10/users/@me", $"PUT /api/v10/users/@me/applications/{AppId}/role-connection"], discord.Asked.Select(c => c.Line));
        var token = discord.Asked[0].Form;
        Assert.Equal(("authorization_code", "code-1", AppId, "test-secret", "https://web.test/discord/callback"),
                     (token["grant_type"], token["code"], token["client_id"], token["client_secret"], token["redirect_uri"]));
        Assert.Equal(["access-1", "access-1"], discord.Asked.Skip(1).Select(c => c.Bearer));
        Eq("""{"platform_name": "Hunter Resurgence", "platform_username": "second", "metadata": {"hunterscore": 20500}}""", discord.Asked[2].Json);

        // 5000 gm$ and 250 em$ through the wallet: a wallet_log row of each with the reason, base = amount, no bonus event; one message in the notice thread
        Assert.Equal((33.0 + 5000, 182.0 + 250), (Gm(8), Em(8)));
        using (var con = state.Store.Open(8))
        {
            var rows = con.Rows("SELECT currency, amount, after, base, bonus_event FROM wallet_log WHERE account_id = $a AND summary = ? ORDER BY n", LinkedRoles.RewardSummary);
            Assert.Equal([("gm", 5000.0, 5033.0, 5000.0), ("em", 250.0, 432.0, 250.0)], rows.Select(r => ((string)r[0], (double)r[1], (double)r[2], (double)r[3])));
            Assert.All(rows, r => Assert.IsType<DBNull>(r[4]));
        }
        Assert.Contains("5000 gm$ and 250 em$", Assert.Single(Inbox(8)));

        // the link keeps the Discord id and the two tokens sealed (never as they came), and what was pushed
        var link = LinkRow(8);
        Assert.Equal((discord.UserId, 20500L), ((string)link[0], (long)link[4]));
        Assert.DoesNotContain("access-1", (string)link[1]);
        Assert.DoesNotContain("refresh-1", (string)link[2]);
        Assert.NotEqual(link[1], link[2]);
        Assert.InRange((long)link[3] - DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 604000, 604800);  // expires_in
        // the ledger holds a hash of the id, not the id, and the account that was paid
        using var ledger = state.Store.Open();
        var paid = ledger.Rows("SELECT hash, account_id FROM discord_rewards").Single();
        Assert.Matches("^[0-9a-f]{64}$", (string)paid[0]);
        Assert.DoesNotContain(discord.UserId, (string)paid[0]);
        Assert.Equal(8L, paid[1]);
    }

    [Fact]
    public async Task TestOneDiscordAccountPerHunterAndOneHunterPerDiscordAccount()
    {
        var (a, b) = (SessionOf(8), SessionOf(9));
        Assert.Equal(Redirect + "linked", await Callback(a));
        discord.Asked.Clear();
        // the Discord account of another hunter is refused, with nothing written or pushed
        Assert.Equal(Redirect + "taken", await Callback(b));
        Assert.Equal((0L, 33.0, 0L), (Count("discord_links", "account_id = 9"), Gm(9), Paid(9)));
        // a hunter with a Discord account does not take another
        discord.UserId = "222222222222222222";
        Assert.Equal(Redirect + "other", await Callback(a));
        Assert.Equal(("111111111111111111", 0L), ((string)LinkRow(8)[0], Count("discord_links", "discord_id = '222222222222222222'")));
        Assert.Empty(discord.Puts);
        // the same pair again is fine: fresh tokens, fresh data, no second reward
        discord.UserId = "111111111111111111";
        Assert.Equal(Redirect + "rewarded", await Callback(a, code: "code-2"));
        Assert.Single(discord.Puts);
        Assert.Equal((33.0 + 5000, 182.0 + 250, 2L), (Gm(8), Em(8), Paid(8)));
        Assert.Equal(1L, Count("discord_links"));
    }

    [Fact]
    public async Task TestTheRewardIsPaidOnceForTwoRequestsAtTheSameTime()
    {
        var cookie = SessionOf(8);
        async Task<string> Raw(string code)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://web.test/discord/callback?code={code}&state={Uri.EscapeDataString(Roles.StateFor(cookie))}");
            request.Headers.TryAddWithoutValidation("Cookie", "hr_session=" + cookie);
            using var reply = await server.Http.SendAsync(request);
            return reply.Headers.Location!.ToString();
        }
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Raw("code-" + i)));
        Assert.Equal(1, results.Count(r => r == Redirect + "linked"));
        Assert.Equal(5, results.Count(r => r == Redirect + "rewarded"));
        Assert.Equal((33.0 + 5000, 182.0 + 250, 2L, 1, 1L), (Gm(8), Em(8), Paid(8), Inbox(8).Length, Count("discord_rewards")));
    }

    [Fact]
    public async Task TestNeitherAnUnlinkAndRelinkNorASecondHunterNorAnotherDiscordAccountPaysTwice()
    {
        var (a, b) = (SessionOf(8), SessionOf(9));
        Assert.Equal(Redirect + "linked", await Callback(a));
        Unlink(8);
        Assert.Equal(Redirect + "rewarded", await Callback(a));  // the same pair again after an unlink
        Assert.Equal((33.0 + 5000, 182.0 + 250), (Gm(8), Em(8)));
        Unlink(8);
        Assert.Equal(Redirect + "rewarded", await Callback(b));  // a second hunter with the Discord account that was paid: linked, not paid
        Assert.Equal((33.0, 1L), (Gm(9), Count("discord_links", "account_id = 9")));
        Unlink(9);
        discord.UserId = "222222222222222222";  // the hunter that was paid, with another Discord account: linked, not paid
        Assert.Equal(Redirect + "rewarded", await Callback(a));
        Assert.Equal((33.0 + 5000, 182.0 + 250, 2L), (Gm(8), Em(8), Paid(8)));
        Assert.Equal(0L, Paid(9));
        Assert.Equal(1L, Count("discord_rewards"));
    }

    [Fact]
    public async Task TestDeleteMyDataRemovesTheLinkAndTheTokensAndKeepsOnlyTheHashOfTheId()
    {
        var cookie = SessionOf(8);
        Assert.Equal(Redirect + "linked", await Callback(cookie));
        discord.Asked.Clear();
        Assert.Equal(200, (await Delete(cookie)).Status);
        // Discord's side first: the role connection goes with the user's access token, then the authorization is revoked once with the stored refresh token
        Assert.Equal([$"DELETE /api/v10/users/@me/applications/{AppId}/role-connection", "POST /api/v10/oauth2/token/revoke"], discord.Asked.Select(c => c.Line));
        Assert.Equal("access-1", discord.Asked[0].Bearer);
        var revoke = Assert.Single(discord.Revokes).Form;
        Assert.Equal(("refresh-1", "refresh_token", AppId, "test-secret"), (revoke["token"], revoke["token_type_hint"], revoke["client_id"], revoke["client_secret"]));
        Assert.Equal(0L, Count("discord_links"));  // the id and the tokens
        using (var con = state.Store.Open())
        {
            var kept = con.Rows("SELECT hash, account_id FROM discord_rewards").Single();  // the hash stays, tied to nobody
            Assert.Matches("^[0-9a-f]{64}$", (string)kept[0]);
            Assert.IsType<DBNull>(kept[1]);
        }
        // a recreated account with the same Discord account is linked and not paid again
        state.CreateAccount(10, "again");
        Assert.Equal(Redirect + "rewarded", await Callback(SessionOf(10)));
        Assert.Equal((33.0, 0L, 1L), (Gm(10), Paid(10), Count("discord_links")));
        Assert.Equal(1L, Count("discord_rewards"));
    }

    Task<Reply> Delete(string cookie) => server.SendAsync("POST", "web.test", "/account/delete",
        [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "x"), ("Cookie", "hr_session=" + cookie)], "confirm=delete"u8.ToArray());

    [Fact]
    public async Task TestDeleteMyDataRefreshesAnEndedAccessTokenToRemoveTheRoleConnection()
    {
        Assert.Equal(Redirect + "linked", await Callback(SessionOf(8)));  // access-1, refresh-1
        Expire(8);
        discord.Asked.Clear();
        Assert.Equal(200, (await Delete(SessionOf(8))).Status);
        Assert.Equal(["POST /api/v10/oauth2/token", $"DELETE /api/v10/users/@me/applications/{AppId}/role-connection", "POST /api/v10/oauth2/token/revoke"], discord.Asked.Select(c => c.Line));
        Assert.Equal(("refresh_token", "refresh-1"), (discord.Asked[0].Form["grant_type"], discord.Asked[0].Form["refresh_token"]));
        Assert.Equal("access-2", discord.Asked[1].Bearer);  // the fresh access token
        Assert.Equal(("refresh-2", "refresh_token"), (discord.Asked[2].Form["token"], discord.Asked[2].Form["token_type_hint"]));  // the newest refresh token
        Assert.Equal((0L, 0L), (Count("accounts", "id = 8"), Count("discord_links")));
    }

    [Fact]
    public async Task TestDeleteMyDataRevokesTheOldRefreshTokenWhenTheRefreshFails()
    {
        Assert.Equal(Redirect + "linked", await Callback(SessionOf(8)));
        Expire(8);
        discord.RefreshStatus = 400;
        discord.Asked.Clear();
        Assert.Equal(200, (await Delete(SessionOf(8))).Status);
        Assert.Equal(["POST /api/v10/oauth2/token", "POST /api/v10/oauth2/token/revoke"], discord.Asked.Select(c => c.Line));  // no access token for the DELETE
        Assert.Equal("refresh-1", discord.Asked[1].Form["token"]);
        Assert.Equal((0L, 0L), (Count("accounts", "id = 8"), Count("discord_links")));
    }

    [Fact]
    public async Task TestDeleteMyDataDeletesTheAccountWhenDiscordRefusesOrIsDown()
    {
        Assert.Equal(Redirect + "linked", await Callback(SessionOf(8)));
        discord.UserId = "222222222222222222";
        Assert.Equal(Redirect + "linked", await Callback(SessionOf(9)));
        discord.RevokeStatus = 500;  // Discord refuses the revoke: logged, the delete goes on
        Assert.Equal(200, (await Delete(SessionOf(8))).Status);
        Assert.Single(discord.Revokes);
        discord.Down = true;  // Discord cannot be reached at all
        Assert.Equal(200, (await Delete(SessionOf(9))).Status);
        Assert.Equal((0L, 0L), (Count("accounts", "id IN (8, 9)"), Count("discord_links")));
    }

    [Fact]
    public async Task TestASweepRacingADeletePushesNothingForTheDeletedAccount()
    {
        Assert.Equal(Redirect + "linked", await Callback(SessionOf(8)));  // tokens access-1 and refresh-1
        discord.UserId = "222222222222222222";
        Assert.Equal(Redirect + "linked", await Callback(SessionOf(9)));  // access-2 and refresh-2
        SetHunterscore(8, 500);
        SetHunterscore(9, 600);
        Expire(8);
        Expire(9);
        Task? deleting = null;
        discord.OnRefresh = () =>
        {
            // the sweep has listed both accounts and holds the gate for the first one: the other is deleted now, and the delete waits for the gate
            discord.OnRefresh = null;
            var other = discord.Asked[^1].Form["refresh_token"] == "refresh-1" ? 9 : 8;
            deleting = Roles.UnlinkAsync(other, () => new Uploads(state, tmp).Delete(other));
        };
        discord.Asked.Clear();
        Assert.Equal(1, await Roles.SweepAsync());
        await deleting!;
        Assert.Single(discord.Puts);  // the first account only
        Assert.Single(discord.Revokes);
        Assert.Equal((1L, 1L), (Count("accounts", "id IN (8, 9)"), Count("discord_links")));
        Assert.Equal(0, await Roles.SweepAsync());
    }

    [Fact]
    public async Task TestTheSessionAnswerSaysWhetherThisAccountHasLinkedDiscordSoTheSiteOffersTheLinkOnlyUntilThen()
    {
        var cookie = SessionOf(8);
        async Task<bool> Linked() => (bool)System.Text.Json.Nodes.JsonNode.Parse((await Get("/auth/me", cookie)).Body)!["discordLinked"]!;
        Assert.False(await Linked());
        Assert.Equal(Redirect + "linked", await Callback(cookie));
        Assert.True(await Linked());
        Assert.Equal(20000, (int)JsonNode.Parse((await Get("/auth/me", cookie)).Body)!["discordVeteranAt"]!);  // the default of discord_veteran_at

        // the Veteran threshold is the server's setting, the one the role bot uses
        var fifteen = new JsonObject(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))))
        {
            ["discord_client_id"] = AppId, ["discord_client_secret"] = "test-secret", ["discord_veteran_at"] = 15000L,
        };
        await using (var at = await Loopback.StartAsync(new Replay.Game(fifteen, state, tmp), tmp, discordHttp: new HttpClient(discord)))
            Assert.Equal(15000, (int)JsonNode.Parse((await at.SendAsync("GET", "web.test", "/auth/me", [("Cookie", "hr_session=" + cookie)])).Body)!["discordVeteranAt"]!);

        // without the Discord settings Linked Roles are off: both answers are null, and the pages offer no link
        var plain = new JsonObject(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
        await using var off = await Loopback.StartAsync(new Replay.Game(plain, state, tmp), tmp);
        var me = JsonNode.Parse((await off.SendAsync("GET", "web.test", "/auth/me", [("Cookie", "hr_session=" + cookie)])).Body)!.AsObject();
        Assert.Equal((true, null, true, null), (me.ContainsKey("discordLinked"), me["discordLinked"], me.ContainsKey("discordVeteranAt"), me["discordVeteranAt"]));
    }

    // ---- the refresh token and the hunterscore

    [Fact]
    public async Task TheRoleGetsTheScoreOthersSee()
    {
        Assert.Equal(Redirect + "linked", await Callback(SessionOf(8)));
        discord.Asked.Clear();
        SetHunterscore(8, 21000);
        state.Store.Filter(true);
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET shown_hunterscore = 500 WHERE id = 8");  // part of his score is left out for others
        Assert.True(await Roles.PushAsync(8));
        Assert.Equal(500, (int)discord.Asked.Single().Json!["metadata"]!["hunterscore"]!);
    }

    [Fact]
    public async Task TestAnExpiredAccessTokenIsRefreshedWithTheStoredRefreshTokenAndTheNewOnesAreKept()
    {
        Assert.Equal(Redirect + "linked", await Callback(SessionOf(8)));
        discord.Asked.Clear();
        SetHunterscore(8, 21000);
        Assert.True(await Roles.PushAsync(8));  // the access token still holds: no refresh
        Assert.Equal(["PUT"], discord.Asked.Select(c => c.Method));
        Assert.Equal(("access-1", 21000), (discord.Asked[0].Bearer, (int)discord.Asked[0].Json!["metadata"]!["hunterscore"]!));

        foreach (var (n, score) in new[] { (1, 22000), (2, 23000) })
        {
            discord.Asked.Clear();
            Expire(8);
            SetHunterscore(8, score);
            Assert.True(await Roles.PushAsync(8));
            Assert.Equal(["POST /api/v10/oauth2/token", $"PUT /api/v10/users/@me/applications/{AppId}/role-connection"], discord.Asked.Select(c => c.Line));
            var refresh = discord.Asked[0].Form;  // the stored refresh token, as Discord gave it, with the application's credentials; every refresh rotates it
            Assert.Equal(("refresh_token", $"refresh-{n}", AppId, "test-secret"), (refresh["grant_type"], refresh["refresh_token"], refresh["client_id"], refresh["client_secret"]));
            Assert.Equal(($"access-{n + 1}", score), (discord.Asked[1].Bearer, (int)discord.Asked[1].Json!["metadata"]!["hunterscore"]!));
            Assert.InRange((long)LinkRow(8)[3] - DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 604000, 604800);
            Assert.Equal((long)score, LinkRow(8)[4]);
        }
    }

    [Fact]
    public async Task TestARevokedRefreshTokenIsDroppedLoggedAndBreaksNothing()
    {
        var cookie = SessionOf(8);
        Assert.Equal(Redirect + "linked", await Callback(cookie));
        Expire(8);
        SetHunterscore(8, 30000);
        discord.Asked.Clear();
        // a refused client (a wrong secret) is the operator's to fix: the player's tokens stay
        (discord.RefreshStatus, discord.RefreshError) = (401, "invalid_client");
        Assert.False(await Roles.PushAsync(8));
        Assert.NotNull(LinkRow(8)[2]);
        // Discord no longer accepts the refresh token: the tokens go, the link stays
        (discord.RefreshStatus, discord.RefreshError) = (400, "invalid_grant");
        Assert.False(await Roles.PushAsync(8));
        var link = LinkRow(8);
        Assert.Equal((discord.UserId, true, true), ((string)link[0], link[1] is DBNull, link[2] is DBNull));
        discord.Asked.Clear();
        Assert.False(await Roles.PushAsync(8));  // nothing left to try
        Assert.Equal(0, await Roles.SweepAsync());
        Assert.Empty(discord.Asked);
        Assert.Equal(1L, Count("discord_links"));  // the rules and the reward stand
        // linking again with new tokens takes the player back in
        Assert.Equal(Redirect + "rewarded", await Callback(cookie, code: "code-9"));
        Assert.Equal((false, 30000L), (LinkRow(8)[2] is DBNull, (long)LinkRow(8)[4]));
        Assert.Equal((33.0 + 5000, 182.0 + 250), (Gm(8), Em(8)));
    }

    [Fact]
    public async Task TestTheSweepPushesTheLinkedAccountsWhoseHunterscoreChangedAndOnlyThem()
    {
        var (a, b) = (SessionOf(8), SessionOf(9));
        SetHunterscore(8, 100);
        SetHunterscore(9, 300);
        Assert.Equal(Redirect + "linked", await Callback(a));
        discord.UserId = "222222222222222222";
        Assert.Equal(Redirect + "linked", await Callback(b));
        discord.Asked.Clear();
        Assert.Equal(0, await Roles.SweepAsync());  // nothing changed since the pushes of the link
        Assert.Empty(discord.Asked);

        SetHunterscore(8, 20000);  // passes the Veteran threshold later, with no new link
        Assert.Equal(1, await Roles.SweepAsync());
        var put = Assert.Single(discord.Asked);
        Eq("""{"platform_name": "Hunter Resurgence", "platform_username": "second", "metadata": {"hunterscore": 20000}}""", put.Json);
        Assert.Equal("access-1", put.Bearer);  // the user's own token of account 8
        Assert.Equal(0, await Roles.SweepAsync());  // pushed: not again until it changes
        SetHunterscore(8, 19000);  // and a lower value is pushed too
        SetHunterscore(9, 301);
        Assert.Equal(2, await Roles.SweepAsync());
        Assert.Equal([19000, 301], discord.Puts.Skip(1).Select(c => (int)c.Json!["metadata"]!["hunterscore"]!));
    }

    [Fact]
    public async Task TestAFailedPushIsTriedAgainAtTheNextSweepAndNeverBreaksTheLink()
    {
        discord.PutStatus = 500;  // Discord is failing while the player links: the link and the reward stand, the push waits
        Assert.Equal(Redirect + "linked", await Callback(SessionOf(8)));
        Assert.Equal((33.0 + 5000, 182.0 + 250), (Gm(8), Em(8)));
        Assert.IsType<DBNull>(LinkRow(8)[4]);
        Assert.Equal(0, await Roles.SweepAsync());
        discord.Down = true;
        Assert.False(await Roles.PushAsync(8));
        Assert.Equal(0, await Roles.SweepAsync());
        (discord.Down, discord.PutStatus) = (false, 200);
        Assert.Equal(1, await Roles.SweepAsync());
        Assert.NotEqual(DBNull.Value, LinkRow(8)[4]);
        // a 401 on the push means the access token is not good: the next push refreshes it
        discord.PutStatus = 401;
        SetHunterscore(8, 5);
        Assert.False(await Roles.PushAsync(8));
        Assert.Equal(0L, LinkRow(8)[3]);
        discord.PutStatus = 200;
        discord.Asked.Clear();
        Assert.True(await Roles.PushAsync(8));
        Assert.Equal("POST", discord.Asked[0].Method);
    }

    [Fact]
    public async Task TestAPlayerWhoLinksAgainWhileTheTokensAreRefreshedKeepsTheNewTokens()
    {
        Assert.Equal(Redirect + "linked", await Callback(SessionOf(8)));
        string? relinked = null;
        discord.OnRefresh = () =>
        {
            Roles.Link(8, discord.UserId, new("access-new", "refresh-new", 604800));  // the player links again while the sweep refreshes
            relinked = (string)LinkRow(8)[2];
        };
        foreach (var (status, score) in new[] { (200, 40000), (400, 41000) })  // a refreshed pair, then a refused one
        {
            Expire(8);
            SetHunterscore(8, score);
            discord.RefreshStatus = status;
            Assert.Equal(status == 200, await Roles.PushAsync(8));
            Assert.Equal(relinked, LinkRow(8)[2]);  // neither the answer nor the refusal touched the tokens of the new link
            Assert.NotNull(relinked);
        }
    }

    [Fact]
    public async Task TestOneAccountsUnexpectedFailureDoesNotStopTheSweepForTheOthers()
    {
        Assert.Equal(Redirect + "linked", await Callback(SessionOf(8)));
        discord.UserId = "222222222222222222";
        Assert.Equal(Redirect + "linked", await Callback(SessionOf(9)));
        using (var con = state.Store.Open())
            con.Exec("UPDATE discord_links SET expires_ts = 'junk' WHERE account_id = 8");  // a row that cannot be read as a number
        SetHunterscore(8, 500);
        SetHunterscore(9, 600);
        discord.Asked.Clear();
        Assert.Equal(1, await Roles.SweepAsync());
        Assert.Equal(600, (int)Assert.Single(discord.Puts).Json!["metadata"]!["hunterscore"]!);
    }

    [Fact]
    public void TestTheProfileBoxNameIsTheHandleCutToDiscordsLimit()
    {
        Assert.Equal("Mikado", LinkedRoles.Username("Mikado"));
        Assert.Equal(new string('h', 100), LinkedRoles.Username(new string('h', 200)));  // Discord's limit is 100 characters
    }

    [Fact]
    public async Task TestTheLinkTheRelinkAndTheSweepAllSendTheCurrentScoreAndAChangedHandleIsPushed()
    {
        string Name(int push) => (string)discord.Puts.ElementAt(push).Json!["platform_username"]!;
        long Score(int push) => (long)discord.Puts.ElementAt(push).Json!["metadata"]!["hunterscore"]!;
        SetHunterscore(8, 12345);
        var cookie = SessionOf(8);
        Assert.Equal(Redirect + "linked", await Callback(cookie));  // the first link
        Assert.Equal(("second", 12345L), (Name(0), Score(0)));
        SetHunterscore(8, 1234567);
        Assert.Equal(Redirect + "rewarded", await Callback(cookie, code: "code-2"));  // a link again
        Assert.Equal(("second", 1234567L), (Name(1), Score(1)));
        SetHunterscore(8, 1234568);  // the sweep, for a changed hunterscore
        Assert.Equal(1, await Roles.SweepAsync());
        Assert.Equal(("second", 1234568L), (Name(2), Score(2)));
        Assert.Equal(0, await Roles.SweepAsync());
        Assert.Equal("ok", Handles.Own(state, 8, "renamed", apply: true).Status);  // a player's own rename (#1268), a changed handle alone, is pushed too
        Assert.Equal(1, await Roles.SweepAsync());
        Assert.Equal(("renamed", 1234568L), (Name(3), Score(3)));
        Assert.Equal(0, await Roles.SweepAsync());
        Assert.Equal(4, discord.Puts.Count());
    }

    // ---- the schema and the settings

    [Fact]
    public void TestTheSchemaOfVersion39GetsTheDiscordTables()
    {
        var file = Path.Combine(tmp, "v39.db");
        var store = new Store(file);
        store.CreateAccount(5, "old", new JsonObject());
        using (var con = store.Open())
        {
            con.Exec("DROP TABLE discord_rewards");
            con.Exec("DROP TABLE discord_links");
            con.Exec("PRAGMA user_version = 39");
        }
        var migrated = new Store(file);
        using var check = migrated.Open();
        Assert.Equal(2L, check.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name IN ('discord_links', 'discord_rewards')"));
        Assert.Equal((long)Store.Version, check.Scalar("PRAGMA user_version"));
        Assert.Equal(5L, check.Scalar("SELECT id FROM accounts WHERE handle = 'old'"));
    }
}
