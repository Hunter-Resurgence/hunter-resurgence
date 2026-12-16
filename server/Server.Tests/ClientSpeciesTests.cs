using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Replay;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A species only a patched client knows (facts `client_species`: 62, a variant of the base species 18): every client request that carries it is recorded as the base species, the lodge replies and the connect name it only
/// to a game whose launcher reported it (`POST /auth/species_content`), and the connect adds it only while the event of the species runs on the game's reserve. The event runs on game reserve 5 (lodge 500); the players are invented.</summary>
public class ClientSpeciesTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    const long ACC = 21, MATE = 22;
    const string Camp = "start=500&loctype=LODGE&reserve=6&time=1080&loadout_id=0";  // the event's reserve
    const string Elsewhere = "start=100&loctype=LODGE&reserve=1&time=1080&loadout_id=0";  // a reserve it does not cover
    const string Together = "start=101&loctype=LODGE&reserve=2&time=540&loadout_id=0";
    static readonly DateTimeOffset Opens = new(2031, 12, 19, 0, 0, 0, TimeSpan.Zero);
    static readonly SeasonalEvent Event = new("christmas", "CHRISTMAS", [5], Opens, Opens.AddDays(14));

    static readonly string L1 = Store.NewLaunch(), L2 = Store.NewLaunch();  // two starts of the game
    double at = Opens.ToUnixTimeSeconds() + 3600;
    Loopback server = null!;
    string bearer = "";

    /// <summary>The shipped facts with a population of the event's own on its reserve (an animal only the event's content draws), and, with <paramref name="species"/> false, no client-side species: an event of coats alone.</summary>
    static Facts EventFacts(bool species = true)
    {
        var root = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json")))!.AsObject();
        root["events"]!["christmas"] = O("""{"reserves": {"5": {"ammo": [], "populations": [{"index": 599, "animal": "event_animal", "endangered": false, "license": 1, "groups": [{"x": 0, "z": 0, "radius": 0, "males": 3, "females": 3}]}]}}}""");
        if (!species) root["client_species"] = new JsonObject();
        return Facts.Parse(root.ToJsonString());
    }

    public async ValueTask InitializeAsync()
    {
        state = Build(EventFacts(), Db);
        bearer = state.Store.CreateToken(ACC, launch: L1);
        server = await Loopback.StartAsync(new Game(Cfg, state, tmp), tmp);
    }

    State Build(Facts facts, string db)
    {
        var connect = Fixtures.CONNECT;
        JsonArray Per(Func<int, JsonNode> f) => new(Enumerable.Range(0, 59).Select(i => (JsonNode?)f(i)).ToArray());
        connect["populations"] = new JsonArray(O("""{"index": 510, "animal": "reindeer", "density_map": "reindeer", "reserve": 6}"""), O("""{"index": 511, "animal": "mule_deer", "density_map": "mule_deer", "reserve": 6}"""));
        connect["species"] = Per(i => new JsonObject { ["scale_factor"] = 1.0 + i, ["variant_id"] = i });
        connect["ethical"] = Per(i => new JsonArray(1000 + i));
        connect["global"] = new JsonObject { ["hearing"] = Per(i => i), ["smell"] = Per(i => 100 + i), ["vision"] = Per(i => 200 + i) };
        connect["spawn_licenses"] = Per(i => i == 18 ? 1 : 0);
        connect["species_ammo"] = new JsonArray(O("""{"species_id": "18", "ammo": [11, 12]}"""), O("""{"species_id": "1", "ammo": [13]}"""));
        var app = APP;
        app["species"]!.AsArray().Add(O("""{"id": 18, "name": "Test Base", "define": "TEST_BASE"}"""));
        app["locations"] = new JsonArray(O("""{"id": 500, "pos": {"y": 150, "x": 7411, "z": -5368}, "type": "LODGE", "reserve": 6}"""),
                                         O("""{"id": 100, "pos": {"y": 150, "x": -6420, "z": 3310}, "type": "LODGE", "reserve": 1}"""),
                                         O("""{"id": 101, "pos": {"y": 150, "x": -6420, "z": 3310}, "type": "LODGE", "reserve": 2}"""));
        var state = new State(db, Py.DumpBytes(connect), BASE, ICON, app, LOCALE, TEXTURES, offline: false, facts: facts, seasonal: Event) { Clock = () => at };
        state.CreateAccount(ACC, "ranger");
        state.CreateAccount(MATE, "mate");
        using (var con = state.Store.Open(ACC))
        {
            con.Begin();
            foreach (var kind in new[] { "tracking", "spotting" })
                for (var i = 0; i < 59; i++)
                    con.Exec("INSERT INTO skills (account_id, kind, key, xp) VALUES ($a, ?, ?, ?)", kind, i, i * 10.0);
            con.Commit();
        }
        return state;
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    /// <summary>The account's session token of a launch (the token of the launch URL).</summary>
    string Session(string launch, long account = ACC) => state.Store.CreateToken(account, launch: launch);

    /// <summary>A new hunt's connect.</summary>
    JsonNode Connect(string? session, string start = Camp)
    {
        state.NoteLaunch(ACC, Encoding.UTF8.GetBytes(start));
        return Reply(state.ConnectReply(ACC, session, "203.0.113.1"));
    }

    void Kill(long who, int individual, int species, int coat, int shotSpecies = -1)
    {
        state.HeartbeatReply(who, Events(
            O($$"""{"event": 7, "individual": {{individual}}, "species": {{species}}, "gender": 0, "weight_grams": 90000, "texture": {{coat}}}"""),
            O($$"""{"event": 1, "individual": {{individual}}, "species": {{(shotSpecies < 0 ? species : shotSpecies) + 1}}, "weapon_id": 5, "ammunition_id": 10, "distance_cms": 5000, "organ1": 17, "organ2": 1, "animal_state": 3}"""),
            O($$"""{"event": 3, "individual": {{individual}}, "extended_species": {{species}}, "scale": 1.0, "trophy_integrity": 100000, "antlers_seed": 1}""")));
    }

    /// <summary>The species fields the account's stored events hold, `event:field` in order: 1 `species`, 3 `extended_species`, 7 `species`.</summary>
    string Stored(long who)
    {
        using var con = state.Store.Open(who);
        return string.Join(" ", con.Rows("SELECT event, body FROM events WHERE account_id = $a AND event IN (1, 3, 7) ORDER BY id")
            .Select(r => $"{r[0]}:{Py.L(JsonNode.Parse((string)r[1])![(long)r[0] == 3 ? "extended_species" : "species"])}"));
    }

    [Fact]
    public void ASpeciesOfAPatchedClientIsStoredAsItsBaseSpeciesInEveryEventThatCarriesIt()
    {
        Kill(ACC, 1, 62, 83);  // event 1 carries the catalogue id + 1
        Kill(ACC, 2, 162, 84);  // a non-typical rack keeps its 100
        Kill(ACC, 3, 14, 87);  // another species is not touched
        Assert.Equal("7:18 1:19 3:18 7:118 1:119 3:118 7:14 1:15 3:14", Stored(ACC));
        Assert.Equal((18L, 83L), (Py.L(Reply(state.HarvestReply(ACC, 1)!)["species"]), Py.L(Reply(state.HarvestReply(ACC, 1)!)["texture_id"])));
        Assert.Equal(18L, Py.L(Reply(state.HarvestReply(ACC, 2)!)["species"]));  // its page names the typical species
    }

    [Fact]
    public void AHarvestOfAnAnimalAnotherPlayerShotCountsForTheShooterWhoseClientHasTheSpecies()
    {
        state.HostGame(ACC, "host-session", Encoding.UTF8.GetBytes($"{Together}&name=Camp&max_players=3"));
        state.HeartbeatReply(ACC, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        var id = (long)Reply(state.NetworkListReply())[0]!["id"]!;
        Assert.Null(state.JoinGame(MATE, Encoding.UTF8.GetBytes($"start=101&loctype=LODGE&network_id={id}&loadout_id=0")).Error);
        state.HeartbeatReply(MATE, Events(O("""{"event": 7, "individual": 9, "species": 62, "gender": 0, "weight_grams": 90000, "texture": 83}"""),
                                          O("""{"event": 1, "individual": 9, "species": 63, "weapon_id": 5, "ammunition_id": 10, "distance_cms": 5000, "organ1": 17, "organ2": 1, "animal_state": 3}""")));
        state.HeartbeatReply(ACC, Events(O("""{"event": 7, "individual": 9, "species": 62, "gender": 0, "weight_grams": 90000, "texture": 83}"""),
                                         O("""{"event": 3, "individual": 9, "extended_species": 62, "scale": 1.0, "trophy_integrity": 100000, "antlers_seed": 1}""")));
        long Count(long who, string table)
        {
            using var con = state.Store.Open(who);
            return (long)con.Scalar($"SELECT COUNT(*) FROM {table} WHERE account_id = $a")!;
        }
        Assert.Equal((0L, 1L), (Count(ACC, "harvests"), Count(MATE, "harvests")));  // the shooter's
        Assert.Equal(18L, Py.L(Reply(state.HarvestReply(MATE, 1)!)["species"]));
        Assert.Equal("7:18 1:19 3:18", Stored(MATE));
        Assert.Equal("7:18", Stored(ACC));  // the harvester's copy of the spawn only: his harvest is the shooter's
    }

    [Fact]
    public void ABoardOfAClientSideSpeciesIsTheBoardOfItsBase()
    {
        Assert.Equal(18L, Py.L(Reply(state.BoardDetailsReply(false, 62, "https://web.test", ACC)!)["id"]));
        Assert.Null(state.BoardDetailsReply(false, 61, "https://web.test", ACC));
    }

    void MountLodge()
    {
        Kill(ACC, 1, 62, 83);
        Kill(ACC, 2, 62, 0);
        Kill(ACC, 3, 18, 86);
        Kill(ACC, 4, 14, 87);
        using var con = state.Store.Open(ACC);
        var slots = string.Join(",", Enumerable.Range(1, 4).Select(k => $$"""{"slot_id": {{k}}, "trophy_id": {{k}}, "pose_id": 1}"""));
        PlayerRows.AddLodge(con, "/game/user/lodges", "7", O($$"""{"id": 7, "name": "seven", "animal_slots": [{{slots}}], "weapon_slots": []}"""));
    }

    static long[] Shown(byte[] lodges) => [.. Reply(lodges)[0]!["animal_slots"]!.AsArray().Select(s => (long)s!["trophy_details"]!["species"]!)];

    [Fact]
    public void ACoatOfTheBaseSpeciesIsMountedAsTheClientSideSpeciesOnlyForAGameThatHasIt()
    {
        MountLodge();
        Assert.Equal([18L, 18, 18, 14], Shown(state.LodgesReply(ACC)));  // another species coat mount is its own rule
        Assert.Equal([62L, 18, 62, 1014], Shown(state.LodgesReply(ACC, content: true)));  // the coats 83 to 86 on the base species: 1 and 3
        Assert.Equal([18L, 18, 18, 14], Shown(state.LodgesReply(ACC, shared: true)));
        Assert.Equal(18L, Py.L(Reply(state.HarvestReply(ACC, 1)!)["species"]));  // nothing stored changes
    }

    JsonNode Lodges(string token) => JsonNode.Parse(server.SendAsync("GET", "apiv2.test", "/game/user/lodges", [("Authorization", "Bearer " + token)], []).Result.Body)!;

    JsonNode Report(string form, bool own = true, bool signedIn = true, long who = ACC)
    {
        var cookie = $"{SignIn.SessionCookie}={state.Store.CreateWebSession(who, TimeSpan.FromHours(1))}";
        var reply = server.SendAsync("POST", "web.test", "/auth/species_content",
            [.. own ? new[] { ("X-Requested-With", "XMLHttpRequest") } : [], ("Content-Type", "application/x-www-form-urlencoded"), .. signedIn ? new[] { ("Cookie", cookie) } : []], Encoding.UTF8.GetBytes(form)).Result;
        return new JsonObject { ["status"] = reply.Status, ["body"] = Encoding.UTF8.GetString(reply.Body) };
    }

    [Fact]
    public void TheLauncherReportsItsGameWithItsOwnPostAndTheLodgeRepliesFollowThatLaunchOnly()
    {
        MountLodge();
        var session = Session(L1);
        Assert.Equal([18L, 18, 18, 14], Shown(Encoding.UTF8.GetBytes(Lodges(bearer).ToJsonString())));  // no report yet
        Assert.Equal(400, (int)Report($"session={session}&ok=1", own: false)["status"]!);  // not from a page of this server
        Assert.Equal(401, (int)Report($"session={session}&ok=1", signedIn: false)["status"]!);
        Assert.Contains("false", (string)Report("ok=1")["body"]!);  // no session named
        Assert.Contains("false", (string)Report("session=" + new string('a', 40) + "&ok=1")["body"]!);  // not a token
        Assert.Contains("false", (string)Report($"session={Session(L2, MATE)}&ok=1")["body"]!);  // another player's
        Assert.Contains("false", (string)Report($"session={state.Store.CreateToken(ACC)}&ok=1")["body"]!);  // a token with no launch
        Assert.Equal([18L, 18, 18, 14], Shown(Encoding.UTF8.GetBytes(Lodges(bearer).ToJsonString())));

        var told = Report($"session={session}&ok=1");
        Assert.Equal(200, (int)told["status"]!);
        Assert.Contains("true", (string)told["body"]!);
        Assert.Equal([62L, 18, 62, 1014], Shown(Encoding.UTF8.GetBytes(Lodges(bearer).ToJsonString())));
        Assert.Equal([18L, 18, 18, 14], Shown(Encoding.UTF8.GetBytes(Lodges(state.Store.CreateToken(ACC, launch: L2)).ToJsonString())));  // the next launch's game has not been reported

        Report($"session={session}&ok=0");  // the same launch, reported again
        Assert.Equal([18L, 18, 18, 14], Shown(Encoding.UTF8.GetBytes(Lodges(bearer).ToJsonString())));
    }

    /// <summary>The reply as text, the hunt's own number (each connect is of a new hunt) aside.</summary>
    static string Same(JsonNode reply)
    {
        var copy = reply.DeepClone();
        copy["expedition"]!["expedition_id"] = 0;
        return copy.ToJsonString();
    }

    static string Lists(JsonNode reply) => reply["ethical"]!.AsArray().Count + " " + reply["global"]!["hearing"]!.AsArray().Count + " " + reply["spawn_licenses"]!.AsArray().Count + " " + reply["species"]!.AsArray().Count;

    [Fact]
    public void TheConnectOfAGameThatHasTheSpeciesCarriesItsDataAndEveryOtherConnectIsTheOneWithoutIt()
    {
        Connect(null);  // an account's first connect fills in its hunterscore: compare from the second on
        var without = Connect(null);
        Assert.Equal("59 59 59 59", Lists(without));
        Assert.Equal("reindeer mule_deer", string.Join(" ", without["populations"]!.AsArray().Select(p => (string?)p!["animal"])));
        var session = Session(L1);
        Assert.True(state.SetSpeciesContent(ACC, session, true));
        Assert.Equal(Same(without), Same(Connect(Session(L2))));  // another launch's game
        Assert.Equal(Same(without), Same(Connect(null)));  // a connect with no session

        var reply = Connect(session);
        Assert.Equal("63 63 63 60", Lists(reply));
        foreach (var list in new[] { reply["ethical"], reply["global"]!["hearing"], reply["global"]!["smell"], reply["global"]!["vision"], reply["skills"]!["tracking"], reply["skills"]!["spotting"] })
        {
            Assert.Equal(63, list!.AsArray().Count);
            Assert.All(new[] { 59, 60, 61, 62 }, i => Assert.Equal(list[18]!.ToJsonString(), list[i]!.ToJsonString()));  // a copy of the base's
        }
        Assert.Equal("[1,1]", $"[{reply["spawn_licenses"]![18]},{reply["spawn_licenses"]![62]}]");  // licensed as the base is
        Assert.Equal("[2,2,2]", $"[{reply["spawn_licenses"]![59]},{reply["spawn_licenses"]![60]},{reply["spawn_licenses"]![61]}]");  // the ids between: not available
        Assert.Equal((62L, 19.0), (Py.L(reply["species"]![59]!["variant_id"]), Py.D(reply["species"]![59]!["scale_factor"])));  // the species rows are not positional: the copy is added
        var ammo = reply["species_ammo"]!.AsArray();
        Assert.Equal(["18", "1", "62"], ammo.Select(a => (string)a!["species_id"]!));
        Assert.Equal(ammo[0]!["ammo"]!.ToJsonString(), ammo[2]!["ammo"]!.ToJsonString());
        Assert.Equal("xmas_reindeer mule_deer event_animal", string.Join(" ", reply["populations"]!.AsArray().Select(p => (string?)p!["animal"])));
        Assert.Equal("reindeer", (string?)reply["populations"]![0]!["density_map"]);  // the density stays the base's
    }

    [Fact]
    public void TheConnectAddsTheSpeciesOnlyWhileItsEventIsSentForTheHuntOnAReserveItCovers()
    {
        var session = Session(L1);
        state.SetSpeciesContent(ACC, session, true);
        Assert.Equal("59 59 59 59", Lists(Connect(session, Elsewhere)));  // the event does not cover that reserve
        state.Store.SetPlaysEvents(ACC, false);
        Assert.Equal("59 59 59 59", Lists(Connect(session)));  // a player who does not play events
        state.Store.SetPlaysEvents(ACC, true);
        Assert.Equal("63 63 63 60", Lists(Connect(session)));
        at = Event.End.ToUnixTimeSeconds() + 60;  // the event is over
        Assert.Equal("59 59 59 59", Lists(Connect(session)));
        at = Event.End.ToUnixTimeSeconds() - 60;
        Assert.Equal("63 63 63 60", Lists(Connect(session)));
        Assert.True(state.SetSpeciesContent(ACC, session, false));  // the launcher forgets it
        Assert.Equal("59 59 59 59", Lists(Connect(session)));
    }

    /// <summary>ACC hosts a game at <paramref name="start"/> (its game reported when <paramref name="reported"/>); the network id.</summary>
    long Host(string start, bool reported, string? launch = null)
    {
        var session = Session(launch ?? L1);
        if (reported) state.SetSpeciesContent(ACC, session, true);
        state.HostGame(ACC, session, Encoding.UTF8.GetBytes($"{start}&name=Camp&max_players=3"));
        state.HeartbeatReply(ACC, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        return (long)Reply(state.NetworkListReply())[0]!["id"]!;
    }

    string? Join(long network, string start, string extra = "") =>
        state.JoinGame(MATE, Encoding.UTF8.GetBytes($"{start}&network_id={network}&loadout_id=0{extra}")).Error;

    [Fact]
    public void AJoinerWhoseLauncherLacksTheSpeciesFixesIsRefusedByAHostWhoseGameHasThem()
    {
        var game = Host(Camp, reported: true);
        Assert.Equal("launcher_too_old", Join(game, Camp));
        Assert.Equal("launcher_too_old", Join(game, Camp, "&species_content=0"));
        Assert.Null(Join(game, Camp, "&species_content=1"));  // a launcher that applies them
    }

    [Fact]
    public void AHostWhoStartedAgainWithoutTheFixesIsNoHostWithTheSpeciesAndTheLaunchesNeverShareAReport()
    {
        Assert.Equal("launcher_too_old", Join(Host(Camp, reported: true), Camp));
        state.LeaveGame(ACC);
        state.LeaveGame(MATE);
        Assert.Null(Join(Host(Camp, reported: false, launch: L2), Camp));  // the report was of the launch before
        MountLodge();
        var session = Session(L1);  // the viewer's game, too, is the launch it was reported for, whatever he starts after
        Assert.True(state.SetSpeciesContent(ACC, session, true));
        Assert.True(state.HasSpeciesContent(ACC, L1));
        Assert.False(state.HasSpeciesContent(ACC, L2));
        Assert.Equal([62L, 18, 62, 1014], Shown(Encoding.UTF8.GetBytes(Lodges(bearer).ToJsonString())));  // the reported launch
        Assert.Equal("59 59 59 59", Lists(Connect(Session(L2))));
        Assert.Equal([18L, 18, 18, 14], Shown(Encoding.UTF8.GetBytes(Lodges(state.Store.CreateToken(ACC, launch: L2)).ToJsonString())));
    }

    [Fact]
    public void AnyJoinerMayJoinAHostWhoseGameHasNoSpeciesOrAHuntThatSendsNone()
    {
        Assert.Null(Join(Host(Camp, reported: false), Camp));  // the host's game was not reported
        state.LeaveGame(ACC);
        state.LeaveGame(MATE);
        Assert.Null(Join(Host(Together, reported: true), Together));  // a reserve the event does not cover
        state.LeaveGame(ACC);
        state.LeaveGame(MATE);
        at = Event.End.ToUnixTimeSeconds() + 60;  // the event is over
        Assert.Null(Join(Host(Camp, reported: true), Camp));
    }

    [Fact]
    public void ADetailsASlotCameWithIsRewrittenLikeThoseFilledInInTheListAndInTheSingleLodge()
    {
        var slots = """
            [{"slot_id": 1, "trophy_id": 91, "pose_id": 1, "trophy_details": {"id": 91, "species": 18, "texture_id": 84, "base_texture": "xmas_coat_nordic_dif.dds", "fur_texture": ""}},
             {"slot_id": 2, "trophy_id": 92, "pose_id": 1, "trophy_details": {"id": 92, "species": 18, "texture_id": 1}},
             {"slot_id": 3, "trophy_id": 93, "pose_id": 1, "trophy_details": {"id": 93, "species": 14, "texture_id": 88, "base_texture": "xmas_fox_v4_evergreen_fur_dif.dds", "fur_texture": "xmas_hat_dif.dds"}}]
            """;
        using (var con = state.Store.Open(ACC))
        {
            var lodge = O($$"""{"id": 7, "name": "seven", "animal_slots": {{slots}}, "weapon_slots": []}""");
            PlayerRows.AddLodge(con, "/game/user/lodges", "7", lodge);
            PlayerRows.AddLodge(con, "/game/user/lodge", "7", lodge.DeepClone());
        }
        static long[] Species(JsonNode lodge) => [.. lodge["animal_slots"]!.AsArray().Select(s => (long)s!["trophy_details"]!["species"]!)];
        Assert.Equal([18L, 18, 14], Species(Reply(state.LodgesReply(ACC))[0]!));
        Assert.Equal([62L, 18, 1014], Species(Reply(state.LodgesReply(ACC, content: true))[0]!));
        Assert.Equal([18L, 18, 14], Species(Reply(state.LodgeReply(ACC, 7, false, out _)!)));
        Assert.Equal([62L, 18, 1014], Species(Reply(state.LodgeReply(ACC, 7, false, out _, content: true)!)));
        static string[] Coats(JsonNode lodge) => [.. lodge["animal_slots"]!.AsArray().Select(s => $"{s!["trophy_details"]!["texture_id"]} {s["trophy_details"]!["base_texture"]} {s["trophy_details"]!["fur_texture"]}")];
        string[] plain = ["0 reindeer_01_DIF.dds ", "1  ", "0 red_fox_DIF.dds "];
        string[] event_ = ["84 xmas_coat_nordic_dif.dds ", "1  ", "88 xmas_fox_v4_evergreen_fur_dif.dds xmas_hat_dif.dds"];
        Assert.Equal(plain, Coats(Reply(state.LodgesReply(ACC))[0]!));  // a game without the content: the plain coat, in the list
        Assert.Equal(plain, Coats(Reply(state.LodgeReply(ACC, 7, false, out _)!)));  // and in the single lodge
        Assert.Equal(event_, Coats(Reply(state.LodgesReply(ACC, content: true))[0]!));  // a game with it: the coat
        Assert.Equal(event_, Coats(Reply(state.LodgeReply(ACC, 7, false, out _, content: true)!)));
    }

    [Fact]
    public void TheKillScreenPictureOfAClientSideSpeciesIsTheOneOfItsBase()
    {
        Assert.Equal("/content/animal_organs/18/male.png", state.FoldOrganPath("/content/animal_organs/62/male.png"));
        Assert.Equal("/content/animal_organs/18/7.png", state.FoldOrganPath("/content/animal_organs/62/7.png"));
        Assert.Equal("/content/animal_organs/14/male.png", state.FoldOrganPath("/content/animal_organs/14/male.png"));
        Assert.Equal("/content/trophies/62.png", state.FoldOrganPath("/content/trophies/62.png"));
        Assert.Equal("/content/animal_organs/018/male.png", state.FoldOrganPath("/content/animal_organs/018/male.png"));  // a zero-padded id is no species folder
        Assert.Equal("/content/animal_organs/062/male.png", state.FoldOrganPath("/content/animal_organs/062/male.png"));
    }

    [Fact]
    public void ACoatThatNeedsTheContentIsThePlainCoatInTheLodgeRepliesAndThePlacingListOfAGameWithout()
    {
        MountLodge();
        static string[] Coats(byte[] lodges) => [.. Reply(lodges)[0]!["animal_slots"]!.AsArray().Select(s => $"{s!["trophy_details"]!["texture_id"]} {s["trophy_details"]!["base_texture"]}")];
        Assert.Equal(["0 reindeer_01_DIF.dds", "0 ", "0 reindeer_01_DIF.dds", "0 red_fox_DIF.dds"], Coats(state.LodgesReply(ACC)));
        Assert.Equal(["83 ", "0 ", "86 ", "87 "], Coats(state.LodgesReply(ACC, content: true)));
        Assert.Equal([83L, 0, 86, 87], Enumerable.Range(1, 4).Select(k => Py.L(Reply(state.HarvestReply(ACC, k)!)["texture_id"])));  // nothing stored changes
        using (var con = state.Store.Open(ACC))  // the placing list holds the restored rows too
            foreach (var (id, species, coat) in new[] { (31, 18, 83), (32, 18, 0), (33, 18, 86), (34, 14, 87) })
                PlayerRows.AddTrophy(con, "/game/user/trophies", id.ToString(), O($$"""{"id": {{id}}, "species": {{species}}, "texture_id": {{coat}}, "hidden": false}"""));
        string[] Placing(byte[] list) => [.. Reply(list).AsArray().OrderBy(t => Py.L(t!["id"])).Where(t => Py.L(t!["id"]) > 30).Select(t => $"{Py.L(t!["species"])}:{Py.L(t["texture_id"])}")];
        Assert.Equal(["18:0", "18:0", "18:0", "14:0"], Placing(state.TrophiesReply(ACC)));
        Assert.Equal(["18:83", "18:0", "18:86", "14:87"], Placing(state.TrophiesReply(ACC, content: true)));
    }

    [Fact]
    public void TheEventsOwnPopulationsGoOnlyToAGameWithTheContent()
    {
        static string Animals(JsonNode reply) => string.Join(" ", reply["populations"]!.AsArray().Select(p => (string?)p!["animal"]));
        var session = Session(L1);
        Assert.Equal("reindeer mule_deer", Animals(Connect(null)));  // the reserve's own animals, none of the event's
        Assert.Equal("reindeer mule_deer", Animals(Connect(session)));  // not reported
        state.SetSpeciesContent(ACC, session, true);
        Assert.Equal("reindeer mule_deer", Animals(Connect(Session(L2))));  // another launch
        Assert.Equal("xmas_reindeer mule_deer event_animal", Animals(Connect(session)));
        state.SetSpeciesContent(ACC, session, false);
        Assert.Equal("reindeer mule_deer", Animals(Connect(session)));
        Assert.NotNull(Connect(session)["ingame_event"]);  // the event itself is still sent
    }

    [Fact]
    public void AJoinerWithoutTheContentIsRefusedByAHostWhoseGameGotCoatsAlone()
    {
        state = Build(EventFacts(species: false), Path.Combine(tmp, "coats.db"));
        var game = Host(Camp, reported: true);
        Assert.Equal("launcher_too_old", Join(game, Camp));
        Assert.Null(Join(game, Camp, "&species_content=1"));
        state.LeaveGame(ACC);
        state.LeaveGame(MATE);
        Assert.Null(Join(Host(Camp, reported: false, launch: L2), Camp));  // the host's game has none
    }

    [Fact]
    public void AJoinersOtherRefusalsKeepTheirOwnReasonWhateverItsLauncherSends()
    {
        var game = Host(Camp, reported: true);
        Assert.Equal("own_game", state.JoinGame(ACC, Encoding.UTF8.GetBytes($"{Camp}&network_id={game}&loadout_id=0")).Error);  // the host's own game
        Assert.Equal("launcher_too_old", Join(game, Camp));
    }

    /// <summary>The joiner's launch joins a game whose host's game got the content, declaring it; its session token, which belongs to the launch (as `/auth/launch` makes it), and then the launcher's report of it (`ok`; none: null).</summary>
    string Joined(bool? ok)
    {
        var join = state.JoinGame(MATE, Encoding.UTF8.GetBytes($"{Camp}&network_id={Host(Camp, reported: true)}&loadout_id=0&species_content=1"), null, new Store.Credential(false, Store.Hash(Session(L2, MATE))));
        Assert.Null(join.Error);
        state.Store.SetLaunch(join.Session!, L2);
        if (ok is { } o) Assert.True(state.SetSpeciesContent(MATE, join.Session!, o));  // after the join, with the join's own session
        return join.Session!;
    }

    [Fact]
    public void AJoinerWhoDeclaredTheContentIsKeptOnlyWhileItsLauncherReportsItAtTheConnect()
    {
        var reported = Joined(true);
        Assert.False(state.RefuseUnreportedJoin(MATE, reported));  // declared and reported: its connect goes on
        state.LeaveGame(ACC);
        state.LeaveGame(MATE);
        var failed = Joined(false);
        Assert.True(state.RefuseUnreportedJoin(MATE, failed));  // its fixes failed
        Assert.Null(state.Store.ResolveToken(failed));  // the session token ended, and the player left the game
        state.LeaveGame(ACC);
        var silent = Joined(null);
        Assert.True(state.RefuseUnreportedJoin(MATE, silent));  // no report at all (an older launcher that declares and never reports)
    }

    [Fact]
    public void AConnectOfAPlayerWhoDeclaredNothingIsNeverRefusedForTheReport()
    {
        Assert.Null(Join(Host(Camp, reported: false), Camp));  // the host's game has no content: no declaration is kept
        Assert.False(state.RefuseUnreportedJoin(MATE, Session(L2, MATE)));
        Assert.False(state.RefuseUnreportedJoin(MATE, Session(L1, MATE)));  // nor a session that is in no game
    }

    /// <summary>The page's join of the launcher (`POST /auth/launch`, `species_content` 1), then, with `report`, its report of the session; the session token of the reply.</summary>
    string PageJoin(string? report)
    {
        var cookie = $"{SignIn.SessionCookie}={state.Store.CreateWebSession(MATE, TimeSpan.FromHours(1))}";
        var reply = server.SendAsync("POST", "web.test", "/auth/launch", [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "XMLHttpRequest"), ("Cookie", cookie)],
            Encoding.UTF8.GetBytes($"mp=join&network_id={Host(Camp, reported: true)}&lodge=500&loadout=0&species_content=1")).Result;
        Assert.Equal(200, reply.Status);
        var session = System.Text.RegularExpressions.Regex.Match((string)JsonNode.Parse(reply.Body)!["url"]!, "/([0-9a-f]{40})/lang/").Groups[1].Value;
        if (report is not null) Assert.Equal(200, (int)Report($"session={session}&ok={report}", who: MATE)["status"]!);
        return session;
    }

    Reply GameConnect(string session) => server.SendAsync("POST", "gameserver.test", Replay.CONNECT, [("Content-Type", "application/json"), ("X-Hun-Session", session)], "{}"u8.ToArray()).Result;

    [Theory]
    [InlineData(null)]  // a launcher that declares and never reports
    [InlineData("0")]  // its fixes failed
    public void ADeclaredJoinerThroughThePageWhoseLauncherDidNotReportIsRefusedAtTheConnect(string? report)
    {
        var session = PageJoin(report);
        long Connected() { using var con = state.Store.Open(MATE); return (long)con.Scalar("SELECT COUNT(*) FROM expeditions WHERE account_id = $a AND connection IS NOT NULL")!; }
        long Hunts() { using var con = state.Store.Open(MATE); return (long)con.Scalar("SELECT COUNT(*) FROM expeditions WHERE account_id = $a ")!; }
        var (hunts, opened) = (Hunts(), Connected());  // the join noted the start; only a connect marks its connection
        var refused = GameConnect(session);
        Assert.Equal("denied", refused.Source);  // the expired-token reply
        Assert.Null(state.Store.ResolveToken(session));  // the session no longer works
        Assert.Equal("denied", GameConnect(session).Source);
        Assert.Equal(hunts, Hunts());  // the refused connect opened no hunt
        Assert.Equal(opened, Connected());
    }

    [Fact]
    public void ADeclaredJoinerThroughThePageWhoseLauncherReportedConnectsAsUsual()
    {
        var session = PageJoin("1");
        var reply = GameConnect(session);
        Assert.Equal(("state", 200), (reply.Source, reply.Status));
        Assert.NotNull(state.Store.ResolveToken(session));
        using var con = state.Store.Open(MATE);
        Assert.Equal(1L, con.Scalar("SELECT COUNT(*) FROM expeditions WHERE account_id = $a AND connection IS NOT NULL"));  // the connect marked its hunt
    }
}
