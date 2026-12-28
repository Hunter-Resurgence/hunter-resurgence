using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The range session (#2574): `POST /auth/launch` with `range` starts the game at a shooting range with every store weapon, scope and ammunition lent, and nothing the game then sends is kept.
/// The player and the items are invented.</summary>
public class RangeSessionTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    const string Api = "api.test", Gs = "gameserver.test", Apiv2 = "apiv2.test";
    const long Player = 11, Other = 12;
    const long Rifle = 801, Scope = 802, Ammo = 803, Bow = 804, Unsold = 805;
    Loopback server = null!;

    readonly JsonObject app = APP;

    public async ValueTask InitializeAsync()
    {
        foreach (var (id, cat, price) in new[] { (Rifle, 1, 10), (Scope, 2, 10), (Ammo, 3, 10), (Bow, 1, 10), (Unsold, 1, 0), (39L, 4, 10), (59L, 4, 10), (188L, 4, 10) })
            app["items"]!.AsArray().Add(O($$"""
                {"id": {{id}}, "name": "Test Item {{id}}", "description": "", "define": "TEST_ITEM_{{id}}", "type": {{cat}}, "group": 1, "cat": {{cat}}, "client_type": 1, "image": "x", "variationname": null,
                 "units": null, "fit": {}, "inventory": {"slots": [0, 1, 2, 3, 4, 8], "capacity": 0, "weight": 1}, "price": {{price}}, "silver_price": {{price}}, "notbuyable": 0, "ownMultiple": true, "subcat": {"id": 0}, "hidden": 0}
                """));
        app["missions"] = JsonNode.Parse("""[{"id": 1, "title": "One", "dependencies": [], "rewards": [], "objectives": [{"id": 0, "title": "Harvest a Test Deer"}]}]""");
        await Start(rangeSession: true);
        state.CreateAccount(Player, "player");
        state.CreateAccount(Other, "other");
    }

    /// <summary>The server on the test's data folder; started again, it has only what the folder holds.</summary>
    async Task Start(bool rangeSession)
    {
        var connect = CONNECT;
        connect["spawn_licenses"] = new JsonArray(1, 1, 1);
        connect["achievements"] = JsonNode.Parse("""[{"id": 1}]""");  // one definition: a hunt's connect has them, the range's none
        connect["ingame_store"] = JsonNode.Parse($$"""[{"id": {{Rifle}}, "price": 10, "silver_price": 10}]""");
        state = new State(Db, Py.DumpBytes(connect), BASE, ICON, app, LOCALE, TEXTURES, offline: false, facts: FactsWithLists(connect)) { RangeSession = rangeSession };
        Settings.TryNetwork("127.0.0.1", out var proxy);  // so a request can name its player's address
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp, [proxy]);
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    /// <summary>The two tokens of a launch URL: the game's session and its access token.</summary>
    sealed record Game(string Session, string Access);

    Task<Reply> Page(string form) => server.SendAsync("POST", "web.test", "/auth/launch",
        [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "XMLHttpRequest"), ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(Player, TimeSpan.FromHours(1))}")],
        Encoding.UTF8.GetBytes(form));

    async Task<Game> Launch(string form)
    {
        var reply = await Page(form);
        var url = (string?)JsonNode.Parse(reply.Body)!["url"] ?? throw new InvalidOperationException(Encoding.UTF8.GetString(reply.Body));
        return new(Regex.Match(url, "/([0-9a-f]{40})/lang/").Groups[1].Value, Regex.Match(url, "/access_token/([^/]+)/").Groups[1].Value);
    }

    const string Hunt = "reserve=2&lodge=101&loadout=0";

    Task<Reply> Send(Game game, string method, string host, string path, string body = "") => server.SendAsync(method, host, path,
        [("Content-Type", body.StartsWith('{') ? "application/json" : "application/x-www-form-urlencoded"), ("X-Hun-Session", game.Session), ("Authorization", "Bearer " + game.Access)], Encoding.UTF8.GetBytes(body));

    async Task<JsonNode> Connect(Game game) => JsonNode.Parse((await Send(game, "POST", Gs, Replay.CONNECT, "{}")).Body)!;

    static string HarvestEvents(int individual) => "{\"events\": [" + string.Join(", ", AccountIsolationTests.Harvest(individual, 72270).Select(e => e.ToJsonString())) + "]}";

    /// <summary>Everything the data folder holds: every row of every table and every file, but for what a launch writes about itself (the session's tokens, the website sign-in and the security log of addresses).</summary>
    string[] Stored()
    {
        var rows = new List<string>();
        foreach (var file in Directory.GetFiles(tmp, "*", SearchOption.AllDirectories))
        {
            var name = Path.GetRelativePath(tmp, file);
            if (name.EndsWith("-wal") || name.EndsWith("-shm")) continue;
            if (!name.EndsWith(".db"))
            {
                if (!name.EndsWith(".log") && !name.EndsWith(".jsonl")) rows.Add($"file {name} {new FileInfo(file).Length}");
                continue;
            }
            using var db = new SqliteConnection($"Data Source={file};Mode=ReadOnly;Pooling=False");
            db.Open();
            var tables = new List<string>();
            using (var list = db.CreateCommand())
            {
                list.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT IN ('tokens', 'account_ips', 'web_sessions', 'sqlite_sequence')";
                using var reader = list.ExecuteReader();
                while (reader.Read()) tables.Add(reader.GetString(0));
            }
            foreach (var table in tables)
            {
                using var select = db.CreateCommand();
                select.CommandText = $"SELECT * FROM \"{table}\"";
                using var reader = select.ExecuteReader();
                while (reader.Read())
                    rows.Add($"{name} {table}: " + string.Join(" | ", Enumerable.Range(0, reader.FieldCount)
                        .Select(i => $"{reader.GetName(i)}={(reader.GetValue(i) is byte[] bytes ? Convert.ToHexString(bytes) : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))}")));
            }
        }
        rows.Sort(StringComparer.Ordinal);
        return [.. rows];
    }

    /// <summary>A hunt before the session, so the account has a last real hunt, harvests and statistics; its game is closed.</summary>
    async Task<Game> Hunted()
    {
        using (var con = state.Store.Open(Player))
            con.Exec("INSERT INTO loadouts (account_id, name, color, entries) VALUES ($a, 'First', 0, '[]')");
        var hunt = await Launch(Hunt);
        await Connect(hunt);
        await Send(hunt, "POST", Gs, Replay.HEARTBEAT, HarvestEvents(1));
        await Send(hunt, "POST", Gs, Replay.DISCONNECT, "{}");
        return hunt;
    }

    /// <summary>A column of the player's first row of a query (`$a` is the account).</summary>
    long Own(string sql)
    {
        using var con = state.Store.Open(Player);
        return Convert.ToInt64(con.Scalar(sql));
    }

    /// <summary>One request of each kind that writes something of a player's.</summary>
    (string Method, string Host, string Path, string Body) Write(string kind) => kind switch
    {
        "heartbeat: harvest" => ("POST", Gs, Replay.HEARTBEAT, HarvestEvents(2)),
        "heartbeat: other events" => ("POST", Gs, Replay.HEARTBEAT, """{"events": [{"event": 21, "weapon_id": 5, "ammunition_id": 10}, {"event": 12, "individual": 3, "track_type": 4}, {"event": 11, "individual": 3}, {"event": 18}, {"event": 19}, {"event": 20}, {"event": 34}], "player_positions": [{"user_id": 11, "x": 1, "y": 2, "z": 3}]}"""),
        "heartbeat: scenario" => ("POST", Gs, Replay.HEARTBEAT_SCENARIO, """{"events": [{"event": 26}]}"""),
        "disconnect" => ("POST", Gs, Replay.DISCONNECT, "{}"),
        "inventory move" => ("POST", Api, Replay.MOVE_MULTIPLE2, "mapping=[{\"item_guid\": " + Own("SELECT guid FROM items WHERE account_id = $a AND slot <> 0 ORDER BY guid LIMIT 1") + ", \"slot_id\": 0}]"),
        "loadout save" => ("PUT", Apiv2, "/game/user/loadout/" + Own("SELECT COALESCE(MIN(id), 1) FROM loadouts WHERE account_id = $a"), """{"name": "Mine", "color": 3, "items": [{"slot_id": 3, "item_id": 5}]}"""),
        "photo upload" => ("POST", Gs, State.UPLOAD_PATH + "?upload_id=1", "x"),
        "taxidermize" => ("POST", Apiv2, "/game/user/harvest/1/taxidermize", ""),
        "buy" => ("POST", Api, Replay.BUY, $"item_id={Rifle}&amount=1&wallet=SILVER"),
        "activate item" => ("POST", Api, Replay.ACTIVATE_ITEM, "item_id=1051"),
        "refill bait" => ("POST", Api, Replay.REFILL_BARREL, "{}"),
        "gallery delete" => ("POST", Api, Replay.GALLERY_DELETE, "photo_id=1"),
        "missions read" => ("POST", Api, Replay.MISSIONS, ""),
        "mission activate" => ("POST", Api, Replay.MISSION_ACTIVATE, "mission_id=1"),
        "mission setting" => ("POST", Api, Replay.MISSION_ONLY_FAVOURITE, "activate_only_favourite=true"),
        "daily calendar" => ("POST", Api, Replay.DAILY_CALENDAR, ""),
        "daily activate" => ("POST", Api, Replay.DAILY_ACTIVATE, ""),
        "chat read" => ("POST", Api, Replay.CHAT_CONVERSATION, "conversation_id=1"),
        "friend add" => ("POST", Api, Replay.FRIEND_ADD, $"friend_user_id={Other}"),
        "friend remove" => ("POST", Api, Replay.FRIEND_REMOVE, $"friend_user_id={Other}"),
        "ban player" => ("POST", Api, Replay.BAN_PLAYER, $"banned_user_id={Other}"),
        "trophy hide" => ("PUT", Apiv2, "/game/user/trophies/1", """{"hidden": true}"""),
        "lodge save" => ("PUT", Apiv2, "/game/user/lodges/1", """{"slots": []}"""),
        _ => throw new ArgumentException(kind),
    };

    /// <summary><paramref name="counts"/>: the same request of a hunt changes the data, so the case proves it is kept out.</summary>
    [Theory]
    [InlineData("heartbeat: harvest", true)]
    [InlineData("heartbeat: other events", true)]
    [InlineData("heartbeat: scenario", false)]
    [InlineData("disconnect", true)]
    [InlineData("inventory move", true)]
    [InlineData("loadout save", true)]
    [InlineData("photo upload", false)]
    [InlineData("taxidermize", false)]
    [InlineData("buy", true)]
    [InlineData("activate item", false)]
    [InlineData("refill bait", false)]
    [InlineData("gallery delete", false)]
    [InlineData("missions read", false)]
    [InlineData("mission activate", true)]
    [InlineData("mission setting", true)]
    [InlineData("daily calendar", false)]
    [InlineData("daily activate", false)]
    [InlineData("chat read", false)]
    [InlineData("friend add", true)]
    [InlineData("friend remove", false)]
    [InlineData("ban player", false)]
    [InlineData("trophy hide", false)]
    [InlineData("lodge save", false)]
    public async Task NothingARangeSessionSendsIsKept(string kind, bool counts)
    {
        var hunt = await Hunted();
        var range = await Launch("range=1");
        await Connect(range);
        var (method, host, path, body) = Write(kind);

        var before = Stored();
        var reply = await Send(range, method, host, path, body);
        Assert.InRange(reply.Status, 200, 404);
        Assert.Equal(before, Stored());

        if (!counts) return;
        var again = await Launch(Hunt);
        await Connect(again);
        before = Stored();
        await Send(again, method, host, path, body);
        Assert.NotEqual(before, Stored());
    }

    [Fact]
    public async Task AWholeSessionLeavesTheAccountAsItWas()
    {
        await Hunted();
        var before = Stored();

        var range = await Launch("range=1");
        await Connect(range);
        string[] all = ["heartbeat: harvest", "heartbeat: other events", "inventory move", "loadout save", "buy", "mission activate", "mission setting", "daily activate", "friend add", "lodge save", "disconnect"];
        foreach (var kind in all)
        {
            var (method, host, path, body) = Write(kind);
            await Send(range, method, host, path, body);
        }
        await Connect(range);  // the game started again in the same session
        // the pages' reads that reach their handlers
        foreach (var path in (string[])[Replay.ME, Replay.CLIENT_APPLICATION, Replay.APPLICATION, Replay.APPLICATION_TOKEN, Replay.POLL, Replay.DISCOUNTS, Replay.AVATARS, Replay.JWT])
            await Send(range, "POST", Api, path);

        Assert.Equal(before, Stored());
    }

    [Fact]
    public async Task TheConnectIsAtTheRangeWithEveryStoreWeaponScopeAndAmmunitionAndNoAnimal()
    {
        var reply = await Connect(await Launch("range=1"));
        var expedition = reply["expedition"]!;
        Assert.Equal((0, 0, 1), ((int)expedition["expedition_id"]!, (int)expedition["mode"]!, (int)expedition["lodge"]!));
        Assert.Equal((-13653, 223, 8692), ((int)expedition["x"]!, (int)expedition["y"]!, (int)expedition["z"]!));
        Assert.Null(reply["ingame_event"]);
        Assert.Empty(reply["spawn"]!.AsArray());
        Assert.Empty(reply["ingame_store"]!.AsArray());
        Assert.Equal([2, 2, 2], reply["spawn_licenses"]!.AsArray().Select(l => (int)l!));
        Assert.Empty(reply["achievements"]!.AsArray());  // nothing for the game to announce

        var items = reply["inventory"]!["items"]!.AsArray();
        var lent = items.Where(i => (long)i!["item_id"]! is >= Rifle and <= Unsold).ToDictionary(i => (long)i!["item_id"]!);
        Assert.Equal([Rifle, Scope, Ammo, Bow], lent.Keys.Order());  // not the one the store does not sell
        Assert.Equal(999, (int)lent[Ammo]!["units"]!);
        // the page's save fails without the clothing it puts into an empty slot
        Assert.Subset(items.Select(i => (long)i!["item_id"]!).ToHashSet(), new HashSet<long> { 39, 59, 188 });
        var guids = items.Select(i => long.Parse((string)i!["guid"]!)).ToArray();
        Assert.Equal(guids.Length, guids.Distinct().Count());
        Assert.All(guids, g => Assert.InRange(g, 2_000_000_000, int.MaxValue));
        var described = reply["inventory"]!["infos"]!.AsArray().Select(i => (long)i!["item_id"]!).ToHashSet();
        Assert.Subset(described, new HashSet<long> { Rifle, Scope, Ammo, Bow });
    }

    const string Refusal = "Close the game and start your hunt from the launcher.";

    /// <summary>The connect's lent inventory: every guid is one no account has.</summary>
    static bool Lends(JsonNode connect) => connect["inventory"]!["items"]!.AsArray().All(i => long.Parse((string)i!["guid"]!) >= 2_000_000_000);

    [Theory]
    [InlineData(Replay.LAUNCH_START, "start=101&loctype=LODGE&reserve=2&time=540&loadout_id=0")]
    [InlineData(Replay.LAUNCH_START_MP, "start=101&loctype=LODGE&reserve=2&time=540&loadout_id=0&name=mine&max_players=8")]
    [InlineData(Replay.LAUNCH_JOIN, "network_id=1&start=101&loctype=LODGE&loadout_id=0&password=")]
    [InlineData(Replay.START_SINGLE_PLAYER, "lodge_id=101&reserve=2&time=540&loadout_id=0")]
    [InlineData(Replay.START_TUTORIAL, "tutorial_id=1&loadout_id=0")]
    public async Task ARangeGameCannotStartHostOrJoinAHuntAndStaysAtTheRange(string path, string body)
    {
        await Hunted();
        var range = await Launch("range=1");
        await Connect(range);
        var before = Stored();

        var reply = JsonNode.Parse((await Send(range, "POST", Api, path, body)).Body)!;
        Assert.Equal((Refusal, Refusal), ((string)reply["error_message"]!, (string)reply["message"]!));
        Assert.Null(reply["session"]);
        Assert.Null(reply["session_id"]);

        // the page's late calls carry the access token alone, the game's its session: neither is kept, and the game is still at the range
        var (method, host, save, loadout) = Write("loadout save");
        await Send(range with { Session = "" }, method, host, save, loadout);
        await Send(range, "POST", Gs, Replay.HEARTBEAT, HarvestEvents(3));
        Assert.True(Lends(await Connect(range)));
        Assert.True(Lends(await Connect(range with { Session = "" })));  // a connect by any token of the launch is a range connect
        Assert.Equal(before, Stored());
        Assert.Empty(state.NetworkListReply().Where(b => b == '{'));
    }

    [Fact]
    public async Task OnlyANewStartFromTheLauncherLeadsOutOfTheRange()
    {
        var range = await Launch("range=1");
        await Connect(range);

        var hunt = await Launch(Hunt);
        var real = await Connect(hunt);
        Assert.False(Lends(real));
        Assert.NotEmpty(real["achievements"]!.AsArray());  // a real hunt has them again
        var before = Stored();
        await Send(hunt, "POST", Gs, Replay.HEARTBEAT, HarvestEvents(3));
        Assert.NotEqual(before, Stored());

        before = Stored();
        await Send(range, "POST", Gs, Replay.HEARTBEAT, HarvestEvents(4));  // the range game, still open beside it
        await Send(range, "POST", Gs, Replay.DISCONNECT, "{}");
        Assert.Equal(before, Stored());
        await Send(hunt, "POST", Gs, Replay.HEARTBEAT, HarvestEvents(5));  // the hunt goes on
        Assert.NotEqual(before, Stored());
    }

    [Fact]
    public async Task ARangeSessionIsNotStartedWhileAHuntRuns()
    {
        var hunt = await Launch(Hunt);
        await Connect(hunt);
        await Send(hunt, "POST", Gs, Replay.HEARTBEAT, HarvestEvents(1));
        var before = Stored();

        var refused = await Page("range=1");
        Assert.Equal((400, "hunt_running"), (refused.Status, (string)JsonNode.Parse(refused.Body)!["error"]!));
        Assert.Equal(before, Stored());

        await Send(hunt, "POST", Gs, Replay.DISCONNECT, "{}");
        Assert.Equal(200, (await Page("range=1")).Status);
    }

    [Fact]
    public async Task ARangeSessionIsNotStartedWhileAHostedGameRunsAndLeavesItOpen()
    {
        var host = await Launch(Hunt + "&mp=host&name=mine&max_players=8");
        await Connect(host);
        using (var con = state.Store.Open(Player))
            con.Exec("UPDATE expeditions SET end_ts = start_ts WHERE account_id = $a");  // the hosted game alone, its hunt over

        Assert.Equal(400, (await Page("range=1")).Status);
        Assert.True(state.games.Hosts(state.Clock(), Player));
    }

    [Fact]
    public async Task TheLaunchersExitCallOfARangeGameClosesNoHunt()
    {
        var hunt = await Launch(Hunt);
        await Connect(hunt);
        await Send(hunt, "POST", Gs, Replay.HEARTBEAT, HarvestEvents(1));
        var now = Py.Now();
        state.Clock = () => now + State.HEARTBEAT_TIMEOUT + 30;  // the hunt's game is silent for a while: the range may start, and the timer has not swept
        var range = await Launch("range=1");
        await Connect(range);
        var before = Stored();

        var reply = await server.SendAsync("POST", "web.test", "/account/hunt/end",
            [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "XMLHttpRequest"), ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(Player, TimeSpan.FromHours(1))}")],
            Encoding.UTF8.GetBytes("session=" + range.Session));

        Assert.Equal("none", (string)JsonNode.Parse(reply.Body)!["status"]!);
        Assert.Equal(before, Stored());
    }

    [Fact]
    public async Task ASessionOutlastsARestartAndTheSettingSwitchedOff()
    {
        await Hunted();
        var range = await Launch("range=1");
        await Connect(range);
        state.RangeSession = false;
        Assert.True(Lends(await Connect(range)));
        var before = Stored();
        await Send(range, "POST", Gs, Replay.HEARTBEAT, HarvestEvents(2));
        Assert.Equal(before, Stored());

        await server.DisposeAsync();
        await Start(rangeSession: false);
        before = Stored();
        await Send(range with { Session = "" }, "POST", Gs, Replay.HEARTBEAT, HarvestEvents(3));  // the access token alone, on a server that has not seen the start
        await Send(range, "POST", Gs, Replay.HEARTBEAT, HarvestEvents(4));
        Assert.True(Lends(await Connect(range)));
        Assert.Equal(before, Stored());
    }

    [Fact]
    public async Task ABannedPlayerOrAddressGetsTheRefusalOfEverySession()
    {
        var range = await Launch("range=1");
        await Connect(range);
        Task<Reply> Beat(string ip) => server.SendAsync("POST", Gs, Replay.HEARTBEAT, [("X-Hun-Session", range.Session), ("X-Forwarded-For", ip)], "{}"u8.ToArray());

        Assert.Equal(200, (await Beat("198.51.100.20")).Status);
        Assert.Null((await state.Ips.BanAsync("203.0.113.7", "x")).Error);
        Assert.Equal(401, (await Beat("203.0.113.7")).Status);
        Assert.Equal(200, (await Beat("198.51.100.20")).Status);

        using (var con = state.Store.Open(Player))
            con.Exec("UPDATE accounts SET banned = 1 WHERE id = $a");
        Assert.Equal(401, (await Beat("198.51.100.20")).Status);
    }

    [Fact]
    public async Task TheOperatorSeesTheRunningSessionsAndEndingThemSignsTheirGamesOut()
    {
        Assert.Empty(state.Store.RangeSessions());
        var range = await Launch("range=1");
        await Connect(range);
        Assert.Equal((Player, "player"), state.Store.RangeSessions().Select(s => (s.Account, s.Handle)).Single());

        Assert.Equal(1, state.Store.EndRangeSessions());
        Assert.Empty(state.Store.RangeSessions());
        Assert.Equal(401, (await Send(range, "POST", Gs, Replay.HEARTBEAT, "{}")).Status);
    }

    [Fact]
    public async Task ASessionWhoseTokensRanOutIsForgotten()
    {
        var range = await Launch("range=1");
        using (var con = state.Store.Open())
            con.Exec("UPDATE tokens SET expires_ts = 1");
        state.CloseStaleHunts();
        Assert.False(state.Store.InRange([range.Session]));
        Assert.Empty(state.Store.RangeSessions());
    }

    [Fact]
    public async Task SwitchedOffThereIsNoRangeSessionAndNoWordOfItInTheCatalogue()
    {
        Assert.Equal(1, (long)state.LaunchCatalogue()["range"]!["reserve"]!);
        state.RangeSession = false;
        Assert.Null(state.LaunchCatalogue()["range"]);
        var refused = await Page("range=1");
        // the launcher picks its message by this sentence (ServerServersService.Refusals)
        Assert.Equal((400, "the shooting range is not offered"), (refused.Status, (string)JsonNode.Parse(refused.Body)!["error"]!));
    }
}
