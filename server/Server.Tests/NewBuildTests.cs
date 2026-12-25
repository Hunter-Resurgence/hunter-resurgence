using Microsoft.AspNetCore.Http;
using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Replay;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The current client build: one host, lower-case paths, JSON bodies, signed JWTs. Through the real HTTP pipeline.</summary>
public class NewBuildTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    const string Host = "game_web.test";  // the game's own web host; our website is web.test
    const long Account = Store.FirstServerId;
    readonly FakeSteam fake = new();
    Loopback server = null!;
    Game game = null!;

    public async ValueTask InitializeAsync() => await StartAsync(offline: false);

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    async Task StartAsync(bool offline)
    {
        if (server is not null) await server.DisposeAsync();
        state = new State(Db, Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: offline, facts: Fixtures.FactsWithLists(Fixtures.CONNECT));
        if (!offline) state.CreateAccount(Account, "tester");
        game = new Game(Cfg, state, tmp);
        server = await Loopback.StartAsync(game, tmp, steamHttp: new HttpClient(fake));
    }

    // ---- helpers

    static (string, string) Bearer(string token) => ("Authorization", "Bearer " + token);

    static (string, string) Cookie(string name, string value) => ("Cookie", $"{name}={value}");

    static JsonNode Body(Reply r) => JsonNode.Parse(r.Body)!;

    Task<Reply> Get(string path, params (string, string)[] headers) => server.SendAsync("GET", Host, path, headers);

    /// <summary>A POST as the current build sends it: a JSON body.</summary>
    Task<Reply> Post(string path, JsonNode body, params (string, string)[] headers) =>
        server.SendAsync("POST", Host, path, [("Content-Type", "application/json; charset=UTF-8"), .. headers], Encoding.UTF8.GetBytes(body.ToJsonString()));

    static JsonNode Part(string jwt, int index)
    {
        var text = jwt.Split('.')[index].Replace('-', '+').Replace('_', '/');
        return JsonNode.Parse(Convert.FromBase64String(text.PadRight((text.Length + 3) / 4 * 4, '=')))!;
    }

    static JsonNode Claims(string jwt) => Part(jwt, 1);

    static string Cookie(Reply r, string name) =>
        r.Headers.Where(h => h.Name == "Set-Cookie" && h.Value.StartsWith(name + "=")).Select(h => h.Value).Single();

    /// <summary>What the launcher page does first: the game's tokens from the refresh cookie.</summary>
    async Task<(string Access, string Refresh)> Tokens(long account = Account)
    {
        var reply = await Post("/auth/jwt/refresh", new JsonObject { ["application_token"] = "x" }, Cookie(ProtocolLiterals.RefreshCookie, game.Tokens!.Refresh(account, 1)), ("X-App-Id", "client"));
        Assert.Equal(200, reply.Status);
        return ((string)Body(reply)["access_token"]!, (string)Body(reply)["refresh_token"]!);
    }

    // ---- tokens

    [Fact]
    public void TestTheJwtsAreSignedAndTheAccessOneLastsFifteenMinutes()
    {
        var tokens = game.Tokens!;
        var access = tokens.Access(Account, GameTokens.GameScope);
        var claims = Claims(access);
        Assert.Equal((Account, ProtocolLiterals.JwtIssuer, 4, "access", Account), ((long)claims["sub"]!, (string)claims["iss"]!, (int)claims["scp"]!, (string)claims["typ"]!, (long)claims["user_id"]!));
        Assert.Equal(900, (long)claims["exp"]! - (long)claims["iat"]!);
        Assert.NotEqual((string)claims["jti"]!, (string)Claims(tokens.Access(Account, 4))["jti"]!);
        Assert.Equal("HS256", (string)Part(access, 0)["alg"]!);
        Assert.Equal(Account, state.Store.ResolveToken(access));  // kept like every token: a ban or a delete ends it

        var refresh = tokens.Refresh(Account, 1);
        Assert.Equal(Account, tokens.UseRefresh(refresh)?.Account);
        Assert.Equal(604_800, (long)Claims(refresh)["exp"]! - (long)Claims(refresh)["iat"]!);  // 7 days
        Assert.Null(tokens.UseRefresh(access));  // an access token does not refresh
        var parts = refresh.Split('.');
        var tampered = (parts[2][0] == 'A' ? 'B' : 'A') + parts[2][1..];  // always differs from the real signature
        Assert.Null(tokens.UseRefresh($"{parts[0]}.{parts[1]}.{tampered}"));  // wrong signature
        Assert.Null(tokens.UseRefresh(tokens.Sign(Account, "refresh", 1, TimeSpan.FromSeconds(-5))));  // expired
        Assert.Null(tokens.UseRefresh("not.a.jwt"));
        Assert.Null(tokens.UseRefresh("x"));
        using (var con = state.Store.Open()) con.Exec("UPDATE accounts SET banned = 1 WHERE id = ?", Account);
        Assert.Null(tokens.UseRefresh(refresh));  // a banned account's tokens end
    }

    [Fact]
    public async Task TestThePhotoUploaderRefreshesWithItsPlaceholderAndTheSession()
    {
        var launch = Store.NewLaunch();
        var session = state.Store.CreateToken(Account, Lifetimes.Session, launch: launch);
        (string, string)[] client = [("X-Hun-Session", session), ("X-App-Id", "client")];
        // the game's photo uploader starts with the text "refresh_token" as its refresh token and asks before its first upload
        var refresh = await Post("/auth/jwt/refresh", new JsonObject { ["application_token"] = "x" }, [.. client, Cookie(ProtocolLiterals.RefreshCookie, "refresh_token")]);
        Assert.Equal(200, refresh.Status);
        var access = (string)Body(refresh)["access_token"]!;
        Assert.Equal(Account, state.Store.ResolveToken(access));
        var beat = await Post(ProtocolLiterals.WebRpcBase + "/heartbeat", new JsonObject { ["events"] = new JsonArray(new JsonObject { ["event"] = 4, ["hash"] = 5, ["photo_type"] = 2 }) }, ("X-Hun-Session", session));
        var url = new Uri((string)Body(beat)["updates"]![0]!["url"]!);
        var upload = await server.SendAsync("POST", Host, url.PathAndQuery, [.. client, Bearer(access), ("Content-Type", "application/json")], PhotoJpeg());
        Assert.Equal(("state", 200), (upload.Source, upload.Status));
        Assert.NotNull(state.PhotoBytes(new Uri((string)JsonNode.Parse(upload.Body)!["mediaLink"]!).AbsolutePath));
        // the refresh JWT lasts as long as the session (7 days), not 30
        Assert.InRange((long)Claims((string)Body(refresh)["refresh_token"]!)["exp"]! - DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 604700, 604800);
        // its tokens carry the launch of the game session it sends, never a launch of their own; presenting its refresh JWT later keeps that
        var uploaderRefresh = (string)Body(refresh)["refresh_token"]!;
        Assert.Equal((launch, launch), (state.Store.LaunchOf(access), state.Store.LaunchOf(uploaderRefresh)));
        Assert.Equal(200, (await Post("/auth/jwt/refresh", new JsonObject { ["application_token"] = "x" }, Cookie(ProtocolLiterals.RefreshCookie, uploaderRefresh), ("X-App-Id", "client"))).Status);
        using (var con = state.Store.Open())
            Assert.Equal(1L, con.Scalar("SELECT COUNT(DISTINCT launch) FROM tokens WHERE account_id = ? AND launch IS NOT NULL", Account));
        // the placeholder alone, with a session that is not the server's, or with a JWT in the session header, is no credential
        Assert.Equal(401, (await Post("/auth/jwt/refresh", new JsonObject(), ("X-Hun-Session", game.Tokens!.Access(Account, 4)), ("X-App-Id", "client"), Cookie(ProtocolLiterals.RefreshCookie, "refresh_token"))).Status);
        Assert.Equal(401, (await Post("/auth/jwt/refresh", new JsonObject(), ("X-App-Id", "client"), Cookie(ProtocolLiterals.RefreshCookie, "refresh_token"))).Status);
        Assert.Equal(401, (await Post("/auth/jwt/refresh", new JsonObject(), ("X-Hun-Session", "nope"), ("X-App-Id", "client"), Cookie(ProtocolLiterals.RefreshCookie, "refresh_token"))).Status);
    }

    [Fact]
    public async Task TestTheUploadersTokensEndWithTheLaunchOfItsSessionNotSevenDaysAfterTheirOwnCreation()
    {
        var launch = Store.NewLaunch();
        var session = state.Store.CreateToken(Account, Lifetimes.Session, launch: launch);
        var start = Store.Now() - 6 * 86400 - 43200;  // the game started 6.5 days ago
        using (var con = state.Store.Open()) con.Exec("UPDATE tokens SET created_ts = ?, expires_ts = ? WHERE hash = ?", start, start + 7 * 86400, Store.Hash(session));
        var reply = await Post("/auth/jwt/refresh", new JsonObject { ["application_token"] = "x" }, [("X-Hun-Session", session), ("X-App-Id", "client"), Cookie(ProtocolLiterals.RefreshCookie, "refresh_token")]);
        Assert.Equal(200, reply.Status);
        var (access, refresh) = ((string)Body(reply)["access_token"]!, (string)Body(reply)["refresh_token"]!);
        var left = start + 7 * 86400 - Store.Now();  // 12 hours
        Assert.InRange((long)Claims(refresh)["exp"]! - Store.Now(), left - 5, left);
        Assert.InRange((long)Claims(access)["exp"]! - Store.Now(), 890, 900);
        Assert.Matches($@"Max-Age=4[23]\d\d\d;", Cookie(reply, ProtocolLiterals.RefreshCookie));
        // a use slides it only to the launch's deadline
        Assert.Equal(200, (await Post("/auth/jwt/refresh", new JsonObject(), Cookie(ProtocolLiterals.RefreshCookie, refresh), ("X-App-Id", "client"))).Status);
        using (var con = state.Store.Open())
            Assert.InRange((long)con.Scalar("SELECT expires_ts FROM tokens WHERE hash = ?", Store.Hash(refresh))!, start + 7 * 86400 - 5, start + 7 * 86400);
        // its last minute: nothing is issued that the game could hold for seconds only
        using (var con = state.Store.Open()) con.Exec("UPDATE tokens SET created_ts = ?, expires_ts = ? WHERE launch = ?", Store.Now() - 7 * 86400 + 30, Store.Now() + 3600, launch);
        Assert.Equal(401, (await Post("/auth/jwt/refresh", new JsonObject(), Cookie(ProtocolLiterals.RefreshCookie, refresh), ("X-App-Id", "client"))).Status);
        Assert.Equal(401, (await Post("/auth/jwt/refresh", new JsonObject(), ("X-Hun-Session", session), ("X-App-Id", "client"), Cookie(ProtocolLiterals.RefreshCookie, "refresh_token"))).Status);
        // a launch past its seven days: neither the session nor a refresh JWT of it refreshes
        using (var con = state.Store.Open()) con.Exec("UPDATE tokens SET created_ts = created_ts - 86400, expires_ts = ? WHERE launch = ?", Store.Now() + 3600, launch);
        Assert.Equal(401, (await Post("/auth/jwt/refresh", new JsonObject(), Cookie(ProtocolLiterals.RefreshCookie, refresh), ("X-App-Id", "client"))).Status);
        Assert.Equal(401, (await Post("/auth/jwt/refresh", new JsonObject(), ("X-Hun-Session", session), ("X-App-Id", "client"), Cookie(ProtocolLiterals.RefreshCookie, "refresh_token"))).Status);
    }

    [Fact]
    public async Task TestAHuntStartedLateInTheRunEndsWithTheRunSoThePurgeOfTheRunsFirstRowsLeavesNothingToRefreshWith()
    {
        var first = game.Tokens!.Launch(Account);
        var access = (string)first["access_token"]!;
        var launch = state.Store.LaunchOf(access)!;
        var start = Store.Now() - 6 * 86400 - 43200;  // the game started 6.5 days ago: its session ends in 12 hours
        using (var con = state.Store.Open()) con.Exec("UPDATE tokens SET created_ts = ?, expires_ts = MIN(expires_ts, ?) WHERE launch = ?", start, start + 7 * 86400, launch);
        // a hunt started now in that game: its session ends with the run, not 7 days from now
        var hunt = (string)Body(await Post("/v1/session/start_single_player", new JsonObject { ["oauth_access_token"] = access, ["lodge_id"] = 101, ["reserve"] = 2 }, Bearer(access)))["session_id"]!;
        using (var con = state.Store.Open())
            Assert.InRange((long)con.Scalar("SELECT expires_ts FROM tokens WHERE hash = ?", Store.Hash(hunt))!, start + 7 * 86400 - 5, start + 7 * 86400);
        // 12 hours later every row of the run has ended and the purge takes them all: the uploader finds no session to refresh with
        using (var con = state.Store.Open()) con.Exec("UPDATE tokens SET created_ts = created_ts - 43201, expires_ts = expires_ts - 43201 WHERE launch = ?", launch);
        state.Store.PurgeExpired();
        using (var con = state.Store.Open()) Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM tokens WHERE launch = ?", launch));
        Assert.Equal(401, (await Post("/auth/jwt/refresh", new JsonObject { ["application_token"] = "x" }, [("X-Hun-Session", hunt), ("X-App-Id", "client"), Cookie(ProtocolLiterals.RefreshCookie, "refresh_token")])).Status);
    }

    [Fact]
    public async Task TestRefreshingAgainAndAgainAddsNoRefreshToken()
    {
        var refresh = game.Tokens!.LaunchUrl(Account).Split('/')[9];
        for (var i = 0; i < 20; i++)
        {
            var reply = await Post("/auth/jwt/refresh", new JsonObject { ["application_token"] = "x" }, Cookie(ProtocolLiterals.RefreshCookie, refresh), ("X-App-Id", "client"));
            Assert.Equal(200, reply.Status);
            Assert.Equal(refresh, (string)Body(reply)["refresh_token"]!);
            Assert.StartsWith($"{ProtocolLiterals.RefreshCookie}={refresh};", Cookie(reply, ProtocolLiterals.RefreshCookie));
        }
        using var con = state.Store.Open();
        Assert.Equal(1L, con.Scalar("SELECT COUNT(*) FROM tokens WHERE account_id = ? AND idle_s IS NOT NULL", Account));  // the launch's own, nothing per refresh
        // a token that has been idle for a day, or is 7 days old, is refused
        con.Exec("UPDATE tokens SET expires_ts = ? WHERE hash = ?", Store.Now() - 1, Store.Hash(refresh));
        Assert.Equal(401, (await Post("/auth/jwt/refresh", new JsonObject(), Cookie(ProtocolLiterals.RefreshCookie, refresh))).Status);
        con.Exec("UPDATE tokens SET created_ts = ?, expires_ts = ? WHERE hash = ?", Store.Now() - 7 * 86400 - 5, Store.Now() + 3600, Store.Hash(refresh));
        Assert.Equal(401, (await Post("/auth/jwt/refresh", new JsonObject(), Cookie(ProtocolLiterals.RefreshCookie, refresh))).Status);
    }

    [Fact]
    public async Task TestRefreshNeverReturnsAnExpiredToken()
    {
        var refresh = game.Tokens!.Refresh(Account, 1);
        var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var (app, scope) in new[] { ("client", 4), ("web", 1) })
        {
            var reply = await Post("/auth/jwt/refresh", new JsonObject { ["application_token"] = "x" }, Cookie(ProtocolLiterals.RefreshCookie, refresh), ("X-App-Id", app));
            Assert.Equal(200, reply.Status);
            var body = Body(reply);
            var (access, newRefresh) = ((string)body["access_token"]!, (string)body["refresh_token"]!);
            Assert.True((long)Claims(access)["exp"]! >= before + 899, "fresh: now + 900 s");
            Assert.Equal(scope, (int)Claims(access)["scp"]!);
            Assert.Equal(Account, state.Store.ResolveToken(access));
            Assert.Equal(refresh, newRefresh);  // the same token (#1764), still good
            Assert.Equal(Account, game.Tokens!.UseRefresh(newRefresh)?.Account);
            Assert.Equal(63072000, (long)body["expires_in"]!);
            Assert.Matches($@"^{ProtocolLiterals.AccessCookie}=[\w.-]+; HttpOnly; Max-Age=63072000; Path=/; SameSite=lax; Secure$", Cookie(reply, ProtocolLiterals.AccessCookie));
            Assert.Matches($@"^{ProtocolLiterals.RefreshCookie}=[\w.-]+; HttpOnly; Max-Age=60[34]\d\d\d; Path=/auth/jwt/refresh; SameSite=lax; Secure$", Cookie(reply, ProtocolLiterals.RefreshCookie));  // about 7 days
        }
        // the refresh token may also come in the body
        Assert.Equal(200, (await Post("/auth/jwt/refresh", new JsonObject { ["application_token"] = "x", ["refresh_token"] = refresh })).Status);
        // nothing that refreshes: an expired or foreign token, a bare access token, nothing at all
        var expired = game.Tokens!.Sign(Account, "refresh", 1, TimeSpan.FromSeconds(-5));
        Assert.Equal(401, (await Post("/auth/jwt/refresh", new JsonObject(), Cookie(ProtocolLiterals.RefreshCookie, expired))).Status);
        Assert.Equal(401, (await Post("/auth/jwt/refresh", new JsonObject(), Cookie(ProtocolLiterals.RefreshCookie, "not-a-token"))).Status);
        Assert.Equal(401, (await Post("/auth/jwt/refresh", new JsonObject(), Bearer(game.Tokens!.Access(Account, 4)))).Status);
        Assert.Equal(401, (await Post("/auth/jwt/refresh", new JsonObject(), ("X-Hun-Session", game.Tokens!.Access(Account, 4)))).Status);  // a JWT is no session
        Assert.Equal(401, (await Post("/auth/jwt/refresh", new JsonObject())).Status);
        // a session id is no credential either
        Assert.Equal(401, (await Post("/auth/jwt/refresh", new JsonObject(), ("X-Hun-Session", state.Store.CreateToken(Account, Lifetimes.Session)), ("X-App-Id", "client"))).Status);
        Assert.Equal(401, (await Post("/auth/jwt/refresh", new JsonObject { ["refresh_token"] = game.Tokens!.Access(Account, 4) })).Status);  // nor an access JWT in the body
    }

    [Fact]
    public async Task TestALocalServerRefreshesForItsOneAccount()
    {
        await StartAsync(offline: true);
        var reply = await Post("/auth/jwt/refresh", new JsonObject());
        Assert.Equal(200, reply.Status);
        Assert.Equal(state.LocalAccount, (long)Claims((string)Body(reply)["access_token"]!)["sub"]!);
    }

    // ---- start of a session

    [Fact]
    public async Task TestStartSinglePlayerGivesASessionAndALaunchUrlTheGameCanUse()
    {
        var (access, _) = await Tokens();
        var body = new JsonObject { ["oauth_access_token"] = access, ["time"] = 480, ["loadout_id"] = 0, ["lodge_id"] = 101, ["reserve"] = 2 };
        Assert.Equal("state", (await Post("/v1/session/start_single_player?locale=en_US", body)).Source);  // the token in the body alone
        var reply = await Post("/v1/session/start_single_player?locale=en_US", body, Bearer(access));
        Assert.Equal(("state", 200), (reply.Source, reply.Status));
        var (session, network) = ((string)Body(reply)["session_id"]!, (long)Body(reply)["network_id"]!);
        Assert.Matches("^[0-9a-f]{40}$", session);
        Assert.Equal(Account, state.Store.ResolveToken(session));
        Assert.Contains($"{ProtocolLiterals.LaunchSessionCookie}={session}; Path=/;", reply.Headers.Single(h => h.Value.StartsWith(ProtocolLiterals.LaunchSessionCookie) && h.Value.Contains("Path=/;")).Value);
        Assert.Contains(reply.Headers, h => h.Value.StartsWith($"{ProtocolLiterals.LaunchNetworkCookie}={network}; Path=/v1/session/;"));
        using var con = state.Store.Open(Account);
        Assert.Equal((101L, 2L), ((long)con.Scalar("SELECT location_id FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1")!,
                                  (long)con.Scalar("SELECT reserve FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1")!));  // the lodge of the lodge_id

        // the launch URL the game is started with: its tokens are the player's
        var url = game.Tokens!.LaunchUrl(Account, session);
        var m = System.Text.RegularExpressions.Regex.Match(url, $@"\A{ProtocolLiterals.LaunchScheme}://game_web\.test/{session}/lang/en_US/access_token/([\w.-]+)/refresh_token/([\w.-]+)\z");
        Assert.True(m.Success, url);
        Assert.Equal(Account, state.Store.ResolveToken(m.Groups[1].Value));
        Assert.Equal(Account, game.Tokens.UseRefresh(m.Groups[2].Value)?.Account);
        Assert.Equal((4, 4), ((int)Claims(m.Groups[1].Value)["scp"]!, (int)Claims(m.Groups[2].Value)["scp"]!));
    }

    [Fact]
    public async Task TestATutorialSessionConnectsToTheTutorialAndLeavesTheAccountAlone()
    {
        var (access, _) = await Tokens();
        var client = (string session) => new[] { Bearer(access), ("X-Hun-Session", session) };
        var connectBody = new JsonObject { ["client_version"] = 1, ["g_data"] = new JsonObject(), ["suspicious_dll"] = 0 };
        long Expeditions() { using var con = state.Store.Open(Account); return (long)con.Scalar("SELECT COUNT(*) FROM expeditions WHERE account_id = $a")!; }
        long Guid1Slot() { using var con = state.Store.Open(Account); return (long)con.Scalar("SELECT slot FROM items WHERE account_id = $a AND guid = 1")!; }

        foreach (var bad in new[] { 6, -1, 99 })
            Assert.Equal(400, (await Post("/v1/session/start_tutorial", new JsonObject { ["oauth_access_token"] = access, ["tutorial_id"] = bad, ["loadout_id"] = 0 })).Status);
        Assert.Equal(0, Expeditions());

        foreach (var (id, reserve, tutorial) in new[] { (0, 2, 1), (1, 2, 1), (2, 4, 2), (3, 1, 3), (4, 10, 4), (5, 2, 5) })
        {
            var started = await Post("/v1/session/start_tutorial?locale=en_US", new JsonObject { ["oauth_access_token"] = access, ["tutorial_id"] = id, ["loadout_id"] = 0 }, Bearer(access));
            Assert.Equal(200, started.Status);
            var session = (string)Body(started)["session_id"]!;
            Assert.Matches("^[0-9a-f]{40}$", session);
            Assert.Equal(2, started.Headers.Count(h => h.Value.StartsWith(ProtocolLiterals.LaunchSessionCookie + "=" + session)));
            Assert.Contains(started.Headers, h => h.Value.StartsWith(ProtocolLiterals.LaunchNetworkCookie + "="));

            var expedition = Body(await Post(ProtocolLiterals.WebRpcBase + "/connect", connectBody, client(session)))["expedition"]!;
            Assert.Equal((1, tutorial, 0, (reserve - 1) * 100), ((int)expedition["mode"]!, (int)expedition["tutorial"]!, (int)expedition["expedition_id"]!, (int)expedition["lodge"]!));
            var entry = APP["tutorials"]!.AsArray().Single(t => (int)t!["id"]! == tutorial)!;
            Assert.Equal((entry["x"]!.ToJsonString(), entry["y"]!.ToJsonString(), entry["z"]!.ToJsonString()), (expedition["x"]!.ToJsonString(), expedition["y"]!.ToJsonString(), expedition["z"]!.ToJsonString()));
            Assert.Equal(APP["tutorials"]!.ToJsonString(), expedition["tutorial_data"]!.ToJsonString());
            Assert.Equal("[1000,0,0,720,0.1,0,0]", $"[{expedition["dir_x"]},{expedition["dir_y"]},{expedition["dir_z"]},{expedition["start_time"]},{expedition["weather"]},{expedition["end_time"]},{expedition["disruptive"]}]");
        }
        Assert.Equal(0, Expeditions());  // none opened

        Assert.Equal("{\"err\": 0}", Encoding.UTF8.GetString((await Get(ProtocolLiterals.WebRpcBase + "/ping")).Body));
        var scenario = await Post(ProtocolLiterals.WebRpcBase + "/heartbeatScenario", new JsonObject { ["events"] = new JsonArray(new JsonObject { ["event"] = 26, ["id"] = "basic_tutorial", ["score"] = 0 }) });
        Assert.Equal((200, "{\"err\": 0}", "state"), (scenario.Status, Encoding.UTF8.GetString(scenario.Body), scenario.Source));
        Assert.Equal(0, Expeditions());

        // the scenario's own item numbers are not the account's
        using (var seed = state.Store.Open(Account)) seed.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 1, 5, 0, '{}', NULL)");
        var before = Guid1Slot();
        var move = await Post("/v1/inventory/move_multiple2", new JsonObject { ["mapping"] = new JsonArray(new JsonObject { ["item_guid"] = 1, ["slot_id"] = before + 5 }), ["clonedItems"] = new JsonArray() }, Bearer(access));
        Assert.Equal("null", Encoding.UTF8.GetString(move.Body));
        Assert.Equal(before, Guid1Slot());

        // the next hunt is as before
        await Post("/v1/session/start_single_player", new JsonObject { ["oauth_access_token"] = access, ["lodge_id"] = 101, ["reserve"] = 2 }, Bearer(access));
        await Post("/v1/inventory/move_multiple2", new JsonObject { ["mapping"] = new JsonArray(new JsonObject { ["item_guid"] = 1, ["slot_id"] = before + 5 }), ["clonedItems"] = new JsonArray() }, Bearer(access));
        Assert.Equal(before + 5, Guid1Slot());
        Assert.Equal(1, Expeditions());
    }

    [Fact]
    public async Task TestOneGamesHuntsTutorialAndInGameLaunchesAreOneRunAndASecondGameIsTwoRunsAtOnce()
    {
        // #1761, 🎮: the launcher's launch gives the game its access, refresh and session tokens; each hunt or tutorial it starts makes a session of its own, and the game then sends the hunt's session and its access token side by side
        var alerts = new List<string>();
        state.Guard.Post = alerts.Add;
        var now = state.Clock();
        state.Clock = () => now;
        var events = new JsonObject { ["events"] = new JsonArray() };
        async Task Play(int minutes, params (string, string)[][] callers)
        {
            for (var t = 0; t < minutes * 2; t++, now += 30)
                foreach (var caller in callers)
                    Assert.Equal(200, (await Post(ProtocolLiterals.WebRpcBase + "/heartbeat", events.DeepClone(), caller)).Status);
        }
        var first = game.Tokens!.Launch(Account);
        var access = (string)first["access_token"]!;
        await Play(3, [Bearer(access)], [("X-Hun-Session", (string)first["session"]!)]);
        foreach (var start in new[] { "/v1/session/start_single_player", "/v1/session/start_single_player", START_TUTORIAL })
        {
            var started = start == START_TUTORIAL
                ? await server.SendAsync("POST", Host, start, [("Content-Type", "application/x-www-form-urlencoded"), Bearer(access)], "tutorial_id=0"u8.ToArray())
                : await Post(start, new JsonObject { ["oauth_access_token"] = access, ["lodge_id"] = 101, ["reserve"] = 2 }, Bearer(access));
            Assert.Equal(200, started.Status);
            await Play(4, [Bearer(access)], [("X-Hun-Session", (string)Body(started)["session_id"]!)]);
        }
        foreach (var (path, form) in new[] { (LAUNCH_START, "start=101&loctype=LODGE&reserve=2&time=540&loadout_id=0"), (LAUNCH_START_MP, "start=101&loctype=LODGE&reserve=2&time=540&loadout_id=0&name=Camp") })
        {
            // the in-game start of a hunt in another reserve or of a multiplayer game: fresh tokens and a session, which the game uses next to the ones it has
            var launched = await server.SendAsync("POST", "api.test", path, [("Content-Type", "application/x-www-form-urlencoded")], Encoding.ASCII.GetBytes($"{form}&oauth_access_token={access}"));
            Assert.Equal((path, 200), (path, launched.Status));
            var fresh = Body(launched);
            await Play(4, [Bearer(access)], [Bearer((string)fresh["access_token"]!)], [("X-Hun-Session", (string)fresh["session"]!)]);
        }
        Assert.DoesNotContain(alerts, a => a.Contains("\U0001F3AE"));

        var second = game.Tokens.Launch(Account);  // another game of the account, at the same time
        await Play(3, [Bearer(access)], [Bearer((string)second["access_token"]!)]);
        Assert.Contains("Two game runs at once", Assert.Single(alerts, a => a.Contains("\U0001F3AE")));
    }

    [Fact]
    public async Task TestConnectAndHeartbeatTakeTheBearerAndTheSessionOnTheWebHost()
    {
        var session = state.Store.CreateToken(Account, Lifetimes.Session);
        var (access, _) = await Tokens();
        var client = new[] { Bearer(access), ("X-Hun-Session", session), ("X-App-Id", "client") };
        var connect = await Post(ProtocolLiterals.WebRpcBase + "/connect", new JsonObject { ["client_version"] = 1, ["g_data"] = new JsonObject(), ["suspicious_dll"] = 0 }, client);
        Assert.Equal(("state", 200), (connect.Source, connect.Status));
        Assert.Equal(Account, (long)Body(connect)["account"]!["user_id"]!);
        // a heartbeat with the session alone, and one with the bearer alone
        var events = new JsonObject { ["events"] = new JsonArray(), ["xpos"] = 0 };
        Assert.Equal("state", (await Post(ProtocolLiterals.WebRpcBase + "/heartbeat", events, ("X-Hun-Session", session))).Source);
        Assert.Equal("state", (await Post(ProtocolLiterals.WebRpcBase + "/heartbeat", events, Bearer(access))).Source);
        Assert.Equal("state", (await Post(ProtocolLiterals.WebRpcBase.ToUpperInvariant() + "/HEARTBEAT", events, Bearer(access))).Source);  // any case
        Assert.Equal(401, (await Post(ProtocolLiterals.WebRpcBase + "/heartbeat", events)).Status);  // no token on a community server
    }

    [Fact]
    public async Task TestTheFirstHeartbeatsZeroQuantityRowsChangeNothing()
    {
        var (access, _) = await Tokens();
        var before = Py.Dumps(state.Inventory(Account));
        var rows = new JsonArray(state.Inventory(Account).Select(i => (JsonNode?)new JsonObject
        { ["event"] = 6, ["item"] = (string)i!["guid"]!, ["parent_item"] = "", ["quantity"] = 0 }).ToArray());
        rows.Add(new JsonObject { ["event"] = 101, ["direction"] = "enter", ["location_name"] = "TEST_LODGE", ["x"] = 1, ["y"] = 2, ["z"] = 3 });
        var reply = await Post(ProtocolLiterals.WebRpcBase + "/heartbeat", new JsonObject { ["events"] = rows }, Bearer(access));
        Assert.Equal(("state", 0), (reply.Source, (int)Body(reply)["err"]!));
        Assert.Equal(before, Py.Dumps(state.Inventory(Account)));
        // the same row with a quantity still uses the item up
        await Post(ProtocolLiterals.WebRpcBase + "/heartbeat", new JsonObject { ["events"] = new JsonArray(new JsonObject { ["event"] = 6, ["item"] = "200", ["parent_item"] = "", ["quantity"] = 3 }) }, Bearer(access));
        Assert.Equal(7, (long)state.Inventory(Account).Single(i => (string)i!["guid"]! == "200")!["units"]!);
    }

    // ---- the pages' calls

    [Fact]
    public async Task TestMeReadWithGetAnswersEachAccountItsOwnProfile()
    {
        const long other = Account + 1;
        state.CreateAccount(other, "second");
        foreach (var (id, handle) in new[] { (Account, "tester"), (other, "second") })
        {
            var me = Body(await Get("/v1/Me/me?locale=en_US", Bearer((await Tokens(id)).Access)));
            Assert.Equal((id, handle), ((long)me["id"]!, (string)me["handle"]!));
        }
        Assert.NotEqual("state", (await Get("/v1/Me/me")).Source);  // no token: no profile
    }

    [Fact]
    public async Task TestLowerCasePathsAndJsonBodiesReachTheHandlers()
    {
        var (access, _) = await Tokens();
        var token = new JsonObject { ["oauth_access_token"] = access };
        var poll = Body(await Post("/v1/me/poll?locale=en_US", token));
        Assert.Equal(["active_campaign", "campaign_stylesheet", "community_campaign_stylesheet", "last_hunt_update_ts"],
            new[] { "active_campaign", "campaign_stylesheet", "community_campaign_stylesheet", "last_hunt_update_ts" }.Where(k => poll[k] is not null));
        Assert.Equal(182, (double)poll["ems"]!);
        Assert.NotNull(Body(await Post("/v1/me/me?locale=en_US", token))["handle"]);

        // the in-game inventory page's move: `mapping` is a string in the JSON body, the reply `null`
        var move = await Post("/v1/inventory/move_multiple2?locale=en_US", new JsonObject
        { ["mapping"] = """[{"item_guid": 200, "slot_id": 5}]""", ["clonedItems"] = "[]", ["oauth_access_token"] = access }, Bearer(access));
        Assert.Equal(("state", "null"), (move.Source, Encoding.UTF8.GetString(move.Body)));
        Assert.Equal(5, (long)state.Inventory(Account).Single(i => (string)i!["guid"]! == "200")!["slot"]!);
        Assert.Equal("""{"success": false}""", Encoding.UTF8.GetString((await Post("/v1/inventory/buy?locale=en_US", new JsonObject { ["item_id"] = 999999, ["amount"] = 1, ["wallet"] = "GOLD" }, Bearer(access))).Body));

        Assert.Equal("""{"active": [], "completed": [], "available": [], "states": {}}""", Encoding.UTF8.GetString((await Post("/v1/mission/missions?locale=en_US", token)).Body));
        Assert.Equal("[]", Encoding.UTF8.GetString((await Post("/v1/network/list", new JsonObject(), Bearer(access))).Body));
        Assert.Equal("[]", Encoding.UTF8.GetString((await Get("/v1/game/user/loadout?locale=en_US", Bearer(access))).Body));
        // any case reaches the same handler
        Assert.Equal("state", (await Post("/v1/Me/Poll", token)).Source);
    }

    [Fact]
    public async Task TestExpeditionListSaysHasMoreInsteadOfTotal()
    {
        var (access, _) = await Tokens();
        for (var i = 0; i < 3; i++)
            await Post("/v1/session/start_single_player", new JsonObject { ["oauth_access_token"] = access, ["lodge_id"] = 101, ["reserve"] = 2 });
        async Task<JsonNode> List(int limit) => Body(await Post("/v1/expedition/list?locale=en_US", new JsonObject { ["user_id"] = Account, ["limit"] = limit, ["offset"] = 0 }, Bearer(access)));
        var page = await List(2);
        Assert.Equal((2, true), (page["expeditions"]!.AsArray().Count, (bool)page["has_more"]!));
        page = await List(10);
        Assert.Equal((3, false), (page["expeditions"]!.AsArray().Count, (bool)page["has_more"]!));
        // another player's list is the empty reply, which says it too
        var other = Body(await Post("/v1/expedition/list", new JsonObject { ["user_id"] = 5, ["limit"] = 10, ["offset"] = 0 }, Bearer(access)));
        Assert.Equal(("[]", false), (other["expeditions"]!.ToJsonString(), (bool)other["has_more"]!));
    }

    [Fact]
    public async Task TestTheInGameCatalogueAndTheNewsFeed()
    {
        var (access, _) = await Tokens();
        var catalogue = Body(await Post("/v1/application/client_application?locale=en_US", new JsonObject { ["lang"] = "en_us" }, Bearer(access)));
        Assert.Equal(["items", "locale", "locations", "mission_groups", "missions", "reserves", "season", "species"], catalogue.AsObject().Select(kv => kv.Key).Order());
        Assert.Equal("en_us", (string)catalogue["locale"]!);
        Assert.Equal("[241,14]", catalogue["species"]!.AsArray().Single(s => (long)s!["id"]! == 17)!["ethicalAmmo"]!.ToJsonString());  // the permitted ammo of the species
        Assert.Equal(APP["items"]!.AsArray().Count, catalogue["items"]!.AsArray().Count);
        // the previous in-game page reads the catalogue again only when this differs: it rests on what the texts say, in every language, not on which objects hold them
        async Task<string> Token() => (string)Body(await Post("/v1/Application/application_token", new JsonObject(), Bearer(access)))["token"]!;
        MissionTexts German(string text) => new([], new() { ["de"] = new() { ["k1000001.name"] = text } });
        state.Texts = German("eins");
        var token = await Token();
        Assert.NotEmpty(token);
        state.Texts = German("eins");
        Assert.Equal(token, await Token());
        state.Texts = German("zwei");
        Assert.NotEqual(token, await Token());

        var feed = Body(await Get("/v1/splash/feed_data?locale=en_US"));
        Assert.Equal((NoticeSubject, "[]"), ((string)feed["splashes"]![0]!["subject"]!, feed["posts"]!.ToJsonString()));
    }

    [Fact]
    public async Task TestTheLauncherPageIsTheSignInAndTheSteamTicketIsRefused()
    {
        var page = await Get("/launcher");
        Assert.Equal(200, page.Status);
        Assert.Contains("Sign in with Steam", Encoding.UTF8.GetString(page.Body));
        var ticket = await Post("/auth/emotelauncher/token", new JsonObject { ["applications"] = new JsonArray(), ["session_id"] = "00" });
        Assert.Equal(401, ticket.Status);
        Assert.Equal("auth.invalid_steam_ticket", (string)Body(ticket)["error"]!["code"]!);
    }

    [Fact]
    public async Task TestTheLauncherSignsInOnOurSiteWhileItPollsTheGameHost()
    {
        static (string, string) Xhr() => ("X-Requested-With", "XMLHttpRequest");
        var link = Body(await server.SendAsync("POST", Host, "/auth/link", [Xhr()], []));
        var code = (string)link["code"]!;
        Assert.Equal($"https://web.test/auth/steam/login?link={code}", (string)link["url"]!);  // the player's browser goes to our site, not the game's host
        Assert.Equal("pending", (string)Body(await Get("/auth/link/" + code))["status"]!);

        // in the player's browser, on our site: Steam, the first name, the confirmation
        var start = await server.SendAsync("GET", "web.test", "/auth/steam/login?link=" + code);
        var login = Cookie(start, "hr_login").Split(';')[0]["hr_login=".Length..];
        var returnTo = System.Web.HttpUtility.ParseQueryString(new Uri(start.Headers.Single(h => h.Name == "Location").Value).Query)["openid.return_to"]!;
        var back = await server.SendAsync("GET", "web.test", returnTo["https://web.test".Length..] + "&" + FakeSteam.Assertion(returnTo, "99999999999999992"), [Cookie("hr_login", login)]);
        Assert.Equal("/signin/handle", back.Headers.Single(h => h.Name == "Location").Value);
        Reply Form(string path, string form) => server.SendAsync("POST", "web.test", path,
            [("Content-Type", "application/x-www-form-urlencoded"), ("Origin", "https://web.test"), Cookie("hr_login", login)], Encoding.UTF8.GetBytes(form)).Result;
        Assert.Equal("/signin/confirm", Form("/auth/handle", $"csrf={login}&handle=Launched").Headers.Single(h => h.Name == "Location").Value);
        Assert.Equal("/signin/done", Form("/auth/confirm", $"csrf={login}").Headers.Single(h => h.Name == "Location").Value);

        // the launcher, on the game's host, now gets its session and a launch URL on that host
        var poll = await Get("/auth/link/" + code);
        Assert.Equal("ok", (string)Body(poll)["status"]!);
        var session = Cookie(poll, "hr_session").Split(';')[0]["hr_session=".Length..];
        var launch = await server.SendAsync("POST", Host, "/auth/launch", [Xhr(), ("Origin", "https://" + Host), Cookie("hr_session", session)], []);
        Assert.StartsWith($"{ProtocolLiterals.LaunchScheme}://{Host}/", (string)Body(launch)["url"]!);
    }

    [Fact]
    public async Task TestPhotoLinksOnTheGameWebHostReachTheUploadHandler()
    {
        var reply = await server.SendAsync("POST", Host, State.UPLOAD_PATH + "?uploadType=resumable&upload_id=999", [Bearer(game.Tokens!.Access(Account, 4))], PhotoJpeg());
        Assert.Equal(("state", 404), (reply.Source, reply.Status));  // the state's own "no such upload"
    }

    [Theory]
    [InlineData(Host, "/v1/me/me")]  // the current tool: the web host, the path in any case
    [InlineData(Host, "/v1/Me/me")]
    [InlineData("api.test", "/v1/Me/me")]  // the first releases: the API host
    public async Task TheBackupToolsUserAgentIsRefusedOnTheApiPaths(string host, string path)
    {
        var reply = await server.SendAsync("POST", host, path, [("User-Agent", ServerApp.BackupToolAgent)], []);
        Assert.Equal((403, "denied", "backup tool"), (reply.Status, reply.Source, reply.Note));
    }

    /// <summary>What the game sends (its own requests; the in-game browser of the current build and of the old launcher) and a browser's near miss: never refused.</summary>
    [Theory]
    [InlineData("Hunter 4894428")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/144.0.0.0 Safari/537.36")]
    [InlineData("Mozilla/5.0 (Windows NT 6.2; WOW64) AppleWebKit/537.22 (KHTML, like Gecko) Chrome/25.0.1364.152 Safari/537.22")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36")]
    public async Task OtherUserAgentsAreNotRefusedOnTheApiPaths(string agent)
    {
        var reply = await server.SendAsync("POST", Host, "/v1/me/me", [("User-Agent", agent)], []);
        Assert.NotEqual("backup tool", reply.Note);
    }

    [Fact]
    public async Task TheBackupToolsUserAgentIsNotRefusedOnAPage()
    {
        var reply = await server.SendAsync("GET", Host, "/client", [("User-Agent", ServerApp.BackupToolAgent)]);
        Assert.NotEqual("backup tool", reply.Note);
    }

    [Fact]
    public void TestAnyCaseOfAHandlersPathIsItsCanonicalOneAndAnotherPathStaysAsSent()
    {
        Assert.Equal(POLL, NewBuild.Canonical("/v1/me/poll"));
        Assert.Equal("/v1/Brand/new", NewBuild.Canonical("/v1/Brand/new"));
    }

    [Fact]
    public void TestTheConnectReplyNeverCarriesAnEventOrItsAmmo()
    {
        var connect = Fixtures.CONNECT;
        connect["ingame_event"] = new JsonObject { ["name"] = "season", ["define"] = "SEASON", ["reserves"] = new JsonArray(2) };
        connect["species_ammo"] = new JsonArray(new JsonObject { ["species_id"] = "17", ["ammo"] = new JsonArray(999) });  // a silver-only row
        var own = new State(Path.Combine(tmp, "event.db"), Py.DumpBytes(connect), BASE, ICON, APP, LOCALE, TEXTURES, facts: Fixtures.FactsWithLists(connect));
        var reply = JsonNode.Parse(own.ConnectReply(own.LocalAccount))!;
        Assert.Null(reply["ingame_event"]);
        Assert.Equal("[241,14]", reply["species_ammo"]![0]!["ammo"]!.ToJsonString());
    }

    // ---- which endpoints have an empty reply

    [Theory]
    [InlineData("/v1/application/client_application", false)]
    [InlineData("/v1/splash/feed_data", false)]
    [InlineData("/client", false)]
    [InlineData("/launcher", false)]
    [InlineData("/static/app/3.0.81/client.js", false)]
    [InlineData("/media/avatar/doc_64.jpg", false)]
    [InlineData("/v1/game/user/loadout", true)]
    [InlineData("/v1/mission/missions", true)]
    [InlineData("/v1/me/poll", true)]
    [InlineData("/v1/expedition/list", true)]
    [InlineData("/v1/network/list", true)]
    public void TestEveryNewPathIsClassified(string path, bool perPlayer)
    {
        var host = path.StartsWith("/v1/", StringComparison.Ordinal) ? game.Api : game.GameWeb;
        var rule = EmptyReplies.Find(game, new Req("GET", host, path, "", _ => null, [], true));
        Assert.Equal(perPlayer, rule is not null);
    }

    [Fact]
    public void TestAPathTheTableDoesNotKnowHasNoEmptyReply()
    {
        var unknown = new Req("POST", game.Api, "/v1/brand/new", "", _ => null, [], true);
        Assert.Null(EmptyReplies.Find(game, unknown));
    }

    static async Task<(DefaultHttpContext Ctx, byte[] Body)> Rewritten(Game g, string target, string body, string contentType)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var ctx = new DefaultHttpContext();
        ctx.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>(new Microsoft.AspNetCore.Http.Features.HttpRequestFeature { RawTarget = target });
        ctx.Request.Host = new HostString("game_web.test");
        ctx.Request.Method = "POST";
        ctx.Request.ContentType = contentType;
        ctx.Request.ContentLength = bytes.Length;
        ctx.Request.Body = new MemoryStream(bytes);
        ctx.Request.Path = target[..target.IndexOf('?')];
        await NewBuild.Rewrite(ctx, g);
        using var read = new MemoryStream();
        await ctx.Request.Body.CopyToAsync(read);
        return (ctx, read.ToArray());
    }

    [Fact]
    public async Task TestAJsonBodyBecomesAFormWhateverItsMembersHold()
    {
        var g = new Game(Cfg, null, tmp);
        var (ctx, body) = await Rewritten(g, "/v1/me/poll?x=1", """{"a b&c":"x&y=z","n":null,"arr":[1,2],"b":true}""", "application/json");
        var form = Py.ParseQs(Encoding.UTF8.GetString(body));
        Assert.True(form.ContainsKey("a b&c"), Encoding.UTF8.GetString(body));
        Assert.Equal(["x&y=z"], form["a b&c"]);
        Assert.Equal(["[1,2]"], form["arr"]);
        Assert.Equal(["true"], form["b"]);
        Assert.Equal(("api.test", "/v1/Me/poll", "x=1"), (ctx.Request.Host.Host, ctx.Request.Path.Value, ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()!.RawTarget.Split('?')[1]));
        foreach (var unchanged in new[] { "not json", "[1,2]" })
            Assert.Equal(unchanged, Encoding.UTF8.GetString((await Rewritten(g, "/v1/me/poll?x=1", unchanged, "application/json")).Body));
    }
}
