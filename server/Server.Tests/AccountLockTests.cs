using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;

namespace Resurgence.Server.Tests;

/// <summary>The operator's account locks (docs/server.md#account-locks): the commands and the admin API, every way in refused with `locked`, every read of the others answering a locked handle as one that does not exist,
/// no row of the account changed, and an unlock that gives all of it back. Two invented players who are friends: viewer_one and locked_one.</summary>
[Trait("Category", "Integration")]
public class AccountLockTests : SeasonTestBase
{
    const string Web = "web.test", Site = "https://web.test", Unknown = "nobody_here";
    const string SteamLocked = "76561190000004001", SteamViewer = "76561190000004002", SteamOther = "76561190000004003", SteamLate = "76561190000004004";
    const long Viewer = 40, Target = 41, Recruit = 42, Late = 43;
    static readonly string Verifier = new('v', 43);
    readonly FakeSteam fake = new();
    readonly DateTimeOffset clock = new(2027, 1, 15, 12, 0, 0, TimeSpan.Zero);

    void Players()
    {
        state.CreateAccount(Viewer, "viewer_one", SteamViewer);
        state.CreateAccount(Target, "locked_one", SteamLocked);
        state.Store.AddFriend(Viewer, Target);
        state.Store.AddFriend(Target, Viewer);  // accepts: they are friends
    }

    void Lock() => Assert.Equal(200, Locks.LockAccount(state, "locked_one", "a dispute").Status);

    void Unlock() => Assert.Equal(200, Locks.UnlockAccount(state, SteamLocked).Status);

    /// <summary>A session the lock did not end: one a race with the lock, or an older server, left. The store refuses to make one for a locked account, so the row is written by hand.</summary>
    string Raced(string? kind = null)
    {
        var cookie = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        using var con = state.Store.Open();
        con.Exec("INSERT INTO web_sessions (hash, account_id, expires_ts, kind) VALUES (?, ?, 4102444800, ?)", Store.Hash(cookie), Target, kind);
        return cookie;
    }

    long Count(string table, long account)
    {
        using var con = state.Store.Open();
        return (long)con.Scalar($"SELECT COUNT(*) FROM {table} WHERE account_id = ?", account)!;
    }

    /// <summary>Every row of the account, sorted: its per-player tables, its accounts row without the flag and, with <paramref name="boards"/>, its board rows.</summary>
    string Rows(long account, bool boards)
    {
        static string Line(object[] r) => string.Join("|", r.Select(v => v is byte[] b ? Convert.ToHexString(b) : Convert.ToString(v, CultureInfo.InvariantCulture)));
        var lines = new List<string>();
        using (var con = state.Store.Open(account))
            foreach (var table in Store.PlayerTables)
                lines.AddRange(con.Rows($"SELECT * FROM {table} WHERE account_id = $a").Select(r => $"{table}: {Line(r)}"));
        using (var all = state.Store.Open())
        {
            lines.AddRange(all.Rows("SELECT id, steam_id64, handle, created_ts, claimed_ts, seasonal_events, start_kit, account FROM accounts WHERE id = ?", account).Select(r => $"accounts: {Line(r)}"));
            if (boards) lines.AddRange(all.Rows("SELECT * FROM bests WHERE account_id = ?", account).Select(r => $"bests: {Line(r)}"));
        }
        lines.Sort(StringComparer.Ordinal);
        return string.Join("\n", lines);
    }

    static string Text(Reply r) => $"{r.Status} {Encoding.UTF8.GetString(r.Body)}";

    static string[] HandlesOf(JsonNode? rows) => [.. rows!.AsArray().Select(r => (string)r!["handle"]!)];

    // ---- the commands and the admin API

    [Fact]
    public void TestALockTakesAHandleAUserIdOrASteamIdIsListedAndTheUnlockLiftsIt()
    {
        Players();
        state.CreateAccount(Recruit, "no_steam");
        Assert.Equal((404, $"no account {Unknown}"), Locks.LockAccount(state, Unknown, "r") is var u ? (u.Status, u.Error) : default);
        Assert.Equal((409, "account no_steam has no Steam id: nothing to lock"), Locks.LockAccount(state, "no_steam", null) is var n ? (n.Status, n.Error) : default);
        Assert.Equal(new Locks.LockResult(SteamLocked, Target), Locks.LockAccount(state, "LOCKED_ONE", "a dispute").Done);  // a handle in any case
        var line = Assert.Single(state.Store.LockLines());
        Assert.StartsWith($"locked account\tsteam id {SteamLocked}\taccount {Target}\thandle locked_one\t20", line);
        Assert.EndsWith("\ta dispute", line);
        Assert.Equal(new Locks.LockResult(SteamLocked, Target), Locks.LockAccount(state, Target.ToString(CultureInfo.InvariantCulture), new string('x', 300)).Done);  // by user id, again: the reason is replaced, and cut
        Assert.EndsWith("\t" + new string('x', Holds.MaxReason), Assert.Single(state.Store.LockLines()));
        Assert.Equal(new Locks.LockResult(SteamOther, null), Locks.LockAccount(state, SteamOther, "takedown").Done);  // a Steam id with no account
        Assert.Equal($"locked account\tsteam id {SteamOther}\taccount none\thandle none", string.Join("\t", state.Store.LockLines()[1].Split('\t')[..4]));
        Assert.Equal(new Locks.LockResult(SteamLocked, Target), Locks.UnlockAccount(state, "locked_one").Done);
        Assert.Equal((404, $"Steam id {SteamLocked} is not locked", true), Locks.UnlockAccount(state, "locked_one") is var again ? (again.Status, again.Error, again.NotLocked) : default);
        Assert.Equal((404, $"no account {Unknown}", false), Locks.UnlockAccount(state, Unknown) is var none ? (none.Status, none.Error, none.NotLocked) : default);
        Assert.Equal(200, Locks.UnlockAccount(state, SteamOther).Status);
        Assert.Empty(state.Store.LockLines());
    }

    [Fact]
    public async Task TestTheAdminApiLocksListsAndUnlocksWithTheStatusOfTheCommands()
    {
        Players();
        state.CreateAccount(Recruit, "no_steam");
        Task<HttpResponseMessage> Admin(string path) => server.Http.PostAsync("http://localhost" + path, null);
        Assert.Equal(HttpStatusCode.NotFound, (await Admin($"/admin/lock?who={Unknown}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Admin("/admin/lock?who=no_steam")).StatusCode);
        var locked = await Admin("/admin/lock?who=locked_one&reason=a%20dispute");
        Assert.Equal($$"""{"steam":"{{SteamLocked}}","account":{{Target}},"opened":false}""", await locked.Content.ReadAsStringAsync());
        Assert.True(state.Store.AccountLocked(Target));
        var list = JsonNode.Parse(await server.Http.GetStringAsync("http://localhost/admin/lock"))!.AsArray();
        var row = Assert.Single(list)!;
        Assert.Equal((SteamLocked, Target, "locked_one", "a dispute"), ((string)row["steam"]!, (long)row["account"]!, (string)row["handle"]!, (string)row["reason"]!));
        Assert.Equal(HttpStatusCode.OK, (await Admin($"/admin/unlock?who={SteamLocked}")).StatusCode);
        var notLocked = await Admin($"/admin/unlock?who={SteamLocked}");
        Assert.Equal(HttpStatusCode.NotFound, notLocked.StatusCode);
        Assert.Contains("Not locked", await notLocked.Content.ReadAsStringAsync());
        var unknown = await Admin($"/admin/unlock?who={Unknown}");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Contains("Unknown account", await unknown.Content.ReadAsStringAsync());
        var odd = await Admin("/admin/unlock?who=foo%20is%20not%20locked");  // text that looks like the not-locked error is still an unknown account
        Assert.Equal(HttpStatusCode.NotFound, odd.StatusCode);
        Assert.Contains("Unknown account", await odd.Content.ReadAsStringAsync());
        Assert.False(state.Store.AccountLocked(Target));
    }

    [Fact]
    public void TestThePurgesLeaveALockedAccountsKeysAndReadCountsUntilTheUnlock()
    {
        Players();
        var day = (long)state.Clock() / 86400;
        state.Store.CreateWebSession(Target, TimeSpan.FromDays(1), "app", null, true, "a-key-thumbprint", "tpm");
        Assert.True(state.Store.SaveReadDay(Target, day, 12, 4));
        Lock();
        var later = (long)state.Clock() + 400 * 86400L;  // far past the 90 days of a key and the 14 of a count
        Assert.Equal((0, 0), (state.Store.PurgeDevices(later), state.Store.PurgeReadDays(later)));
        Assert.Single(state.Store.DeviceKeysOf(Target));
        Assert.Single(state.Store.ReadDaysOf(Target));

        Unlock();
        Assert.Equal((1, 1), (state.Store.PurgeDevices(later), state.Store.PurgeReadDays(later)));  // an unlocked account ages out as before
    }

    [Fact]
    public void TestABanOnTopOfALockKeepsTheKeysAndReadCountsUntilTheUnlock()
    {
        Players();
        var day = (long)state.Clock() / 86400;
        state.Store.CreateWebSession(Target, TimeSpan.FromDays(1), "app", null, true, "a-key-thumbprint", "tpm");
        Assert.True(state.Store.SaveReadDay(Target, day, 12, 4));
        Lock();
        AdminApi.Ban(state, "locked_one", "cheated");  // the flag is 1 now, the lock row stays
        var later = (long)state.Clock() + 400 * 86400L;
        Assert.Equal((0, 0), (state.Store.PurgeDevices(later), state.Store.PurgeReadDays(later)));
        Assert.Single(state.Store.DeviceKeysOf(Target));
        Assert.Single(state.Store.ReadDaysOf(Target));
    }

    [Fact]
    public void TestTheGamesListCountsOnlyTheMembersItShows()
    {
        Players();
        state.CreateAccount(Recruit, "recruit_one", SteamOther);
        state.HostGame(Viewer, "host-session", "start=101&loctype=LODGE&reserve=2&time=540&loadout_id=0&name=Camp&max_players=3"u8.ToArray());
        state.HeartbeatReply(Viewer, Events(JsonNode.Parse("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")!));
        var game = (long)Reply(state.NetworkListReply())[0]!["id"]!;
        foreach (var guest in new[] { Target, Recruit })
            Assert.Null(state.JoinGame(guest, Encoding.UTF8.GetBytes($"start=101&loctype=LODGE&network_id={game}&loadout_id=0")).Error);
        string Listed()
        {
            var g = Reply(state.NetworkListReply())[0]!;
            return $"{(long)g["clients_len"]!} {string.Join(",", HandlesOf(g["clients"]))}";
        }
        Assert.Equal("3 viewer_one,locked_one,recruit_one", Listed());

        Lock();
        Assert.Equal("2 viewer_one,recruit_one", Listed());  // the count does not tell that someone hidden is there
    }

    long OpenGame(int max = 3)
    {
        state.HostGame(Viewer, "host-session", Encoding.UTF8.GetBytes($"start=101&loctype=LODGE&reserve=2&time=540&loadout_id=0&name=Camp&max_players={max}"));
        state.HeartbeatReply(Viewer, Events(JsonNode.Parse("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")!));
        return (long)Reply(state.NetworkListReply())[0]!["id"]!;
    }

    (string? Error, string? Session) Join(long who, long game) => state.JoinGame(who, Encoding.UTF8.GetBytes($"start=101&loctype=LODGE&network_id={game}&loadout_id=0"));

    [Fact]
    public void TestAGuestAcceptedBeforeTheLockIsToldNothingOfTheLockedHost()
    {
        Players();
        var game = OpenGame();
        var (error, session) = Join(Target, game);
        Assert.Null(error);
        var before = Reply(state.ConnectReply(Target, session))["network"]!;
        Assert.Equal((false, Viewer), ((bool)before["singleplayer"]!, (long)before["host"]!));
        Assert.Equal("viewer_one", (string)before["clients"]![0]!["handle"]!);

        Assert.Equal(200, Locks.LockAccount(state, "viewer_one", "a dispute").Status);  // the operator's command, the guest's session stays valid
        var after = Reply(state.ConnectReply(Target, session))["network"];
        Assert.True(after is null || (bool)after["singleplayer"]!);  // a hunt of its own
        Assert.DoesNotContain("viewer_one", after?.ToJsonString() ?? "");  // no host id, handle or address
        Assert.Null(after?["clients"]);
        Assert.Empty(Reply(state.NetworkListReply()).AsArray());
        Assert.Equal(0L, state.OnlineCounts().Games);  // the games count is the list's
    }

    [Fact]
    public void TestALockedPlayerCountsTowardNoCapacityAndLeavesRoomForAnEligibleViewer()
    {
        Players();
        state.CreateAccount(Recruit, "recruit_one", SteamOther);
        state.CreateAccount(Late, "late_one", SteamLate);
        var game = OpenGame();
        Assert.Null(Join(Target, game).Error);
        Assert.Null(Join(Recruit, game).Error);
        Assert.Equal("full", Join(Late, game).Error);
        Lock();  // locked_one's seat is free for everyone else
        Assert.Null(Join(Late, game).Error);
        var members = Reply(state.NetworkListReply(Late))[0]!;
        Assert.Equal((3L, "viewer_one,recruit_one,late_one"), ((long)members["clients_len"]!, string.Join(",", HandlesOf(members["clients"]))));
    }

    [Fact]
    public void TestABanAddedToALockKeepsTheHostBansListTheRecruiterAndTheCodeAsTheLockHidesThem()
    {
        // the host bans list and the recruiter shown to a recruit read the lock itself, never the flag a ban on top replaces
        Players();
        state.CreateAccount(Recruit, "recruit_one", SteamOther);
        state.CreateAccount(Late, "late_one", SteamLate);
        state.LoadReferral(JsonNode.Parse("{}"));
        Assert.Equal("ok", state.EnterReferralCode(Target, (string)state.ReferralStatus(Viewer, Site)["code"]!).Status);
        var code = (string)state.ReferralStatus(Target, Site)["code"]!;
        Assert.Equal("ok", state.EnterReferralCode(Recruit, code).Status);
        state.Store.BanFromGames(Viewer, Target);
        Lock();
        Assert.Equal(200, AdminApi.Ban(state, "locked_one", "cheated").Status);  // the flag is 1 now
        Assert.Empty(HandlesOf(state.WebBans(Viewer, Site)["bans"]));
        Assert.False(state.WebUnban(Viewer, "locked_one"));  // the edge stays, the player cannot even name it
        Assert.Empty(HandlesOf(state.ReferralStatus(Viewer, Site)["recruits"]));
        Assert.Null(state.ReferralStatus(Recruit, Site)["recruiter"]);
        Assert.Equal("unknown", state.EnterReferralCode(Late, code).Status);  // never `banned`
    }

    [Fact]
    public void TestALockAddedToABanHidesWhatABanAloneShows()
    {
        Players();
        state.CreateAccount(Late, "late_one", SteamLate);
        state.LoadReferral(JsonNode.Parse("{}"));
        var code = (string)state.ReferralStatus(Target, Site)["code"]!;
        state.Store.BanFromGames(Viewer, Target);
        Assert.Equal(200, AdminApi.Ban(state, "locked_one", "cheated").Status);  // a ban alone: the code reads banned and the edge is listed
        Assert.Equal("banned", state.EnterReferralCode(Late, code).Status);
        Assert.Equal(["locked_one"], HandlesOf(state.WebBans(Viewer, Site)["bans"]));
        Lock();  // the lock is added to the ban: the flag stays 1
        Assert.Equal("unknown", state.EnterReferralCode(Late, code).Status);
        Assert.Empty(HandlesOf(state.WebBans(Viewer, Site)["bans"]));
        Assert.True(state.Store.AccountLocked(Target));
    }

    [Fact]
    public void TestNothingIssuedDuringALockComesAliveAtTheUnlockOrAcrossARestart()
    {
        Players();
        Lock();
        Assert.Null(state.Store.ResolveWebSession(state.Store.CreateWebSession(Target, TimeSpan.FromDays(1))));
        state.Store.AddToken("a-game-token", Target, TimeSpan.FromDays(1));
        Assert.Equal((0L, 0L), (Count("web_sessions", Target), Count("tokens", Target)));  // not even kept
        void Leftover()
        {
            using var con = state.Store.Open();  // what a race with the lock, or an older server, leaves behind
            con.Exec("INSERT OR REPLACE INTO web_sessions (hash, account_id, expires_ts) VALUES (?, ?, 4102444800)", Store.Hash("late-cookie"), Target);
            con.Exec("INSERT OR REPLACE INTO tokens (hash, account_id, created_ts, expires_ts) VALUES (?, ?, 0, 4102444800)", Store.Hash("late-token"), Target);
        }
        Leftover();
        Assert.Null(state.Store.ResolveWebSession("late-cookie"));  // unusable while locked
        using (var con = state.Store.Open())
        {
            con.Begin();
            Locks.Migrate(con);  // the start of the server ends it
            con.Commit();
        }
        Assert.Equal((0L, 0L), (Count("web_sessions", Target), Count("tokens", Target)));
        Leftover();
        Unlock();
        Assert.Null(state.Store.ResolveWebSession("late-cookie"));
        Assert.Equal((0L, 0L), (Count("web_sessions", Target), Count("tokens", Target)));  // the player signs in again
    }

    // ---- what a lock changes, and what it does not

    [Fact]
    public void TestALockEndsEverySessionAndTokenOfTheAccountChangesNoneOfItsRowsAndTheUnlockIsExact()
    {
        Players();
        Harvest(Target, 1, Deer, "70", Second, cm: 10000);
        state.ConnectReply(Target);
        state.Store.CreateToken(Target, Lifetimes.Session);
        new GameTokens(state.Store, Web).Launch(Target);
        state.Store.CreateWebSession(Target, TimeSpan.FromDays(1));
        state.Store.CreateWebSession(Target, TimeSpan.FromDays(1));
        var viewerSession = state.Store.CreateWebSession(Viewer, TimeSpan.FromDays(1));
        var (all, kept) = (Rows(Target, boards: true), Rows(Target, boards: false));
        Assert.Contains("bests: ", all);
        Assert.NotEqual(0L, Count("tokens", Target));

        Lock();
        Assert.Equal((0L, 0L), (Count("tokens", Target), Count("web_sessions", Target)));
        Assert.Equal(kept, Rows(Target, boards: false));  // nothing of the account is deleted or changed
        Assert.DoesNotContain("bests: ", Rows(Target, boards: true));  // only its board rows go, made again from its data at the unlock
        Assert.Equal(Viewer, state.Store.ResolveWebSession(viewerSession));  // nobody else is signed out

        Unlock();
        Assert.Equal(all, Rows(Target, boards: true));
        Assert.Equal(0L, Count("web_sessions", Target));  // the sessions are not given back: the player signs in again
        Assert.Equal(Target, state.Store.Listed("locked_one", null));
    }

    [Fact]
    public void TestANewAccountOfALockedSteamIdIsLockedAndTheLockedHandleStaysTaken()
    {
        Players();
        Lock();
        Assert.Equal(("taken", 0L), Handles.Own(state, Viewer, "locked_one", apply: false));  // as any name another player has
        state.Store.DeleteAccount(Target);
        Assert.Contains("\taccount none\t", Assert.Single(state.Store.LockLines()));  // the lock follows the Steam id
        state.CreateAccount(Late, "late_one", SteamLocked);
        Assert.True(state.Store.AccountLocked(Late));
        Assert.Null(state.Store.Listed("late_one", null));
        Assert.Null(state.Store.ResolveWebSession(state.Store.CreateWebSession(Late, TimeSpan.FromDays(1))));
        Unlock();
        Assert.Equal(Late, state.Store.Listed("late_one", null));
    }

    [Fact]
    public void TestABanOfALockedAccountWinsAndItsLiftLeavesTheLock()
    {
        Players();
        Lock();
        AdminApi.Ban(state, "locked_one", "cheated");
        Assert.Equal("cheated", state.Store.BanReason(SteamLocked));
        Assert.Equal(200, AdminApi.Unban(state, SteamLocked).Status);
        Assert.Null(state.Store.Listed("locked_one", null));  // still locked
        Assert.Null(state.Store.CreateToken(Target));  // none is issued to a locked account
        Unlock();
        Assert.Equal(Target, state.Store.Listed("locked_one", null));
    }

    [Fact]
    public void TestAStartLocksAgainAnAccountWhoseFlagAnOlderServerCleared()
    {
        Players();
        Harvest(Target, 1, Deer, "70", Second, cm: 10000);
        Lock();
        using (var con = state.Store.Open())  // an older server's `ban` then `unban`: the flag goes, the board rows come back
        {
            con.Exec("UPDATE accounts SET banned = 0 WHERE id = ?", Target);
            Aggregates.Rebuild(con, Target);
        }
        var (token, session) = ("old-token", "old-session");  // and the player signed in on it
        using (var con = state.Store.Open())
        {
            con.Exec("INSERT INTO tokens (hash, account_id, created_ts, expires_ts) VALUES (?, ?, 0, 4102444800)", Store.Hash(token), Target);
            con.Exec("INSERT INTO web_sessions (hash, account_id, expires_ts) VALUES (?, ?, 4102444800)", Store.Hash(session), Target);
        }
        Assert.Equal(Target, state.Store.ResolveToken(token));
        Assert.Equal(Target, state.Store.Listed("locked_one", null));
        Assert.Contains("bests: ", Rows(Target, boards: true));

        _ = new Store(Db, upkeep: false);  // the roll forward's start
        using (var con = state.Store.Open())
            Assert.Equal(Locks.Flag, (long)con.Scalar("SELECT banned FROM accounts WHERE id = ?", Target)!);
        Assert.Equal((0L, 0L), (Count("tokens", Target), Count("web_sessions", Target)));
        Assert.Null(state.Store.ResolveWebSession(session));
        Assert.Null(state.Store.Listed("locked_one", null));
        Assert.DoesNotContain("bests: ", Rows(Target, boards: true));
        Assert.Equal(Viewer, state.Store.Listed("viewer_one", null));  // nobody else is touched
    }

    // ---- every way in

    SignIn NewSignIn() => new(state, new SteamOpenId(new HttpClient(fake), () => clock), () => clock);

    static Req Rq(string method, string path, string? cookie = null, string query = "", string body = "") => new(method, Web, path, query,
        k => k switch { "Origin" => "https://" + Web, "Cookie" => cookie, "X-Requested-With" => "XMLHttpRequest", _ => null }, Encoding.UTF8.GetBytes(body), true, "192.0.2.7");

    static string LoginOf(Reply start) => start.Headers.Single(h => h.Name == "Set-Cookie" && h.Value.StartsWith("hr_login=", StringComparison.Ordinal)).Value.Split(';')[0]["hr_login=".Length..];

    static string Location(Reply r) => r.Headers.Single(h => h.Name == "Location").Value;

    static string Challenge => Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)));

    Task<Reply> Return(SignIn signIn, string login, string steamId)
    {
        var returnTo = $"https://{Web}/auth/steam/return?login={login}";
        var nonce = clock.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) + "x" + Guid.NewGuid().ToString("N");
        return signIn.Return(Rq("GET", "/auth/steam/return", $"hr_login={login}", $"login={login}&" + FakeSteam.Assertion(returnTo, steamId, nonce)));
    }

    string AppLogin(SignIn signIn) => LoginOf(signIn.StartApp(Rq("GET", "/auth/app/start", query: $"challenge={Challenge}&port=51234&state=abcdefghijklmnop0123456789")));

    [Fact]
    public async Task TestASignInOfALockedSteamIdOnEveryRouteGetsTheLockedPageAndOpensNothing()
    {
        Players();
        Lock();
        var signIn = NewSignIn();
        var web = LoginOf(signIn.Start(Rq("GET", "/auth/steam/login")));
        Assert.Equal("/signin/problem?reason=locked", Location(await Return(signIn, web, SteamLocked)));
        Assert.Equal(404, signIn.Pending(Rq("GET", "/auth/pending", $"hr_login={web}")).Status);  // the sign-in ended there: no later step of it goes on
        Assert.Equal("/signin/problem?reason=locked", Location(await Return(signIn, AppLogin(signIn), SteamLocked)));
        var code = (string)JsonNode.Parse(signIn.NewLink(Rq("POST", "/auth/link")).Body)!["code"]!;
        Assert.Equal("/signin/problem?reason=locked", Location(await Return(signIn, LoginOf(signIn.Start(Rq("GET", "/auth/steam/login", query: "link=" + code))), SteamLocked)));
        Assert.Equal("pending", (string)JsonNode.Parse(signIn.PollLink(Rq("GET", "/auth/link/" + code)).Body)!["status"]!);  // the launcher waiting for it gets nothing
        Assert.Equal(0L, Count("web_sessions", Target));
        Unlock();
        Assert.Equal("/", Location(await Return(signIn, LoginOf(signIn.Start(Rq("GET", "/auth/steam/login"))), SteamLocked)));
        Assert.Equal(1L, Count("web_sessions", Target));
    }

    [Fact]
    public async Task TestASignInThatPassedSteamBeforeTheLockIsRefusedAtEachLaterStep()
    {
        Players();
        var signIn = NewSignIn();
        // an app whose player confirmed: its exchange comes after the lock
        var confirmed = AppLogin(signIn);
        Assert.Equal("/signin/confirm", Location(await Return(signIn, confirmed, SteamLocked)));
        var back = Location(signIn.Confirm(Rq("POST", "/auth/confirm", $"hr_login={confirmed}", body: $"csrf={confirmed}")));
        Assert.StartsWith("http://127.0.0.1:51234/?code=", back);
        var appCode = back["http://127.0.0.1:51234/?code=".Length..].Split('&')[0];
        // an app waiting for the confirmation, a launcher's code confirmed, and a new Steam id on the name page
        var waiting = AppLogin(signIn);
        Assert.Equal("/signin/confirm", Location(await Return(signIn, waiting, SteamLocked)));
        var linkCode = (string)JsonNode.Parse(signIn.NewLink(Rq("POST", "/auth/link")).Body)!["code"]!;
        var linked = LoginOf(signIn.Start(Rq("GET", "/auth/steam/login", query: "link=" + linkCode)));
        Assert.Equal("/signin/confirm", Location(await Return(signIn, linked, SteamLocked)));
        Assert.Equal("/signin/done", Location(signIn.Confirm(Rq("POST", "/auth/confirm", $"hr_login={linked}", body: $"csrf={linked}"))));
        var newcomer = LoginOf(signIn.Start(Rq("GET", "/auth/steam/login")));
        Assert.Equal("/signin/handle", Location(await Return(signIn, newcomer, SteamOther)));

        Lock();
        Assert.Equal(200, Locks.LockAccount(state, SteamOther, "takedown").Status);
        var exchange = signIn.ExchangeApp(Rq("POST", "/auth/app/exchange", body: $"code={appCode}&verifier={Verifier}"));
        Assert.Equal((403, "locked"), (exchange.Status, (string)JsonNode.Parse(exchange.Body)!["status"]!));
        Assert.Equal("/signin/problem?reason=locked", Location(signIn.Confirm(Rq("POST", "/auth/confirm", $"hr_login={waiting}", body: $"csrf={waiting}"))));
        var poll = signIn.PollLink(Rq("GET", "/auth/link/" + linkCode));
        Assert.Equal((403, "locked"), (poll.Status, (string)JsonNode.Parse(poll.Body)!["status"]!));
        Assert.Equal("/signin/problem?reason=locked", Location(signIn.ChooseHandle(Rq("POST", "/auth/handle", $"hr_login={newcomer}", body: $"csrf={newcomer}&handle=new_one"))));
        Assert.Null(state.Store.AccountBySteam(SteamOther));  // no account is made for a locked Steam id
        Assert.Equal(0L, Count("web_sessions", Target));
    }

    [Fact]
    public async Task TestMeAndStartGameAnswerLockedForASessionOfALockedAccountAndEndIt()
    {
        Players();
        var signIn = NewSignIn();
        var tokens = new GameTokens(state.Store, Web);
        Task<Reply> Me(string cookie) => server.SendAsync("GET", Web, "/auth/me", [("Cookie", "hr_session=" + cookie)]);
        var before = state.Store.CreateWebSession(Target, TimeSpan.FromDays(1));
        Assert.Equal(200, (await Me(before)).Status);
        Lock();
        Assert.Equal(401, (await Me(before)).Status);  // ended by the lock: signed out
        var late = Raced();  // one made in a race with the lock
        var me = await Me(late);
        Assert.Equal((403, "locked"), (me.Status, (string)JsonNode.Parse(me.Body)!["error"]!));
        Assert.Equal(401, (await Me(late)).Status);  // once: the session is gone
        var start = Raced();
        var refused = await signIn.LaunchAsync(Rq("POST", "/auth/launch", $"hr_session={start}"), tokens);
        Assert.Equal((403, "locked"), (refused.Status, (string)JsonNode.Parse(refused.Body)!["error"]!));
        Assert.Equal(0L, Count("tokens", Target));  // no launch URL, no token
        Assert.Equal(401, (await signIn.LaunchAsync(Rq("POST", "/auth/launch", $"hr_session={before}"), tokens)).Status);
    }

    [Fact]
    public async Task TestTheKeysRoutesAnswerLockedAndTheOperatorStillSeesTheKeysAndReadCounts()
    {
        Players();
        Task<Reply> Post(string cookie, string path) =>
            server.SendAsync("POST", Web, path, [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "launcher"), ("Cookie", "hr_session=" + cookie)], []);
        var day = (long)state.Clock() / 86400;
        state.Store.CreateWebSession(Target, TimeSpan.FromDays(1), "app", null, true, "a-key-thumbprint", "tpm");
        Assert.True(state.Store.SaveReadDay(Target, day, 12, 4));
        Lock();
        Assert.Empty(state.Store.DevicesOf(Target));  // `admin devices`: no session left
        Assert.Equal("a-key-thumbprint", Assert.Single(state.Store.DeviceKeysOf(Target)).Jkt);  // its keys and read counts stay, as for a ban
        Assert.Equal((day, 12L, 4L), Assert.Single(state.Store.ReadDaysOf(Target)));
        var late = Raced("app");  // one made in a race with the lock
        foreach (var path in (string[])["/auth/device/refresh", "/auth/device/bind"])
        {
            var refused = await Post(late, path);
            Assert.Equal((403, "locked"), (refused.Status, (string)JsonNode.Parse(refused.Body)!["status"]!));
        }
        var me = await server.SendAsync("GET", Web, "/auth/me", [("Cookie", "hr_session=" + late)]);
        Assert.Equal((403, "locked"), (me.Status, (string)JsonNode.Parse(me.Body)!["error"]!));  // the keys' routes left the session for /auth/me to say so
        Assert.Equal(401, (await Post(late, "/auth/device/refresh")).Status);
        Assert.Equal(401, (await Post("not-a-session", "/auth/device/refresh")).Status);
    }

    [Fact]
    public async Task TestARunningGameIsRefusedAtItsNextConnectOrRenewAndATokenMadeAfterTheLockToo()
    {
        Players();
        var session = state.Store.CreateToken(Target, Lifetimes.Session);
        var launch = new GameTokens(state.Store, Web).Launch(Target, session);
        Task<Reply> Connect(string token) => server.SendAsync("POST", "gameserver.test", Replay.CONNECT, [("X-Hun-Session", token)], "{}"u8.ToArray());
        Task<Reply> Renew(string refresh) => server.SendAsync("POST", "api.test", Replay.OAUTH_TOKEN, [("Content-Type", "application/x-www-form-urlencoded")], Encoding.ASCII.GetBytes("oauth_refresh_token=" + refresh));
        Assert.Equal(200, (await Connect(session)).Status);
        Assert.Equal(200, (await Renew((string)launch["refresh_token"]!)).Status);
        Lock();
        var connect = await Connect(session);
        Assert.Equal((401, "denied"), (connect.Status, connect.Source));
        Assert.Equal("denied", (await Renew((string)launch["refresh_token"]!)).Source);
        Assert.Null(state.Store.ResolveToken((string)launch["access_token"]!));
        Assert.Equal("denied", (await Connect(state.Store.CreateToken(Target, Lifetimes.Session))).Source);  // the flag refuses a token made in a race with the lock
        Unlock();
        Assert.Equal("denied", (await Connect(session)).Source);  // the old tokens stay gone
        Assert.Equal(200, (await Connect(state.Store.CreateToken(Target, Lifetimes.Session))).Status);  // a new start works
    }

    // ---- every read of the others

    [Fact]
    public async Task TestEveryProfileReadAnswersALockedHandleAsOneThatDoesNotExistUntilTheUnlock()
    {
        Players();
        Harvest(Target, 1, Deer, "70", Second, cm: 10000);
        var viewer = Session(Viewer);
        string[] routes = ["", "/statistics", "/skills", "/trophies", "/dogs", "/ranks", "/achievements", "/challenges", "/best", "/friends", "/hunts", "/hunts/latest", "/hunts/1", "/score/1", "/antler/1", "/gallery"];
        async Task<string> Read(string handle, string route) => Text(await Get($"/hunters/{handle}{route}", viewer));
        var bearer = ("Authorization", "Bearer " + state.Store.CreateToken(Viewer, Lifetimes.Jwt, "eyJ.x."));
        async Task<string> InGame(long id) => Text(await server.SendAsync("GET", "apiv2.test", $"/game/user/{id}/profile", [bearer]));
        Assert.StartsWith("200 ", await Read("locked_one", ""));
        Assert.StartsWith("200 ", await InGame(Target));  // a friend's profile in the game

        Lock();
        foreach (var route in routes)
            Assert.Equal(await Read(Unknown, route), await Read("locked_one", route));
        Assert.Equal(await InGame(999), await InGame(Target));
        Assert.Null(state.PublicAccount("locked_one"));

        Unlock();
        Assert.StartsWith("200 ", await Read("locked_one", ""));
        Assert.StartsWith("200 ", await Read("locked_one", "/statistics"));
    }

    [Fact]
    public async Task TestTheBoardsLeaveALockedAccountOutAndTheOthersMoveUpUntilTheUnlock()
    {
        Players();
        Harvest(Target, 1, Deer, "70", Second, cm: 10000);
        Harvest(Viewer, 1, Deer, "60", Second, cm: 20000);
        using (var con = state.Store.Open())
            foreach (var (id, score) in new[] { (Target, 500L), (Viewer, 100L) })
                con.Exec("UPDATE accounts SET account = json_set(account, '$.hunterscore', ?) WHERE id = ?", score, id);
        var viewer = Session(Viewer);
        async Task<string[]> Hunterscore() => HandlesOf((await Json("/hunters", viewer))["rows"]);
        Assert.Equal("locked_one:70 viewer_one:60", await Board("score", Deer, 0));
        Assert.Equal(["locked_one", "viewer_one"], await Hunterscore());
        Assert.Equal(2L, (long)(await Json("/hunters/viewer_one", viewer))["rank"]!);

        Lock();
        Assert.Equal("viewer_one:60", await Board("score", Deer, 0));
        Assert.Equal(["viewer_one"], await Hunterscore());
        Assert.Equal(1L, (long)(await Json("/hunters/viewer_one", viewer))["rank"]!);  // the ranks of the others close up

        Unlock();
        Assert.Equal("locked_one:70 viewer_one:60", await Board("score", Deer, 0));
        Assert.Equal(["locked_one", "viewer_one"], await Hunterscore());
    }

    [Fact]
    public void TestFriendsSearchMessagesAndHostBansLeaveALockedPlayerOutAndKeepEveryRowForTheUnlock()
    {
        Players();
        Assert.Equal(State.SendResult.Ok, state.SendMessage(Target, "viewer_one", "hello"));
        state.Store.BanFromGames(Viewer, Target);
        string[] Friends() => HandlesOf(state.WebFriends(Viewer, Site)["friends"]);
        string[] Found() => HandlesOf(state.WebFriendSearch(Viewer, "locked", Site)["hunters"]);
        string[] Partners() => HandlesOf(state.WebConversations(Viewer, Site)["conversations"]);
        string[] Banned() => HandlesOf(state.WebBans(Viewer, Site)["bans"]);
        Assert.Equal(["locked_one"], Friends());
        Assert.Equal(["locked_one"], Found());
        Assert.Contains("locked_one", Partners());
        Assert.Equal(["locked_one"], Banned());

        Lock();
        Assert.Empty(Friends());
        Assert.Empty(Found());
        Assert.DoesNotContain("locked_one", Partners());  // the conversation is hidden, its messages are kept
        Assert.Empty(Banned());
        Assert.Equal(state.SendMessage(Viewer, Unknown, "hi"), state.SendMessage(Viewer, "locked_one", "hi"));
        Assert.Equal(state.WebFriend(Viewer, Unknown, add: true), state.WebFriend(Viewer, "locked_one", add: true));
        Assert.Equal(state.WebUnban(Viewer, Unknown), state.WebUnban(Viewer, "locked_one"));

        Unlock();
        Assert.Equal(["locked_one"], Friends());
        Assert.Contains("locked_one", Partners());
        Assert.Equal(["locked_one"], Banned());
    }

    [Fact]
    public async Task TestTheGamesListLeavesOutAGameALockedPlayerHostsUntilTheUnlock()
    {
        Players();
        state.HostGame(Target, "host-session", "start=101&loctype=LODGE&reserve=2&time=540&loadout_id=0&name=Camp&max_players=3"u8.ToArray());
        var viewer = Session(Viewer);
        var listed = Assert.Single((await Json("/catalog/games", viewer)).AsArray())!;
        Assert.Equal("locked_one", (string)listed["handle"]!);
        var placed = $"/catalog/games/{(long)listed["id"]!}/placed";

        Lock();
        Assert.Empty((await Json("/catalog/games", viewer)).AsArray());
        Assert.Equal("[]", Encoding.UTF8.GetString(state.NetworkListReply()));  // the game's own list too
        Assert.Equal((404, "gone"), await Get(placed, viewer) is var gone ? (gone.Status, (string)JsonNode.Parse(gone.Body)!["status"]!) : default);

        Unlock();
        Assert.Empty((await Json("/catalog/games", viewer)).AsArray());  // its game ended at the lock (the session is ephemeral): the host starts another
    }

    [Fact]
    public async Task TestALockedPlayersPicturesAnswerAsARemovedPictureOnEveryHost()
    {
        Players();
        var folder = Path.Combine(tmp, "photos", Target.ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, State.ImportedAvatar), [0xff, 0xd8, 0xff, 0xd9]);
        var viewer = Session(Viewer);
        async Task<string> Picture(string host, long owner, params (string, string)[] headers) =>
            await server.SendAsync("GET", host, $"/photos/{owner}/{State.ImportedAvatar}", headers) is var r ? $"{r.Status} {r.Source}" : "";
        Assert.StartsWith("200 ", await Picture(Web, Target));
        Assert.StartsWith("200 ", await Picture("gameserver.test", Target));

        Lock();
        Assert.Equal(await Picture(Web, Viewer), await Picture(Web, Target));  // the viewer has no picture there: a removed one
        Assert.Equal(await Picture(Web, Viewer, viewer), await Picture(Web, Target, viewer));
        Assert.Equal(await Picture("gameserver.test", Viewer), await Picture("gameserver.test", Target));
        Assert.True(File.Exists(Path.Combine(folder, State.ImportedAvatar)));

        Unlock();
        Assert.StartsWith("200 ", await Picture(Web, Target));
    }

    [Fact]
    public void TestReferralsLeaveALockedPlayerOutAndHisCodeReadsAsUnknown()
    {
        Players();
        state.CreateAccount(Recruit, "recruit_one", SteamOther);
        state.CreateAccount(Late, "late_one", SteamLate);
        state.LoadReferral(JsonNode.Parse("{}"));
        Assert.Equal("ok", state.EnterReferralCode(Target, (string)state.ReferralStatus(Viewer, Site)["code"]!).Status);  // locked_one is viewer_one's recruit
        var code = (string)state.ReferralStatus(Target, Site)["code"]!;
        Assert.Equal("ok", state.EnterReferralCode(Recruit, code).Status);  // and recruit_one's recruiter
        using (var con = state.Store.Open())
            con.Exec("UPDATE referrals SET qualified_ts = ? WHERE recruit_id = ?", Second, Target);  // a qualified recruit
        Assert.Equal(["locked_one"], HandlesOf(state.ReferralStatus(Viewer, Site)["recruits"]));
        Assert.Equal(1, (int)state.ReferralStatus(Viewer, Site)["qualifiedCount"]!);
        Assert.Equal("locked_one", (string)state.ReferralStatus(Recruit, Site)["recruiter"]!);

        Lock();
        Assert.Empty(HandlesOf(state.ReferralStatus(Viewer, Site)["recruits"]));
        Assert.Equal(1, (int)state.ReferralStatus(Viewer, Site)["qualifiedCount"]!);  // not listed, still counted
        var entered = state.ReferralStatus(Recruit, Site);
        Assert.Null(entered["recruiter"]);
        Assert.Null(entered["enteredCode"]);
        Assert.False((bool)entered["canEnter"]!);  // his code is entered: none can be entered again
        Assert.Equal("unknown", state.EnterReferralCode(Late, code).Status);

        Unlock();
        Assert.Equal(["locked_one"], HandlesOf(state.ReferralStatus(Viewer, Site)["recruits"]));
        Assert.Equal(code, (string)state.ReferralStatus(Recruit, Site)["enteredCode"]!);
    }
}

/// <summary>`admin lock-account`, `unlock-account`, `lock --list` and the review list, through the real entry point.</summary>
[Collection("ProcessState")]  // the entry point swaps the console, the exit hook and Scoring's config
[Trait("Category", "Integration")]
public class AccountLockCommandTests : IDisposable
{
    const long Alice = 2000000001;
    const string AliceSteam = "76561190000000011";
    readonly ProgramHost host = new();

    public AccountLockCommandTests()
    {
        var archive = Path.Combine(host.Root, "archive.db");  // the review list reads the claims too
        HoldArchive.Make(archive);
        host.Config["archive_db"] = archive;
        host.Open().CreateAccount(Alice, "alice", AliceSteam);
    }

    public void Dispose() => host.Dispose();

    List<string> Ok(params string[] words)
    {
        var (code, output, err) = host.Run(words);
        Assert.True(code == 0, $"exit {code}: {err}{output}");
        return [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).Where(l => !l.StartsWith("read ahead: ") && !l.StartsWith("bests: ") && !l.StartsWith("event_counts: ") && !l.StartsWith("daily missions: "))];
    }

    string Fails(params string[] words)
    {
        var (code, output, err) = host.Run(words);
        Assert.True(code == 1, $"exit {code}: {err}{output}");
        return err.Trim();
    }

    [Fact]
    public void TestLocksAreSetListedInTheReviewListAndLiftedByTheCommands()
    {
        Assert.Equal(["nothing is locked"], Ok("admin", "lock", "--list"));
        Assert.Equal([$"locked Steam id {AliceSteam} and its account {Alice}: its sessions and game tokens are ended and nobody else sees it"], Ok("admin", "lock-account", "alice", "a", "dispute"));
        Assert.StartsWith("locked Steam id 76561190000000099 (it has no account):", Ok("admin", "lock-account", "76561190000000099")[0]);
        var list = Ok("admin", "lock", "--list");
        Assert.Equal(2, list.Count);
        Assert.StartsWith($"locked account\tsteam id {AliceSteam}\taccount {Alice}\thandle alice\t20", list[0]);
        Assert.EndsWith("\ta dispute", list[0]);
        Assert.Equal(list, Ok("review", "list"));  // nothing else waits: the review list shows the locks
        Assert.True(host.Open().Store.AccountLocked(Alice));
        var lifted = Ok("admin", "unlock-account", "alice");
        Assert.Equal($"lifted the lock of Steam id {AliceSteam} and its account {Alice}: the player signs in again", lifted[0]);
        Assert.Contains("admin referral pay-qualified", Assert.Single(lifted.Skip(1)));  // the reminder: nothing skipped is paid by itself
        Assert.Contains("admin referral pay-welcome", lifted[1]);
        Assert.Contains("admin bounty pay", lifted[1]);
        Assert.Equal($"Steam id {AliceSteam} is not locked", Fails("admin", "unlock-account", AliceSteam));
        Assert.Equal("no account nobody", Fails("admin", "lock-account", "nobody"));
        Ok("admin", "unlock-account", "76561190000000099");
        Assert.Equal(["nothing waits for review"], Ok("review", "list"));
        Assert.Equal(Alice, host.Open().Store.Listed("alice", null));
    }
}
