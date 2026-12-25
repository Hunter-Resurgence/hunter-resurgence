using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Resurgence.Server;

using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Multiplayer sessions through the real HTTP pipeline: Launch/start_mp and Launch/join (and the start page's /auth/launch), Network/list, Map/locations, the connect reply's `network` of a host,
/// a joiner and a single-player hunt, heartbeat events 29 and 30, and a session that ends with its host. The players are invented.</summary>
public class MultiplayerTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    const string Api = "api.test", Gs = "gameserver.test", Guid1 = "9007199254740993", Guid2 = "1234567890123456789";
    const long HOST = 11, GUEST = 12, THIRD = 13;
    readonly Dictionary<long, string> tokens = [];
    double now = 1_000_000;
    Loopback server = null!;

    public async ValueTask InitializeAsync()
    {
        var connect = CONNECT;
        connect["network"] = O("""{"singleplayer": true, "host": 7, "user_id": 7, "handle": "x", "ip": "203.0.113.9", "max_players": 8, "clients": null}""");
        connect["localization"] = O("""{"url": "x", "crc32": -1, "languages": [{"name": "en_US", "index": 0}, {"name": "sv_SE", "index": 12}, {"name": "nb_NO", "index": 15}, {"name": "sl_SI", "index": 19}]}""");
        var app = APP;  // two items that can be placed: a tent and a stand
        foreach (var (id, define) in new[] { (901, "TENT02"), (902, "TREE_STAND01") })
            app["items"]!.AsArray().Add(JsonNode.Parse($$"""
                {"id": {{id}}, "name": "Test {{define}}", "description": "", "define": "{{define}}", "type": 41, "group": 13, "cat": 41, "client_type": 4,
                 "image": "x", "variationname": null, "units": null, "fit": {}, "inventory": {"slots": [0, 23], "capacity": 0, "weight": 1},
                 "price": 10, "silver_price": 100, "notbuyable": 0, "ownMultiple": true, "subcat": {"id": 0}, "hidden": 0}
                """));
        app["missions"] = JsonNode.Parse("""[{"id": 1, "title": "One", "dependencies": [], "rewards": [], "objectives": [{"id": 0, "title": "Harvest a Test Deer"}]}]""");
        state = new State(Db, Py.DumpBytes(connect), BASE, ICON, app, LOCALE, TEXTURES, offline: false, facts: MapFacts()) { Clock = () => now };
        foreach (var (id, handle) in new[] { (HOST, "host"), (GUEST, "guest"), (THIRD, "third") })
        {
            state.CreateAccount(id, handle);
            tokens[id] = state.Store.CreateToken(id);
        }
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    Task<Reply> Send(string method, string host, string path, long? who = null, string body = "", string? session = null) =>
        server.SendAsync(method, host, path, [("Content-Type", "application/x-www-form-urlencoded"), .. who is { } w ? [("Authorization", "Bearer " + tokens[w])] : Array.Empty<(string, string)>(),
                                              .. session is null ? Array.Empty<(string, string)>() : [("X-Hun-Session", session)]], Encoding.UTF8.GetBytes(body));

    static JsonNode Json(Reply r) => JsonNode.Parse(r.Body)!;

    const string Start = "start=101&loctype=LODGE&reserve=2&time=540&loadout_id=0";

    /// <summary>The host opens a session; its session token.</summary>
    async Task<string> Host(string extra = "", long who = HOST)
    {
        var reply = await Send("POST", Api, "/v1/Launch/start_mp", who, $"{Start}&name=Test+Camp&max_players=3{extra}");
        Assert.Equal(("state", 200, "ok"), (reply.Source, reply.Status, (string)Json(reply)["status"]!));
        return (string)Json(reply)["session"]!;
    }

    async Task<JsonArray> List(string method = "GET") => Json(await Send(method, Api, "/v1/Network/list")).AsArray();

    async Task<long> NetworkId() => (long)(await List())[0]!["id"]!;

    Task<JsonNode> Connect(string session, long who) => Send("POST", Gs, Replay.CONNECT, who, "{}", session).ContinueWith(t => Json(t.Result));

    Task Beat(string session, long who, string events) => Send("POST", Gs, Replay.HEARTBEAT, who, $$"""{"events": [{{events}}]}""", session);

    static string Port(string guid, int port = 32303, string color = "c73378") => $$"""{"event": 29, "port": {{port}}, "guid": "{{guid}}", "color": "{{color}}"}""";

    /// <summary>The host's game reported its port and network id (what the first heartbeat carries).</summary>
    async Task<string> ReadyHost(string extra = "")
    {
        var session = await Host(extra);
        await Beat(session, HOST, Port(Guid1));
        return session;
    }

    async Task<Reply> Join(long who, string extra = "") => await Send("POST", Api, "/v1/Launch/join", who, $"start=101&loctype=LODGE&network_id={await NetworkId()}&loadout_id=0{extra}");

    static void Refused(Reply r)
    {
        Assert.Equal(("state", 200), (r.Source, r.Status));
        Eq("""{"errorCode": 23, "message": "USER_CANT_JOIN"}""", Json(r));
    }

    static string Joined(Reply r)
    {
        Assert.Equal(("state", 200, "ok"), (r.Source, r.Status, (string)Json(r)["status"]!));
        return (string)Json(r)["session"]!;
    }

    long TokensOf(long account)
    {
        using var con = state.Store.Open();
        return (long)con.Scalar("SELECT COUNT(*) FROM tokens WHERE account_id = ?", account)!;
    }

    /// <summary>The command line's Sign out everywhere of <paramref name="who"/> (#1761), its write lock taken before <paramref name="request"/> starts and committed while it runs: the request authenticates on what was committed, then waits to write.</summary>
    async Task<Reply> SignedOutMeanwhile(long who, Func<Task<Reply>> request)
    {
        using var cli = new Store(Db).Open();
        cli.Begin();
        cli.Exec("DELETE FROM web_sessions WHERE account_id = ?", who);
        cli.Exec("DELETE FROM tokens WHERE account_id = ?", who);
        var reply = Task.Run(request);
        await Task.Delay(300);
        cli.Commit();
        return await reply;
    }

    [Fact]
    public async Task EveryGameTokenIssuerKeepsNothingWhenSignOutEverywhereCommitsAfterTheRequestAuthenticated()
    {
        await ReadyHost();
        var join = $"start=101&loctype=LODGE&network_id={await NetworkId()}&loadout_id=0";
        foreach (var (path, body) in new[] { (Replay.LAUNCH_START, Start), (Replay.LAUNCH_START_MP, $"{Start}&name=Second+Camp"), (Replay.LAUNCH_JOIN, join), (Replay.START_SINGLE_PLAYER, Start), (Replay.START_TUTORIAL, "tutorial_id=0") })
        {
            tokens[GUEST] = state.Store.CreateToken(GUEST);
            var reply = await SignedOutMeanwhile(GUEST, () => Send("POST", Api, path, GUEST, body));
            Assert.Equal((path, "denied"), (path, reply.Source));  // the expired-token reply: the game asks the player to sign in
            Assert.Equal((path, 0L), (path, TokensOf(GUEST)));
            if (path == Replay.LAUNCH_JOIN) Assert.Equal(1, (int)(await List())[0]!["clients_len"]!);  // the join never put the guest in the host's list
        }
    }

    long HuntsOf(long account)
    {
        using var con = state.Store.Open(account);
        return (long)con.Scalar("SELECT COUNT(*) FROM expeditions WHERE account_id = $a")!;
    }

    [Fact]
    public async Task AJoinWhoseLaunchLosesToSignOutEverywhereLeavesNoHuntMembershipOrFailedJoin()
    {
        await ReadyHost();
        Account(14);
        using (var con = state.Store.Open())  // Sign out everywhere commits right after the join's session token was written, before the launch's tokens
            con.Script($"CREATE TRIGGER sign_out AFTER INSERT ON tokens WHEN NEW.account_id <> {HOST} BEGIN DELETE FROM tokens WHERE account_id = NEW.account_id; DELETE FROM web_sessions WHERE account_id = NEW.account_id; END");
        var guests = new[] { GUEST, THIRD, 14L };  // as many players as mark a host (Games.JoinFailures)
        foreach (var who in guests)
            Assert.Equal("denied", (await Join(who)).Source);  // the game's own route
        Assert.Equal((401, "signed out", null), await PageJoin(GUEST, $"mp=join&network_id={await NetworkId()}&lodge=101&loadout=0"));  // the start page's join, under its cookie session
        Assert.Equal(1, (int)(await List())[0]!["clients_len"]!);
        Assert.False(await JoinsFail(HOST));
        Assert.All(guests, who => Assert.Equal((0L, 0L), (TokensOf(who), HuntsOf(who))));
    }

    [Fact]
    public async Task AJoinWhoseHuntCannotOpenLeavesTheHostsListWithoutAFailedJoin()
    {
        await ReadyHost();
        Account(14);
        using (var con = state.Store.Open())
            con.Script($"CREATE TRIGGER no_hunt BEFORE INSERT ON expeditions WHEN NEW.account_id <> {HOST} BEGIN SELECT RAISE(ABORT, 'no'); END");
        var body = Encoding.UTF8.GetBytes($"start=101&loctype=LODGE&network_id={await NetworkId()}&loadout_id=0");
        foreach (var who in new[] { GUEST, THIRD, 14L })
            Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => state.JoinGame(who, body));
        Assert.Equal(1, (int)(await List())[0]!["clients_len"]!);
        Assert.False(await JoinsFail(HOST));
    }

    [Fact]
    public async Task ASecondJoinReplacingOneThatNeverConnectedIsNoFailedJoin()
    {
        await ReadyHost();
        Account(14);
        var body = Encoding.UTF8.GetBytes($"start=101&loctype=LODGE&network_id={await NetworkId()}&loadout_id=0");
        foreach (var who in new[] { GUEST, THIRD, 14L })
        {
            state.JoinGame(who, body);
            state.JoinGame(who, body, opening: _ => false);  // replaces the first, then is taken back: the session has room for the next player
        }
        Assert.Equal(1, (int)(await List())[0]!["clients_len"]!);
        Assert.False(await JoinsFail(HOST));
    }

    [Fact]
    public async Task TestAHostOpensASessionThatIsListedAndItsConnectNamesTheHost()
    {
        var session = await Host("&description=Fun&hs_min=5");
        foreach (var method in new[] { "GET", "POST" })
        {
            var list = await List(method);  // no token, either method
            var game = Assert.Single(list)!;
            Assert.True((long)game["id"]! >= 7_000_000_000L);
            var shown = game.DeepClone().AsObject();
            shown.Remove("id");
            shown["clients"]![0]!.AsObject().Remove("avatar");
            Eq($$"""
                {"name": "Test Camp", "handle": "host", "host": {{HOST}}, "description": "Fun", "password": false, "public": true, "singleplayer": false, "freeplayers": true,
                 "hs_min": 5, "hs_max": null, "max_players": 3, "start_ts": 1000000, "clients_len": 1,
                 "clients": [{"user_id": {{HOST}}, "handle": "host", "guid": "", "color": "", "x": 0, "y": 0, "z": 0, "hunterscore": 0}],
                 "reserve": {"id": 2, "define": "", "name": "Test Reserve", "species": [], "border": [] } }
                """, shown);
        }
        Eq($$"""{"singleplayer": false, "host": {{HOST}}, "user_id": {{HOST}}, "handle": "host", "ip": "127.0.0.1", "max_players": 3, "clients": null}""", (await Connect(session, HOST))["network"]);
        using var con = state.Store.Open(HOST);
        Assert.Equal("2:101", string.Join(",", con.Rows("SELECT reserve, location_id FROM expeditions WHERE account_id = $a AND end_ts IS NULL").Select(r => $"{r[0]}:{r[1]}")));  // the host's hunt is open at the start
    }

    [Fact]
    public async Task TheConnectsLanguageListIsSpelledAsTheGameSpellsIt()  // #2173: the game looks its launch language up in it
    {
        var languages = (await Connect(await Host(), HOST))["localization"]!["languages"]!.AsArray();
        Assert.Equal(["en_US 0", "se_SV 12", "no_NO 15", "si_SI 19"], languages.Select(l => $"{(string)l!["name"]!} {(int)l["index"]!}"));
    }

    [Fact]
    public async Task TestAGuestJoinsOnceTheHostHasReportedItsPortAndItsConnectNamesTheHost()
    {
        var hostSession = await Host();
        Refused(await Join(GUEST));  // the host's port and network id are not known yet
        await Connect(hostSession, HOST);
        await Beat(hostSession, HOST, Port(Guid1, 32304, "9B9BE4"));
        var first = (await List())[0]!["clients"]![0]!;
        Assert.Equal(("9007199254740993", "9b9be4"), ((string)first["guid"]!, (string)first["color"]!));
        var guestSession = Joined(await Join(GUEST));
        Eq($$"""
            {"singleplayer": false, "host": {{HOST}}, "user_id": {{GUEST}}, "handle": "guest", "ip": "127.0.0.1", "max_players": 3,
             "clients": [{"user_id": {{HOST}}, "handle": "host", "ip": "127.0.0.1", "port": 32304, "guid": "9007199254740993"}]}
            """, (await Connect(guestSession, GUEST))["network"]);
        await Beat(guestSession, GUEST, Port(Guid2, 32303, "c73378"));
        var game = (await List())[0]!;
        Assert.Equal(2L, (long)game["clients_len"]!);
        Assert.Equal([HOST, GUEST], game["clients"]!.AsArray().Select(c => (long)c!["user_id"]!));
        Assert.Equal([Guid1, Guid2], game["clients"]!.AsArray().Select(c => (string)c!["guid"]!));
        using var con = state.Store.Open(GUEST);
        Assert.Equal("2:101", string.Join(",", con.Rows("SELECT reserve, location_id FROM expeditions WHERE account_id = $a AND end_ts IS NULL").Select(r => $"{r[0]}:{r[1]}")));  // the guest hunts in the session's reserve
        Assert.Equal(2L, (long?)JsonNode.Parse(state.MissionsReply(GUEST)!)!["hunt_reserve"]);  // the missions page's box "Only this reserve" (#2221)
    }

    [Fact]
    public async Task TestTheHostsPositionsAreListedAndAMissingOrBrokenEventChangesNothing()
    {
        var session = await ReadyHost();
        await Beat(session, HOST, Port("not a number") + "," + Port(Guid2, 0) + "," + Port(Guid2, 70000));
        Assert.Equal(Guid1, (string)(await List())[0]!["clients"]![0]!["guid"]!);
        await Send("POST", Gs, Replay.HEARTBEAT, HOST, $$"""{"events": [], "player_positions": [{"user_id": {{HOST}}, "x": 12.5, "y": 3, "z": -7, "hunterscore": 1}, {"user_id": 999, "x": 1, "y": 1, "z": 1}]}""", session);
        Eq("""[12.5, 3, -7]""", T((await List())[0]!["clients"]![0]!["x"], (await List())[0]!["clients"]![0]!["y"], (await List())[0]!["clients"]![0]!["z"]));
    }

    [Fact]
    public async Task TestAJoinIsRefusedForAWrongPasswordAFullSessionTheHostItselfAndAnUnknownSession()
    {
        await ReadyHost("&password=s3cret");
        Refused(await Join(GUEST));
        Refused(await Join(GUEST, "&password=wrong"));
        Assert.Equal(("ok"), (string)Json(await Join(GUEST, "&password=s3cret"))["status"]!);
        Refused(await Send("POST", Api, "/v1/Launch/join", GUEST, "start=101&loctype=LODGE&network_id=1&loadout_id=0"));  // no such session
        Refused(await Send("POST", Api, "/v1/Launch/join", HOST, $"start=101&loctype=LODGE&network_id={await NetworkId()}&loadout_id=0&password=s3cret"));  // the host's own

        // a third fits (max 3)
        var third = await Join(THIRD, "&password=s3cret");
        Assert.Equal("ok", (string)Json(third)["status"]!);
        state.CreateAccount(14, "fourth");
        tokens[14] = state.Store.CreateToken(14);
        Refused(await Join(14, "&password=s3cret"));  // full
    }

    [Fact]
    public async Task TestAFriendsOnlySessionAdmitsOnlyFriendsAndAHunterscoreRangeOnlyItsPlayers()
    {
        await ReadyHost("&public_game=0&hs_min=100&hs_max=200");
        state.Store.AddFriend(GUEST, HOST);
        Refused(await Join(GUEST));  // a request only
        state.Store.AddFriend(HOST, GUEST);
        Refused(await Join(GUEST));  // friends, but a hunterscore of 0
        using (var con = state.Store.Open(GUEST))
            con.Exec("UPDATE accounts SET account = json_set(account, '$.hunterscore', 150) WHERE id = ?", GUEST);
        Joined(await Join(GUEST));
        using (var con = state.Store.Open(THIRD))
            con.Exec("UPDATE accounts SET account = json_set(account, '$.hunterscore', 150) WHERE id = ?", THIRD);
        Refused(await Join(THIRD));  // in range, not a friend
    }

    [Fact]
    public async Task TestEvent30DropsTheJoinerWhoseConnectionFailedAndNobodyElse()
    {
        var hostSession = await ReadyHost();
        var guestSession = Joined(await Join(GUEST));
        await Beat(hostSession, HOST, $$"""{"event": 30, "guid": "{{Guid1}}"}""");  // the host is never dropped
        await Beat(guestSession, GUEST, $$"""{"event": 30, "guid": "{{Guid2}}"}""");  // not the host's guid
        Assert.Equal(2L, (long)(await List())[0]!["clients_len"]!);
        await Beat(guestSession, GUEST, $$"""{"event": 30, "guid": "{{Guid1}}"}""");
        Assert.Equal([HOST], (await List())[0]!["clients"]!.AsArray().Select(c => (long)c!["user_id"]!));
        Assert.Equal(1L, (long)(await List())[0]!["clients_len"]!);
    }

    [Fact]
    public async Task TestTheHostLeavingEndsTheSessionForAll()
    {
        var hostSession = await ReadyHost();
        var guestSession = Joined(await Join(GUEST));
        await Send("POST", Gs, Replay.DISCONNECT, HOST, "{}", hostSession);
        Assert.Empty(await List());
        Assert.True((bool)(await Connect(guestSession, GUEST))["network"]!["singleplayer"]!);  // the guest's connect is a hunt of its own
    }

    [Fact]
    public async Task TestSilenceEndsAJoinerAndASilentHostEndsTheSession()
    {
        var hostSession = await ReadyHost();
        var guestSession = Joined(await Join(GUEST));
        await Beat(guestSession, GUEST, Port(Guid2));
        now += 100;
        await Beat(hostSession, HOST, "");
        now += 100;
        await Beat(hostSession, HOST, "");  // the guest was silent for 200 s
        Assert.Equal([HOST], (await List())[0]!["clients"]!.AsArray().Select(c => (long)c!["user_id"]!));
        now += 200;  // the host too
        Assert.Empty(await List());
        Refused(await Send("POST", Api, "/v1/Launch/join", GUEST, "start=101&loctype=LODGE&network_id=1&loadout_id=0"));
    }

    async Task<bool> JoinsFail(long who) => (bool)(await Listed(who))["joins_fail"]!;

    void Account(long id)
    {
        state.CreateAccount(id, "player" + id);
        tokens[id] = state.Store.CreateToken(id);
    }

    /// <summary>The player joins the first game and its game says it could not connect to the host (event 30).</summary>
    async Task FailedJoin(long who)
    {
        var session = Joined(await Join(who));
        await Beat(session, who, $$"""{"event": 30, "guid": "{{Guid1}}"}""");
    }

    [Fact]
    public async Task AJoinWhoseLaunchThrowsLeavesTheHostsListWithoutAFailedJoin()
    {
        await ReadyHost();
        Account(14);
        var body = Encoding.UTF8.GetBytes($"start=101&loctype=LODGE&network_id={await NetworkId()}&loadout_id=0");
        foreach (var who in new[] { GUEST, THIRD, 14L })  // as many players as mark a host (Games.JoinFailures)
            Assert.Throws<IOException>(() => state.JoinGame(who, body, opening: _ => throw new IOException()));
        Assert.Equal(1, (int)(await List())[0]!["clients_len"]!);
        Assert.False(await JoinsFail(GUEST));
    }

    [Fact]
    public async Task ARefusedJoinTakesBackOnlyItsOwnMembership()
    {
        await ReadyHost();
        var body = Encoding.UTF8.GetBytes($"start=101&loctype=LODGE&network_id={await NetworkId()}&loadout_id=0");
        // a second launch of the player joins while the first is still issuing its tokens, then the first is refused
        var (error, _) = state.JoinGame(GUEST, body, opening: _ => state.JoinGame(GUEST, body).Error is not null);
        Assert.Equal(State.SignedOut, error);
        Assert.Equal(2, (int)(await List())[0]!["clients_len"]!);
    }

    [Fact]
    public async Task TestAHostWithJoinsOfThreeDifferentPlayersFailedAndNoneSuccessfulIsMarkedAndOneSuccessClearsIt()
    {
        await ReadyHost();
        Account(14);
        await FailedJoin(GUEST);
        await FailedJoin(THIRD);
        Assert.False(await JoinsFail(GUEST));
        await FailedJoin(14);
        Assert.True(await JoinsFail(GUEST));  // for everybody who lists the game
        Assert.True(await JoinsFail(14));
        Assert.Null((string?)(await Listed(GUEST))["why"]);  // the mark is no refusal
        var guest = Joined(await Join(GUEST));
        await Beat(guest, GUEST, Port(Guid2));  // and a join that reaches its hunt clears it
        Assert.False(await JoinsFail(THIRD));
    }

    [Fact]
    public async Task TestOnePlayerFailingAgainAndAgainCountsOnce()
    {
        await ReadyHost();
        for (var i = 0; i < 5; i++) await FailedJoin(GUEST);
        await FailedJoin(THIRD);
        Assert.False(await JoinsFail(GUEST));
    }

    [Fact]
    public async Task TestAJoinerWhoLeavesOrIsSilentBeforeHisGameIsInTheHuntFailedTooAndTheHostsOwnLeavingDecidesNothing()
    {
        var host = await ReadyHost();
        Account(14);
        Joined(await Join(GUEST));
        Assert.Equal(200, (await Send("POST", Api, "/v1/Launch/start", GUEST, Start)).Status);  // gave up: a hunt of his own
        Joined(await Join(THIRD));
        Joined(await Join(14));
        for (var i = 0; i < 7; i++)  // THIRD and 14 send no heartbeat for longer than the grace; the host does
        {
            now += 100;
            await Beat(host, HOST, "");
        }
        Assert.Equal([HOST], (await List())[0]!["clients"]!.AsArray().Select(c => (long)c!["user_id"]!));
        Assert.True(await JoinsFail(GUEST));
    }

    [Fact]
    public async Task TestAJoinThatReachedTheHuntBeforeIsNotAFailureWhenItEndsAndOldFailuresExpire()
    {
        await ReadyHost();
        var guest = Joined(await Join(GUEST));
        await Beat(guest, GUEST, Port(Guid2));  // in the hunt
        Assert.Equal(200, (await Send("POST", Api, "/v1/Launch/start", GUEST, Start)).Status);  // and leaves
        await FailedJoin(THIRD);
        Account(14);
        Account(15);
        await FailedJoin(14);
        Assert.False(await JoinsFail(GUEST));  // two failures: the guest's leaving after his hunt is not a third
        await FailedJoin(15);
        Assert.True(await JoinsFail(GUEST));
        Assert.Equal(200, (await Send("POST", Api, "/v1/Launch/start", HOST, Start)).Status);  // the host ends his game: the failures are his, not the game's
        now += Games.JoinFailureSeconds - 100;
        await Host();
        Assert.True(await JoinsFail(GUEST));
        await Send("POST", Api, "/v1/Launch/start", HOST, Start);
        now += 200;  // the oldest three are now over a day old
        await Host();
        Assert.False(await JoinsFail(GUEST));
    }

    [Fact]
    public async Task TestAHostsBanAndTheEndOfHisSessionDecideNothingForJoinersBeforeTheirFirstHeartbeat()
    {
        await ReadyHost();  // a session holds the host and two players
        Account(14);
        Account(15);
        Account(16);
        foreach (var who in new[] { GUEST, THIRD }) Joined(await Join(who));
        foreach (var who in new[] { GUEST, THIRD }) Assert.Equal("true", await Ban(HOST, who));  // the host bans players who never reached the hunt
        Joined(await Join(14));
        Assert.Equal("true", await Ban(HOST, 14));
        Assert.False(await JoinsFail(15));
        foreach (var who in new[] { 15, 16 }) Joined(await Join(who));
        Assert.Equal(200, (await Send("POST", Api, "/v1/Launch/start", HOST, Start)).Status);  // the host ends his session with two joiners who never sent a heartbeat
        await ReadyHost();
        Account(17);
        Joined(await Join(17));
        Assert.Equal(200, (await Send("POST", Api, "/v1/Launch/start", HOST, Start)).Status);
        await ReadyHost();
        Assert.False(await JoinsFail(15));  // five players who never got to the hunt, none of them failed
    }

    [Fact]
    public async Task TestFailuresAreNotCountedWhileThePunchThroughListIsEmptyStaleOrMissingAndAreWithoutTheSetting()
    {
        await ReadyHost();
        Account(14);
        var file = Path.Combine(tmp, "clients");
        File.WriteAllText(file, "");
        state.Nat = new NatClients(file);
        await FailedJoin(GUEST);
        await FailedJoin(THIRD);
        await FailedJoin(14);  // the list is empty: a restarted or unreachable punch-through server, every join fails
        Assert.False(await JoinsFail(GUEST));
        File.WriteAllText(file, $"{Guid1} 192.0.2.7 32303 1000000\n");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow - NatClients.Stale - TimeSpan.FromMinutes(1));  // stale
        await FailedJoin(GUEST);
        await FailedJoin(THIRD);
        await FailedJoin(14);
        Assert.False(await JoinsFail(GUEST));
        File.Delete(file);  // missing
        await FailedJoin(GUEST);
        await FailedJoin(THIRD);
        await FailedJoin(14);
        Assert.False(await JoinsFail(GUEST));
        File.WriteAllText(file, $"{Guid1} 192.0.2.7 32303 1000000\n");  // a list that is current and has clients: they count
        await FailedJoin(GUEST);
        await FailedJoin(THIRD);
        await FailedJoin(14);
        Assert.True(await JoinsFail(GUEST));
    }

    [Fact]
    public async Task TestAHostThatWasSilentLongerThanTheListsTimeoutIsListedAgainAtItsNextHeartbeat()
    {
        var hostSession = await ReadyHost();
        var id = await NetworkId();
        now += State.HEARTBEAT_TIMEOUT + 30;  // a dropped connection: the game goes on, its heartbeats do not arrive
        Assert.Empty(await List());  // not listed, and nobody can join it
        Refused(await Send("POST", Api, "/v1/Launch/join", GUEST, $"start=101&loctype=LODGE&network_id={id}&loadout_id=0"));
        await Beat(hostSession, HOST, "");  // the same session heartbeats again; its port and network id are not sent again
        var game = Assert.Single(await List())!;
        Assert.Equal(Guid1, (string)game["clients"]![0]!["guid"]!);
        Joined(await Join(GUEST));

        now += Games.Grace;  // silent for as long as a game that never started may take: the session is gone for good
        await Beat(hostSession, HOST, "");
        Assert.Empty(await List());
    }

    /// <summary>The server started again on the same database: a new State whose Games has only what the file of `KeepGames` holds.</summary>
    State Restart() => new(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Clock = () => now };

    static JsonArray Listed(State s) => JsonNode.Parse(s.NetworkListReply())!.AsArray();

    [Fact]
    public async Task TestAHostSessionSurvivesARestartAndEndsAfterGraceWithoutAHeartbeat()
    {
        var file = Path.Combine(tmp, "games.json");
        state.KeepGames(file);  // no file yet: no session taken back
        var hostSession = await ReadyHost("&password=s3cret");
        await Connect(hostSession, HOST);  // the host's address
        var id = await NetworkId();
        var guestSession = Joined(await Join(GUEST, "&password=s3cret"));
        var text = File.ReadAllText(file);
        Assert.Contains("s3cret", text);  // data_dir is private: the password is kept with the session
        Assert.DoesNotContain(hostSession, text);  // a session token is kept as its hash only
        Assert.DoesNotContain(guestSession, text);
        now += 30;

        var restarted = Restart();
        restarted.KeepGames(file);
        var game = Assert.Single(Listed(restarted))!;
        Assert.Equal((id, "Test Camp", Guid1, true), ((long)game["id"]!, (string)game["name"]!, (string)game["clients"]![0]!["guid"]!, (bool)game["password"]!));
        Assert.Equal([HOST, GUEST], game["clients"]!.AsArray().Select(c => (long)c!["user_id"]!));  // the joiner survives too
        now += 200;  // heard from at the start, then silent
        Assert.Empty(Listed(restarted));
        restarted.HeartbeatReply(HOST, """{"events": []}"""u8.ToArray());
        game = Assert.Single(Listed(restarted))!;
        Assert.Equal(id, (long)game["id"]!);
        Assert.Equal([HOST], game["clients"]!.AsArray().Select(c => (long)c!["user_id"]!));  // the joiner sent nothing: the 120 s rule dropped him
        Assert.Null(restarted.JoinGame(GUEST, Encoding.UTF8.GetBytes($"start=101&loctype=LODGE&network_id={id}&loadout_id=0&password=s3cret")).Error);  // its port and network id came with the file

        var again = Restart();  // a second restart, and the host sends nothing
        again.KeepGames(file);
        Assert.Single(Listed(again));
        now += Games.Grace;
        Assert.Empty(Listed(again));
        again.HeartbeatReply(HOST, """{"events": []}"""u8.ToArray());
        Assert.Empty(Listed(again));
        Assert.Equal("[]", File.ReadAllText(file));  // the ended session is out of the file
    }

    [Fact]
    public async Task TestARestoredHostsNetworkIdIsNotClaimedByAnotherAccountBeforeHisNextHeartbeat()
    {
        var file = Path.Combine(tmp, "games.json");
        state.KeepGames(file);
        await ReadyHost();
        now += 30;
        var restarted = Restart();
        restarted.KeepGames(file);
        restarted.HostGame(GUEST, "claimant", Encoding.UTF8.GetBytes($"{Start}&name=Copy&max_players=3"));
        restarted.HeartbeatReply(GUEST, Encoding.UTF8.GetBytes($$"""{"events": [{{Port(Guid1)}}]}"""));  // the public id of the restored game, before its host sent anything
        Assert.Equal([Guid1, ""], Listed(restarted).Select(g => (string)g!["clients"]![0]!["guid"]!));
    }

    [Fact]
    public async Task TestAnUnreadableSessionsFileGivesNoSessionsAndIsWrittenAgain()
    {
        var file = Path.Combine(tmp, "games.json");
        File.WriteAllText(file, "{not json");
        state.KeepGames(file);
        Assert.Empty(await List());
        await Host();
        Assert.Single(JsonNode.Parse(File.ReadAllText(file))!.AsArray());
    }

    [Fact]
    public async Task TestAGameThatNeverStartsEndsAfterItsGrace()
    {
        await Host();
        now += Games.Grace - 1;
        Assert.Single(await List());
        now += 1;
        Assert.Empty(await List());
    }

    [Fact]
    public async Task TestASinglePlayerHuntKeepsItsConnectAndLeavesTheSessionOfItsPlayer()
    {
        await Host();
        var launched = Json(await Send("POST", Api, "/v1/Launch/start", HOST, Start));
        Assert.Empty(await List());  // a hunt of one's own ends the session one hosted
        var network = (await Connect((string)launched["session"]!, HOST))["network"]!;
        Assert.True((bool)network["singleplayer"]!);
        Assert.Null(network["ip"]);
        Assert.Null(network["clients"]);
    }

    [Fact]
    public async Task TestTheStartPageHostsAndJoinsAndNamesWhyAJoinFailed()
    {
        string Cookie(long who) => $"{SignIn.SessionCookie}={state.Store.CreateWebSession(who, TimeSpan.FromHours(1))}";
        async Task<Reply> Page(long who, string form) => await server.SendAsync("POST", "web.test", "/auth/launch",
            [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "XMLHttpRequest"), ("Cookie", Cookie(who))], Encoding.UTF8.GetBytes(form));
        static string Session(Reply r) => Regex.Match((string)Json(r)["url"]!, "/([0-9a-f]{40})/lang/").Groups[1].Value;
        static string Error(Reply r) => (string)Json(r)["error"]!;

        var hosted = await Page(HOST, "mp=host&reserve=2&lodge=101&time=540&loadout=0&name=Web+Camp&description=Hi%26there&public_game=1&free_players=1&password=pw&max_players=2");
        Assert.Equal(200, hosted.Status);
        var game = Assert.Single(await List())!;
        Assert.Equal(("Web Camp", "Hi&there", true, 2L), ((string)game["name"]!, (string)game["description"]!, (bool)game["password"]!, (long)game["max_players"]!));
        var id = (long)game["id"]!;
        Eq($$"""{"singleplayer": false, "host": {{HOST}}, "user_id": {{HOST}}, "handle": "host", "ip": "127.0.0.1", "max_players": 2, "clients": null}""", (await Connect(Session(hosted), HOST))["network"]);

        Assert.Equal("host_not_ready", Error(await Page(GUEST, $"mp=join&network_id={id}&lodge=101&loadout=0&password=pw")));
        await Beat(Session(hosted), HOST, Port(Guid1));
        Assert.Equal("password", Error(await Page(GUEST, $"mp=join&network_id={id}&lodge=101&loadout=0&password=no")));
        Assert.Equal("gone", Error(await Page(GUEST, "mp=join&network_id=5&lodge=101&loadout=0")));
        var joined = await Page(GUEST, $"mp=join&network_id={id}&lodge=101&loadout=0&password=pw");  // no reserve, no time
        Assert.Equal(200, joined.Status);
        var entry = (await Connect(Session(joined), GUEST))["network"]!["clients"]![0]!;
        Assert.Equal(($"{HOST}", "32303", Guid1), (entry["user_id"]!.ToString(), entry["port"]!.ToString(), (string)entry["guid"]!));
        Assert.Equal("full", Error(await Page(THIRD, $"mp=join&network_id={id}&lodge=101&loadout=0&password=pw")));
        Assert.Equal("own_game", Error(await Page(HOST, $"mp=join&network_id={id}&lodge=101&loadout=0&password=pw")));
        Assert.Equal(400, (await Page(GUEST, $"mp=watch&network_id={id}&lodge=101")).Status);
        Assert.Equal(400, (await Page(GUEST, "mp=host&lodge=101")).Status);  // a host needs a reserve
    }

    [Fact]
    public async Task TestTheWebsiteHostListsTheSameGamesToASignedInPlayer()
    {
        (string, string)[] signedIn = [("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(THIRD, TimeSpan.FromHours(1))}")];
        Eq("[]", Json(await server.SendAsync("GET", "web.test", "/catalog/games", signedIn)));
        await Host();
        var refused = await Send("GET", "web.test", "/catalog/games");  // signed out: refused, while the game's own list still answers without a token
        Assert.Equal((401, "signed_out"), (refused.Status, (string)Json(refused)["status"]!));
        Assert.NotEmpty(Json(await Send("GET", "api.test", "/v1/Network/list")).AsArray());
        var reply = await server.SendAsync("GET", "web.test", "/catalog/games", signedIn);
        Assert.Equal(("catalog", 200), (reply.Source, reply.Status));
        var listed = Json(reply);
        var game = listed[0]!.AsObject();
        Assert.Equal((false, "starting"), ((bool)game["joinable"]!, (string?)game["why"]));  // the host's game has not reported its port yet
        Assert.Null(game["clients"]![0]!["mapX"]);  // no position yet
        Assert.True(game.ContainsKey("language") && game["language"] is null);  // hosted without one
        Assert.True(game.ContainsKey("event") && game.ContainsKey("event_differs"));  // the website's list adds the game's event state ...
        Assert.Equal(((string?)null, false), ((string?)game["event"], (bool)game["event_differs"]!));  // (this server has no event)
        Assert.True(game.ContainsKey("distance") && game["distance"] is null);  // ... and its distance bucket (null: this server has no IP database)
        foreach (var name in new[] { "joinable", "why", "language", "event", "event_differs", "distance", "joins_fail" })
            game.Remove(name);
        foreach (var client in game["clients"]!.AsArray())
            foreach (var name in new[] { "mapX", "mapY" })
                client!.AsObject().Remove(name);
        // the caller may not join this game yet (`starting`), so the website's list hides the raw coordinates too (null); the game's own list cannot tell who asks and sends 0
        Assert.All(game["clients"]!.AsArray(), c => Assert.Equal((true, true, true), (c!["x"] is null, c["y"] is null, c["z"] is null)));
        foreach (var client in game["clients"]!.AsArray())
            foreach (var name in new[] { "x", "y", "z" })
                client![name] = 0;
        Eq(await List(), listed);  // ... and with those two fields and the ones above removed, it is the game's own list
        Assert.DoesNotContain("distance", Encoding.UTF8.GetString((await Send("GET", Api, "/v1/Network/list")).Body));
        Assert.Equal("Test Camp", (string)listed[0]!["name"]!);
    }

    // invented places of invented addresses: the host's connect came from Paris
    static readonly Dictionary<string, (double, double)> Where = new()
    {
        ["203.0.113.5"] = (48.8566, 2.3522), ["198.51.100.7"] = (52.2297, 21.0122), ["198.51.100.8"] = (40.7128, -74.0060), ["198.51.100.9"] = (-23.5505, -46.6333), ["10.1.2.3"] = (52.2297, 21.0122),
    };

    /// <summary>A game hosted from 203.0.113.5 (its connect came through a trusted proxy), and a server on the same state that believes `X-Forwarded-For`, like the one behind the reverse proxy.</summary>
    async Task<Loopback> HostedFromParis(bool databaseLoaded = true, Places? places = null)
    {
        state.Places = places ?? (databaseLoaded ? new Places(ip => Where.TryGetValue(ip.ToString(), out var place) ? place : null) : null);
        var session = await ReadyHost();
        Settings.TryNetwork("127.0.0.0/8", out var loopback);
        var proxied = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp, [loopback]);
        await proxied.SendAsync("POST", Gs, Replay.CONNECT, [("X-Hun-Session", session), ("X-Forwarded-For", "203.0.113.5")], "{}"u8.ToArray());
        return proxied;
    }

    /// <summary>`GET /catalog/games` as `who` asks from `viewerIp` (null: the proxy names none).</summary>
    async Task<Reply> ListFrom(Loopback proxied, long who, string? viewerIp) =>
        await proxied.SendAsync("GET", "web.test", "/catalog/games", [("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(who, TimeSpan.FromHours(1))}"), .. viewerIp is null ? Array.Empty<(string, string)>() : [("X-Forwarded-For", viewerIp)]]);

    [Theory]
    [InlineData("198.51.100.7", "short")]  // Warsaw, 1,400 km from Paris
    [InlineData("198.51.100.8", "medium")]  // New York, 5,800 km
    [InlineData("198.51.100.9", "long")]  // Sao Paulo, 9,000 km
    [InlineData("198.51.100.99", null)]  // an address the database does not have
    [InlineData("10.1.2.3", null)]  // a private address, even where the database has one
    [InlineData("2001:db8::7", null)]  // not in the database either
    [InlineData(null, null)]  // the proxy names no address
    public async Task TestTheListGivesTheDistanceBucketOfTheViewersAndTheHostsPlace(string? viewer, string? expected)
    {
        await using var proxied = await HostedFromParis();
        var reply = await ListFrom(proxied, THIRD, viewer);
        Assert.Equal(expected, (string?)Json(reply)[0]!["distance"]);
    }

    [Fact]
    public async Task TestTheHostsOwnGameAndANonPlayerHaveNoDistance()
    {
        await using var proxied = await HostedFromParis();
        Assert.Null(Json(await ListFrom(proxied, HOST, "198.51.100.8"))[0]!["distance"]);  // the caller's own game
        Assert.Equal("medium", (string?)Json(await ListFrom(proxied, GUEST, "198.51.100.8"))[0]!["distance"]);  // another player's
        var signedOut = await proxied.SendAsync("GET", "web.test", "/catalog/games", [("X-Forwarded-For", "198.51.100.8")]);
        Assert.Equal(401, signedOut.Status);
        Assert.DoesNotContain("distance", Encoding.UTF8.GetString(signedOut.Body));
    }

    [Fact]
    public async Task TestWithoutADatabaseEveryDistanceIsNull()
    {
        await using var proxied = await HostedFromParis(databaseLoaded: false);
        Assert.Null(Json(await ListFrom(proxied, THIRD, "198.51.100.8"))[0]!["distance"]);
    }

    [Fact]
    public async Task TestADamagedDatabaseNeverBreaksTheListItTurnsTheDotsOffOnce()
    {
        var path = MmdbFile.Write(tmp, [new("203.0.113.0/24", 48.8566, 2.3522), new("198.51.100.0/24", 40.7128, -74.0060)], corruptData: true);  // opens, every lookup fails
        var db = new Mmdb(path);
        var (calls, lines) = (0, new List<string>());
        await using var proxied = await HostedFromParis(places: new Places(ip => { calls++; return db.Find(ip); }, log: lines.Add));
        for (var i = 0; i < 3; i++)
        {
            var reply = await ListFrom(proxied, THIRD, "198.51.100.8");
            Assert.Equal(200, reply.Status);
            Assert.Null(Json(reply)[0]!["distance"]);
        }
        Assert.Equal((1, 1), (calls, lines.Count));  // the first lookup failed, said so once and was never repeated
        Assert.StartsWith("distance dots: off (", lines[0]);
        Assert.DoesNotContain("198.51.100", lines[0]);
        Assert.DoesNotContain("203.0.113", lines[0]);
    }

    // run by MultiplayerConsoleTests: the lines are the server's, written on its own threads
    internal async Task TestTheListWritesNoAddressOrPlaceToTheConsoleOrTheRequestLog()
    {
        await using var proxied = await HostedFromParis();
        var (old, output) = (Console.Out, new StringWriter());
        Console.SetOut(output);
        try
        {
            var reply = await ListFrom(proxied, THIRD, "198.51.100.8");
            Assert.Equal("medium", (string?)Json(reply)[0]!["distance"]);
            new RequestLog(console: true, null).Write(new Req("GET", "web.test", "/catalog/games", "", _ => null, [], false, "198.51.100.8"), reply);  // the line the server prints for a request
        }
        finally
        {
            Console.SetOut(old);
        }
        Assert.Contains("/catalog/games", output.ToString());
        foreach (var leak in new[] { "198.51.100", "203.0.113", "48.85", "2.35", "40.71", "74.00", "medium" })
            Assert.DoesNotContain(leak, output.ToString());
    }

    [Fact]
    public async Task TestTheListSendsOnlyTheWordNeverAnAddressOrAPlace()
    {
        await using var proxied = await HostedFromParis();
        var text = Encoding.UTF8.GetString((await ListFrom(proxied, THIRD, "198.51.100.8")).Body);
        Assert.Contains("\"distance\": \"medium\"", text);
        foreach (var leak in new[] { "203.0.113.5", "198.51.100.8", "\"ip\"", "latitude", "longitude", "\"lat\"", "\"lon\"", "country", "continent", "city", "48.85", "2.35", "40.71", "74.00" })
            Assert.DoesNotContain(leak, text);
    }

    [Theory]
    [InlineData("&language=fr", "fr")]
    [InlineData("&language=pt-br", "pt-BR")]  // the code as the launcher has it, whatever the case
    [InlineData("&language=es-419", "es-419")]  // a host language the launcher has no interface for
    [InlineData("&language=en-gb", "en-GB")]
    [InlineData("&language=uk", "uk")]
    [InlineData("&language=xx", null)]  // not a host language
    [InlineData("&language=en_US", null)]  // the game's codes are not the launcher's
    [InlineData("&language=", null)]
    [InlineData("", null)]
    public async Task TestAHostsLanguageIsStoredAndListedOrNone(string extra, string? expected)
    {
        await Host(extra);
        Assert.Equal(expected, (string?)(await Listed(THIRD))["language"]);
    }

    [Fact]
    public async Task TestAHostAndAJoinerFromTheStartPageKeepTheirLauncherVersion()
    {
        async Task<Reply> Page(long who, string form, string agent) => await server.SendAsync("POST", "web.test", "/auth/launch",
            [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "XMLHttpRequest"), ("User-Agent", agent),
             ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(who, TimeSpan.FromHours(1))}")], Encoding.UTF8.GetBytes(form));
        string? Launcher(long who)
        {
            using var con = state.Store.Open(who);
            return con.Scalar("SELECT launcher FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1") as string;
        }
        var hosted = await Page(HOST, "mp=host&reserve=2&lodge=101&time=540&loadout=0&name=Camp&max_players=2&connection=kit&connection_why=the%20player%20chose%20the%20old%20connection%20setup", "HunterResurgence-Launcher/0.50.1");
        Assert.Equal(200, hosted.Status);
        Assert.Equal("0.50.1", Launcher(HOST));
        using (var con = state.Store.Open(HOST))
            Assert.Equal("the player chose the old connection setup", con.Scalar("SELECT connection_why FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1") as string);  // through the form's escaping once
        await Beat(Regex.Match((string)Json(hosted)["url"]!, "/([0-9a-f]{40})/lang/").Groups[1].Value, HOST, Port(Guid1));
        var joined = await Page(GUEST, $"mp=join&network_id={(long)(await Listed(GUEST))["id"]!}&lodge=101&loadout=0", "HunterResurgence-Launcher/0.50.2-test.9");
        Assert.Equal(200, joined.Status);
        Assert.Equal("0.50.2", Launcher(GUEST));
    }

    [Fact]
    public async Task TestTheStartPageHostsWithALanguage()
    {
        var cookie = $"{SignIn.SessionCookie}={state.Store.CreateWebSession(HOST, TimeSpan.FromHours(1))}";
        var hosted = await server.SendAsync("POST", "web.test", "/auth/launch", [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "XMLHttpRequest"), ("Cookie", cookie)],
            Encoding.UTF8.GetBytes("mp=host&reserve=2&lodge=101&time=540&loadout=0&language=sv&lang=sv_SE"));
        Assert.Equal(200, hosted.Status);
        Assert.Equal("sv", (string?)(await Listed(THIRD))["language"]);
    }

    /// <summary>The first game of `GET /catalog/games` as `who` sees it.</summary>
    async Task<JsonNode> Listed(long who) =>
        Json(await server.SendAsync("GET", "web.test", "/catalog/games", [("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(who, TimeSpan.FromHours(1))}")]))[0]!;

    /// <summary>The list gives `who` this `why` (and `joinable` when it is null), and `Launch/join` lets the player in exactly when it is null: the same answer, for the same player and game.</summary>
    async Task Agrees(long who, string? why)
    {
        var game = await Listed(who);
        Assert.Equal((why is null, why), ((bool)game["joinable"]!, (string?)game["why"]));
        Assert.Equal(why is null, (string?)Json(await Join(who))["status"] == "ok");
    }

    void Score(long who, int score)
    {
        using var con = state.Store.Open(who);
        con.Exec("UPDATE accounts SET account = json_set(account, '$.hunterscore', ?) WHERE id = ?", score, who);
    }

    [Fact]
    public async Task TestTheGamesListSaysWhyAPlayerCannotJoinAndTheJoinAgrees()
    {
        await Host();
        await Agrees(GUEST, "starting");  // the host's port and network id are not known yet

        await ReadyHost();  // a new game of the host; max 3
        await Agrees(HOST, "own");
        await Agrees(THIRD, null);
        await Agrees(GUEST, null);
        state.CreateAccount(14, "fourth");
        tokens[14] = state.Store.CreateToken(14);
        await Agrees(14, "full");

        await ReadyHost("&public_game=0");
        await Agrees(THIRD, "friends");
        state.Store.AddFriend(GUEST, HOST);
        await Agrees(GUEST, "friends");  // a request only
        state.Store.AddFriend(HOST, GUEST);
        await Agrees(GUEST, null);

        await ReadyHost("&hs_min=100&hs_max=200");
        await Agrees(THIRD, "hunterscore");  // below
        Score(THIRD, 300);
        await Agrees(THIRD, "hunterscore");  // above
        Score(THIRD, 150);
        await Agrees(THIRD, null);

        await ReadyHost("&password=s3cret");
        await Agrees(GUEST, "password");  // a password game is never joinable, whatever the player
        await Agrees(HOST, "own");
    }

    /// <summary>The shipped facts with a map of our own for reserve 2: x from -1000 to 1000 and z from 500 to 1500 (the box the positions are percent of).</summary>
    static Facts MapFacts()
    {
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json")))!.AsObject();
        json["reserves"]!.AsArray().Single(r => (int)r!["id"]! == 2)!["map"] = new JsonArray(-1000, 500, 1000, 1500);
        return Facts.Parse(json.ToJsonString());
    }

    /// <summary>The host's heartbeat tells where each player is (game metres).</summary>
    Task Positions(string session, params (long Who, double X, double Z)[] at) =>
        Send("POST", Gs, Replay.HEARTBEAT, HOST, "{\"events\": [], \"player_positions\": [" + string.Join(", ", at.Select(p =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $$"""{"user_id": {{p.Who}}, "x": {{p.X}}, "y": 80, "z": {{p.Z}} }"""))) + "]}", session);

    /// <summary>`mapX,mapY` of each client of the first game as `who` sees it ("-" for none).</summary>
    async Task<string[]> Places(long who) =>
        [.. (await Listed(who))["clients"]!.AsArray().Select(c => c!["mapX"] is null ? "-" : $"{Num(c["mapX"])},{Num(c["mapY"])}")];

    static string Num(JsonNode? n) => ((double)n!).ToString(System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task TestEachClientHasItsPositionAsPercentOfTheReservesMapAndNullWithoutOne()
    {
        var session = await ReadyHost();
        Joined(await Join(GUEST));
        Assert.Equal(["-", "-"], await Places(THIRD));  // joined, no heartbeat with positions yet: listed, not placed
        await Positions(session, (HOST, -1000, 500), (GUEST, 0, 1000));  // the top left corner and the centre
        Assert.Equal(["0,0", "50,50"], await Places(THIRD));
        await Positions(session, (HOST, 1000, 1500), (GUEST, 123.456, 1000.1));  // the bottom right corner; two decimals
        Assert.Equal(["100,100", "56.17,50.01"], await Places(THIRD));
        Joined(await Join(THIRD));
        Assert.Equal(["100,100", "56.17,50.01", "-"], await Places(THIRD));
        var host = (await Listed(THIRD))["clients"]![0]!;
        Assert.Equal((1000L, 80L, 1500L), ((long)host["x"]!, (long)host["y"]!, (long)host["z"]!));  // the game's own coordinates stay
        Assert.All((await List())[0]!["clients"]!.AsArray(), c => Assert.False(c!.AsObject().ContainsKey("mapX")));  // the game's own list has none
    }

    [Fact]
    public async Task TestAGameThatIsNotOpenToAllShowsItsPositionsOnlyToThoseWhoMayJoinIt()
    {
        var session = await ReadyHost("&public_game=0");
        await Positions(session, (HOST, 0, 1000));
        state.Store.AddFriend(GUEST, HOST);
        state.Store.AddFriend(HOST, GUEST);
        Assert.Equal(["50,50"], await Places(GUEST));  // a friend may join
        Assert.Equal(["50,50"], await Places(HOST));  // the host is in it
        Assert.Equal(["-"], await Places(THIRD));  // a stranger may not
        var hidden = (await Listed(THIRD))["clients"]![0]!;
        Assert.Equal((true, true, true), (hidden["x"] is null, hidden["y"] is null, hidden["z"] is null));  // not through the raw coordinates either

        session = await ReadyHost("&password=s3cret");
        await Positions(session, (HOST, 0, 1000));
        Assert.Equal(["-"], await Places(GUEST));  // a password game is not joinable without it
        Assert.Equal(["50,50"], await Places(HOST));

        // the game's own list cannot name its caller: a game not open to all sends neutral coordinates, any other the real ones
        await Positions(session, (HOST, 400, 700));
        var own = (await List())[0]!["clients"]![0]!;
        Assert.Equal((0L, 0L, 0L), ((long)own["x"]!, (long)own["y"]!, (long)own["z"]!));
        session = await ReadyHost();
        await Positions(session, (HOST, 400, 700));
        own = (await List())[0]!["clients"]![0]!;
        Assert.Equal((400L, 80L, 700L), ((long)own["x"]!, (long)own["y"]!, (long)own["z"]!));
        await Positions(session, (HOST, 5000, -300));  // off the map: on its edge
        Assert.Equal(["100,0"], await Places(GUEST));
    }

    /// <summary>An item of the account placed in a reserve, `mmX` and `mmZ` millimetres from the origin.</summary>
    void Place(long who, long guid, long item, long reserve, long mmX, long mmZ, string direction = "")
    {
        using var con = state.Store.Open(who);
        con.Begin();
        PlayerRows.AddItem(con, guid, item, 23, null, O($$"""{"__position": {"x": {{mmX}}, "y": 0, "z": {{mmZ}}}, "__reserve": {{reserve}}{{direction}}}"""));
        con.Commit();
    }

    /// <summary>`GET /catalog/games/&lt;id&gt;/placed` of the first game as `who` (null: signed out), with the password the player entered.</summary>
    async Task<Reply> PlacedOf(long? who, string? password = null)
    {
        List<(string, string)> headers = [];
        if (who is { } w) headers.Add(("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(w, TimeSpan.FromHours(1))}"));
        if (password is not null) headers.Add((CatalogApi.GamePassword, Uri.EscapeDataString(password)));
        return await server.SendAsync("GET", "web.test", $"/catalog/games/{await NetworkId()}/placed", [.. headers]);
    }

    /// <summary>The answer is the host's items (ids of the items, in order), or a 403 with this reason.</summary>
    async Task Placed(long who, string? answer, string? password = null)
    {
        var reply = await PlacedOf(who, password);
        if (answer is null)
            Assert.Equal((200, "501,502"), (reply.Status, string.Join(",", Json(reply)["items"]!.AsArray().Select(i => (long)i!["id"]!))));
        else
        {
            Assert.Equal((403, "refused", answer), (reply.Status, (string)Json(reply)["status"]!, (string)Json(reply)["why"]!));
            Assert.Null(Json(reply)["items"]);
        }
    }

    [Fact]
    public async Task TestTheGamesPlacedItemsAreTheHostsInTheGamesReserveAndOnlyForAPlayerWhoMayJoin()
    {
        Place(HOST, 501, 901, 2, 0, 1_000_000);  // the host's tent in the middle of the map
        Place(HOST, 502, 902, 2, -1_000_000, 500_000);  // a stand at the top left corner
        Place(HOST, 503, 902, 1, 0, 0);  // a stand in another reserve
        Place(THIRD, 601, 901, 2, 0, 1_000_000);  // the joining player's own tent is not the host's

        await Host();
        await Placed(THIRD, "starting");  // the host's port and network id are not known yet
        await ReadyHost();
        Eq("""{"items": [{"id": 501, "reserve": 2, "kind": "tent", "name": "Test TENT02", "x": 50, "y": 50}, {"id": 502, "reserve": 2, "kind": "treestand", "name": "Test TREE_STAND01", "x": 0, "y": 0}]}""", Json(await PlacedOf(THIRD)));
        await Placed(GUEST, null);
        await Placed(HOST, "own");
        Assert.Equal(401, (await PlacedOf(null)).Status);
        Assert.Equal(404, (await server.SendAsync("GET", "web.test", "/catalog/games/7000000001/placed", [("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(THIRD, TimeSpan.FromHours(1))}")])).Status);

        // full: the host and two players are in (max 3)
        Joined(await Join(GUEST));
        Joined(await Join(THIRD));
        state.CreateAccount(14, "fourth");
        await Placed(14, "full");

        await ReadyHost("&public_game=0");
        await Placed(THIRD, "friends");
        state.Store.AddFriend(GUEST, HOST);
        state.Store.AddFriend(HOST, GUEST);
        await Placed(GUEST, null);

        await ReadyHost("&hs_min=100&hs_max=200");
        await Placed(THIRD, "hunterscore");
        Score(THIRD, 150);
        await Placed(THIRD, null);

        await ReadyHost("&password=pä ss");  // a password with a character that is no ASCII travels percent-encoded
        await Placed(GUEST, "password");
        await Placed(GUEST, "password", "wrong");
        await Placed(GUEST, null, "pä ss");
        await Placed(GUEST, "password", "pä");
    }

    [Fact]
    public async Task TestAGameHidesItsPositionsFromAPlayerWhoMayNotJoinItWhateverTheReason()
    {
        var session = await ReadyHost("&hs_min=100&hs_max=200");
        await Positions(session, (HOST, 0, 1000));
        Assert.Equal(["-"], await Places(THIRD));  // a public game, but the score is out of its range
        Score(THIRD, 150);
        Assert.Equal(["50,50"], await Places(THIRD));

        session = await ReadyHost();  // max 3: full for a fourth player
        await Positions(session, (HOST, 0, 1000));
        Joined(await Join(GUEST));
        Joined(await Join(THIRD));
        state.CreateAccount(14, "fourth");
        tokens[14] = state.Store.CreateToken(14);
        Assert.Equal(["-", "-", "-"], await Places(14));
        Assert.Equal(["50,50", "-", "-"], await Places(GUEST));  // the ones in it see it
    }

    /// <summary>`POST /auth/launch` of the page, as `who`: the status and the `error` (null on success) or the session token.</summary>
    async Task<(int Status, string? Error, string? Session)> PageJoin(long who, string form)
    {
        var reply = await server.SendAsync("POST", "web.test", "/auth/launch",
            [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "XMLHttpRequest"), ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(who, TimeSpan.FromHours(1))}")], Encoding.UTF8.GetBytes(form));
        return (reply.Status, (string?)Json(reply)["error"], Regex.Match((string?)Json(reply)["url"] ?? "", "/([0-9a-f]{40})/lang/") is { Success: true } m ? m.Groups[1].Value : null);
    }

    [Fact]
    public async Task TestAJoinerMayStartAtTheHostsTentAndAtNoOtherPlayersTent()
    {
        Place(HOST, 501, 901, 2, 500_000, 1_200_000, """, "__direction": {"x": 0, "y": 0, "z": 1000}""");  // the host's tent, 500 m and 1200 m from the origin, facing +z
        Place(HOST, 502, 901, 1, 0, 0);  // a tent of the host in another reserve
        Place(HOST, 503, 902, 2, 0, 0);  // a stand of the host: no start
        Place(THIRD, 601, 901, 2, 0, 0);  // another player's tent
        Place(GUEST, 501, 901, 2, -700_000, 600_000);  // the joiner's own tent, with the guid of the host's
        await ReadyHost();
        var id = await NetworkId();
        string Form(string start) => $"mp=join&network_id={id}&{start}&loadout=0";

        // another player's tent, one of the host's in another reserve and a stand are no start; nobody joined
        Assert.Equal("bad_start", (await PageJoin(THIRD, Form("tent=601&host_tent=1"))).Error);
        Assert.Equal("bad_start", (await PageJoin(THIRD, Form("tent=502&host_tent=1"))).Error);
        Assert.Equal("bad_start", (await PageJoin(THIRD, Form("tent=503&host_tent=1"))).Error);
        Assert.Equal("bad_start", (await PageJoin(THIRD, Form("lodge=101&host_tent=1"))).Error);  // `host_tent` without a tent
        Assert.Equal(1L, (long)(await List())[0]!["clients_len"]!);

        // the host's tent is the joiner's start: the hunt is at the host's tent, not at the joiner's tent of the same guid
        var joined = await PageJoin(GUEST, Form("tent=501&host_tent=1"));
        Assert.Equal((200, null), (joined.Status, joined.Error));
        var expedition = (await Connect(joined.Session!, GUEST))["expedition"]!;
        Assert.Equal((500.0, 1204.0), ((double)expedition["x"]!, (double)expedition["z"]!));  // 4 m in front of it
        Assert.Equal(2L, (long)(await List())[0]!["clients_len"]!);

        // the hunt history and the hunt page name that start a tent (no lodge, and not an unlisted place), as for a tent of the joiner's own
        Assert.Equal("", (string)state.PublicHunts(GUEST, 1)["rows"]![0]!["lodge"]!);
        Assert.Equal("", (string)state.PublicHunt(GUEST, null)!["lodge"]!);
        Assert.Null(state.PublicHunts(GUEST, 1)["rows"]![0]!["lodgeUnknown"]);  // not the reserve's first location, which the catalogue does not list
        Assert.Null(state.PublicHunt(GUEST, null)!["lodgeUnknown"]);

        // without `host_tent` a tent is the joiner's own, as before
        var own = await PageJoin(THIRD, Form("tent=601"));
        Assert.Null(own.Error);
        using (var third = state.Store.Open(THIRD))
            Assert.Equal(0L, third.Scalar("SELECT COUNT(*) FROM expeditions WHERE account_id = $a AND host_tent IS NOT NULL"));  // an own tent is `tent`, not `host_tent`
        Assert.InRange((double)(await Connect(own.Session!, THIRD))["expedition"]!["x"]!, -6.0, 6.0);  // the joiner's own tent at the origin (no direction: in front of it), not the host's

        // a player the game refuses cannot start at its tent either: no setup of the host reaches it
        await ReadyHost("&public_game=0");
        Assert.Equal("not_allowed", (await PageJoin(THIRD, $"mp=join&network_id={await NetworkId()}&tent=501&host_tent=1&loadout=0")).Error);
    }

    [Fact]
    public async Task TestAJoinersStartFallsBackToTheReservesFirstLocationWhenTheHostPicksUpTheTent()
    {
        Place(HOST, 501, 901, 2, 500_000, 1_200_000, """, "__direction": {"x": 0, "y": 0, "z": 1000}""");
        await ReadyHost();
        var joined = await PageJoin(GUEST, $"mp=join&network_id={await NetworkId()}&tent=501&host_tent=1&loadout=0");
        Assert.Null(joined.Error);
        var first = (await Connect(joined.Session!, GUEST))["expedition"]!;
        Assert.Equal((500.0, 1204.0), ((double)first["x"]!, (double)first["z"]!));  // in front of the host's tent

        using (var con = state.Store.Open(HOST))  // the host picks the tent up: it goes back to the stash
            con.Exec("UPDATE items SET slot = 0 WHERE account_id = $a AND guid = 501");
        var expedition = (await Connect(joined.Session!, GUEST))["expedition"]!;
        Assert.NotEqual((500.0, 1204.0), ((double)expedition["x"]!, (double)expedition["z"]!));  // no longer at the tent
        using var guest = state.Store.Open(GUEST);
        Assert.Equal("100:", string.Join(",", guest.Rows("SELECT location_id, tent FROM expeditions WHERE account_id = $a AND end_ts IS NULL").Select(r => $"{r[0]}:{r[1]}")));  // the hunt is at the reserve's first location, with no tent of the joiner's own

        // a refused player sees the refusal of the rule, also with a start that is no tent of the host's
        await ReadyHost("&public_game=0");
        Assert.Equal("not_allowed", (await PageJoin(THIRD, $"mp=join&network_id={await NetworkId()}&lodge=101&host_tent=1&loadout=0")).Error);
        Assert.Equal("not_allowed", (await PageJoin(THIRD, $"mp=join&network_id={await NetworkId()}&tent=999&host_tent=1&loadout=0")).Error);
    }

    /// <summary>`User/ban_player` as the game's page posts it: the host's token and `banned_user_id` in the form; the reply's text.</summary>
    async Task<string> Ban(long host, long banned) =>
        Encoding.UTF8.GetString((await Send("POST", Api, Replay.BAN_PLAYER, body: $"oauth_access_token={tokens[host]}&banned_user_id={banned}")).Body);

    [Fact]
    public async Task TestBanPlayerStoresTheHostsBanOnceAndNeverOfItselfOrAnUnknownPlayer()
    {
        await ReadyHost();
        Joined(await Join(GUEST));
        Assert.Equal("true", await Ban(HOST, GUEST));
        var first = state.Store.GameBansOf(HOST);
        Assert.Equal("true", await Ban(HOST, GUEST));  // again: nothing changes
        Assert.Equal(first, state.Store.GameBansOf(HOST));
        Assert.Equal([GUEST], first.Select(b => b.Account));
        const string refused = """{"errorCode": 400}""";
        Assert.Equal(refused, await Ban(HOST, HOST));
        Assert.Equal(refused, await Ban(HOST, 999));  // no such player
        var unsigned = await Send("POST", Api, Replay.BAN_PLAYER, body: $"banned_user_id={GUEST}");  // without a token: nothing stored
        Assert.NotEqual("true", Encoding.UTF8.GetString(unsigned.Body));
        Assert.Equal(first, state.Store.GameBansOf(HOST));
        Assert.Empty(state.Store.GameBansOf(GUEST));  // the ban is the host's own list
    }

    [Fact]
    public async Task TestABannedPlayerCannotJoinTheHostsGameAndTheListAndPlacedSayWhy()
    {
        await ReadyHost();
        var guestSession = Joined(await Join(GUEST));
        Assert.Equal("true", await Ban(HOST, GUEST));
        await Send("POST", Gs, Replay.DISCONNECT, GUEST, "{}", guestSession);  // the game's own kick follows the ban
        Refused(await Join(GUEST));
        var game = await Listed(GUEST);
        Assert.Equal((false, "banned"), ((bool)game["joinable"]!, (string?)game["why"]));
        var placed = await PlacedOf(GUEST);
        Assert.Equal((403, "banned"), (placed.Status, (string)Json(placed)["why"]!));
        Assert.Equal("banned", (await PageJoin(GUEST, $"mp=join&network_id={await NetworkId()}&lodge=101&loadout=0")).Error);
        await Agrees(THIRD, null);  // another player is unaffected
        Assert.True(state.Store.UnbanFromGames(HOST, GUEST));
        await Agrees(GUEST, null);
    }

    [Fact]
    public async Task TestABanDropsTheBannedPlayerFromTheRunningSessionAndNobodyElse()
    {
        var hostSession = await ReadyHost();
        var guestSession = Joined(await Join(GUEST));
        Joined(await Join(THIRD));
        Assert.Equal(3L, (long)(await List())[0]!["clients_len"]!);
        Assert.Equal("true", await Ban(HOST, GUEST));  // no disconnect of the guest's own game is needed
        Assert.Equal([HOST, THIRD], (await List())[0]!["clients"]!.AsArray().Select(c => (long)c!["user_id"]!));  // he no longer counts toward full
        Assert.True((bool)(await Connect(guestSession, GUEST))["network"]!["singleplayer"]!);  // his session token no longer connects him to the game
        Assert.False((bool)(await Connect(hostSession, HOST))["network"]!["singleplayer"]!);
    }

    [Fact]
    public void TestWhyIsTheFirstRefusalInTheOrderJoinChecksThem()
    {
        var host = new Games.Member(HOST, "s", 0);
        var g = new Games.Game { Host = HOST, Public = false, Password = "pw", HsMin = 100, Max = 2, Members = [host] };
        string? Why(long who, long score, bool friend, string? password = null, bool banned = false) => Games.Why(g, who, score, _ => friend, _ => banned, password);
        Assert.Equal("own", Why(HOST, 50, false, banned: true));
        Assert.Equal("banned", Why(GUEST, 50, false, banned: true));  // before the friends-only refusal
        Assert.Equal("banned", Why(GUEST, 150, true, "pw", banned: true));
        Assert.Equal("friends", Why(GUEST, 50, false));
        Assert.Equal("hunterscore", Why(GUEST, 50, true));
        Assert.Equal("starting", Why(GUEST, 150, true));  // the host's port and network id are not known
        (host.Port, host.Guid) = (32303, Guid1);
        Assert.Equal("password", Why(GUEST, 150, true));  // none given
        Assert.Equal("password", Why(GUEST, 150, true, "wrong"));
        g.Members.Add(new(THIRD, "t", 0));
        Assert.Equal("full", Why(GUEST, 150, true, "pw"));
        g.Members.RemoveAt(1);
        Assert.Null(Why(GUEST, 150, true, "pw"));
        // the solo-only limit, of either side, is said only where the player would join
        foreach (var limited in (long[])[GUEST, HOST])
        {
            string? Solo(string? password) => Games.Why(g, GUEST, 150, _ => true, _ => false, password, solo: who => who == limited);
            Assert.Equal("punch", Solo("pw"));
            Assert.Equal("password", Solo("wrong"));
            g.Members.Add(new(THIRD, "t", 0));
            Assert.Equal("full", Solo("pw"));
            g.Members.RemoveAt(1);
        }
    }

    /// <summary>#1970: the launcher's end of a hunt closes the caller's own hunt only and leaves the session and the other member's hunt as the stale timer leaves them: a host's exit keeps the guest's hunt and the session, a guest's keeps the host's.</summary>
    [Fact]
    public async Task TestTheLaunchersHuntEndClosesOnlyTheCallersHuntAndLeavesTheSession()
    {
        var (host, guest) = (await ReadyHost(), Joined(await Join(GUEST)));  // the sessions of the two launches
        state.Store.SetLaunch(host, "LH");
        state.Store.SetLaunch(guest, "LG");
        bool Open(long id) { using var con = state.Store.Open(id); return con.Scalar("SELECT COUNT(*) FROM expeditions WHERE account_id = $a AND end_ts IS NULL") is > 0L; }
        Assert.True(Open(HOST) && Open(GUEST));

        Assert.True(state.EndHunt(HOST, host));
        Assert.False(Open(HOST));
        Assert.True(Open(GUEST));  // the guest's hunt goes on
        Assert.Single(await List());  // and the session stays, as with the timer

        Assert.True(state.EndHunt(GUEST, guest));
        Assert.False(Open(GUEST));
        Assert.Single(await List());
    }

    [Fact]
    public void TestAJoinMakesItsSessionTokenWithTheGamesLockFree()
    {
        // the token is a database write: a heartbeat holding the write lock asks the games lock (a harvest's credit), so a join holding the games lock while it waits for the write lock deadlocked both until its command timed out (35 s, #1785)
        var games = new Games();
        var g = new Games.Game { Host = HOST, Public = true, Max = 3 };
        games.Create(now, g, "host");
        (g.Members[0].Port, g.Members[0].Guid) = (32303, Guid1);
        var free = false;
        List<string> dropped = [];
        var (joined, error, session) = games.Join(now, g.Id, GUEST, "", 0, _ => false, _ => false, () =>
        {
            free = Task.Run(() => games.SnapshotOf(HOST)).Wait(TimeSpan.FromSeconds(10));
            return "guest";
        }, dropped.Add);
        Assert.True(free);
        Assert.Equal((null, "guest", 2), (error, session, joined?.Members.Count));
        // the host left while the token was made: the join is refused after all and its token dropped
        var late = games.Join(now, g.Id, THIRD, "", 0, _ => false, _ => false, () => Task.Run(() => games.Leave(now, HOST)).Wait(TimeSpan.FromSeconds(10)) ? "third" : null, dropped.Add);
        Assert.Equal((null, "gone", null), late);
        Assert.Equal(["third"], dropped);
    }

    Task<Reply> Online() => Send("GET", "web.test", "/stats/online");

    [Fact]
    public async Task TestTheGameBuildIsNullUntilSetAndCachedForFiveMinutes()
    {
        var unset = await Send("GET", "web.test", "/stats/game");
        Eq("""{"build": null}""", Json(unset));
        Assert.Contains(("Cache-Control", "no-store"), unset.Headers);
        Cfg["game_build"] = 123;
        Eq("""{"build": 123}""", Json(await Send("GET", "web.test", "/stats/game")));
    }

    static string Counts(Reply r) => $"{Json(r)["players"]}/{Json(r)["games"]}";

    [Fact]
    public async Task TestTheOnlineCountsFollowTheHeartbeatsOfTheLastTwoMinutesAndAreKeptFor30Seconds()
    {
        var none = await Online();  // no cookie, no token
        Assert.Equal(("stats", 200, "0/0"), (none.Source, none.Status, Counts(none)));
        Assert.Contains(("Cache-Control", "public, max-age=30"), none.Headers);
        Eq("""{"players": 0, "games": 0}""", Json(none));

        await ReadyHost();  // a hunt and a game, the host's heartbeat now
        Assert.Equal("0/0", Counts(await Online()));  // the answer of a moment ago
        now += 60;
        Assert.Equal("1/1", Counts(await Online()));  // a heartbeat 1 minute old counts
        now += 120;
        Assert.Equal("0/0", Counts(await Online()));  // 3 minutes old: the hunt and its game have gone quiet
    }

    [Fact]
    public async Task TestTheOnlineCountsCountAccountsOnceAndOnlyTheGamesStillOpen()
    {
        await ReadyHost();
        var guestSession = Joined(await Join(GUEST));
        await Beat(guestSession, GUEST, "");
        now += 40;
        Assert.Equal("2/1", Counts(await Online()));  // two players in one game

        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET banned = 1 WHERE handle = 'guest'");
        now += 40;
        Assert.Equal("1/1", Counts(await Online()));  // a banned account is not counted

        Assert.Equal(200, (await Send("POST", Api, "/v1/Launch/start", HOST, Start)).Status);  // the host's own hunt ends its game
        now += 40;
        Assert.Equal("1/0", Counts(await Online()));
    }

    [Fact]
    public async Task TestTheAddressIsTheLastForwardedOneOfATrustedProxyAndNeverTheProxysOwn()
    {
        var session = await Host();
        Settings.TryNetwork("127.0.0.0/8", out var loopback);
        await using var proxied = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp, [loopback]);
        async Task<JsonNode?> Ip(string? forwarded) => Json(await proxied.SendAsync("POST", Gs, Replay.CONNECT,
            [("X-Hun-Session", session), .. forwarded is null ? Array.Empty<(string, string)>() : [("X-Forwarded-For", forwarded)]], "{}"u8.ToArray()))["network"]!["ip"];
        Assert.Equal("203.0.113.5", (string?)await Ip("198.51.100.7, 203.0.113.5"));  // the one the proxy appended
        Assert.Equal("2001:db8::1", (string?)await Ip("2001:db8::1"));
        Assert.Null(await Ip(null));  // a proxy that names none
        Assert.Null(await Ip("not an address"));
        var direct = await server.SendAsync("POST", Gs, Replay.CONNECT, [("X-Hun-Session", session), ("X-Forwarded-For", "203.0.113.5")], "{}"u8.ToArray());
        Assert.Equal("127.0.0.1", (string?)Json(direct)["network"]!["ip"]);  // a peer that is no proxy: the header counts for nothing
    }

    [Theory]
    [InlineData("203.0.113.5", "203.0.113.5", null)]
    [InlineData("::ffff:203.0.113.5", "203.0.113.5", null)]  // an IPv4-mapped peer is an IPv4 host
    [InlineData("2001:db8::1", "2001:db8::1", "network")]
    public async Task TestAHostWhoseConnectCameOverIpv6IsListedNotJoinableAndTheJoinIsRefused(string forwarded, string recorded, string? why)
    {
        var session = await ReadyHost();
        Settings.TryNetwork("127.0.0.0/8", out var loopback);
        await using var proxied = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp, [loopback]);
        var connect = await proxied.SendAsync("POST", Gs, Replay.CONNECT, [("X-Hun-Session", session), ("X-Forwarded-For", forwarded)], "{}"u8.ToArray());
        Assert.Equal(recorded, (string?)Json(connect)["network"]!["ip"]);
        await Agrees(GUEST, why);
        if (why is not null)
        {
            var page = await server.SendAsync("POST", "web.test", "/auth/launch", [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "XMLHttpRequest"),
                ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(GUEST, TimeSpan.FromHours(1))}")], Encoding.UTF8.GetBytes($"mp=join&network_id={await NetworkId()}&lodge=101&loadout=0"));
            Assert.Equal((400, "host_network"), (page.Status, (string)Json(page)["error"]!));
        }
    }

    // the punch-through server's list of clients ("guid ip port time"); 2001:db8::/32 and 192.0.2.0/24 are documentation addresses
    TimeSpan skew;  // the punch-through reader's clock runs this far ahead of the file's write times

    string Natpt(params string[] lines)
    {
        var file = Path.Combine(tmp, "clients");
        File.WriteAllText(file, string.Concat(lines.Select(l => l + "\n")));
        state.Nat = new NatClients(file, () => DateTime.UtcNow + skew);
        return file;
    }

    async Task<Loopback> Proxied()
    {
        Settings.TryNetwork("127.0.0.0/8", out var loopback);
        return await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp, [loopback]);
    }

    static Task<Reply> ConnectFrom(Loopback proxied, string session, string ip) =>
        proxied.SendAsync("POST", Gs, Replay.CONNECT, [("X-Hun-Session", session), ("X-Forwarded-For", ip)], "{}"u8.ToArray());

    async Task<string?> HostIpSeenByJoiner()
    {
        var guest = Joined(await Join(GUEST));
        return (string?)(await Connect(guest, GUEST))["network"]!["clients"]![0]!["ip"];
    }

    [Theory]
    [InlineData(true)]  // the game's order: its connect, then its first heartbeat with event 29
    [InlineData(false)]  // a reconnect: the network id is known when the connect comes
    public async Task TestAnIpv6HostWhoseNetworkIdThePunchThroughServerListsIsJoinableAtItsIpv4Address(bool connectFirst)
    {
        Natpt($"{Guid1} 192.0.2.7 32303 1000000", $"{Guid2} 192.0.2.8 32303 1000000");
        var session = await Host();
        await using var proxied = await Proxied();
        if (connectFirst) await ConnectFrom(proxied, session, "2001:db8::1");
        await Beat(session, HOST, Port(Guid1));
        if (!connectFirst) await ConnectFrom(proxied, session, "2001:db8::1");
        await Agrees(GUEST, null);  // the list says joinable and the join lets the guest in
        Assert.Equal("192.0.2.7", (string?)Json(await ConnectFrom(proxied, session, "2001:db8::1"))["network"]!["ip"]);  // the host's own reconnect
        var guest = await Connect((string)Json(await Send("POST", Api, "/v1/Launch/join", THIRD, $"start=101&loctype=LODGE&network_id={await NetworkId()}&loadout_id=0"))["session"]!, THIRD);
        Assert.Equal("192.0.2.7", (string?)guest["network"]!["clients"]![0]!["ip"]);  // never the IPv6 address
    }

    [Theory]
    [InlineData(null)]  // no file
    [InlineData("")]  // an empty one: the punch-through server just started
    [InlineData("1234 192.0.2.8 32303 1000000\n")]  // another client
    [InlineData("9007199254740993 2001:db8::9 32303 1000000\n")]  // an address that is not IPv4
    [InlineData("9007199254740993 192.0.2.7 32303 1000000")]  // a line cut before its end
    [InlineData("9007199254740993 192.0.2 32303 1000000\n")]  // an address cut short
    [InlineData("9007199254740993 192.0.2.7 99999 1000000\n")]  // a port that is none
    [InlineData("9007199254740993 192.0.2.7\n")]  // missing fields
    [InlineData("\0\0\u00ff garbage\n\n\n \n")]
    public async Task TestAnIpv6HostStaysNotJoinableWhenTheListLacksItsAddressOrIsDamaged(string? content)  // `punch` when the list is whole, has clients and lacks the host, `network` when it is missing, empty or damaged
    {
        var file = Natpt();
        if (content is null) File.Delete(file);
        else File.WriteAllText(file, content);
        var session = await Host();
        await using var proxied = await Proxied();
        await ConnectFrom(proxied, session, "2001:db8::1");
        await Beat(session, HOST, Port(Guid1));
        await Agrees(GUEST, content is "1234 192.0.2.8 32303 1000000\n" ? "punch" : "network");
        Assert.Equal("2001:db8::1", (string?)Json(await ConnectFrom(proxied, session, "2001:db8::1"))["network"]!["ip"]);
    }

    [Fact]
    public async Task TestAnIpv4HostKeepsItsAddressWhateverTheListHolds()
    {
        Natpt($"{Guid1} 192.0.2.7 32303 1000000");
        var session = await ReadyHost();
        await using var proxied = await Proxied();
        await ConnectFrom(proxied, session, "203.0.113.5");
        await Agrees(GUEST, null);
        Assert.Equal("203.0.113.5", await HostIpSeenByJoiner());
    }

    [Fact]
    public async Task TestAHostTheCurrentPunchThroughListLacksIsNotJoinableUntilItRegisters()
    {
        var file = Natpt($"{Guid2} 192.0.2.8 32303 1000000");  // another game only
        await ReadyHost();
        await Agrees(GUEST, "punch");  // listed, and the join refused with the same answer
        Refused(await Join(GUEST));
        File.WriteAllText(file, $"{Guid2} 192.0.2.8 32303 1000000\n{Guid1} 192.0.2.7 32303 1000000\n");  // the host's game registers
        await Agrees(GUEST, null);
        Assert.Equal(Guid1, (string)(await Connect(Joined(await Join(THIRD)), THIRD))["network"]!["clients"]![0]!["guid"]!);
    }

    [Fact]
    public async Task TestAHostIsNotJoinableWhenTheCurrentListHasOtherClientsAndAStartPageJoinSaysHostNotReady()
    {
        Natpt($"{Guid2} 192.0.2.8 32303 1000000");
        await ReadyHost();
        await Agrees(GUEST, "punch");
        var page = await server.SendAsync("POST", "web.test", "/auth/launch",
            [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "XMLHttpRequest"), ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(GUEST, TimeSpan.FromHours(1))}")],
            Encoding.UTF8.GetBytes($"mp=join&network_id={await NetworkId()}&lodge=101&loadout=0"));
        Assert.Equal((400, "host_not_ready"), (page.Status, (string)Json(page)["error"]!));
        Assert.Equal("punch", (string?)(await Listed(GUEST))["why"]);
    }

    // run by MultiplayerConsoleTests: the lines are the server's, written on its own threads
    internal async Task TestEachJoinResultIsOneLineSayingWhetherTheHostsPortDiffers()
    {
        var file = Natpt($"{Guid1} 192.0.2.8 32303 1000000");  // the port the game announced
        await ReadyHost();
        var (old, output) = (Console.Out, new StringWriter());
        Console.SetOut(output);
        try
        {
            await Beat(Joined(await Join(GUEST)), GUEST, Port(Guid2));
            Natpt($"{Guid1} 192.0.2.8 40001 1000000");  // another port
            await FailedJoin(THIRD);
            File.Delete(file);  // no list
            Account(14);
            await FailedJoin(14);
            Natpt($"{Guid1} 192.0.2.8 40001 1000000", "damaged");
            await FailedJoin(THIRD);
            var pending = Joined(await Join(14));  // a list without the host refuses a new join (`punch`), so this one starts before it
            Natpt($"{Guid2} 192.0.2.8 40001 1000000");
            await Beat(pending, 14, $$"""{"event": 30, "guid": "{{Guid1}}"}""");
            Natpt($"{Guid1} 192.0.2.8 40001 1000000");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow - NatClients.Stale - TimeSpan.FromMinutes(1));
            await FailedJoin(14);
        }
        finally
        {
            Console.SetOut(old);
        }
        Assert.Equal(["worked, host port differs: no, retry: no", "failed, host port differs: yes, retry: no", "failed, host port differs: unknown, retry: no",
            "failed, host port differs: unknown, retry: yes", "failed, host port differs: unknown, retry: no", "failed, host port differs: unknown, retry: yes"],
            output.ToString().Split('\n', StringSplitOptions.TrimEntries).Where(l => l.StartsWith("multiplayer: join ")).Select(l => l["multiplayer: join ".Length..]));
    }

    [Fact]
    public async Task TestAnEmptyCurrentListChangesNothingForItIsAPunchThroughServerThatJustStartedOrNobodyReaches()
    {
        Natpt();
        File.WriteAllText(Path.Combine(tmp, "clients"), "");
        await ReadyHost();
        await Agrees(GUEST, null);
    }

    [Fact]
    public async Task TestAMissingOrStalePunchThroughListChangesNothingAndTheHostWaitsForItsNetworkIdFirst()
    {
        var file = Natpt($"{Guid2} 192.0.2.8 32303 1000000");
        var session = await Host();
        await Agrees(GUEST, "starting");  // no event 29 yet: starting comes first
        await Beat(session, HOST, Port(Guid1));
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow - NatClients.Stale - TimeSpan.FromMinutes(1));  // the server stopped writing
        await Agrees(GUEST, null);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
        Assert.Equal("punch", (string?)(await Listed(GUEST))["why"]);  // written again: believed again
        File.Delete(file);
        await Agrees(GUEST, null);
    }

    [Fact]
    public async Task TestAnIpv6HostIsNotGivenANetworkIdAnotherPlayerHolds()
    {
        Natpt($"{Guid1} 192.0.2.7 32303 1000000");
        await using var proxied = await Proxied();
        await ConnectFrom(proxied, await ReadyHost(), "203.0.113.5");  // the first game holds the network id from an IPv4 address
        now += 1;
        var claimant = await Host(who: GUEST);
        await ConnectFrom(proxied, claimant, "2001:db8::1");
        await Beat(claimant, GUEST, Port(Guid1));  // the second game's host claims the same id
        var second = Json(await server.SendAsync("GET", "web.test", "/catalog/games", [("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(THIRD, TimeSpan.FromHours(1))}")]))[1]!;
        Assert.Equal(("starting", "guest"), ((string?)second["why"], (string?)second["handle"]));  // the id is dropped from his heartbeat: not joinable
    }

    [Fact]
    public async Task TestAnOwnersNetworkIdStaysHisAfterHeLeavesSoAnotherAccountsClaimGetsNoAddress()
    {
        Natpt($"{Guid1} 192.0.2.7 32303 1000000");  // the owner's game stays on the punch-through server after he left the session
        await using var proxied = await Proxied();
        var owner = await Host();
        await ConnectFrom(proxied, owner, "203.0.113.5");
        await Beat(owner, HOST, Port(Guid1));
        Assert.Equal(HOST, (long)(await Listed(GUEST))["host"]!);
        Assert.Equal(200, (await Send("POST", Api, "/v1/Launch/start", HOST, Start)).Status);  // the owner leaves: his session ends
        now += 1;
        var attacker = await Host(who: GUEST);
        await ConnectFrom(proxied, attacker, "2001:db8::1");
        await Beat(attacker, GUEST, Port(Guid1));  // the public id of the owner's game
        Assert.Equal("2001:db8::1", (string?)Json(await ConnectFrom(proxied, attacker, "2001:db8::1"))["network"]!["ip"]);  // no IPv4 of the owner in his own reply
        Assert.Equal("starting", (string?)(await Listed(THIRD))["why"]);  // and the id is not his: not joinable
    }

    [Fact]
    public async Task TestAPlayerCopyingAHostsNetworkIdDoesNotMakeTheHostRefused()
    {
        Natpt($"{Guid1} 192.0.2.7 32303 1000000");
        await using var proxied = await Proxied();
        var host = await Host();
        await ConnectFrom(proxied, host, "2001:db8::1");
        await Beat(host, HOST, Port(Guid1));
        var copier = await Host(who: GUEST);
        await Beat(copier, GUEST, Port(Guid1));  // copies it into his own heartbeat
        Assert.Equal("192.0.2.7", (string?)Json(await ConnectFrom(proxied, host, "2001:db8::1"))["network"]!["ip"]);  // the host's reconnect still resolves
        Assert.Equal("2001:db8::2", (string?)Json(await ConnectFrom(proxied, copier, "2001:db8::2"))["network"]!["ip"]);  // the copier gets nothing
    }

    [Fact]
    public async Task TestAHostReportingAnotherGamesNetworkIdKeepsNoneAndItsJoinersAreRefused()
    {
        await ReadyHost();  // no punch-through list: the binding does not need one
        var copier = await Host(who: GUEST);
        await Beat(copier, GUEST, Port(Guid1));
        Assert.Equal([Guid1, ""], (await List()).Select(g => (string)g!["clients"]![0]!["guid"]!));
        var web = Json(await server.SendAsync("GET", "web.test", "/catalog/games", [("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(THIRD, TimeSpan.FromHours(1))}")]));
        Assert.Equal(new string?[] { null, "starting" }, web.AsArray().Select(g => (string?)g!["why"]));
        Refused(await Send("POST", Api, "/v1/Launch/join", THIRD, $"start=101&loctype=LODGE&network_id={(long)web[1]!["id"]!}&loadout_id=0"));
        await Beat(copier, GUEST, Port(Guid1));  // the game sends event 29 once per connect: a later one claims the id again
        Assert.Equal("", (string)(await List())[1]!["clients"]![0]!["guid"]!);
        Assert.Equal(Guid1, (string)(await Connect(Joined(await Join(THIRD)), THIRD))["network"]!["clients"]![0]!["guid"]!);  // the first game is still joinable
    }

    [Fact]
    public async Task TestARealHostRestartingHisGameWithANewNetworkIdIsUnaffected()
    {
        await ReadyHost();
        Assert.Equal(200, (await Send("POST", Api, "/v1/Launch/start", HOST, Start)).Status);  // the game ends
        now += 30;
        var second = await Host();  // a new game: the game makes a new id at its start
        await Beat(second, HOST, Port(Guid2));
        await Agrees(GUEST, null);
        Assert.Equal(Guid2, (string)(await List())[0]!["clients"]![0]!["guid"]!);
        Assert.Equal(Guid2, (string)(await Connect(Joined(await Join(GUEST)), GUEST))["network"]!["clients"]![0]!["guid"]!);
        var again = await Host();  // and the same id again after a restart of the session (same game, same account)
        await Beat(again, HOST, Port(Guid2));
        Assert.Equal(Guid2, (string)(await List())[0]!["clients"]![0]!["guid"]!);
    }

    /// <summary>The owner binds Guid1 at 192.0.2.7 (IPv6 connect), then the punch-through server is down for two hours (the file goes stale) while a second account copies Guid1 into his own heartbeat.</summary>
    async Task<(Loopback Proxied, string Copier, string File)> OutageWithACopier()
    {
        var file = Natpt($"{Guid1} 192.0.2.7 32303 1000000");
        var proxied = await Proxied();
        var owner = await Host();
        await ConnectFrom(proxied, owner, "2001:db8::1");
        await Beat(owner, HOST, Port(Guid1));
        Assert.Equal("192.0.2.7", (string?)Json(await ConnectFrom(proxied, owner, "2001:db8::1"))["network"]!["ip"]);
        skew = TimeSpan.FromHours(2);
        now += 7200;  // both sessions are long gone, the binding is not
        var copier = await Host(who: GUEST);
        await ConnectFrom(proxied, copier, "2001:db8::2");
        await Beat(copier, GUEST, Port(Guid1));
        Assert.Equal("2001:db8::2", (string?)Json(await ConnectFrom(proxied, copier, "2001:db8::2"))["network"]!["ip"]);
        return (proxied, copier, file);
    }

    [Fact]
    public async Task TestABindingSurvivesAnOutageOfThePunchThroughServerWhileACopierClaims()
    {
        var (proxied, copier, file) = await OutageWithACopier();
        await using var _ = proxied;
        skew = default;
        File.WriteAllText(file, $"{Guid1} 192.0.2.7 32303 1000000\n");  // it is back and lists the id again
        now += 70;
        await Beat(copier, GUEST, Port(Guid1));
        Assert.Equal("2001:db8::2", (string?)Json(await ConnectFrom(proxied, copier, "2001:db8::2"))["network"]!["ip"]);
        var owner = await Host();  // the owner's next game with the same id
        await ConnectFrom(proxied, owner, "2001:db8::1");
        await Beat(owner, HOST, Port(Guid1));
        Assert.Equal("192.0.2.7", (string?)Json(await ConnectFrom(proxied, owner, "2001:db8::1"))["network"]!["ip"]);
    }

    [Fact]
    public async Task TestABindingSurvivesARestartOfThePunchThroughServerBeforeTheOwnerRegistersAgain()
    {
        var (proxied, copier, file) = await OutageWithACopier();
        await using var _ = proxied;
        skew = default;
        File.WriteAllText(file, "");  // restarted: an empty list until the games register again
        now += 70;
        await Beat(copier, GUEST, Port(Guid1));
        Assert.Equal("2001:db8::2", (string?)Json(await ConnectFrom(proxied, copier, "2001:db8::2"))["network"]!["ip"]);  // the sweep does not drop it: unlisted for 70 s only
        File.WriteAllText(file, $"{Guid1} 192.0.2.7 32303 1000000\n");  // the owner's game registered again
        var owner = await Host();
        await ConnectFrom(proxied, owner, "2001:db8::1");
        await Beat(owner, HOST, Port(Guid1));
        Assert.Equal("192.0.2.7", (string?)Json(await ConnectFrom(proxied, owner, "2001:db8::1"))["network"]!["ip"]);
    }

    [Fact]
    public async Task TestAnAccountHoldsAtMostEightNetworkIdsAndTheOldestIsReleased()
    {
        Natpt("1 192.0.2.1 32303 1000000");
        await using var proxied = await Proxied();
        var greedy = await Host(who: GUEST);
        for (var id = 1; id <= 9; id++)  // a new id with every heartbeat
        {
            await Beat(greedy, GUEST, Port(id.ToString()));
            now += 1;
        }
        var owner = await Host();  // the first id is free again
        await ConnectFrom(proxied, owner, "2001:db8::1");
        await Beat(owner, HOST, Port("1"));
        Assert.Equal("192.0.2.1", (string?)Json(await ConnectFrom(proxied, owner, "2001:db8::1"))["network"]!["ip"]);
    }

    [Fact]
    public async Task TestAFileThePunchThroughServerStoppedWritingIsNotTrusted()
    {
        var file = Natpt($"{Guid1} 192.0.2.7 32303 1000000");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow - NatClients.Stale - TimeSpan.FromMinutes(1));
        var session = await Host();
        await using var proxied = await Proxied();
        await ConnectFrom(proxied, session, "2001:db8::1");
        await Beat(session, HOST, Port(Guid1));
        await Agrees(GUEST, "network");
    }

    // run by MultiplayerConsoleTests
    internal async Task TestTheAddressIsReplacedOnceAndTheLinesNameTheHostAndItsJoinerButNoAddress()
    {
        Natpt($"{Guid1} 192.0.2.7 32303 1000000");
        var session = await Host();
        await using var proxied = await Proxied();
        var (old, output) = (Console.Out, new StringWriter());
        Console.SetOut(output);
        try
        {
            await ConnectFrom(proxied, session, "2001:db8::1");
            await Beat(session, HOST, Port(Guid1));
            await ConnectFrom(proxied, session, "2001:db8::1");  // the game reconnects over IPv6 again
            await Beat(session, HOST, Port(Guid1));
            var guest = Joined(await Join(GUEST));
            await Connect(guest, GUEST);
            await Beat(guest, GUEST, Port(Guid2));  // the joiner's game is in the hunt
            await Beat(guest, GUEST, Port(Guid2));
        }
        finally
        {
            Console.SetOut(old);
        }
        Assert.Equal(["multiplayer: a host's IPv6 address was replaced by the punch-through server's IPv4 address", "multiplayer: join worked, host port differs: no, retry: no", "multiplayer: a joiner is in the hunt of a host whose IPv6 address was replaced"],
            output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).Where(l => l.StartsWith("multiplayer:", StringComparison.Ordinal)));  // the guest's start logs its loadout too
        foreach (var leak in new[] { "192.0.2", "2001:db8", Guid1 })
            Assert.DoesNotContain(leak, output.ToString());
    }

    [Fact]
    public async Task TestWithoutAListTheIpv6HostIsAsBefore()
    {
        var session = await ReadyHost();  // state.Nat is null
        await using var proxied = await Proxied();
        await ConnectFrom(proxied, session, "2001:db8::1");
        await Agrees(GUEST, "network");
    }

    [Fact]
    public async Task TestMapLocationsAreThoseOfTheSessionsReserve()
    {
        await Host();
        var id = await NetworkId();
        foreach (var form in new[] { $"network_id={id}", "reserve=2", $"network_id={id}&reserve=9" })
        {
            var rows = Json(await Send("POST", Api, "/v1/Map/locations", HOST, form)).AsArray();
            Eq("""[{"id": 101, "define": "", "name": "", "description": "", "reserve": 2, "type": "LODGE", "pos": {"y": 150, "x": -6420, "z": 3310}, "metadata": {}}]""", rows);
        }
        Eq("[]", Json(await Send("POST", Api, "/v1/Map/locations", HOST, "network_id=5")));
        Eq("[]", Json(await Send("POST", Api, "/v1/Map/locations", HOST, "")));
    }
}

/// <summary>The two multiplayer tests that read the console: a server writes its lines on threads of its own, which only the console itself holds, so each runs alone (`ProcessState`) in the class above.</summary>
[Collection("ProcessState")]
public class MultiplayerConsoleTests
{
    [Fact]
    public async Task TestTheListWritesNoAddressOrPlaceToTheConsoleOrTheRequestLog()
    {
        await using var multiplayer = new MultiplayerTests();
        await multiplayer.InitializeAsync();
        await multiplayer.TestTheListWritesNoAddressOrPlaceToTheConsoleOrTheRequestLog();
    }

    [Fact]
    public async Task TestEachJoinResultIsOneLineSayingWhetherTheHostsPortDiffers()
    {
        await using var multiplayer = new MultiplayerTests();
        await multiplayer.InitializeAsync();
        await multiplayer.TestEachJoinResultIsOneLineSayingWhetherTheHostsPortDiffers();
    }

    [Fact]
    public async Task TestTheAddressIsReplacedOnceAndTheLinesNameTheHostAndItsJoinerButNoAddress()
    {
        await using var multiplayer = new MultiplayerTests();
        await multiplayer.InitializeAsync();
        await multiplayer.TestTheAddressIsReplacedOnceAndTheLinesNameTheHostAndItsJoinerButNoAddress();
    }
}
