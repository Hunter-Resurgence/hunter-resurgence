using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The fixtures of the season tests: a server over invented data, written to the tables. The tests are in several classes, which xUnit runs in parallel.</summary>
public abstract class SeasonTestBase : StateTestBase, IAsyncLifetime
{
    protected static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    protected static readonly long Second = Store.SecondSeasonStart;  // 2026-11-12 00:00:00 UTC
    protected const long Deer = 1, Rabbit = 17, DeerNonTypical = 101, NonTypical = DeerNonTypical;
    protected Loopback server = null!;

    public async ValueTask InitializeAsync()
    {
        var app = APP;
        app["species"]!.AsArray().Add(JsonNode.Parse("""{"id": 101, "name": "Test Deer (Non-Typical)", "define": "MULE_DEER_NON_TYPICAL"}"""));
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false, avatars: (JsonArray)JsonNode.Parse("""[{"id": 1000000, "url": "https://avatar.test/256/1000000.png", "gender": "m"}]""")!)
        { CatalogueFile = """{"season": 46, "items": []}"""u8.ToArray() };
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    protected static string Iso(long ts) => DateTimeOffset.FromUnixTimeSeconds(ts).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    /// <summary>An account whose backup was restored: its saved all-time bests for a species (one kill for the score and the range), killed at `ts`.</summary>
    protected void Restored(long id, string handle, long species, string score, long mm, long ts)
    {
        state.CreateAccount(id, handle);
        var rec = $$"""{"distance": {{mm}}, "confirm_ts": {{ts}}, "weapon_id": 5, "animal_id": 900, "gender": 0, "texture": 0, "score": "{{score}}", "species": {{species}}}""";
        using var con = state.Store.Open(id);
        con.Begin();
        PlayerRows.SetExtra(con, "Leaderboard_personal__user_id=8__season_no=0.json", JsonNode.Parse($$"""{"status": "done", "data": [{"specie": {{species}}, "score": {{rec}}, "distance": {{rec}}}]}"""));
        con.Commit();
        Aggregates.Rebuild(con, id);  // as a restore does
    }

    /// <summary>A harvest of this server (the kill, its last hit `cm` centimetres away with the rifle 5, the page with its score and time).</summary>
    protected void Harvest(long id, long kill, long species, string score, long ts, long cm = 0, bool hidden = false)
    {
        var e3 = $$"""{"event": 3, "individual": {{kill}}, "extended_species": {{species}}}""";
        using var con = state.Store.Open(id);
        if (cm > 0)
            con.Exec("INSERT INTO events (account_id, event, body) VALUES ($a, 1, ?)", $$"""{"event": 1, "individual": {{kill}}, "distance_cms": {{cm}}, "weapon_id": 5}""");
        con.Exec("INSERT INTO events (account_id, event, body) VALUES ($a, 3, ?)", e3);
        con.Exec("INSERT INTO kills (account_id, kill_id, individual, species, harvest) VALUES ($a, ?, ?, ?, ?)", kill, kill, species, e3);
        con.Exec("INSERT INTO harvests (account_id, kill_id, body, hidden) VALUES ($a, ?, ?, ?)", kill, $$"""{"score": {{score}}, "species": {{species}}, "timestamp": "{{Iso(ts)}}"}""", hidden ? 1 : 0);
        Aggregates.OnHarvest(con, kill);  // as State.StoreHarvest does, in the same connection
    }

    /// <summary>A GET on the website's host; without a cookie it goes as a signed-in visitor, the first account: the boards and the profiles are for signed-in players only.</summary>
    protected async Task<Reply> Get(string path, params (string, string)[] headers) => await server.SendAsync("GET", "web.test", path,
        !headers.Any(h => h.Item1 == "Cookie") ? [.. headers, Visitor()] : headers);

    protected (string, string) Visitor()
    {
        using var con = state.Store.Open();
        return ("Cookie", "hr_session=" + state.Store.CreateWebSession((long)con.Scalar("SELECT id FROM accounts WHERE banned = 0 ORDER BY id LIMIT 1")!, TimeSpan.FromHours(1)));
    }

    /// <summary>A GET without a session.</summary>
    protected async Task<Reply> Anon(string path) => await server.SendAsync("GET", "web.test", path, []);

    protected (string, string) Session(long id) => ("Cookie", "hr_session=" + state.Store.CreateWebSession(id, TimeSpan.FromHours(1)));

    protected async Task<JsonNode> Json(string path, params (string, string)[] headers) => JsonNode.Parse((await Get(path, headers)).Body)!;

    /// <summary>The handles of a species' board in rank order, "handle:value".</summary>
    protected async Task<string> Board(string kind, long species, long? season = null) =>
        string.Join(" ", (await Json($"/leaderboards/{kind}/{species}" + (season is { } s ? $"?season={s}" : "")))["rows"]!.AsArray()
            .Select(r => $"{r!["handle"]}:{r["value"]!.GetValue<double>().ToString(System.Globalization.CultureInfo.InvariantCulture)}"));

    /// <summary>Four hunters of the same species: a restored one of 2025, a restored one on the last second of Season 1, a hunter of this server on the first second of Season 2, and the left out ones.</summary>
    protected void Scene()
    {
        Restored(20, "alpha", Deer, "60.0000", 120000, new DateTimeOffset(2025, 6, 1, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds());
        Restored(21, "bravo", Deer, "50.0000", 80000, Second - 1);
        state.CreateAccount(22, "charlie");
        Harvest(22, 1, Deer, "70", Second, cm: 10000);
        state.CreateAccount(23, "delta");
        Harvest(23, 1, Deer, "99", Second + 5, cm: 99000, hidden: true);  // hidden by its owner
        state.CreateAccount(24, "echo");
        Harvest(24, 1, Deer, "0", Second + 5, cm: 99000);  // refused: no score
        state.CreateAccount(25, "foxtrot");
        Harvest(25, 1, Deer, "80", Second + 5, cm: 99000);
        using var con = state.Store.Open();
        con.Exec("UPDATE accounts SET banned = 1 WHERE id = 25");
        Aggregates.Rebuild(con, 25);  // as Store.Ban does
    }

    /// <summary>A claimed account: no saved bests, a trophy list and a lodge that mounts the animals `mounted` (id, species, score, time).</summary>
    protected void Claimed(long id, string handle, (long Id, long Species, double Score, long Ts)[] listed, (long Id, long Species, double Score, long Ts)[] mounted)
    {
        state.CreateAccount(id, handle);
        static string Num(double d) => d.ToString(System.Globalization.CultureInfo.InvariantCulture);
        static string Details((long Id, long Species, double Score, long Ts) t) => $$"""{"species": {{t.Species}}, "score": {{Num(t.Score)}}, "timestamp": {{t.Ts}}}""";
        using var con = state.Store.Open(id);
        con.Begin();
        foreach (var t in listed) PlayerRows.AddTrophy(con, "/game/user/trophies", t.Id.ToString(), JsonNode.Parse($$"""{"id": {{t.Id}}, "hidden": false, "species": {{t.Species}}, "score": {{Num(t.Score)}}, "timestamp": {{t.Ts}}}"""));
        var slots = string.Join(",", mounted.Select((t, i) => $$"""{"slot_id": {{i}}, "trophy_id": {{t.Id}}, "pose_id": 1, "trophy_details": {{Details(t)}}}"""));
        PlayerRows.AddLodge(con, "/game/user/lodges", "3", JsonNode.Parse($$"""{"id": 3, "name": "three", "animal_slots": [{{slots}}], "weapon_slots": []}"""));
        con.Commit();
        Aggregates.Rebuild(con, id);  // as a restore does
    }

    protected Task<Reply> Post(string path, string body) => server.SendAsync("POST", "api.test", path, [("Content-Type", "application/x-www-form-urlencoded")], System.Text.Encoding.ASCII.GetBytes(body));

    /// <summary>A call of the original's pages with the token of the first account: the boards need a player's.</summary>
    protected async Task<JsonNode> Call(string path, string body)
    {
        long first;
        using (var con = state.Store.Open())
            first = (long)con.Scalar("SELECT id FROM accounts WHERE banned = 0 ORDER BY id LIMIT 1")!;
        return JsonNode.Parse((await Post(path, (body == "" ? "" : body + "&") + "oauth_access_token=" + state.Store.CreateToken(first))).Body)!;
    }

    protected static long[] Ranks(JsonNode? rows) => [.. rows!.AsArray().Select(r => (long)r!["rank"]!)];

    protected static long[] Places(int from, int count) => [.. Enumerable.Range(from, count).Select(n => (long)n)];
}

/// <summary>The species boards by season (docs/server.md#leaderboards-and-seasons): the season of a harvest, what is left out, the pages, the Hall of Fame and the season start.</summary>
public class SeasonTests : SeasonTestBase
{
    [Fact]
    public async Task TestEveryHostnameIsTheCurrentHandleInLowerCaseWhateverTheStoredTextIs()
    {
        const long Stale = 30, Mixup = 31, Viewer = 32;
        state.CreateAccount(Stale, "Stale");
        state.CreateAccount(Mixup, "Mixup");
        state.CreateAccount(Viewer, "Viewer");
        // one restored account whose stored copies hold a text that is no handle; one (no restored profile) whose stored text is the other player's handle
        using (var con = state.Store.Open(Stale))
        {
            con.Exec("UPDATE accounts SET account = json_set(account, '$.hostname', 'another-text') WHERE id = $a");
            PlayerRows.SetProfile(con, O("""{"id": 30, "handle": "Stale", "hostname": "another-text", "hunterscore": 7, "avatar": "x"}"""));
        }
        using (var con = state.Store.Open(Mixup))
            con.Exec("UPDATE accounts SET account = json_set(account, '$.hostname', 'stale') WHERE id = $a");
        foreach (var friend in new[] { Stale, Mixup })
        {
            state.Store.AddFriend(friend, Viewer);
            state.Store.AddFriend(Viewer, friend);  // accepts
        }
        Harvest(Stale, 1, Deer, "70", Second);

        async Task<JsonNode> Api(long caller, string path, string body = "") =>
            JsonNode.Parse((await Post(path, body + "&oauth_access_token=" + state.Store.CreateToken(caller))).Body)!;
        // the reply names him by his handle in lower case, and following that text ends at him
        async Task Links(JsonNode entry, long id, string handle)
        {
            Assert.Equal(handle.ToLowerInvariant(), (string?)entry["hostname"]);
            var opened = await Api(Viewer, Replay.PUBLIC_USER, "hostname=" + (string)entry["hostname"]!);
            Eq(T(id, handle), T(opened["id"], opened["handle"]));
        }
        async Task Check(string staleHandle)
        {
            foreach (var (id, handle) in new[] { (Stale, staleHandle), (Mixup, "Mixup") })
            {
                await Links(Reply(state.ConnectReply(id))["account"]!, id, handle);
                await Links(await Api(id, Replay.ME), id, handle);
                await Links(await Api(Viewer, Replay.PUBLIC_USER, "hostname=" + handle), id, handle);
                foreach (var path in new[] { Replay.ME_FRIENDS, Replay.FRIENDS_LIST })
                {
                    var friends = await Api(Viewer, path, $"user_id={Viewer}");
                    await Links(friends["friends"]!.AsArray().Single(f => (long)f!["id"]! == id)!, id, handle);
                }
            }
            // a board entry has no `hostname`: the page links by the handle
            var user = (await Api(Viewer, Replay.LEADERBOARD_DETAILS, "type=1&species=1"))["records"]![0]!["user"]!;
            Eq(T(Stale, staleHandle), T(user["id"], user["handle"]));
        }

        await Check("Stale");
        using (var con = state.Store.Open())  // reads rewrite no stored row
            Assert.Equal("another-text", (string)con.Scalar("SELECT json_extract(account, '$.hostname') FROM accounts WHERE id = ?", Stale)!);
        Assert.Null(state.Store.Rename(Stale, "Renamed", apply: true, self: false, Second, days: 30).Refusal);
        await Check("Renamed");
    }

    [Fact]
    public void TestAHarvestIsInTheSeasonItsKillTimeFallsIn()
    {
        var seasons = state.Store.Seasons();
        Assert.Equal([new Store.Season(1, 0, Second - 1), new Store.Season(2, Second, null)], seasons);
        Assert.Equal(1, Store.SeasonAt(seasons, Second - 1));  // 2026-11-11 23:59:59 UTC
        Assert.Equal(2, Store.SeasonAt(seasons, Second));      // 2026-11-12 00:00:00 UTC
        Assert.Equal(1, Store.SeasonAt(seasons, 0));
        Assert.Equal(2, Store.SeasonAt(seasons, Second + 86400L * 3650));
    }

    [Fact]
    public async Task TestTheBoardsOfEachSeasonHoldTheirOwnHarvests()
    {
        Scene();
        // the restored 2025 harvest and the one of the last second: Season 1 and all time; the first second of this server: Season 2 and all time
        Assert.Equal("alpha:60 bravo:50", await Board("score", Deer, 1));
        Assert.Equal("charlie:70", await Board("score", Deer, 2));
        Assert.Equal("charlie:70 alpha:60 bravo:50", await Board("score", Deer, 0));
        Assert.Equal("charlie:70", await Board("score", Deer));  // no season: the current one
        Assert.Equal("alpha:120 bravo:80", await Board("range", Deer, 1));
        Assert.Equal("charlie:100", await Board("range", Deer, 2));
        Assert.Equal("alpha:120 charlie:100 bravo:80", await Board("range", Deer, 0));
        // a harvest of this server made before its first day is a Season 2 one: Season 1 holds the restored harvests only
        Harvest(22, 2, Rabbit, "10", Second - 1, cm: 500);
        Assert.Equal("", await Board("score", Rabbit, 1));
        Assert.Equal("charlie:10", await Board("score", Rabbit, 2));
        Assert.Equal(404, (await Get("/leaderboards/score/1?season=9")).Status);
        Assert.Equal(404, (await Get("/leaderboards/score/1?season=x")).Status);
        Assert.Equal(404, (await Get("/leaderboards/weight/1")).Status);
    }

    [Fact]
    public async Task TestAClaimedAccountRanksItsRestoredTrophiesOnTheScoreBoardsOnly()
    {
        var kill = new DateTimeOffset(2025, 5, 21, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        // the 70.4 deer is in the list and in the lodge (once); the 40 deer is in the list only; the rabbit is mounted only
        Claimed(40, "hotel", [(1, Deer, 70.401, kill), (2, Deer, 40, kill)], [(1, Deer, 70.401, kill), (3, Rabbit, 12, kill)]);
        Restored(41, "india", Deer, "60.0000", 90000, kill);  // saved bests win: a claimed rule does not apply
        Assert.Equal("hotel:70.401 india:60", await Board("score", Deer, 1));
        Assert.Equal("hotel:70.401 india:60", await Board("score", Deer, 0));
        Assert.Equal("india:90", await Board("range", Deer, 1));  // no shot distance: off the range board
        Assert.Equal("hotel:12", await Board("score", Rabbit, 1));
        Assert.Equal("", await Board("range", Rabbit, 1));
        var hall = (await Json("/leaderboards/halloffame?season=1"))["rows"]!.AsArray();
        Eq("""["hotel", "india"]""", T(hall[0]!["score"]!["handle"], hall[0]!["range"]!["handle"]));
        Eq("""["hotel", null]""", T(hall[1]!["score"]!["handle"], hall[1]!["range"]));
        var top = (await Json($"/leaderboards/score/{Deer}?season=1"))["rows"]![0]!;
        Eq("""["", 70.401]""", T(top["weaponName"], top["value"]));  // weapon unknown
        // a trophy the owner hid is in the list as hidden while its lodge still shows it: it ranks nowhere
        Claimed(42, "juliet", [(5, Rabbit, 99, kill)], [(5, Rabbit, 99, kill)]);
        using (var con = state.Store.Open(42))
        {
            con.Exec("UPDATE trophies SET node = json_set(node, '$.hidden', json('true')) WHERE account_id = $a");
            Aggregates.Rebuild(con, 42);
        }
        Assert.Equal("hotel:12", await Board("score", Rabbit, 1));
    }

    [Fact]
    public async Task TestARestoredNonTypicalRackRanksOnItsOwnBoardAndOneThatCannotBeToldStaysTypicalAndIsCounted()
    {
        var kill = new DateTimeOffset(2025, 5, 21, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        // the pinned bounds: the species' typical racks score up to 260, its non-typical ones (101) from 70. Above 260 a rack is non-typical for sure, from 70 to 260 it could be either, below 70 it is typical for sure
        Claimed(40, "hotel", [(1, Deer, 300, kill), (2, Deer, 200, kill)], [(3, Deer, 40, kill)]);
        Claimed(41, "india", [(4, Deer, 250, kill)], []);
        Restored(42, "juliet", Deer, "255.0000", 90000, kill);  // saved bests stay as saved: the original's have typical rows only, none above the species' max_score, so this one (below 260) is not moved
        foreach (var season in (long[])[0, 1])
        {
            Assert.Equal("hotel:300", await Board("score", NonTypical, season));
            Assert.Equal("juliet:255 india:250 hotel:200", await Board("score", Deer, season));
        }
        Assert.Equal("", await Board("score", NonTypical, 2));
        Assert.Equal("", await Board("range", NonTypical, 0));  // a restored row has no shot distance
        var top = (await Json($"/leaderboards/score/{NonTypical}?season=1"))["rows"]![0]!;
        Eq("[1, 0, 300.0]", T(top["rank"], top["kill"], top["value"]));  // kill 0: a restored one
        // the two that could be either are counted (hotel's 200 and india's 250), not the sure ones nor the saved bests
        Assert.Equal(2, state.UnsureRestored);
    }

    [Fact]
    public async Task TestAServerHarvestOfEachKindIsOnItsOwnBoardInEverySeasonAndAllTime()
    {
        state.CreateAccount(50, "kilo");
        Harvest(50, 1, Deer, "150", Second + 10, cm: 1000);
        Harvest(50, 2, NonTypical, "300", Second + 20, cm: 2000);
        Assert.NotNull(state.Store.StartSeason(Second + 1000));
        Harvest(50, 3, Deer, "160", Second + 1000, cm: 1500);
        Harvest(50, 4, NonTypical, "310", Second + 1010, cm: 2500);
        foreach (var (season, typical, nonTypical, typicalRange, nonTypicalRange) in new (long, string, string, string, string)[]
                 { (1, "", "", "", ""), (2, "kilo:150", "kilo:300", "kilo:10", "kilo:20"), (3, "kilo:160", "kilo:310", "kilo:15", "kilo:25"), (0, "kilo:160", "kilo:310", "kilo:15", "kilo:25") })
        {
            Assert.Equal(typical, await Board("score", Deer, season));
            Assert.Equal(nonTypical, await Board("score", NonTypical, season));
            Assert.Equal(typicalRange, await Board("range", Deer, season));
            Assert.Equal(nonTypicalRange, await Board("range", NonTypical, season));
        }
        Assert.Equal(0, state.UnsureRestored);  // no restored trophy
    }

    [Fact]
    public async Task TestTheOverviewListsTheTopThreeOfEachSpeciesAndEachRowCarriesItsKill()
    {
        Scene();
        for (var i = 0; i < 4; i++)
        {
            state.CreateAccount(30 + i, "rabbit" + i);
            Harvest(30 + i, 1, Rabbit, (10 + i).ToString(), Second + 60, cm: 1000 + i);
        }
        var board = (await Json("/leaderboards/score?season=2"))["boards"]!.AsArray();
        Eq("[1, 17]", T(board[0]!["species"], board[1]!["species"]));
        Eq("""["Test Deer (Typical)", "Test Rabbit"]""", T(board[0]!["name"], board[1]!["name"]));
        Eq("""["rabbit3", "rabbit2", "rabbit1"]""", new JsonArray([.. board[1]!["top"]!.AsArray().Select(r => (JsonNode?)r!["handle"]!.DeepClone())]));
        var row = board[0]!["top"]![0]!;
        Eq("""[1, "charlie", 70.0, "Test Rifle", 1]""", T(row["rank"], row["handle"], row["value"], row["weaponName"], row["kill"]));
        Assert.Null(row["weapon"]);
        Assert.Equal(Second, (long)row["ts"]!);
        var restored = (await Json("/leaderboards/range?season=1"))["boards"]![0]!["top"]![0]!;
        Eq("""["alpha", 120.0, 0]""", T(restored["handle"], restored["value"], restored["kill"]));  // a restored kill has no sheet here
    }

    [Fact]
    public async Task TestTheTypicalAndTheNonTypicalBoardsOfASpeciesAreNamedApartEverywhere()
    {
        state.CreateAccount(30, "kilo");
        Harvest(30, 1, Deer, "70", Second + 10, cm: 10000);
        state.CreateAccount(31, "lima");
        Harvest(31, 1, DeerNonTypical, "210", Second + 10, cm: 20000);
        // the overview: two boards, each with its own hunter
        var boards = (await Json("/leaderboards/score?season=2"))["boards"]!.AsArray();
        Eq("""[[1, "Test Deer (Typical)", "kilo"], [101, "Test Deer (Non-Typical)", "lima"]]""",
            new JsonArray([.. boards.Select(b => (JsonNode?)new JsonArray(b!["species"]!.DeepClone(), b["name"]!.DeepClone(), b["top"]![0]!["handle"]!.DeepClone()))]));
        Assert.Equal("kilo:70", await Board("score", Deer));
        Assert.Equal("lima:210", await Board("score", DeerNonTypical));
        // the original's page names them the same, ids 1 and 101 each with its define
        var all = (await Call(Replay.LEADERBOARDS_ALL, "type=1")).AsArray();
        Eq("""[[1, "Test Deer (Typical)"], [101, "Test Deer (Non-Typical)"]]""", new JsonArray([.. all.Select(b => (JsonNode?)new JsonArray(b!["id"]!.DeepClone(), b["name"]!.DeepClone()))]));
        // the personal bests of the hunter of the non-typical rack
        var best = (await Json("/hunters/lima/best", Session(31)))["rows"]!.AsArray();
        Eq("""["Test Deer (Non-Typical)"]""", new JsonArray([.. best.Select(r => (JsonNode?)r!["species"]!.DeepClone())]));
        // the Hall of Fame of an ended season
        Assert.NotNull(state.Store.StartSeason(Second + 1000));
        var hall = (await Json("/leaderboards/halloffame?season=2"))["rows"]!.AsArray();
        Eq("""[[1, "Test Deer (Typical)", "kilo"], [101, "Test Deer (Non-Typical)", "lima"]]""",
            new JsonArray([.. hall.Select(h => (JsonNode?)new JsonArray(h!["id"]!.DeepClone(), h["species"]!.DeepClone(), h["score"]!["handle"]!.DeepClone()))]));
    }

    [Fact]
    public async Task TestASpeciesBoardIsTheTopHundredInPagesOf25AndTheSignedInHunterSeesItsPlace()
    {
        for (var i = 1; i <= 27; i++)
        {
            state.CreateAccount(100 + i, "p" + i);
            Harvest(100 + i, 1, Deer, i.ToString(), Second + i);
        }
        var page2 = await Json($"/leaderboards/score/{Deer}?page=2");
        Eq("[2, 2]", T(page2["page"], page2["pages"]));
        Assert.False(page2.AsObject().ContainsKey("total"));  // no count of the players
        Eq("""["p2", "p1"]""", new JsonArray([.. page2["rows"]!.AsArray().Select(r => (JsonNode?)r!["handle"]!.DeepClone())]));
        Assert.Equal(26, (long)page2["rows"]![0]!["rank"]!);
        Eq("[1, 1]", T((await Json($"/leaderboards/score/{Rabbit}"))["page"], (await Json($"/leaderboards/score/{Rabbit}"))["pages"]));
        var cookie = ("Cookie", "hr_session=" + state.Store.CreateWebSession(103, TimeSpan.FromHours(1)));
        var me = JsonNode.Parse((await Get($"/leaderboards/score/{Deer}/me", cookie)).Body)!;
        Eq("""[25, "p3", 3.0]""", T(me["rank"], me["handle"], me["value"]));
        Assert.Equal(404, (await Get($"/leaderboards/score/{Rabbit}/me", cookie)).Status);  // not ranked
        Assert.Equal(401, (await Anon($"/leaderboards/score/{Deer}/me")).Status);
        // beyond the 100: the place is still told (only 27 here, so the board's last)
        var last = ("Cookie", "hr_session=" + state.Store.CreateWebSession(101, TimeSpan.FromHours(1)));
        Assert.Equal(27, (long)JsonNode.Parse((await Get($"/leaderboards/score/{Deer}/me", last)).Body)!["rank"]!);
    }

    [Fact]
    public async Task TestTheHallOfFameOfAnEndedSeasonHasTheBestScoreAndRangeOfEachSpecies()
    {
        Scene();
        Harvest(22, 2, Rabbit, "10", Second + 10, cm: 500);
        state.CreateAccount(26, "golf");
        Harvest(26, 1, Rabbit, "5", Second + 20, cm: 2500);
        // season 0 and the current one have none
        Eq("[]", (await Json("/leaderboards/halloffame?season=0"))["rows"]);
        Eq("[]", (await Json("/leaderboards/halloffame"))["rows"]);
        // Season 1 has ended
        var hall = (await Json("/leaderboards/halloffame?season=1"))["rows"]!.AsArray();
        Eq("""[1, "Test Deer (Typical)", "alpha", "alpha"]""", T(hall[0]!["id"], hall[0]!["species"], hall[0]!["score"]!["handle"], hall[0]!["range"]!["handle"]));
        Assert.Single(hall);
        // Season 2 ends when the next starts
        Assert.NotNull(state.Store.StartSeason(Second + 1000));
        Harvest(22, 3, Deer, "75", Second + 1000, cm: 20000);  // the first second of Season 3
        var two = (await Json("/leaderboards/halloffame?season=2"))["rows"]!.AsArray();
        Eq("""[[1, "charlie", "charlie"], [17, "charlie", "golf"]]""", new JsonArray([.. two.Select(r => (JsonNode?)new JsonArray(r!["id"]!.DeepClone(), r["score"]!["handle"]!.DeepClone(), r["range"]!["handle"]!.DeepClone()))]));
        Eq("[70.0, 100.0]", T(two[0]!["score"]!["value"], two[0]!["range"]!["value"]));
        Assert.Equal("charlie:75", await Board("score", Deer, 3));
        Assert.Equal("charlie:70", await Board("score", Deer, 2));
        Assert.Equal(404, (await Get("/leaderboards/halloffame?season=4")).Status);
        var seasons = await Json("/leaderboards/seasons");
        Eq($$"""{"current": 3, "seasons": [{"no": 1, "start": 0, "end": {{Second - 1}}}, {"no": 2, "start": {{Second}}, "end": {{Second + 999}}}, {"no": 3, "start": {{Second + 1000}}, "end": null}]}""", seasons);
    }
}

/// <summary>The calls of the original's pages, the tables the boards are read from and their rebuilds.</summary>
public class SeasonTableTests : SeasonTestBase
{
    [Fact]
    public async Task TestTheCallsOfTheOriginalsPagesAnswerFromTheSameBoards()
    {
        Scene();
        Eq("""{"season": 2, "items": []}""", await Call(Replay.APPLICATION, ""));  // the current season, not the recorded one
        var all = (await Call(Replay.LEADERBOARDS_ALL, "type=1")).AsArray();
        var block = all[0]!;
        Eq("""[1, "mule_deer", "Test Deer (Typical)", 1, 1000]""", T(block["id"], block["define"], block["name"], block["scoretype"], block["total"]));
        Assert.Single(all);
        var record = block["records"]![0]!;
        Eq("""[1, 1, 1, 1, 70.0, null, 22, "charlie"]""", T(record["id"], record["animal_id"], record["rank"], record["scoretype"], record["score"], record["scoreType"], record["user"]!["id"], record["user"]!["handle"]));
        Assert.Equal($"{BASE}/media/avatar/256/1000000.png", (string?)record["user"]!["avatar"]);  // the game's page: the game host, not the website's copy
        var range = await Call(Replay.LEADERBOARD_DETAILS, "type=2&species=1");
        Eq("""[2, null, 100.0]""", T(range["scoretype"], range["position"], range["records"]![0]!["score"]));
        Eq("[]", (await Call(Replay.LEADERBOARD_DETAILS, "type=1&species=17"))["records"]);
        // the Hall of Fame: the season before the current one by default; a score is a text, a range a number
        var hall = await Call(Replay.HALL_OF_FAME, "");
        Eq("""[1, "60", null, 120.0]""", T(hall[0]!["speciesId"], hall[0]!["score"]!["score"], hall[0]!["range"]!["scoretype"], hall[0]!["range"]!["score"]));
        Eq("[]", await Call(Replay.HALL_OF_FAME, "season_no=2"));
        Eq("[]", await Call(Replay.HALL_OF_FAME, "season_no=0"));
        var mine = (await Call(Replay.CURRENT_PERSONAL, "user_id=22")).AsArray();
        Eq("""[1, 1, 1, 70.0, 100.0]""", T(mine[0]!["species_id"], mine[0]!["score"]!["total"], mine[0]!["score"]!["rank"], mine[0]!["score"]!["score"], mine[0]!["distance_min"]!["score"]));
        Eq("[]", await Call(Replay.CURRENT_PERSONAL, "user_id=25"));  // banned
        Eq("[]", await Call(Replay.CURRENT_PERSONAL, "user_id=999"));
        // without a player's token: the expired-token reply, no board
        foreach (var (path, body) in new[] { (Replay.LEADERBOARDS_ALL, "type=1"), (Replay.LEADERBOARD_DETAILS, "type=1&species=1"), (Replay.HALL_OF_FAME, ""), (Replay.CURRENT_PERSONAL, "user_id=22") })
            Eq("""{"errorCode": 5, "message": "token expired"}""", JsonNode.Parse((await Post(path, body)).Body));
        Assert.NotNull(state.Store.StartSeason(Second + 1000));
        Eq("""{"season": 3, "items": []}""", await Call(Replay.APPLICATION, ""));
    }

    [Fact]
    public async Task TestARestoredKillIsSeasonOneWhateverTimeItsBackupSaysAndAPersonalBestIsPerSeason()
    {
        // a backup's time is the player's: one in 2030 is still a restored kill, so Season 1 (not Season 2), and a weapon id that is no number leaves the board whole
        Restored(20, "alpha", Deer, "60.0000", 120000, new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds());
        using (var con = state.Store.Open(20))
        {
            con.Exec("UPDATE extras SET body = replace(body, '\"weapon_id\": 5', '\"weapon_id\": \"x\"') WHERE account_id = $a");
            Aggregates.Rebuild(con, 20);
        }
        Harvest(20, 1, Deer, "70", Second + 5, cm: 5000);
        Assert.Equal("alpha:60", await Board("score", Deer, 1));
        Assert.Equal("alpha:70", await Board("score", Deer, 2));
        Assert.Equal("alpha:70", await Board("score", Deer, 0));
        var first = (await Json($"/leaderboards/score/{Deer}?season=1"))["rows"]![0]!;
        Eq("""["alpha", ""]""", T(first["handle"], first["weaponName"]));
        // /hunters/<handle>/best: all time by default, a season on request, 404 for none
        async Task<JsonNode> Best(string query) => (await Json("/hunters/alpha/best" + query))["rows"]![0]!;
        Eq("[70.0, 50.0]", T((await Best(""))["score"], (await Best("?season=0"))["range"]));
        Eq("[60.0, 120.0]", T((await Best("?season=1"))["score"], (await Best("?season=1"))["range"]));
        Eq("[70.0, 50.0]", T((await Best("?season=2"))["score"], (await Best("?season=2"))["range"]));
        Assert.Equal(404, (await Get("/hunters/alpha/best?season=9")).Status);
        Assert.Equal(404, (await Get("/hunters/nobody/best?season=1")).Status);
    }

    [Fact]
    public async Task TestANewHarvestAndAHiddenOneShowOnTheBoardsAtOnce()
    {
        Scene();
        var first = await Get($"/leaderboards/score/{Deer}");
        Assert.Equal("no-store", first.Headers.Single(h => h.Name == "Cache-Control").Value);  // a board is for one signed-in player
        Assert.Equal("no-store", (await Get("/hunters/alpha/best")).Headers.Single(h => h.Name == "Cache-Control").Value);
        Assert.Equal("charlie:70", await Board("score", Deer));
        state.CreateAccount(30, "hotel");
        Harvest(30, 1, Deer, "90", Second + 10, cm: 1000);
        Assert.Equal("hotel:90 charlie:70", await Board("score", Deer));  // at once: no board is kept
        Harvest(30, 2, Deer, "90", Second + 5, cm: 1000);  // the same score, an earlier kill: it takes the place
        Harvest(30, 3, Deer, "10", Second + 1, cm: 1000);  // a worse one changes nothing
        Assert.Equal(2, (long)(await Json($"/leaderboards/score/{Deer}"))["rows"]![0]!["kill"]!);
        // a season start: the new season's boards are empty, the ended one's stay
        Assert.NotNull(state.Store.StartSeason(Second + 50));
        Assert.Equal("", await Board("score", Deer));
        Assert.Equal("hotel:90 charlie:70", await Board("score", Deer, 2));
        // hiding a harvest takes it off at once and the next best takes its place
        Assert.Equal(200, state.HideTrophy(30, 2, """{"hidden": true}"""u8.ToArray()));
        Assert.Equal(1, (long)(await Json($"/leaderboards/score/{Deer}?season=2"))["rows"]![0]!["kill"]!);
        Assert.Equal(200, state.HideTrophy(30, 1, """{"hidden": true}"""u8.ToArray()));
        Assert.Equal("charlie:70 hotel:10", await Board("score", Deer, 2));
        Assert.Equal(200, state.HideTrophy(30, 1, """{"hidden": false}"""u8.ToArray()));
        Assert.Equal("hotel:90 charlie:70", await Board("score", Deer, 2));
    }

    [Fact]
    public void TestTheBoardsOfTheTableAreTheBoardsOfTheScanOfEveryAccountAndARebuildLeavesTheRowsTheHarvestsWrote()
    {
        Scene();
        var old = new DateTimeOffset(2025, 5, 21, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        Claimed(40, "hotel", [(1, Deer, 300, old), (2, Deer, 200, old)], [(3, Deer, 40, old), (6, Rabbit, 12, old)]);
        Claimed(41, "india", [(4, Deer, 250, old)], []);
        Restored(42, "juliet", Deer, "255.0000", 90000, old);
        Restored(43, "kilo", Rabbit, "9.0000", 4000, old);
        // this server's: a tie with charlie's best (the lower account id wins), two kills of one score (the earlier wins, the longer range wins), a non-typical rack, and a later season
        state.CreateAccount(50, "lima");
        Harvest(50, 1, Deer, "70", Second, cm: 10000);
        Harvest(50, 2, Rabbit, "10", Second + 10, cm: 500);
        Harvest(50, 3, Rabbit, "10", Second + 5, cm: 700);
        Harvest(50, 4, NonTypical, "310", Second + 20, cm: 2500);
        state.CreateAccount(51, "mike");
        Harvest(51, 1, Rabbit, "10", Second + 5, cm: 700);  // the very kill time, score and range of lima's: the lower account id wins
        Assert.NotNull(state.Store.StartSeason(Second + 1000));
        Harvest(50, 5, Deer, "75", Second + 1000, cm: 20000);
        Harvest(22, 3, Deer, "75", Second + 1001, cm: 20000);
        Harvest(51, 2, Deer, "5", Second + 1002);  // no hit: no range
        var scanned = BoardCheck.Lines(BoardCheck.Scan(state.Store, state.LocalAccount));
        Assert.True(scanned.Count > 30);  // the data is rich enough to mean something
        var boards = state.Boards.All();
        Assert.Equal(scanned, BoardCheck.Lines(boards));
        // every query agrees with the whole board: its top, a page of it, the place of each hunter on it
        foreach (var ((range, season), species) in boards)
            foreach (var (id, rows) in species)
            {
                Assert.Equal(rows.Take(100).Select(Line), state.Boards.Rows(range, season, id, 0, 100).Select(Line));
                Assert.Equal(rows.Skip(1).Take(2).Select(Line), state.Boards.Rows(range, season, id, 1, 2).Select(Line));
                foreach (var row in rows)
                    Assert.Equal(Line(row), Line(state.Boards.Place(range, season, id, row.Account)!));
                Assert.Equal(Line(rows[0]), Line(state.Boards.Tops(range, season, 1)[id][0]));
            }
        Assert.Null(state.Boards.Place(false, 2, Deer, 99999));
        // a rebuild of every account gives the rows the harvests wrote one by one
        using var con = state.Store.Open();
        foreach (var id in con.Rows("SELECT id FROM accounts").Select(r => (long)r[0]).ToList())
            Aggregates.Rebuild(con, id);
        Assert.Equal(scanned, BoardCheck.Lines(state.Boards.All()));
    }

    /// <summary>One line of a board row, to compare boards.</summary>
    static string Line(State.BoardRow r) => r.ToString();

    [Fact]
    public async Task TestABanItsLiftingAndDeletingTheAccountMakeTheRowsAgain()
    {
        var steam = "76561198000000060";
        state.Store.CreateAccount(60, "nine", new JsonObject(), steam);
        Harvest(60, 1, Deer, "99", Second + 5, cm: 1000);
        Assert.Equal("nine:99", await Board("score", Deer));
        state.Store.Ban(steam, "test", Second);
        Assert.Equal("", await Board("score", Deer));
        using (var con = state.Store.Open())
            Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM bests WHERE account_id = 60"));
        Assert.True(state.Store.Unban(steam, Second + 1).Lifted);
        Assert.Equal("nine:99", await Board("score", Deer));
        state.Store.DeleteAccount(60);
        Assert.Equal("", await Board("score", Deer));
        using (var con = state.Store.Open())
            Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM bests WHERE account_id = 60"));
    }

    [Fact]
    public void TestTheTableOfASchemaBefore54IsMadeAndFilledAtTheStart()
    {
        Scene();
        var want = BoardCheck.Lines(state.Boards.All());
        Assert.NotEmpty(want);
        var file = state.Store.Backup();  // a consistent copy: the live file's changes may still be in its log
        using (var con = new Store(file).Open())
        {
            con.Exec("DROP TABLE bests");
            con.Exec("PRAGMA user_version = 53");
        }
        var check = new Store(file);
        using (var con = check.Open())
            Assert.Equal((long)Store.Version, con.Scalar("PRAGMA user_version"));
        Assert.Equal(want, BoardCheck.Lines(new BoardQueries(check, state.LocalAccount).All()));
    }

    [Fact]
    public void TestARulesChangeRefillsTheTableAtTheNextStart()
    {
        Scene();
        var want = BoardCheck.Lines(state.Boards.All());
        var file = state.Store.Backup();
        using (var con = new Store(file).Open())
        {
            con.Exec("UPDATE aggregate_marks SET fingerprint = 'an older rule' WHERE name = 'bests'");  // the rows were filled under other rules
            con.Exec("DELETE FROM bests");
        }
        var check = new Store(file);
        Assert.Equal(want, BoardCheck.Lines(new BoardQueries(check, state.LocalAccount).All()));
        using var again = check.Open();
        Assert.NotEqual("an older rule", again.Scalar("SELECT fingerprint FROM aggregate_marks WHERE name = 'bests'"));
    }

    [Fact]
    public async Task TestABannedAccountsHarvestHasNoRowsAndAHarvestOfTheSecondASeasonStartsIsInTheNewSeason()
    {
        state.CreateAccount(60, "nine");
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET banned = 1 WHERE id = 60");  // banned during a session: the shooter's rule still credits it a harvest
        Harvest(60, 1, Deer, "99", Second + 5, cm: 1000);
        using (var con = state.Store.Open())
            Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM bests WHERE account_id = 60"));
        state.CreateAccount(70, "oscar");
        Harvest(70, 1, Deer, "98", Second + 2000, cm: 1000);  // stored in Season 2, the current one, just before the next starts at its second
        Assert.Equal("oscar:98", await Board("score", Deer, 2));
        Assert.NotNull(state.Store.StartSeason(Second + 2000));
        Assert.Equal("oscar:98", await Board("score", Deer, 3));
        Assert.Equal("", await Board("score", Deer, 2));
        Assert.Equal(BoardCheck.Lines(BoardCheck.Scan(state.Store, state.LocalAccount)), BoardCheck.Lines(state.Boards.All()));
    }

    [Fact]
    public void TestHidingNothingRebuildsNothingAndHidingAHarvestDoes()
    {
        Scene();
        using (var con = state.Store.Open())  // a row no data of the account explains: only a rebuild removes it
            con.Exec("INSERT INTO bests (account_id, season, species, kind, value, kill, ts, weapon, animal) VALUES (22, 0, 99999, 0, 1, 0, 0, NULL, 0)");
        long Stale() { using var con = state.Store.Open(); return (long)con.Scalar("SELECT COUNT(*) FROM bests WHERE account_id = 22 AND species = 99999")!; }
        Assert.Equal(404, state.HideTrophy(22, 12345, """{"hidden": true}"""u8.ToArray()));
        Assert.Equal(1L, Stale());
        Assert.Equal(200, state.HideTrophy(22, 1, """{"hidden": true}"""u8.ToArray()));
        Assert.Equal(0L, Stale());
    }

    [Fact]
    public void TestASeasonStartsAfterTheCurrentOnesStartOnly()
    {
        Assert.Null(state.Store.StartSeason(Second));
        Assert.Null(state.Store.StartSeason(Second - 5));
        Assert.Equal(new Store.Season(3, Second + 1, null), state.Store.StartSeason(Second + 1));
        Assert.Equal(Second, state.Store.Seasons()[1].End);  // closed one second before the next starts
    }
}

/// <summary>A species board's pages and windows (170 accounts, the slowest of the season tests).</summary>
public class SeasonTop100Tests : SeasonTestBase
{
    [Fact]
    public async Task TestABoardIsItsTop100AndThePlayersOwnPlaceWith50AboveAndBelow()
    {
        for (var i = 1; i <= 170; i++)  // p<i> scores i: its place is 171 - i
        {
            state.CreateAccount(1000 + i, "p" + i);
            Harvest(1000 + i, 1, Deer, i.ToString(), Second + i);
        }
        var low = Session(1011);  // p11: place 160
        // signed out: no board, no seasons
        var anon = await Anon($"/leaderboards/score/{Deer}");
        Eq("[401, \"signed_out\"]", T(anon.Status, JsonNode.Parse(anon.Body)!["status"]));
        foreach (var path in new[] { "/leaderboards/seasons", "/leaderboards/score", "/leaderboards/halloffame?season=1", "/leaderboards/lanebandit", "/hunters" })
            Assert.Equal(401, (await Anon(path)).Status);
        // the top 100 in 4 pages and no count; a page past them is the last one
        List<long> top = [];
        for (var p = 1; p <= 4; p++)
            top.AddRange(Ranks((await Json($"/leaderboards/score/{Deer}?page={p}", low))["rows"]));
        Assert.Equal(Places(1, 100), top);
        var past = await Json($"/leaderboards/score/{Deer}?page=9", low);
        Eq("[4, 4]", T(past["page"], past["pages"]));
        Assert.False(past.AsObject().ContainsKey("total"));
        // the window: places 110 to 170 (the board's end), the player's own at 160; places 101 to 109 are not his to see
        Assert.Equal(Places(110, 61), Ranks(past["around"]));
        Eq("""["p11", 160]""", T(past["around"]![50]!["handle"], past["around"]![50]!["rank"]));
        Eq("[]", (await Json($"/leaderboards/score/{Deer}", Session(1150)))["around"]);  // place 21: the top holds the window
        Assert.Equal(Places(101, 70), Ranks((await Json($"/leaderboards/score/{Deer}", Session(1051)))["around"]));  // place 120
        // the game's page: the top 100, then the window; without a token nothing
        var details = await Post(Replay.LEADERBOARD_DETAILS, "type=1&species=1&oauth_access_token=" + state.Store.CreateToken(1011));
        Assert.Equal([.. Places(1, 100), .. Places(110, 61)], Ranks(JsonNode.Parse(details.Body)!["records"]));
        Assert.DoesNotContain("p11", System.Text.Encoding.UTF8.GetString((await Post(Replay.LEADERBOARD_DETAILS, "type=1&species=1")).Body));
    }
}

/// <summary>The hunterscore board, a minigame board and the version 28 schema.</summary>
public class SeasonHunterBoardTests : SeasonTestBase
{
    [Fact]
    public async Task TestHunterscoreBoardAndCanSeeGiveTop100OwnWindowAndFriendsOnly()
    {
        for (var i = 1; i <= 200; i++)  // all at hunterscore 0: the board is in account id order, h<i> at place i
            state.CreateAccount(1000 + i, "h" + i);
        var board = await Json("/hunters?page=9", Session(1160));
        Eq("[4, 4]", T(board["page"], board["pages"]));
        Assert.Equal(Places(91, 10), Ranks(board["rows"]));
        Assert.Equal(Places(110, 91), Ranks(board["around"]));  // 160 - 50 to the board's end
        Assert.False(board.AsObject().ContainsKey("total"));
        Assert.True(state.CanSee(1160, 1160));
        Assert.True(state.CanSee(1160, 1100));  // the top 100
        Assert.True(state.CanSee(1160, 1110));  // his window
        Assert.True(state.CanSee(1160, 1200));
        Assert.False(state.CanSee(1160, 1105));  // place 105: past the top, 55 above him
        Assert.False(state.CanSee(1001, 1105));
        state.Store.AddFriend(1160, 1105);
        state.Store.AddFriend(1105, 1160);
        Assert.True(state.CanSee(1160, 1105));  // a friend
        Assert.False(state.CanSee(1001, 1105));
        // the game's places of a player: for one the caller sees only
        Harvest(1150, 1, Deer, "5", Second + 1);
        Assert.Equal("[]", System.Text.Encoding.UTF8.GetString((await Post(Replay.CURRENT_PERSONAL, "user_id=1105&oauth_access_token=" + state.Store.CreateToken(1001))).Body));
        Assert.Contains("\"species_id\": 1", System.Text.Encoding.UTF8.GetString((await Post(Replay.CURRENT_PERSONAL, "user_id=1150&oauth_access_token=" + state.Store.CreateToken(1001))).Body));
        Assert.False(state.CanSee(1160, 99999));  // no such account
        using (var con = state.Store.Open())
        {
            con.Exec("UPDATE accounts SET banned = 1 WHERE id = 1002");
            Aggregates.Rebuild(con, 1002);
        }
        Assert.False(state.CanSee(1160, 1002));  // banned: on no board, though place 2 before
    }

    [Fact]
    public async Task TestAMinigameBoardIsItsTop100AndThePlayersWindow()
    {
        for (var i = 1; i <= 120; i++)  // g<i> scores i at Lane Bandit: its place is 121 - i
        {
            state.CreateAccount(1000 + i, "g" + i);
            using var con = state.Store.Open(1000 + i);
            PlayerRows.SetStatistics(con, new JsonObject(), 0, 0, null, i);
        }
        var board = await Json("/leaderboards/lanebandit?page=9", Session(1005));  // place 116
        Eq("[4, 4]", T(board["page"], board["pages"]));
        Assert.Equal(Places(91, 10), Ranks(board["rows"]));
        Assert.Equal(Places(101, 20), Ranks(board["around"]));  // 66 to 166: past the top, to the board's end
        Eq("[]", (await Json("/leaderboards/lanebandit", Session(1120)))["around"]);  // place 1
    }

    [Fact]
    public void TestTheSchemaOfVersion28GetsTheSeasons()
    {
        var file = Path.Combine(tmp, "v28.db");
        var store = new Store(file);
        using (var con = store.Open())
        {
            con.Exec("DROP TABLE seasons");
            con.Exec("PRAGMA user_version = 28");
        }
        var check = new Store(file);
        Assert.Equal([1L, 2L], check.Seasons().Select(s => s.No));
        using var con2 = check.Open();
        Assert.Equal((long)Store.Version, con2.Scalar("PRAGMA user_version"));
    }
}
