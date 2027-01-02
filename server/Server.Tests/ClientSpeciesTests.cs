using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Replay;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A species only a patched client knows (facts `client_species`: 62, a variant of the base species 18): every client request that carries it is recorded as the base species, the lodge replies and the connect name it only
/// to a game whose launcher reported it (`POST /auth/species_content`), and the connect adds it only while the event of the species runs on the game's reserve. The event runs on game reserve 5 (lodge 500); the players are invented.</summary>
[Collection("ProcessState")]  // Scoring.Load replaces the process-wide variant table with the facts file's
public class ClientSpeciesTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    const long ACC = 21, MATE = 22;
    const string Camp = "start=500&loctype=LODGE&reserve=6&time=1080&loadout_id=0";  // the event's reserve
    const string Elsewhere = "start=100&loctype=LODGE&reserve=1&time=1080&loadout_id=0";  // a reserve it does not cover
    const string Together = "start=101&loctype=LODGE&reserve=2&time=540&loadout_id=0";
    const string Redfeather = "start=300&loctype=LODGE&reserve=4&time=1080&loadout_id=0";  // game reserve 3: a moose reserve, no roe deer
    const string Hirschfelden = "start=400&loctype=LODGE&reserve=5&time=1080&loadout_id=0";  // 4: roe deer
    const string ValDesBois = "start=700&loctype=LODGE&reserve=8&time=1080&loadout_id=0";  // 7: roe deer
    const string Whiterime = "start=900&loctype=LODGE&reserve=10&time=1080&loadout_id=0";  // 9: moose
    static readonly DateTimeOffset Opens = new(2031, 12, 19, 0, 0, 0, TimeSpan.Zero);
    static readonly SeasonalEvent Event = new("christmas", "CHRISTMAS", [5], Opens, Opens.AddDays(14));

    static readonly string L1 = Store.NewLaunch(), L2 = Store.NewLaunch();  // two starts of the game
    double at = Opens.ToUnixTimeSeconds() + 3600;
    Loopback server = null!;
    string bearer = "";

    /// <summary>The shipped facts with a population of the event's own on its reserve (an animal only the event's content draws), and, with <paramref name="species"/> false, no client-side species: an event of coats alone.</summary>
    static Facts EventFacts(bool species = true, Action<JsonObject>? edit = null, Action<JsonObject>? coats = null)
    {
        var root = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json")))!.AsObject();
        // a permitted list that names its species, so a reply shows whose list a slot carries
        root["species_rules"] = new JsonObject(Enumerable.Range(0, Facts.Default.Animals.Length).Select(i => KeyValuePair.Create(i.ToString(), (JsonNode?)new JsonObject { ["ammo"] = new JsonArray(1000 + i) })));
        root["events"]!["christmas"] = O("""{"reserves": {"5": {"ammo": [], "populations": [{"index": 599, "animal": "event_animal", "endangered": false, "license": 1, "groups": [{"x": 0, "z": 0, "radius": 0, "males": 3, "females": 3}]}]}}}""");
        if (!species) root["client_species"] = new JsonObject();
        edit?.Invoke(root["client_species"]!.AsObject());
        coats?.Invoke(root["content_coats"]!.AsObject());
        return Facts.Parse(root.ToJsonString());
    }

    public async ValueTask InitializeAsync()
    {
        state = Build(EventFacts(), Db);
        bearer = state.Store.CreateToken(ACC, launch: L1);
        Scoring.Load(O("""{"game_web_host": "static.test"}"""));
        server = await Loopback.StartAsync(new Game(Cfg, state, tmp), tmp);
    }

    public override void Dispose()
    {
        base.Dispose();
        PinScoring();
    }

    State Build(Facts facts, string db, bool fresh = true)
    {
        var connect = Fixtures.CONNECT;
        JsonArray Per(Func<int, JsonNode> f) => new(Enumerable.Range(0, 59).Select(i => (JsonNode?)f(i)).ToArray());
        connect["populations"] = new JsonArray(O("""{"index": 510, "animal": "reindeer", "density_map": "reindeer", "reserve": 6}"""), O("""{"index": 511, "animal": "mule_deer", "density_map": "mule_deer", "reserve": 6}"""),
                                                 O("""{"index": 512, "animal": "moose", "density_map": "moose", "reserve": 6, "groups": [{"x": 0, "z": 0, "radius": 0, "males": 2, "females": 4}]}"""), O("""{"index": 513, "animal": "roe_deer", "density_map": "roe_deer", "reserve": 6, "groups": [{"x": 0, "z": 0, "radius": 0, "males": 2, "females": 4}]}"""));
        connect["species"] = Per(i => new JsonObject { ["scale_factor"] = 1.0 + i, ["variant_id"] = i });
        connect["global"] = new JsonObject { ["hearing"] = Per(i => i), ["smell"] = Per(i => 100 + i), ["vision"] = Per(i => 200 + i) };
        connect["spawn_licenses"] = Per(i => i is 18 or 8 or 11 ? 1 : 0);
        connect["species_ammo"] = new JsonArray(O("""{"species_id": "18", "ammo": [11, 12]}"""), O("""{"species_id": "1", "ammo": [13]}"""), O("""{"species_id": "8", "ammo": [14]}"""), O("""{"species_id": "11", "ammo": [15]}"""));
        var app = APP;
        app["species"]!.AsArray().Add(O("""{"id": 18, "name": "Test Base", "define": "TEST_BASE"}"""));
        app["locations"] = new JsonArray(O("""{"id": 500, "pos": {"y": 150, "x": 7411, "z": -5368}, "type": "LODGE", "reserve": 6}"""),
                                         O("""{"id": 300, "pos": {"y": 150, "x": 7411, "z": -5368}, "type": "LODGE", "reserve": 4}"""),
                                         O("""{"id": 400, "pos": {"y": 150, "x": 7411, "z": -5368}, "type": "LODGE", "reserve": 5}"""),
                                         O("""{"id": 700, "pos": {"y": 150, "x": 7411, "z": -5368}, "type": "LODGE", "reserve": 8}"""),
                                         O("""{"id": 900, "pos": {"y": 150, "x": 7411, "z": -5368}, "type": "LODGE", "reserve": 10}"""),
                                         O("""{"id": 100, "pos": {"y": 150, "x": -6420, "z": 3310}, "type": "LODGE", "reserve": 1}"""),
                                         O("""{"id": 101, "pos": {"y": 150, "x": -6420, "z": 3310}, "type": "LODGE", "reserve": 2}"""));
        var state = new State(db, Py.DumpBytes(connect), BASE, ICON, app, LOCALE, TEXTURES, offline: false, facts: facts, seasonal: Event) { Clock = () => at };
        if (!fresh) return state;  // the same database started again: its accounts are there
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

    /// <summary>The connect of a game that is already in its session (a game started again): no new launch is noted.</summary>
    JsonNode Reconnect(string session, long who = ACC) => Reply(state.ConnectReply(who, session, "203.0.113.1"));

    /// <summary>A new hunt's connect.</summary>
    JsonNode Connect(string? session, string start = Camp)
    {
        state.NoteLaunch(ACC, Encoding.UTF8.GetBytes(start));
        return Reply(state.ConnectReply(ACC, session, "203.0.113.1"));
    }

    void Kill(long who, int individual, int species, int coat, int shotSpecies = -1, int extended = -1)
    {
        state.HeartbeatReply(who, Events(
            O($$"""{"event": 7, "individual": {{individual}}, "species": {{species}}, "gender": 0, "weight_grams": 90000, "texture": {{coat}}}"""),
            O($$"""{"event": 1, "individual": {{individual}}, "species": {{(shotSpecies < 0 ? species : shotSpecies) + 1}}, "weapon_id": 5, "ammunition_id": 10, "distance_cms": 5000, "organ1": 17, "organ2": 1, "animal_state": 3}"""),
            O($$"""{"event": 3, "individual": {{individual}}, "extended_species": {{(extended < 0 ? species : extended)}}, "scale": 1.0, "trophy_integrity": 100000, "antlers_seed": 1}""")));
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
        Kill(ACC, 2, 62, 84, shotSpecies: 62, extended: 162);  // a non-typical rack keeps its 100 in the harvest only: the spawn's species is 62, the shot's catalogue id + 1 is 63
        Kill(ACC, 3, 14, 87);  // another species is not touched
        Assert.Equal("7:18 1:19 3:18 7:18 1:19 3:118 7:14 1:15 3:14", Stored(ACC));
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

    // the rare coats keep the killed look on the mount: a nosed bull on the reindeer clone's mount, a hatted rare fox on the hatted fox, a Yule lynx on its own alias
    [Fact]
    public void ARareChristmasCoatIsMountedWithItsOwnLook()
    {
        Kill(ACC, 1, 18, 96);
        Kill(ACC, 2, 14, 101);
        Kill(ACC, 3, 49, 110);
        Kill(ACC, 4, 49, 4);
        using var con = state.Store.Open(ACC);
        var slots = string.Join(",", Enumerable.Range(1, 4).Select(k => $$"""{"slot_id": {{k}}, "trophy_id": {{k}}, "pose_id": 1}"""));
        PlayerRows.AddLodge(con, "/game/user/lodges", "7", O($$"""{"id": 7, "name": "seven", "animal_slots": [{{slots}}], "weapon_slots": []}"""));
        Assert.Equal([62L, 1014, 1049, 49], Shown(state.LodgesReply(ACC, content: true)));
        Assert.Equal([18L, 14, 49, 49], Shown(state.LodgesReply(ACC)));
        // a viewer without the content gets the Yule lynx as the plain coat 0
        Assert.Equal(["0", "0", "4"], Reply(state.LodgesReply(ACC))[0]!["animal_slots"]!.AsArray().Skip(1).Select(x => (string)x!["trophy_details"]!["texture_id"]!.ToString()).ToArray());
    }

    [Fact]
    public void ACoatOfTheBaseSpeciesIsMountedAsTheClientSideSpeciesOnlyForAGameThatHasIt()
    {
        MountLodge();
        Assert.Equal([18L, 18, 18, 14], Shown(state.LodgesReply(ACC)));  // another species coat mount is its own rule
        Assert.Equal([62L, 62, 62, 1014], Shown(state.LodgesReply(ACC, content: true)));  // the coats 83 to 86 on the base species: 1 and 3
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
        Assert.Equal([62L, 62, 62, 1014], Shown(Encoding.UTF8.GetBytes(Lodges(bearer).ToJsonString())));
        Assert.Equal([18L, 18, 18, 14], Shown(Encoding.UTF8.GetBytes(Lodges(state.Store.CreateToken(ACC, launch: L2)).ToJsonString())));  // the next launch's game has not been reported

        var again = Report($"session={session}&ok=0");  // the same launch, reported again with another answer: refused, the first stands
        Assert.Equal(409, (int)again["status"]!);
        Assert.Contains("report_exists", (string)again["body"]!);
        Assert.Equal([62L, 62, 62, 1014], Shown(Encoding.UTF8.GetBytes(Lodges(bearer).ToJsonString())));
    }

    [Fact]
    public void AReportsPartIsKeptWithItsStartForThirtyDaysAndAnyOtherValueChangesNothing()
    {
        string? Part(string launch)
        {
            using var con = state.Store.Open();
            return con.Scalar("SELECT part FROM start_parts WHERE account_id = ?1 AND launch = ?2", ACC, launch) as string;
        }
        int Status(string form) => (int)Report(form)["status"]!;
        void Age(string launch, int days)
        {
            using var con = state.Store.Open();
            con.Exec("UPDATE start_parts SET ts = ts - ?1 WHERE launch = ?2", days * 86400L, launch);
        }
        var (first, second) = (Session(L1), Session(L2));

        Assert.Equal(200, Status($"session={first}&ok=1"));  // a launcher without the field
        Assert.Null(Part(L1));
        Assert.Equal(200, Status($"session={first}&ok=1&part=started"));
        Assert.Equal(200, Status($"session={second}&ok=0&part=2"));
        Assert.Equal(("started", "2"), (Part(L1), Part(L2)));

        foreach (var bad in new[] { "", "0", "1", "02", "%2B2", "-2", "%202", "2%20", "2%00", "1.5", "0x2", "4294967296", "00000000002", "%D9%A2", "Started", "other" })
        {
            Assert.Equal(200, Status($"session={first}&ok=1&part={bad}"));
            Assert.Equal("started", Part(L1));
        }
        foreach (var value in new[] { "signature", "expired", "other_exe", "no_memory", "4294967295" })  // the last one stands
        {
            Assert.Equal(200, Status($"session={second}&ok=0&part={value}"));
            Assert.Equal(value, Part(L2));
        }
        Assert.Equal(409, Status($"session={first}&ok=0&part=expired"));  // the species answer is refused as before; the part is no part of it
        Assert.Equal("expired", Part(L1));
        Report($"session={Session(L1, MATE)}&ok=1&part=started");  // another account's token
        Assert.Equal("expired", Part(L1));

        Age(L1, Store.StartPartDays - 1);
        state.Store.PurgeExpired();
        Assert.Equal("expired", Part(L1));
        Age(L1, 1);
        Assert.Equal(200, Status($"session={first}&ok=1&part=started"));  // saying it again adds no days
        state.Store.PurgeExpired();
        Assert.Equal((null, "4294967295"), (Part(L1), Part(L2)));

        state.Store.DeleteAccount(ACC);
        Assert.Null(Part(L2));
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
        Assert.Equal("reindeer mule_deer moose roe_deer", string.Join(" ", without["populations"]!.AsArray().Select(p => (string?)p!["animal"])));
        var session = Session(L1);
        Assert.Equal(State.SpeciesReport.Taken, state.SetSpeciesContent(ACC, session, true));
        Assert.Equal(Same(without), Same(Connect(Session(L2))));  // another launch's game
        Assert.Equal(Same(without), Same(Connect(null)));  // a connect with no session

        var reply = Connect(session);
        Assert.Equal("65 65 65 62", Lists(reply));
        foreach (var list in new[] { reply["ethical"], reply["global"]!["hearing"], reply["global"]!["smell"], reply["global"]!["vision"], reply["skills"]!["tracking"], reply["skills"]!["spotting"] })
        {
            Assert.Equal(65, list!.AsArray().Count);
            Assert.All(new[] { 59, 60, 61, 62 }, i => Assert.Equal(list[18]!.ToJsonString(), list[i]!.ToJsonString()));  // a copy of the base's
            Assert.Equal(list[8]!.ToJsonString(), list[63]!.ToJsonString());  // the moose's own base
            Assert.Equal(list[11]!.ToJsonString(), list[64]!.ToJsonString());  // and the roe deer's
        }
        Assert.Equal("[1,1,1,1,1]", $"[{reply["spawn_licenses"]![18]},{reply["spawn_licenses"]![62]},{reply["spawn_licenses"]![63]},{reply["spawn_licenses"]![64]},{reply["spawn_licenses"]![8]}]");  // licensed as the base is
        Assert.Equal("[2,2,2]", $"[{reply["spawn_licenses"]![59]},{reply["spawn_licenses"]![60]},{reply["spawn_licenses"]![61]}]");  // the ids between: not available
        Assert.Equal((62L, 19.0), (Py.L(reply["species"]![59]!["variant_id"]), Py.D(reply["species"]![59]!["scale_factor"])));  // the species rows are not positional: the copy is added
        Assert.Equal(new[] { (63L, 9.0), (64L, 12.0) }, reply["species"]!.AsArray().Skip(60).Select(r => (Py.L(r!["variant_id"]), Py.D(r["scale_factor"]))));  // the moose's and the roe deer's own base rows
        var ammo = reply["species_ammo"]!.AsArray();
        Assert.Equal(["18", "1", "8", "11", "62", "63", "64"], ammo.Select(a => (string)a!["species_id"]!));
        Assert.Equal(new[] { ammo[0], ammo[2], ammo[3] }.Select(a => a!["ammo"]!.ToJsonString()), ammo.Skip(4).Select(a => a!["ammo"]!.ToJsonString()));
        Assert.Equal("community_62 mule_deer community_63 community_64 event_animal", string.Join(" ", reply["populations"]!.AsArray().Select(p => (string?)p!["animal"])));
        Assert.Equal("reindeer", (string?)reply["populations"]![0]!["density_map"]);  // the density stays the base's
        var swapped = reply["populations"]!.AsArray().Where(p => (string?)p!["animal"] is "community_63" or "community_64").ToArray();  // the moose and the roe deer swap too, both sexes with them
        Assert.Equal(["moose 2/4", "roe_deer 2/4"], swapped.Select(p => $"{p!["density_map"]} {p["groups"]![0]!["males"]}/{p["groups"]![0]!["females"]}"));
    }

    [Fact]
    public void TheConnectAddsTheSpeciesOnlyWhileItsEventIsSentForTheHuntOnAReserveItCovers()
    {
        var session = Session(L1);
        state.SetSpeciesContent(ACC, session, true);
        Assert.Equal("59 59 59 59", Lists(Connect(session, Elsewhere)));  // the event does not cover that reserve
        Assert.Equal("reindeer mule_deer moose roe_deer", string.Join(" ", Connect(session, Elsewhere)["populations"]!.AsArray().Select(p => (string?)p!["animal"])));  // and swaps no population there
        state.Store.SetPlaysEvents(ACC, false);
        Assert.Equal("59 59 59 59", Lists(Connect(session)));  // a player who does not play events
        state.Store.SetPlaysEvents(ACC, true);
        Assert.Equal("65 65 65 62", Lists(Connect(session)));
        at = Event.End.ToUnixTimeSeconds() + 60;  // the event is over
        Assert.Equal("59 59 59 59", Lists(Connect(session)));
        at = Event.End.ToUnixTimeSeconds() - 60;
        Assert.Equal("65 65 65 62", Lists(Connect(session)));
        var failed = Session(L2);  // another launch whose launcher says its game has none
        Assert.Equal(State.SpeciesReport.Taken, state.SetSpeciesContent(ACC, failed, false));
        Assert.Equal("59 59 59 59", Lists(Connect(failed)));
    }

    static string Animals(JsonNode reply) => string.Join(" ", reply["populations"]!.AsArray().Select(p => (string?)p!["animal"]));

    void Disconnect(long account) => state.Disconnect(account, "{}"u8.ToArray());  // the game's own disconnect: the player leaves his session

    [Fact]
    public void EachClientSpeciesIsDrawnOnItsOwnReservesAndOnlyForAGameThatHasTheContent()
    {
        var session = Session(L1);
        state.SetSpeciesContent(ACC, session, true);
        Assert.Equal("community_62 mule_deer community_63 community_64 event_animal", Animals(Connect(session)));  // the event's own reserve
        Assert.Equal(("reindeer mule_deer community_63 roe_deer", "64 64 64 60"), (Animals(Connect(session, Whiterime)), Lists(Connect(session, Whiterime))));  // moose only: no roe deer there
        Assert.Equal("reindeer mule_deer moose community_64", Animals(Connect(session, Hirschfelden)));
        Assert.Equal("reindeer mule_deer moose community_64", Animals(Connect(session, ValDesBois)));
        Assert.Equal("65 65 65 60", Lists(Connect(session, Hirschfelden)));
        Assert.Equal(("reindeer mule_deer moose roe_deer", "59 59 59 59"), (Animals(Connect(session, Redfeather)), Lists(Connect(session, Redfeather))));  // a plain moose
        Assert.Equal("reindeer mule_deer moose roe_deer", Animals(Connect(Session(L2), Whiterime)));  // a launcher that did not report
        Assert.Equal("reindeer mule_deer moose roe_deer", Animals(Connect(null, Whiterime)));
        state.Store.SetPlaysEvents(ACC, false);
        Assert.Equal("reindeer mule_deer moose roe_deer", Animals(Connect(session, Whiterime)));  // a player who does not play events
    }

    [Fact]
    public void AClientSpeciesOffTheEventsReservesLeavesTheHuntsEventEmptyAndItsAmmunitionNormal()
    {
        var session = Session(L1);
        state.SetSpeciesContent(ACC, session, true);
        var reply = Connect(session, Whiterime);
        using var con = state.Store.Open(ACC);
        var row = con.Rows("SELECT event, event_sent FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1").Single();
        Assert.Equal(("", "christmas"), ((string)row[0]!, (string)row[1]!));  // no content decision, the event itself is sent as everywhere
        Assert.Equal(["1008", "1008", "1018"], new[] { reply["ethical"]![8], reply["ethical"]![63], reply["ethical"]![18] }.Select(a => a![0]!.ToString()));  // the moose's own list, the variant's the same: no silver
    }

    [Fact]
    public void WithoutReservesAClientSpeciesFollowsTheEventsReservesAsBefore()
    {
        state = Build(EventFacts(edit: s => { s["63"]!.AsObject().Remove("reserves"); s["64"]!.AsObject().Remove("reserves"); }), Db, fresh: false);
        var session = Session(L1);
        state.SetSpeciesContent(ACC, session, true);
        Assert.Equal("community_62 mule_deer community_63 community_64 event_animal", Animals(Connect(session)));
        foreach (var start in new[] { Whiterime, Hirschfelden, Redfeather, Elsewhere })
            Assert.Equal("reindeer mule_deer moose roe_deer", Animals(Connect(session, start)));
        Assert.Null(Join(Host(Whiterime, reported: true), Whiterime));
    }

    [Fact]
    public void AGuestWithoutTheContentCannotJoinAHostWhoseHuntHasAClientSpeciesOffTheEventsReserves()
    {
        Assert.Equal("content_missing", Join(Host(Whiterime, reported: true), Whiterime));
        Assert.Equal("content_missing", Join(hostNetwork, Whiterime, "&species_content=0"));
        Assert.Null(Join(hostNetwork, Whiterime, "&species_content=1"));
        Disconnect(ACC);
        Disconnect(MATE);
        Assert.Equal("content_missing", Join(Host(Hirschfelden, reported: true), Hirschfelden));
        Disconnect(ACC);
        Disconnect(MATE);
        Assert.Null(Join(Host(Redfeather, reported: true), Redfeather));  // no client species there
    }

    [Fact]
    public void TheFactsRefuseAClientSpeciesReserveWhereItsBaseSpeciesDoesNotLiveOrIsListedTwice()
    {
        static void Rejects(string reserves) =>
            Assert.Contains("client_species.64.reserves", Assert.Throws<InvalidDataException>(() => EventFacts(edit: s => s["64"]!["reserves"] = JsonNode.Parse(reserves))).Message);
        Rejects("[3]");  // moose, no roe deer
        Rejects("[4, 4]");
        Rejects("[99]");
        Rejects("[]");
        Rejects("[-1]");
        Rejects("\"5\"");
        var shipped = EventFacts().ClientSpecies;  // the game's reserve numbers (catalogue id minus 1)
        Assert.Equal("5,9 4,5,7 -", string.Join(" ", new[] { 63, 64, 62 }.Select(id => shipped[id].Reserves is { } r ? string.Join(",", r) : "-")));
    }

    string hostSession = "";  // the session token of the last host
    long hostNetwork;  // the network id of the last host

    /// <summary>ACC hosts a game at <paramref name="start"/> (its game reported when <paramref name="reported"/>); the network id.</summary>
    long Host(string start, bool reported, string? launch = null, int version = 0)
    {
        var session = hostSession = Session(launch ?? L1);
        if (reported) state.SetSpeciesContent(ACC, session, true, new(version, ""));
        state.HostGame(ACC, session, Encoding.UTF8.GetBytes($"{start}&name=Camp&max_players=3"));
        state.ConnectReply(ACC, session, "203.0.113.1");  // the host's game connects: the hosted session records whether it got the event's content
        state.HeartbeatReply(ACC, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        return hostNetwork = (long)Reply(state.NetworkListReply())[0]!["id"]!;
    }

    string? Join(long network, string start, string extra = "") =>
        state.JoinGame(MATE, Encoding.UTF8.GetBytes($"{start}&network_id={network}&loadout_id=0{extra}")).Error;

    [Fact]
    public void AJoinerWhoseLauncherLacksTheSpeciesFixesIsRefusedByAHostWhoseGameHasThem()
    {
        var game = Host(Camp, reported: true);
        Assert.Equal("content_missing", Join(game, Camp));
        Assert.Equal("content_missing", Join(game, Camp, "&species_content=0"));
        Assert.Null(Join(game, Camp, "&species_content=1"));  // a launcher that applies them
    }

    [Fact]
    public void AHostWhoStartedAgainWithoutTheFixesIsNoHostWithTheSpeciesAndTheLaunchesNeverShareAReport()
    {
        Assert.Equal("content_missing", Join(Host(Camp, reported: true), Camp));
        Disconnect(ACC);
        Disconnect(MATE);
        Assert.Null(Join(Host(Camp, reported: false, launch: L2), Camp));  // the report was of the launch before
        MountLodge();
        var session = Session(L1);  // the viewer's game, too, is the launch it was reported for, whatever he starts after
        Assert.Equal(State.SpeciesReport.Taken, state.SetSpeciesContent(ACC, session, true));
        Assert.True(state.HasSpeciesContent(ACC, L1));
        Assert.False(state.HasSpeciesContent(ACC, L2));
        Assert.Equal([62L, 62, 62, 1014], Shown(Encoding.UTF8.GetBytes(Lodges(bearer).ToJsonString())));  // the reported launch
        Assert.Equal("59 59 59 59", Lists(Connect(Session(L2))));
        Assert.Equal([18L, 18, 18, 14], Shown(Encoding.UTF8.GetBytes(Lodges(state.Store.CreateToken(ACC, launch: L2)).ToJsonString())));
    }

    [Fact]
    public void AnyJoinerMayJoinAHostWhoseGameHasNoSpeciesOrAHuntThatSendsNone()
    {
        Assert.Null(Join(Host(Camp, reported: false), Camp));  // the host's game was not reported
        Disconnect(ACC);
        Disconnect(MATE);
        Assert.Null(Join(Host(Together, reported: true), Together));  // a reserve the event does not cover
        Disconnect(ACC);
        Disconnect(MATE);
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

    // a later content package, version 17: a new moose variant (63) and a new reindeer coat (84). 62, 64 and the other coats are in the content of today, which needs no version
    static void Later(JsonObject coats) => coats["18"]!["min_content_version"]!["84"] = 17;

    static Facts LaterPackage() => EventFacts(edit: s => s["63"]!["min_content_version"] = 17, coats: Later);

    [Theory]
    [InlineData(true, 16, "community_62 mule_deer moose community_64 event_animal", "65 65 65 61")]  // old
    [InlineData(true, 17, "community_62 mule_deer community_63 community_64 event_animal", "65 65 65 62")]  // current
    [InlineData(false, 0, "reindeer mule_deer moose roe_deer", "59 59 59 59")]  // missing
    [InlineData(true, 0, "community_62 mule_deer moose community_64 event_animal", "65 65 65 61")]  // no version reported (no launcher up to 0.82 reports one)
    public void AHuntIsNotSentASpeciesOfAContentItsGameDoesNotHave(bool content, int version, string animals, string lists)
    {
        state = Build(LaterPackage(), Db, fresh: false);
        var session = Session(L1);
        state.SetSpeciesContent(ACC, session, content, new(version, ""));
        var reply = Connect(session);
        Assert.Equal((animals, lists), (Animals(reply), Lists(reply)));
    }

    [Theory]
    [InlineData("&species_content=1&content_version=16", "content_missing")]
    [InlineData("&species_content=1&content_version=17", null)]
    [InlineData("&species_content=0", "content_missing")]
    [InlineData("&species_content=1", "content_missing")]  // no version reported
    public void AHostWhoseHuntHasContentOfALaterPackageRefusesAGuestWithoutIt(string guest, string? refused)
    {
        state = Build(LaterPackage(), Db, fresh: false);
        Assert.Equal(refused, Join(Host(Camp, reported: true, version: 17), Camp, guest));
    }

    [Theory]
    [InlineData(16)]
    [InlineData(0)]  // no version reported
    public void AHostWithoutTheLaterPackageTakesAnyGuestWithContentAndSendsHimNoMoreThanItHas(int version)
    {
        state = Build(LaterPackage(), Db, fresh: false);
        var game = Host(Camp, reported: true, version: version);
        var (error, session) = state.JoinGame(MATE, Encoding.UTF8.GetBytes($"{Camp}&network_id={game}&loadout_id=0&species_content=1"));
        Assert.Null(error);
        state.Store.SetLaunch(session!, L2);  // the guest's own game has the later package
        state.SetSpeciesContent(MATE, session!, true, new(17, ""));
        Assert.Equal("community_62 mule_deer moose community_64 event_animal", Animals(Reply(state.ConnectReply(MATE, session, "203.0.113.2"))));
    }

    [Fact]
    public void AGuestOfAHostWhoseGameLacksTheContentIsSentNoEventAnimalWhateverVersionTheHostReports()
    {
        state = Build(EventFacts(), Db, fresh: false);
        var session = Session(L1);
        state.SetSpeciesContent(ACC, session, false, new(16, ""));
        state.HostGame(ACC, session, Encoding.UTF8.GetBytes($"{Whiterime}&name=Camp&max_players=3"));
        var hosted = Animals(Reply(state.ConnectReply(ACC, session, "203.0.113.1")));
        state.HeartbeatReply(ACC, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        Assert.Equal(hosted, Animals(Reconnect(JoinedTo((long)Reply(state.NetworkListReply())[0]!["id"]!, true), MATE)));
    }

    [Fact]
    public void AGuestWhoLacksOnlyACoatJoinsAndIsSentTheHostsAnimals()
    {
        state = Build(EventFacts(), Db, fresh: false);
        var session = Session(L1);
        state.SetSpeciesContent(ACC, session, true, new(14, ""));
        state.HostGame(ACC, session, Encoding.UTF8.GetBytes($"{Camp}&name=Camp&max_players=3"));
        var hosted = Animals(Reply(state.ConnectReply(ACC, session, "203.0.113.1")));
        state.HeartbeatReply(ACC, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        var game = (long)Reply(state.NetworkListReply())[0]!["id"]!;
        var (error, guest) = state.JoinGame(MATE, Encoding.UTF8.GetBytes($"{Camp}&network_id={game}&loadout_id=0&species_content=1&content_version=11"));
        Assert.Null(error);
        state.Store.SetLaunch(guest!, L2);
        state.SetSpeciesContent(MATE, guest!, true, new(11, ""));
        Assert.False(state.RefuseUnreportedJoin(MATE, guest));
        Assert.Equal(hosted, Animals(Reply(state.ConnectReply(MATE, guest, "203.0.113.2"))));
    }

    [Theory]
    [InlineData(true, 16, "3:62 4:62", "3 4")]  // old
    [InlineData(true, 17, "1:63 2:62 3:62 4:62", "1 2 3 4")]  // current
    [InlineData(false, 0, "1:8 2:18 3:18 4:18", "1 2 3 4")]  // missing
    [InlineData(true, 0, "3:62 4:62", "3 4")]  // no version reported
    public void AMountOfALaterPackageIsLeftOutOfTheLodgeAndStaysStored(bool content, int reported, string shown, string placeable)
    {
        state = Build(LaterPackage(), Db, fresh: false);
        state.SetSpeciesContent(ACC, Session(L1), content, new(reported, ""));
        var version = state.ContentVersionOf(ACC, L1);  // what the replies and saves of that game go by
        Kill(ACC, 1, 63, 0);
        Kill(ACC, 2, 18, 84);
        Kill(ACC, 3, 18, 83);
        Kill(ACC, 4, 62, 0);
        using (var con = state.Store.Open(ACC))
            con.Exec("UPDATE harvests SET body = json_set(body, '$.taxidermized', json('true')) WHERE account_id = $a");  // in the editor's placing list
        Assert.Equal(placeable, string.Join(" ", Reply(state.TrophiesReply(ACC, content, version)).AsArray().Select(t => Py.L(t!["id"])).Order()));  // before they are mounted
        var slots = string.Join(",", Enumerable.Range(1, 4).Select(k => $$"""{"slot_id": {{k}}, "trophy_id": {{k}}, "pose_id": 1}"""));
        using (var con = state.Store.Open(ACC))
            PlayerRows.AddLodge(con, "/game/user/lodges", "7", O($$"""{"id": 7, "name": "seven", "animal_slots": [{{slots}}], "weapon_slots": []}"""));
        JsonArray Sent() => Reply(state.LodgesReply(ACC, content: content, contentVersion: version))[0]!["animal_slots"]!.AsArray();
        Assert.Equal(shown, string.Join(" ", Sent().Select(s => $"{s!["slot_id"]}:{s["trophy_details"]!["species"]}")));
        var back = Encoding.UTF8.GetBytes($$"""{"animal_slots": {{Sent().ToJsonString()}}}""");
        foreach (var save in new[] { state.SaveLodgeOfGame(ACC, 7, back, version), state.SaveLodge(ACC, 7, back, version) })
            Assert.Equal(200, save);
        Assert.Equal([1L, 2, 3, 4], Reply(state.LodgesReply(ACC, content: true, contentVersion: 17))[0]!["animal_slots"]!.AsArray().Select(s => Py.L(s!["trophy_id"])).Order());
    }

    [Theory]
    [InlineData("&species_content=1&content_version=3", "content_missing")]  // an older version: without the event moose and roe deer
    [InlineData("&species_content=1&content_version=10", "content_missing")]
    [InlineData("&species_content=1&content_version=11", null)]  // the event animals, not the coats 95 to 111
    [InlineData("&species_content=1&content_version=14", null)]
    [InlineData("&species_content=1", null)]  // no version reported: today's content
    public void AHostWithTodaysContentRefusesAGuestWhoseVersionLacksAnAnimalOfTheHunt(string guest, string? refused) =>
        Assert.Equal(refused, Join(Host(Camp, reported: true, version: 14), Camp, guest));

    /// <summary>The numbers of today's content change nothing for a game that reports no version: what it is sent is what a server without any number sends it.</summary>
    [Fact]
    public void WithTodaysContentAndNoReportedVersionTheNumbersChangeNothing()
    {
        static void Strip(JsonObject entries) { foreach (var (_, e) in entries) e!.AsObject().Remove("min_content_version"); }
        string Dump(Facts facts, string db)
        {
            state = Build(facts, db);
            var session = Session(L1);
            state.SetSpeciesContent(ACC, session, true);
            var replies = new[] { Camp, Whiterime, Hirschfelden, ValDesBois, Redfeather, Elsewhere, Together }.Select(start => Same(Connect(session, start))).ToList();
            var coats = facts.ClientSpecies.Count > 0 ? new[] { (62, 0), (63, 92), (64, 94), (18, 90), (18, 97), (14, 108), (49, 111) } : [];
            var id = 0;
            foreach (var (species, coat) in coats)
                Kill(ACC, ++id, species, coat);
            using (var con = state.Store.Open(ACC))
                PlayerRows.AddLodge(con, "/game/user/lodges", "7", O($$"""{"id": 7, "name": "seven", "animal_slots": [{{string.Join(",", Enumerable.Range(1, id).Select(k => $$"""{"slot_id": {{k}}, "trophy_id": {{k}}, "pose_id": 1}"""))}}], "weapon_slots": []}"""));
            // a harvest is stamped with the wall clock, not the state's, and the two builds may fall in two seconds
            replies.Add(System.Text.RegularExpressions.Regex.Replace(Encoding.UTF8.GetString(state.LodgesReply(ACC, content: true, contentVersion: state.ContentVersionOf(ACC, L1))), "\"timestamp\": ?\"[^\"]*\"", ""));
            state.HostGame(ACC, session, Encoding.UTF8.GetBytes($"{Camp}&name=Camp&max_players=3"));
            state.ConnectReply(ACC, session, "203.0.113.1");
            state.HeartbeatReply(ACC, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
            var game = (long)Reply(state.NetworkListReply())[0]!["id"]!;
            replies.Add(Join(game, Camp, "&species_content=1") ?? "joined");
            return string.Join("\n", replies);
        }
        var numbered = Dump(EventFacts(), Path.Combine(tmp, "numbered.db"));
        var plain = Dump(EventFacts(edit: Strip, coats: Strip), Path.Combine(tmp, "plain.db"));
        Assert.Equal(plain, numbered);
    }

    [Theory]
    [InlineData("""{"85x": 17}""")]
    [InlineData("""{"1": 17}""")]  // not a coat of the entry
    [InlineData("""{"84": 0}""")]
    public void TheFactsRefuseAContentVersionOfNoCoatOrNoVersion(string needed) =>
        Assert.Contains("content_coats.18.min_content_version", Assert.Throws<InvalidDataException>(() => EventFacts(coats: c => c["18"]!["min_content_version"] = JsonNode.Parse(needed))).Message);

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
        Assert.Equal("reindeer mule_deer moose roe_deer", Animals(Connect(null)));  // the reserve's own animals, none of the event's
        Assert.Equal("reindeer mule_deer moose roe_deer", Animals(Connect(session)));  // not reported
        state.SetSpeciesContent(ACC, session, true);
        Assert.Equal("reindeer mule_deer moose roe_deer", Animals(Connect(Session(L2))));  // another launch
        Assert.Equal("community_62 mule_deer community_63 community_64 event_animal", Animals(Connect(session)));
        var failed = Session(L2);
        state.SetSpeciesContent(ACC, failed, false);
        Assert.Equal("reindeer mule_deer moose roe_deer", Animals(Connect(failed)));
        Assert.NotNull(Connect(session)["ingame_event"]);  // the event itself goes to the game that has the content
    }

    [Fact]
    public void AHuntWithoutTheContentOnTheEventsReserveGetsNoEventAtAll()
    {
        var silent = Session(L1);
        Assert.Null(Connect(silent)["ingame_event"]);  // no report: the game keeps its own built-in Christmas settings off
        Assert.Equal("59 59 59 59", Lists(Reconnect(silent)));
        state.SetSpeciesContent(ACC, silent, true);  // the report comes late: the hunt stays as it was decided
        Assert.Null(Reconnect(silent)["ingame_event"]);
        var failed = Session(L2);
        state.SetSpeciesContent(ACC, failed, false);
        Assert.Null(Connect(failed)["ingame_event"]);
        Assert.Null(Connect(null)["ingame_event"]);  // a connect with no session has no report either

        var content = Session(Store.NewLaunch());
        state.SetSpeciesContent(ACC, content, true);
        Assert.Equal("christmas", (string?)Connect(content)["ingame_event"]!["name"]);  // a game that has it: the event and its content
        Assert.Equal("65 65 65 62", Lists(Reconnect(content)));

        Assert.NotNull(Connect(Session(Store.NewLaunch()), Elsewhere)["ingame_event"]);  // a reserve the event's content is not for: the event (presents) still runs
    }

    [Fact]
    public void AGameWithoutTheContentKeepsTheEventOnTheReservesWhereOnlyAClientSpeciesIsDrawn()
    {
        foreach (var start in new[] { Hirschfelden, ValDesBois, Whiterime })  // 64 on 4 and 7, 63 on 9: the event does not run there, so no red nose either
            Assert.Equal("christmas", (string?)Connect(Session(Store.NewLaunch()), start)["ingame_event"]!["name"]);
    }

    /// <summary>The server started again on the same database: a new <see cref="State"/> (its start's purge included) behind a new listener.</summary>
    async Task Restart()
    {
        await server.DisposeAsync();
        state = Build(EventFacts(), Db, fresh: false);
        server = await Loopback.StartAsync(new Game(Cfg, state, tmp), tmp);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task AServerRestartKeepsWhatALaunchReported(bool? ok)
    {
        MountLodge();
        if (ok is { } said) state.SetSpeciesContent(ACC, Session(L1), said);
        await Restart();
        long[] plain = [18, 18, 18, 14], content = [62, 62, 62, 1014];
        Assert.Equal(ok == true ? content : plain, Shown(Encoding.UTF8.GetBytes(Lodges(bearer).ToJsonString())));
        Assert.Equal(ok == true, state.AccountHasSpeciesContent(ACC));  // the daily mission's pick and a host's event
        Assert.Equal(plain, Shown(Encoding.UTF8.GetBytes(Lodges(Session(L2)).ToJsonString())));  // another launch of the account inherits nothing
        if (ok is { } first)  // the first answer still stands
            Assert.Equal(State.SpeciesReport.Exists, state.SetSpeciesContent(ACC, Session(L1), !first));
        Assert.Equal(ok == true, Connect(Session(L1))["ingame_event"] is not null);
    }

    [Fact]
    public void AReportMovesWithItsAccountAndGoesWithIt()
    {
        long Parts()
        {
            using var con = state.Store.Open();
            return (long)con.Scalar("SELECT COUNT(*) FROM start_parts WHERE account_id = 99")!;
        }
        state.SetSpeciesContent(ACC, Session(L1), true, part: "started");
        using (var con = state.Store.Open(ACC))
        {
            con.Begin();
            Restorer.Adopt(con, ACC, 99);  // a restore gives the account another user id
            con.Commit();
        }
        Assert.True(state.HasSpeciesContent(99, L1));
        Assert.Equal(1L, Parts());
        state.Store.DeleteAccount(99);
        Assert.False(state.HasSpeciesContent(99, L1));
        Assert.Equal(0L, Parts());
    }

    [Fact]
    public async Task AnOlderLaunchsReportNeverSpeaksForALaterStartWithoutTheContent()
    {
        state.SetSpeciesContent(ACC, Session(L1), true);
        var later = Session(L2);  // the next start reports nothing: the content was withdrawn, or it is a second PC without it
        await Restart();
        Assert.True(state.HasSpeciesContent(ACC, L1));  // the older game, if it still runs, keeps its own
        Assert.False(state.AccountHasSpeciesContent(ACC));
        state.HostGame(ACC, later, Encoding.UTF8.GetBytes($"{Camp}&name=Camp&max_players=3"));  // hosted from the later start, whose game has not connected yet
        state.HeartbeatReply(ACC, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        var list = Reply(state.NetworkListReply(MATE, website: true))[0]!;
        Assert.Null(list["event"]);  // as the host's own connect will decide
        Assert.False((bool)list["event_differs"]!);
    }

    [Fact]
    public void ALaunchWithNoLiveTokenSpeaksForTheAccountNoMore()
    {
        state.SetSpeciesContent(ACC, Session(L2), true);  // begun after L1, which reported nothing
        Assert.True(state.AccountHasSpeciesContent(ACC));
        using (var con = state.Store.Open())
            con.Exec("UPDATE tokens SET expires_ts = 1 WHERE launch = ?", L2);  // ended, not yet purged
        Assert.False(state.AccountHasSpeciesContent(ACC));
    }

    [Fact]
    public void ALaunchMadeBeforeTheReportsWereKeptKeepsItsEventUnlessItReportedNone()
    {
        var (old, failed) = (Session(L2), Session(L1));
        state.SetSpeciesContent(ACC, failed, false);
        using (var con = state.Store.Open())
            con.Exec("UPDATE tokens SET created_ts = created_ts - 86400");  // launches from before the database kept reports
        Assert.Equal("christmas", (string?)Connect(old)["ingame_event"]!["name"]);
        Assert.Null(Connect(failed)["ingame_event"]);  // its report says no: never guessed from the launch's age
        Assert.Null(Connect(Session(Store.NewLaunch()))["ingame_event"]);  // a later launch without a report is plain
    }

    [Fact]
    public async Task AReportGoesWithItsLaunchAndAnOlderDatabaseGetsTheTable()
    {
        using (var con = state.Store.Open())
        {
            con.Script("DROP TABLE species_reports");  // a database of an older server
            con.Exec("DELETE FROM schema_marks WHERE version = 2138");
        }
        await Restart();
        state.SetSpeciesContent(ACC, Session(L1), true);
        var ended = Session(L2);
        state.SetSpeciesContent(ACC, ended, true);
        using (var con = state.Store.Open())
        {
            con.Exec("UPDATE schema_marks SET ts = 1 WHERE version = 2138");
            con.Exec("UPDATE tokens SET expires_ts = 0 WHERE launch = ?", L2);
        }
        await Restart();
        Assert.True(state.HasSpeciesContent(ACC, L1));
        Assert.False(state.HasSpeciesContent(ACC, L2));  // its last token ended, so did its report
        using var after = state.Store.Open();
        Assert.Equal(1L, after.Scalar("SELECT ts FROM schema_marks WHERE version = 2138"));  // written once
    }

    [Fact]
    public void TheGamesListNamesTheHostsEventAndWhetherTheCallersOwnWouldDiffer()
    {
        var game = Host(Camp, reported: false);
        Assert.Null(Reply(state.NetworkListReply(MATE, website: true))[0]!["event"]);
        Assert.False((bool)Reply(state.NetworkListReply(MATE, website: true))[0]!["event_differs"]!);  // the caller has no content either: plain for him too
        state.SetSpeciesContent(MATE, Session(L2, MATE), true);
        Assert.True((bool)Reply(state.NetworkListReply(MATE, website: true))[0]!["event_differs"]!);
        Disconnect(ACC);
        Host(Camp, reported: true);
        var list = Reply(state.NetworkListReply(MATE, website: true))[0]!;
        Assert.Equal("christmas", (string?)list["event"]);
        Assert.False((bool)list["event_differs"]!);
    }

    // #2019: a reserve where only a client species is drawn is an event reserve for the games list, for a game with the content; one that is neither covered nor drawn is not
    [Theory]
    [InlineData(Whiterime, true, "christmas")]  // the moose is drawn there
    [InlineData(Whiterime, false, null)]        // the host's game lacks the content: nothing is drawn, a plain game
    [InlineData(Redfeather, true, null)]        // neither covered nor drawn (a moose reserve, but not one of the event's)
    public void TheGamesListNamesTheEventWhereAClientSpeciesIsDrawn(string start, bool reported, string? expected)
    {
        state.SetSpeciesContent(MATE, Session(L2, MATE), true);
        Host(start, reported);
        (string?, bool) Listed()
        {
            var list = Reply(state.NetworkListReply(MATE, website: true))[0]!;
            return ((string?)list["event"], (bool)list["event_differs"]!);
        }
        Assert.Equal((expected, expected is null && !reported), Listed());  // a caller who plays and has the content: his own hunt on Whiterime would have the moose
        state.Store.SetPlaysEvents(MATE, false);
        Assert.Equal((expected, expected is not null), Listed());  // opted out, with the content: told the game differs
    }

    // #2019: every reserve the event window names for an animal is an event reserve (covered or drawn), and the animal really is there: its species (a client species' base) lives on the reserve, and a client species is drawn there
    [Fact]
    public void EveryReserveTheEventWindowNamesForAnAnimalIsMarkedAndHoldsThatAnimal()
    {
        var root = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json")))!;
        state = Build(Facts.Load(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json")), Path.Combine(tmp, "shipped.db"));
        var status = state.EventStatus(ACC)["event"]!;
        long[] covered = [.. status["reserves"]!.AsArray().Select(Py.L)], drawn = [.. status["drawn_reserves"]!.AsArray().Select(Py.L)];
        Assert.Equal([4L, 7, 8, 9], drawn);  // 8, Bushrangers Run: the Christmas foxes, a normal species with the event's coats
        foreach (var card in root["events"]!["christmas"]!["animals"]!.AsArray())
        {
            var variant = root["client_species"]![Py.L(card!["species"]).ToString()];
            var species = Py.L(variant?["base"] ?? card["species"]);
            foreach (var reserve in card["reserves"]!.AsArray().Select(Py.L))
            {
                Assert.Contains(reserve, covered.Concat(drawn));
                Assert.Contains(species, root["reserves"]!.AsArray().Single(r => Py.L(r!["id"]) == reserve + 1)!["species"]!.AsArray().Select(Py.L));
                if (variant is not null)
                    Assert.Contains(reserve, variant["reserves"] is JsonArray own ? own.Select(Py.L) : covered);
            }
        }
    }

    [Fact]
    public async Task TheGamesListAndTheEventStatusOverHttpNameTheDrawnReserves()
    {
        Host(Whiterime, reported: true);
        state.SetSpeciesContent(MATE, Session(L2, MATE), true);
        state.Store.SetPlaysEvents(MATE, false);
        async Task<JsonNode> Get(string path) => JsonNode.Parse((await server.SendAsync("GET", "web.test", path, [("Cookie", "hr_session=" + state.Store.CreateWebSession(MATE, TimeSpan.FromHours(1)))])).Body)!;
        var list = (await Get("/catalog/games"))[0]!;
        Assert.Equal(("christmas", true), ((string?)list["event"], (bool)list["event_differs"]!));
        var running = (await Get("/account/events"))["event"]!;
        Assert.Equal("[5]", running["reserves"]!.ToJsonString());  // the event's own: the start hours stay on these
        Assert.Equal("[4,7,9]", running["drawn_reserves"]!.ToJsonString());
    }

    [Fact]
    public void AGameHostedWithoutTheContentIsOnePlainGameForAJoinerWhoHasIt()
    {
        var game = Host(Camp, reported: false);
        Assert.Null(Reconnect(hostSession)["ingame_event"]);
        var joined = JoinedTo(game, true);  // declared and reported content, joining a plain host
        Assert.False(state.RefuseUnreportedJoin(MATE, joined));
        var reply = Reconnect(joined, MATE);
        Assert.Null(reply["ingame_event"]);  // the host's decision: the joiner is in the host's game, not in an event of his own
        Assert.Equal("59 59 59 59", Lists(reply));

        Disconnect(ACC);
        Disconnect(MATE);
        game = Host(Camp, reported: true);  // the other way: the host's game has it
        var withContent = Reconnect(JoinedTo(game, true), MATE);
        Assert.Equal("christmas", (string?)withContent["ingame_event"]!["name"]);
        Assert.Equal("content_missing", Join(game, Camp));  // a joiner who declares none is refused, as before
    }

    [Fact]
    public void AJoinerWithoutTheContentIsRefusedByAHostWhoseGameGotCoatsAlone()
    {
        state = Build(EventFacts(species: false), Path.Combine(tmp, "coats.db"));
        var game = Host(Camp, reported: true);
        Assert.Equal("content_missing", Join(game, Camp));
        Assert.Null(Join(game, Camp, "&species_content=1"));
        Disconnect(ACC);
        Disconnect(MATE);
        Assert.Null(Join(Host(Camp, reported: false, launch: L2), Camp));  // the host's game has none
    }

    [Fact]
    public void AJoinersOtherRefusalsKeepTheirOwnReasonWhateverItsLauncherSends()
    {
        var game = Host(Camp, reported: true);
        Assert.Equal("own_game", state.JoinGame(ACC, Encoding.UTF8.GetBytes($"{Camp}&network_id={game}&loadout_id=0")).Error);  // the host's own game
        Assert.Equal("content_missing", Join(game, Camp));
    }

    /// <summary>The joiner's launch joins a game whose host's game got the content, declaring it; its session token, which belongs to the launch (as `/auth/launch` makes it), and then the launcher's report of it (`ok`; none: null).</summary>
    string Joined(bool? ok) => JoinedTo(Host(Camp, reported: true), ok);

    string JoinedTo(long game, bool? ok)
    {
        var join = state.JoinGame(MATE, Encoding.UTF8.GetBytes($"{Camp}&network_id={game}&loadout_id=0&species_content=1"), null, new Store.Credential(false, Store.Hash(Session(L2, MATE))));
        Assert.Null(join.Error);
        state.Store.SetLaunch(join.Session!, Store.NewLaunch());  // each join is a launch of its own: a launch reports once
        if (ok is { } o) Assert.Equal(State.SpeciesReport.Taken, state.SetSpeciesContent(MATE, join.Session!, o));  // after the join, with the join's own session
        return join.Session!;
    }

    [Fact]
    public void AJoinerWhoDeclaredTheContentIsKeptOnlyWhileItsLauncherReportsItAtTheConnect()
    {
        var reported = Joined(true);
        Assert.False(state.RefuseUnreportedJoin(MATE, reported));  // declared and reported: its connect goes on
        Disconnect(ACC);
        Disconnect(MATE);
        var failed = Joined(false);
        Assert.True(state.RefuseUnreportedJoin(MATE, failed));  // its fixes failed
        Assert.Null(state.Store.ResolveToken(failed));  // the session token ended, and the player left the game
        Disconnect(ACC);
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

    /// <summary>The page's join of the launcher (`POST /auth/launch`, `mp=join`) of a game whose host's launcher reported (<paramref name="hostReported"/>) or not, with <paramref name="extra"/> in its form.</summary>
    Reply PageJoinReply(string extra, bool hostReported = true)
    {
        var cookie = $"{SignIn.SessionCookie}={state.Store.CreateWebSession(MATE, TimeSpan.FromHours(1))}";
        return server.SendAsync("POST", "web.test", "/auth/launch", [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "XMLHttpRequest"), ("Cookie", cookie)],
            Encoding.UTF8.GetBytes($"mp=join&network_id={Host(Camp, reported: hostReported, launch: hostReported ? null : L2)}&lodge=500&loadout=0{extra}")).Result;
    }

    /// <summary>settings.json `closed_value_file` (ClosedValueTests): with no value for the closed part a joining player counts as without content before the join is decided.</summary>
    [Fact]
    public void AJoinWithoutAValueForTheClosedPartCountsAsWithoutContent()
    {
        var file = Path.Combine(tmp, "closed.bin");
        state.ClosedValue.Source = file;
        const string Declares = "&species_content=1&content_version=20&closed_value=1";

        var refused = PageJoinReply(Declares);
        Assert.Equal((400, "content_missing"), (refused.Status, (string)JsonNode.Parse(refused.Body)!["error"]!));
        Assert.Empty(ClosedCounts.NoValueDays(state.Store));  // a refused join is not counted
        Disconnect(ACC);
        var without = PageJoinReply(Declares, hostReported: false);  // a host whose game has no content takes him
        Assert.Equal(200, without.Status);
        Assert.Null(JsonNode.Parse(without.Body)!["closed"]);
        Assert.Equal(1, Assert.Single(ClosedCounts.NoValueDays(state.Store)).Launches);
        Disconnect(ACC);
        Disconnect(MATE);

        File.WriteAllBytes(file, System.Security.Cryptography.RandomNumberGenerator.GetBytes(1000));
        state.ClosedValue.Look(_ => { }, null);
        var joined = PageJoinReply(Declares);
        Assert.Equal(200, joined.Status);
        Assert.NotNull(JsonNode.Parse(joined.Body)!["closed"]);
    }

    /// <summary>The page's join with `species_content` 1, then, with `report`, the launcher's report of the session; the session token of the reply.</summary>
    string PageJoin(string? report)
    {
        var reply = PageJoinReply("&species_content=1");
        Assert.Equal(200, reply.Status);
        Assert.Equal(true, (bool)JsonNode.Parse(reply.Body)!["host_content"]!);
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

    [Fact]
    public void ThePageJoinSaysWhetherTheHostGotTheContentAndRefusesALauncherThatDidNotDeclareIt()
    {
        var refused = PageJoinReply("");
        Assert.Equal((400, "content_missing"), (refused.Status, (string)JsonNode.Parse(refused.Body)!["error"]!));  // a current launcher without the content: not "too old"
        Disconnect(ACC);
        var plain = PageJoinReply("", hostReported: false);
        Assert.Equal((200, ""), (plain.Status, plain.Status == 200 ? "" : Encoding.UTF8.GetString(plain.Body)));
        Assert.Equal(false, (bool)JsonNode.Parse(plain.Body)!["host_content"]!);  // the host's game has none: the launcher need not stop its game for a failed report
    }

    [Fact]
    public void ARestartKeepsWhatTheHostedSessionGotAndTheGuestsThatDeclared()
    {
        var file = Path.Combine(tmp, "games.json");
        state.KeepGames(file);
        var game = Host(Camp, reported: true);
        var declared = JoinedTo(game, null);  // declared at join, no report yet
        state = Build(EventFacts(), Db, fresh: false);  // the server starts again on the same database: the session comes back from the file
        state.KeepGames(file);
        Assert.True(state.RefuseUnreportedJoin(MATE, declared));  // the guest that declared before the restart still needs its report at the connect
        Assert.Equal("content_missing", Join(game, Camp));  // a running content host is no host for an unpatched game after the restart either
        Assert.Null(Join(game, Camp, "&species_content=1"));
    }

    [Fact]
    public void AGuestThatReportedIsNotDroppedByAConnectAfterARestart()
    {
        var file = Path.Combine(tmp, "games.json");
        state.KeepGames(file);
        var joined = JoinedTo(Host(Camp, reported: true), true);
        state = Build(EventFacts(), Db, fresh: false);
        state.KeepGames(file);
        Assert.False(state.RefuseUnreportedJoin(MATE, joined));
    }

    [Fact]
    public void ASessionSavedWithoutANumberCountsAsTodaysContentForNewAndReconnectingGuests()
    {
        var file = Path.Combine(tmp, "games.json");
        state.KeepGames(file);
        var game = Host(Camp, reported: true);
        var before = JoinedTo(game, true);
        var saved = JsonNode.Parse(File.ReadAllText(file))!;
        saved[0]!["addon_version"] = 0;  // as a server without the event content numbers wrote it
        saved[0]!.AsObject().Remove("host_version");
        File.WriteAllText(file, saved.ToJsonString());
        state = Build(EventFacts(), Db, fresh: false);
        state.KeepGames(file);
        Assert.Equal("content_missing", Join(game, Camp, "&species_content=1&content_version=3"));
        Assert.False(state.RefuseUnreportedJoin(MATE, before));
        Assert.Contains("community_63", Animals(Reconnect(before, MATE)));
        Disconnect(MATE);
        Assert.Contains("community_63", Animals(Reconnect(JoinedTo(game, true), MATE)));
    }

    [Fact]
    public void AReportOfOneLaunchNeverChangesAnother()
    {
        var (a, b) = (Session(L1), Session(L2));
        Assert.Equal(State.SpeciesReport.Taken, state.SetSpeciesContent(ACC, a, false));  // the older start's failure
        Assert.Equal(State.SpeciesReport.Taken, state.SetSpeciesContent(ACC, b, true));
        Assert.True(state.HasSpeciesContent(ACC, L2));
        Assert.False(state.HasSpeciesContent(ACC, L1));
        Assert.Equal(State.SpeciesReport.Exists, state.SetSpeciesContent(ACC, a, true));  // and its late success: the first answer of a launch stands
        Assert.True(state.HasSpeciesContent(ACC, L2));
        MountLodge();
        Assert.Equal([62L, 62, 62, 1014], Shown(Encoding.UTF8.GetBytes(Lodges(b).ToJsonString())));  // B keeps its lodge models
        Assert.Contains("community_62", string.Join(" ", Connect(b)["populations"]!.AsArray().Select(p => (string?)p!["animal"])));  // and its connect
    }

    [Fact]
    public void AStaleRefusalNeverRemovesTheSessionThatReplacedIt()
    {
        var stale = Joined(null);
        var current = Joined(null);  // the host started again and the player joined that game
        Assert.False(state.RefuseUnreportedJoin(MATE, stale));
        Assert.True(state.RefuseUnreportedJoin(MATE, current));  // the replacement was in its game until its own refusal
    }

    [Fact]
    public void AShedAntlersSpeciesIsStoredAndCountedAsItsBase()
    {
        Connect(null);
        state.HeartbeatReply(ACC, Events(O("""{"event": 36, "collectable_id": 1, "species_id": 62, "double_antler": 0, "x": 1, "y": 2, "z": 3}"""),
                                         O("""{"event": 36, "collectable_id": 2, "species_id": 162, "double_antler": 0, "x": 1, "y": 2, "z": 3}""")));
        using var con = state.Store.Open(ACC);
        Assert.Equal("18 118", string.Join(" ", con.Rows("SELECT body FROM events WHERE account_id = $a AND event = 36 ORDER BY id").Select(r => Py.L(JsonNode.Parse((string)r[0])!["species_id"]))));
        Assert.Equal([2018L, 2018], State.Pickups(con, JsonValue.Create(0L), State.LastEvent(con)).Select(p => p.Type));  // its type is the base species'
        Assert.Equal("18 118", string.Join(" ", Reply(state.ExpeditionReply(ACC, "{}"u8.ToArray()))["antler_collectables"]!.AsArray().Select(c => Py.L(c!["species"]))));
    }

    const string Rec = """{"distance": 9000, "confirm_ts": 1767323045, "weapon_id": 5, "animal_id": 5, "gender": 0, "texture": 83, "score": "120.5000", "species": 62}""";

    [Fact]
    public void ARestoredBackupStoresAndBoardsClientSideSpeciesAndMountAliasesAsTheirBase()
    {
        var zip = TestZip.Own()
            .Replace("Statistics_total.json", """{"duration":3600,"distance":12.5,"data":{"collectables":{},"weapon":{},"animal":{"18":{"ethical_kills":3,"deep":{"n":1}},"62":{"ethical_kills":4,"deep":{"n":2},"spots":5},"162":{"ethical_kills":6},"+62":{"ethical_kills":99999999999999999999,"spots":"x"}},"daily_missions":{}}}""")
            .Reply("game_user_trophies.json", "/game/user/trophies", """[{"id": 5, "species": 62, "texture_id": 83, "score": 120.5, "timestamp": "2026-01-02T03:04:05Z", "gender": 0}]""")
            .Replace("game_user_1001_lodges.json", """
                [{"id": 7, "name": "seven", "weapon_slots": [], "animal_slots": [
                    {"slot_id": 1, "trophy_id": 5, "pose_id": 1, "trophy_details": {"id": 5, "species": 62, "texture_id": 83, "score": 120.5, "base_texture": "x", "fur_texture": "y"}},
                    {"slot_id": 2, "trophy_id": 6, "pose_id": 1, "trophy_details": {"id": 6, "species": 1014, "texture_id": 87, "score": 50, "base_texture": "x", "fur_texture": "y"}}]}]
                """)
            .Reply("Leaderboard_personal__user_id=1001__season_no=0.json", "/v1/Leaderboard/personal", $$"""{"status": "done", "data": [{"specie": 62, "score": {{Rec}}, "distance": {{Rec}}}]}""", ("user_id", "1001"), ("season_no", "0"))
            .Reply("Expedition_list__user_id=1001__offset=0__limit=2.json", "/v1/Expedition/list", """{"total":1,"expeditions":[{"id":9100,"kills":1,"collectables":1,"start_ts":1700000100,"end_ts":1700003700,"reserve":6,"location_id":101}]}""", ("offset", "0"), ("limit", "2"))
            .Reply("Public_user_expedition__user_id=1001__expedition_id=9100.json", "/v1/Public_user/expedition", """
                {"stats":{"duration":3600,"distance":4000,"data":{"animal":{"18":{"kills":1},"62":{"kills":2}}}},
                 "antler_collectables":[{"id":5,"species":62,"score":40.5,"type":"double","ts":1700002000}],
                 "kills":[{"id":777,"species":62,"speciesName":"x","texture":83,"weight":64350,"kill":{"score":120.5,"confirmTs":1700000500},"hits":[]}],
                 "expedition":{"id":9100,"reserve":6,"location_id":101,"start_ts":1700000100,"end_ts":1700003700}}
                """, ("user_id", "1001"), ("expedition_id", "9100"));
        Restorer.Import(state, zip.Write(tmp), null, tmp);
        using var con = state.Store.Open(1001);
        JsonNode One(string sql) => JsonNode.Parse((string)con.Scalar(sql)!)!;
        var animal = One("SELECT user_stats FROM statistics WHERE account_id = $a")["animal"]!;
        Assert.Equal("""{"18":{"ethical_kills":1000000007,"deep":{"n":3},"spots":5},"118":{"ethical_kills":6}}""", animal.ToJsonString());  // a variant's counts are added to its base's (a key of the rank reader's syntax included), bounded as it counts: a value beyond 64 bits is a billion, a text is no count
        Assert.Equal(18L, Py.L(One("SELECT node FROM trophies WHERE account_id = $a AND id = '5'")["species"]));
        var slots = One("SELECT node FROM lodges WHERE account_id = $a")["animal_slots"]!.AsArray();
        Assert.Equal([18L, 14], slots.Select(x => Py.L(x!["trophy_details"]!["species"])));  // the mount alias is the species it was made from
        var hunt = One("SELECT body FROM extras WHERE account_id = $a AND path LIKE 'Public!_user!_expedition%' ESCAPE '!'");
        Assert.Equal([18L, 18], [Py.L(hunt["kills"]![0]!["species"]), Py.L(hunt["antler_collectables"]![0]!["species"])]);
        Assert.Equal("""{"18":{"kills":3}}""", hunt["stats"]!["data"]!["animal"]!.ToJsonString());
        Assert.Equal((1, 0), (state.Boards.Rows(false, 0, 18, 0, 10).Count, state.Boards.Rows(false, 0, 62, 0, 10).Count));  // the board of the base holds the saved best
        Assert.Equal([18L, 14], Shown(state.LodgesReply(1001)));  // a viewer without the content gets the plain coats
        Assert.Equal([0L, 0], Reply(state.LodgesReply(1001))[0]!["animal_slots"]!.AsArray().Select(x => Py.L(x!["trophy_details"]!["texture_id"])));
        Assert.Equal([62L, 1014], Shown(state.LodgesReply(1001, content: true)));  // and one with it the mounts
        var placed = Reply(state.TrophiesReply(1001, false)).AsArray().Single(r => Py.L(r!["id"]) == 5);
        Assert.Equal((18L, 0L), (Py.L(placed["species"]), Py.L(placed["texture_id"])));
    }

    [Fact]
    public void ARestoreOfSavedRepliesOfOtherShapesStillImportsTheValidOnes()
    {
        var zip = TestZip.Own()
            .Reply("game_user_trophies.json", "/game/user/trophies", """[{"id": 5, "species": 62, "texture_id": 0, "score": 1, "timestamp": "2026-01-02T03:04:05Z", "gender": 0}, 7, "x"]""")
            .Replace("game_user_1001_lodges.json", """[{"id": 7, "name": "seven", "weapon_slots": [], "animal_slots": [3, "x", {"slot_id": 1, "trophy_id": 5, "pose_id": 1, "trophy_details": 4}]}]""")
            .Reply("Leaderboard_personal__user_id=1001__season_no=0.json", "/v1/Leaderboard/personal", "[]", ("user_id", "1001"), ("season_no", "0"))
            .Reply("Leaderboard_personal__user_id=1001__season_no=1.json", "/v1/Leaderboard/personal", """{"status": "done", "data": [3, {"specie": 62, "score": 5, "distance": "x"}]}""", ("user_id", "1001"), ("season_no", "1"))
            .Reply("Expedition_list__user_id=1001__offset=0__limit=2.json", "/v1/Expedition/list", """{"total":1,"expeditions":[{"id":9100,"kills":1,"collectables":1,"start_ts":1700000100,"end_ts":1700003700,"reserve":6,"location_id":101}]}""", ("offset", "0"), ("limit", "2"))
            .Reply("Public_user_expedition__user_id=1001__expedition_id=9100.json", "/v1/Public_user/expedition", """{"kills": [5, {"species": 62}], "antler_collectables": 3, "stats": []}""", ("user_id", "1001"), ("expedition_id", "9100"));
        Restorer.Import(state, zip.Write(tmp), null, tmp);
        using var con = state.Store.Open(1001);
        Assert.Equal(18L, Py.L(JsonNode.Parse((string)con.Scalar("SELECT node FROM trophies WHERE account_id = $a AND id = '5'")!)!["species"]));  // the valid row of the same reply is folded
        Assert.Equal(18L, Py.L(JsonNode.Parse((string)con.Scalar("SELECT body FROM extras WHERE account_id = $a AND path LIKE 'Public!_user!_expedition%' ESCAPE '!'")!)!["kills"]![1]!["species"]));
    }

    [Fact]
    public void AnIdKeptAsTextIsReadAsTheNumberBeforeTheViewersReplyIsDecided()
    {
        using (var con = state.Store.Open(ACC))
        {
            con.Begin();
            PlayerRows.AddTrophy(con, "/game/user/trophies", "9", O("""{"id": 9, "species": "18", "texture_id": "84", "score": 10, "base_texture": "t", "fur_texture": "f"}"""));
            PlayerRows.AddLodge(con, "/game/user/lodges", "7", O("""{"id": 7, "name": "seven", "weapon_slots": [], "animal_slots": [{"slot_id": 1, "trophy_id": 9, "pose_id": 1}, {"slot_id": 2, "trophy_id": 8, "pose_id": 1, "trophy_details": {"id": 8, "species": "18", "texture_id": "83", "base_texture": "t", "fur_texture": "f"}}]}"""));
            con.Commit();
        }
        JsonNode[] Slots(bool content) => [.. Reply(state.LodgesReply(ACC, content: content))[0]!["animal_slots"]!.AsArray().Select(s => s!["trophy_details"]!)];
        Assert.Equal([0L, 0], Slots(false).Select(d => Py.L(d["texture_id"])));  // filled in and stored: the plain coat
        Assert.Equal([18L, 18], Slots(false).Select(d => Py.L(d["species"])));
        Assert.Equal([62L, 62], Slots(true).Select(d => Py.L(d["species"])));  // and the mount of the coat
        Assert.Equal(0L, Py.L(Reply(state.TrophiesReply(ACC, false)).AsArray().Single(r => Py.L(r!["id"]) == 9)!["texture_id"]));  // the placing list
        using var read = state.Store.Open(ACC);
        Assert.Equal("18", (string?)JsonNode.Parse((string)read.Scalar("SELECT node FROM lodges WHERE account_id = $a AND id = '7'")!)!["animal_slots"]![1]!["trophy_details"]!["species"]);  // the stored rows are as they were
    }

    [Fact]
    public void TheViewersDecisionReadsAnIdAsTheWireDoesAndTouchesOnlyWhatItOverrides()
    {
        const string Rest = """, "score": 10, "base_texture": "t", "fur_texture": "f"}""";
        using (var con = state.Store.Open(ACC))
        {
            con.Begin();
            PlayerRows.AddTrophy(con, "/game/user/trophies", "13", O("""{"id": 13, "species": "14", "texture_id": "1", "score": 10, "base_texture": "t", "fur_texture": "f"}"""));
            PlayerRows.AddTrophy(con, "/game/user/trophies", "14", O("""{"id": 14, "species": "+18", "texture_id": "+84", "score": 10, "base_texture": "t", "fur_texture": "f"}"""));
            PlayerRows.AddLodge(con, "/game/user/lodges", "7", O($$"""
                {"id": 7, "name": "seven", "weapon_slots": [], "animal_slots": [
                  {"slot_id": 1, "trophy_id": 8, "pose_id": 1, "trophy_details": {"id": 8, "species": "+18", "texture_id": "+84"{{Rest}}},
                  {"slot_id": 2, "trophy_id": 9, "pose_id": 1, "trophy_details": {"id": 9, "species": 18446744073709551616, "texture_id": 84{{Rest}}},
                  {"slot_id": 3, "trophy_id": 10, "pose_id": 1, "trophy_details": {"id": 10, "species": "-18", "texture_id": -84{{Rest}}}]}
                """));
            con.Commit();
        }
        var details = Reply(state.LodgesReply(ACC))[0]!["animal_slots"]!.AsArray().Select(x => x!["trophy_details"]!).ToList();
        Assert.Equal(0L, Py.L(details[0]["texture_id"]));  // a signed text is the number the wire sends: the plain coat
        Assert.Equal(3, details.Count);  // a number beyond the range of an id, or a negative one, is no reason to fail the reply
        var rows = Reply(state.TrophiesReply(ACC, false)).AsArray();
        Assert.Equal(0L, Py.L(rows.Single(r => Py.L(r!["id"]) == 14)!["texture_id"]));
        Assert.Equal("""{"species":"14","texture_id":"1"}""", $$"""{"species":{{rows.Single(r => Py.L(r!["id"]) == 13)!["species"]!.ToJsonString()}},"texture_id":{{rows.Single(r => Py.L(r!["id"]) == 13)!["texture_id"]!.ToJsonString()}}}""");  // a row no rule overrides is as stored
    }

    [Fact]
    public void AHostedSessionKeepsTheContentModeItsFirstConnectPinned()
    {
        var game = Host(Camp, reported: false);  // no report at its first connect: plain
        var host = hostSession;
        var pending = state.JoinGame(MATE, Encoding.UTF8.GetBytes($"{Camp}&network_id={game}&loadout_id=0"));
        Assert.Null(pending.Error);  // a guest without the content is admitted
        Assert.Equal(State.SpeciesReport.Taken, state.SetSpeciesContent(ACC, host, true));  // the host's launcher reports late
        Assert.Equal("59 59 59 59", Lists(Reconnect(host)));  // and the reconnect of the host is plain, as its first connect was
        Assert.False(state.GameHasContent(host));
        Assert.False(state.RefuseUnreportedJoin(MATE, pending.Session!));
        Assert.DoesNotContain("community_62", string.Join(" ", Reconnect(pending.Session!, MATE)["populations"]!.AsArray().Select(p => (string?)p!["animal"])));  // the connected guest meets the same game

        Disconnect(ACC);
        Disconnect(MATE);
        game = Host(Camp, reported: true);  // the other way: content at its first connect
        host = hostSession;
        var declared = JoinedTo(game, true);
        Assert.Equal(State.SpeciesReport.Exists, state.SetSpeciesContent(ACC, host, false));  // a report of the launch is written once: no revocation of what the game got
        Assert.Equal("65 65 65 62", Lists(Reconnect(host)));  // the same game keeps the content
        Assert.True(state.GameHasContent(host));
        Assert.False(state.RefuseUnreportedJoin(MATE, declared));
        Assert.Equal("content_missing", Join(game, Camp));
    }

    [Fact]
    public void AReportOfALaunchIsWrittenOnceAndAnotherAnswerIsRefused()
    {
        var (first, second) = (Session(L1), Session(L2));
        Assert.Equal(State.SpeciesReport.Taken, state.SetSpeciesContent(ACC, first, true));
        Assert.Equal(State.SpeciesReport.Exists, state.SetSpeciesContent(ACC, first, false));  // a revocation
        Assert.Equal(State.SpeciesReport.Taken, state.SetSpeciesContent(ACC, first, true));  // the same answer again
        Assert.True(state.HasSpeciesContent(ACC, L1));
        Assert.Equal(State.SpeciesReport.Taken, state.SetSpeciesContent(ACC, second, false));
        Assert.Equal(State.SpeciesReport.Exists, state.SetSpeciesContent(ACC, second, true));  // and the other way
        Assert.False(state.HasSpeciesContent(ACC, L2));
        Assert.Equal(State.SpeciesReport.Unknown, state.SetSpeciesContent(MATE, first, true));  // a token of another account
        MountLodge();
        Assert.Equal([62L, 62, 62, 1014], Shown(Encoding.UTF8.GetBytes(Lodges(first).ToJsonString())));  // the lodges are those of the first answer
        Assert.Equal(409, (int)Report($"session={first}&ok=0")["status"]!);
        Assert.Equal(200, (int)Report($"session={first}&ok=1")["status"]!);
    }

    [Fact]
    public void ABadStartKeepsItsReasonWhenTheJoinerAlsoLacksTheContent()
    {
        var game = Host(Camp, reported: true);
        Assert.Equal("bad_start", Join(game, "start=77&loctype=TENT&reserve=6&time=1080", "&host_tent=1"));  // a tent the host has not
        Assert.Equal("content_missing", Join(game, Camp));
    }

    [Theory]
    [InlineData(18, 62), InlineData(8, 63), InlineData(11, 64)]
    public async Task TheWebsitesSpeciesBoardsAnswerAVariantWithTheBoardOfItsBase(int species, int variantId)
    {
        var rec = $$"""{"distance": 9000, "confirm_ts": 1767323045, "weapon_id": 5, "animal_id": 5, "gender": 0, "texture": 0, "score": "120.5000", "species": {{species}}}""";
        using (var con = state.Store.Open(ACC))
        {
            con.Begin();
            PlayerRows.SetExtra(con, "Leaderboard_personal__user_id=8__season_no=0.json", O($$"""{"status": "done", "data": [{"specie": {{species}}, "score": {{rec}}, "distance": {{rec}}}]}"""));
            con.Commit();
            Aggregates.Rebuild(con, ACC);
        }
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ACC, TimeSpan.FromHours(1))}");
        async Task<Reply> Get(string path) => await server.SendAsync("GET", "web.test", path, [cookie]);
        foreach (var kind in new[] { "score", "range" })
        {
            var (plain, variant) = (await Get($"/leaderboards/{kind}/{species}?season=0"), await Get($"/leaderboards/{kind}/{variantId}?season=0"));
            Assert.Equal(1, JsonNode.Parse(plain.Body)!["rows"]!.AsArray().Count);
            Assert.Equal(plain.Body, variant.Body);
            Assert.Equal(200, (await Get($"/leaderboards/{kind}/{variantId}/me?season=0")).Status);  // placed, not "not ranked"
        }
    }

    [Fact]
    public void ThePopulationOfTheVariantCarriesTheTypeTheFactsNameAndThePackHas()
    {
        // must equal the animal type name the content pack gives the variant (its `animal_types`), which the launcher's species slots name COMMUNITY_62
        Assert.Equal("community_62", EventFacts().ClientSpecies[62].Type);
        var session = Session(L1);
        state.SetSpeciesContent(ACC, session, true);
        Assert.Equal("community_62", (string?)Connect(session)["populations"]!.AsArray()[0]!["animal"]);
    }

    [Fact]
    public void AScoredHarvestOfTheVariantScoresAndPaysAsItsBase()
    {
        string Scored(long who, int individual, int spawn, int extended, int shot = -1)
        {
            var antler = """{"circumference_h1": 200, "circumference_h2": 180, "circumference_h3": 160, "circumference_h4": 140, "palm_length": 300, "palm_width": 200, "brow_palm_width": 100, "top_palm_width": 100, "top_palm_length": 100, "nof_points_excluding_brows": 6, "nof_brow_points": 2, "points": [{"length": 60000, "type": 0}, {"length": 300, "type": 1}, {"length": 300, "type": 2}, {"length": 300, "type": 3}]}""";
            var trophy = O($$"""{"event": 22, "individual": {{individual}}, "greatest_spread": 900, "tip_to_tip_spread": 800, "inside_spread_of_main_beams": 700, "weight": 9000, "volume": 200000, "color": 2, "pearling": 1, "coronets": 1, "age_rings": 1, "horn_curve": 1}""");
            (trophy["left_antler"], trophy["right_antler"]) = (O(antler), O(antler));
            state.HeartbeatReply(who, Events(
                O($$"""{"event": 7, "individual": {{individual}}, "species": {{spawn}}, "gender": 0, "weight_grams": 200000, "texture": 83, "feature": 200000000}"""), trophy,
                O($$"""{"event": 1, "individual": {{individual}}, "species": {{(shot < 0 ? spawn : shot) + 1}}, "weapon_id": 5, "ammunition_id": 10, "distance_cms": 5000, "organ1": 17, "organ2": 8388610, "animal_state": 3, "pose": 2, "player_x": 1, "player_z": 2}"""),
                O($$"""{"event": 3, "individual": {{individual}}, "extended_species": {{extended}}, "scale": 1.0, "trophy_integrity": 100000, "antlers_seed": {{individual}}}""")));
            var update = Reply(state.HeartbeatReply(who, Events()))["updates"]!.AsArray().Single(u => Py.Eq(u!["update"], 6) && Py.Eq(u["individual"], individual))!;  // the kill's score arrives with the next heartbeat
            var page = Reply(state.HarvestReply(who, individual)!);
            return $"{Py.L(page["species"])} {Py.L(page["texture_id"])} {Py.D(update["score"])} {page["score"]}";
        }
        var (variant, plain) = (Scored(ACC, 1, 62, 62), Scored(MATE, 1, 18, 18));
        Assert.StartsWith("18 83 ", variant);  // the page names the base species and keeps the coat
        Assert.Equal(plain, variant);  // the same measurements, the same score
        Assert.NotEqual("0", variant.Split(' ')[2]);  // and it is a score
        // the game reports the moose's spawn and kill as the base species and only the shot as the variant: the same
        var (moose, plainMoose) = (Scored(ACC, 2, 8, 8, shot: 63), Scored(MATE, 2, 8, 8));
        Assert.Equal(plainMoose, moose);
        Assert.StartsWith("8 83 ", moose);
        using var con = state.Store.Open(ACC);
        Assert.Contains("\"species\":63", (string)con.Scalar("SELECT json_extract(body, '$.content') FROM harvests WHERE account_id = $a AND kill_id = 2")!);
    }

    // ---- the harvest's content record (docs/server/lodges.md, "Animals and coats a plain game does not know"): what a kill of a client-side species was, kept in its page for the operator and never sent

    const string PackageList = """{"packages": [{"name": "winter", "version": 3, "files": [{"name": "winter_v3.arc", "size": 10, "sha256": "aa"}]}, {"name": "coats", "version": 1, "files": []}]}""";

    /// <summary>The content list the server publishes (`list.json` of the content folder), as the operator wrote it.</summary>
    void Publish(string list)
    {
        var folder = Directory.CreateDirectory(Path.Combine(tmp, "content")).FullName;
        File.WriteAllText(Path.Combine(folder, ContentApi.ListFile), list);
        state.Content = new ContentFolder(folder);
    }

    static string Sha(string text) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>A stored harvest page (`harvests.body`), as the operator reads it.</summary>
    JsonObject Page(long who, long kill, State? from = null)
    {
        using var con = (from ?? state).Store.Open(who);
        return JsonNode.Parse((string)con.Scalar("SELECT body FROM harvests WHERE account_id = $a AND kill_id = ?", kill)!)!.AsObject();
    }

    string Content(long who, long kill) => Page(who, kill)["content"]?.ToJsonString() ?? "none";

    string Record(string species, string packages = "") => $$"""{"species":{{species}},"event":"christmas","list_sha256":"{{Sha(PackageList)}}"{{packages}}}""";

    const string Packages = ""","packages":[{"name":"winter","version":3},{"name":"coats","version":1}]""";

    [Fact]
    public void AKillOfAClientSideSpeciesKeepsTheSpeciesAsSentAndTheContentListInItsPageAndTheBaseSpeciesEverywhereElse()
    {
        Connect(null);
        Publish(PackageList);
        Kill(ACC, 1, 62, 83, shotSpecies: 62, extended: 162);  // a non-typical rack: the species is kept as the game sent it
        Kill(ACC, 2, 62, 0);
        Kill(ACC, 3, 18, 86);  // the base species in a content coat: no record (the coat is in its page)
        Kill(ACC, 4, 14, 87);
        Assert.Equal(Record("162", Packages), Content(ACC, 1));
        Assert.Equal(Record("62", Packages), Content(ACC, 2));
        Assert.Equal(["none", "none"], new[] { Content(ACC, 3), Content(ACC, 4) });
        Assert.Equal(Page(ACC, 4).Select(p => p.Key), Page(ACC, 2).Select(p => p.Key).Where(k => k != "content"));  // the page is the plain one, and the record the only addition
        using var con = state.Store.Open(ACC);
        Assert.Equal("118 18 18 14", string.Join(" ", con.Rows("SELECT species FROM kills WHERE account_id = $a ORDER BY kill_id").Select(r => r[0])));  // what scores, boards, missions, statistics and the hunterscore read
        Assert.Equal("7:18 1:19 3:118 7:18 1:19 3:18 7:18 1:19 3:18 7:14 1:15 3:14", Stored(ACC));
        Assert.Equal([118L, 18, 18, 14], Reply(state.ExpeditionReply(ACC, "{}"u8.ToArray()))["kills"]!.AsArray().OrderBy(k => Py.L(k!["id"])).Select(k => Py.L(k!["species"])));  // the hunt page names the base species
    }

    [Fact]
    public void AKillOfTheMooseOrTheRoeDeerVariantIsItsBaseSpeciesEverywhereAndKeepsItsRecordAndTheirMountsAreTheirOwn()
    {
        Connect(null);
        Publish(PackageList);
        // the game reports the spawn and the kill of both as the base species; only the shot names the variant
        Kill(ACC, 1, 8, 92, shotSpecies: 63);
        Kill(ACC, 2, 11, 94, shotSpecies: 64, extended: 111);  // a non-typical rack: its hundreds come from the kill
        Kill(ACC, 3, 8, 0, shotSpecies: 63);
        Kill(ACC, 4, 8, 0);  // a plain moose: no record
        Kill(ACC, 5, 8, 0, shotSpecies: 64);  // a shot of the roe deer variant on a moose animal: not the kill's species, no record
        Assert.Equal([Record("63", Packages), Record("164", Packages), Record("63", Packages), "none", "none"], [Content(ACC, 1), Content(ACC, 2), Content(ACC, 3), Content(ACC, 4), Content(ACC, 5)]);
        using var con = state.Store.Open(ACC);
        Assert.Equal("8 111 8 8 8", string.Join(" ", con.Rows("SELECT species FROM kills WHERE account_id = $a ORDER BY kill_id").Select(r => r[0])));
        Assert.Equal("7:8 1:9 3:8 7:11 1:12 3:111 7:8 1:9 3:8 7:8 1:9 3:8 7:8 1:12 3:8", Stored(ACC));
        var slots = string.Join(",", Enumerable.Range(1, 3).Select(k => $$"""{"slot_id": {{k}}, "trophy_id": {{k}}, "pose_id": 1}"""));
        PlayerRows.AddLodge(con, "/game/user/lodges", "7", O($$"""{"id": 7, "name": "seven", "animal_slots": [{{slots}}], "weapon_slots": []}"""));
        Assert.Equal([63L, 64, 63], Shown(state.LodgesReply(ACC, content: true)));  // the record decides, whatever the coat
        Assert.Equal([8L, 11, 8], Shown(state.LodgesReply(ACC)));
        var plain = Reply(state.LodgesReply(ACC))[0]!["animal_slots"]!.AsArray().Select(s => s!["trophy_details"]!).ToArray();
        Assert.Equal(["0 moose_male_dif.dds", "0 roe_deer_male_DIF.dds"], plain.Take(2).Select(d => $"{Py.L(d["texture_id"])} {(string?)d["base_texture"]}"));  // a game without the content gets the plain coat of the species
    }

    [Fact]
    public void TheVariantOfAShotCountsWhateverHeartbeatCarriesTheKillAndOnlyForThatAnimalInItsHuntSinceItsLatestSpawn()
    {
        Connect(null);
        Publish(PackageList);
        const string Shot = """{"event": 1, "individual": 9, "species": 64, "weapon_id": 5, "ammunition_id": 10, "distance_cms": 5000, "organ1": 17, "organ2": 1, "animal_state": 3}""";
        const string Spawn = """{"event": 7, "individual": 9, "species": 8, "gender": 0, "weight_grams": 90000, "texture": 0}""";
        const string Kill9 = """{"event": 3, "individual": 9, "extended_species": 8, "scale": 1.0, "trophy_integrity": 100000, "antlers_seed": 1}""";
        state.HeartbeatReply(ACC, Events(O(Spawn), O(Shot)));
        state.HeartbeatReply(ACC, Events(O(Kill9)));  // the kill in a heartbeat of its own
        state.HeartbeatReply(ACC, Events(O(Spawn), O(Kill9)));  // the same individual id spawns again as a plain moose: the old shot is not its shot
        state.HeartbeatReply(ACC, Events(O(Shot)));  // a variant shot after that spawn: the last shot of the animal is the variant's
        Connect(null);  // a new hunt: the same individual id, no sighting of it yet, is not the animal of the old hunt
        state.HeartbeatReply(ACC, Events(O(Kill9)));
        Assert.Equal([Record("63", Packages), "none", "none"], [Content(ACC, 1), Content(ACC, 2), Content(ACC, 3)]);
    }

    [Fact]
    public void AShotThatIsNoEvidenceOfTheVariantIsNeverBelievedAndNeverFailsTheHarvest()
    {
        Publish(PackageList);
        const string Kill = """{"event": 3, "individual": 4, "extended_species": 8, "scale": 1.0, "trophy_integrity": 100000, "antlers_seed": 1}""";
        // a kind sent as text is stored as its number: the key it carries is dropped like any other
        state.HeartbeatReply(ACC, Events(O("""{"event": "1", "individual": 4, "species": 9, "client_species": 62, "weapon_id": 5, "ammunition_id": 10, "distance_cms": 5000, "organ1": 17, "organ2": 1, "animal_state": 3}"""), O(Kill)));
        using var con = state.Store.Open(ACC);
        Assert.Equal(1L, con.Scalar("SELECT COUNT(*) FROM events WHERE account_id = $a AND event = 1 AND body NOT LIKE '%client_species%'"));
        // rows the server's own writes never make: a key that is no number, a species that is not the key's base, a key that is no client-side species, a key of another species' variant (the reindeer's on a moose)
        long id = 5;
        foreach (var body in new[] { """{"event":1,"species":9,"client_species":"abc"}""", """{"event":1,"species":12,"client_species":63}""", """{"event":1,"species":9,"client_species":{"a":1}}""", """{"event":1,"species":"9","client_species":63}""", """{"event":1,"species":9,"client_species":99}""", """{"event":1,"species":9,"client_species":62}""", """{"event":1,"species":9,"client_species":9223372036854775808}""", """{"event":1,"species":9,"client_species":63.5}""" })
        {
            con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 1, ?, 1)", body.Replace("\"event\":1", $"\"event\":1,\"individual\":{id}"));
            state.HeartbeatReply(ACC, Events(O(Kill.Replace("\"individual\": 4", $"\"individual\": {id++}"))));
        }
        Assert.Equal(Enumerable.Repeat("none", 9), Enumerable.Range(1, 9).Select(k => Content(ACC, k)));
    }

    [Fact]
    public void AHarvestCreditedToTheShooterReadsTheShootersShotsOnlyWhateverTheHarvesterClaimed()
    {
        Publish(PackageList);
        state.HostGame(ACC, "host-session", Encoding.UTF8.GetBytes($"{Together}&name=Camp&max_players=3"));
        state.HeartbeatReply(ACC, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        var id = (long)Reply(state.NetworkListReply())[0]!["id"]!;
        Assert.Null(state.JoinGame(MATE, Encoding.UTF8.GetBytes($"start=101&loctype=LODGE&network_id={id}&loadout_id=0")).Error);
        string Spawn(int individual) => $$"""{"event": 7, "individual": {{individual}}, "species": 8, "gender": 0, "weight_grams": 90000, "texture": 0}""";
        string Shot(int individual, int species) => $$"""{"event": 1, "individual": {{individual}}, "species": {{species}}, "weapon_id": 5, "ammunition_id": 10, "distance_cms": 5000, "organ1": 17, "organ2": 1, "animal_state": 3}""";
        string Kill(int individual) => $$"""{"event": 3, "individual": {{individual}}, "extended_species": 8, "scale": 1.0, "trophy_integrity": 100000, "antlers_seed": 1}""";
        // the harvester hit the animal as the variant first, the shooter last as the plain moose: a plain moose
        state.HeartbeatReply(ACC, Events(O(Spawn(9)), O(Shot(9, 64))));
        state.HeartbeatReply(MATE, Events(O(Spawn(9)), O(Shot(9, 9))));
        state.HeartbeatReply(ACC, Events(O(Kill(9))));
        // the harvester hit it plain first, the shooter last as the variant: the shooter's
        state.HeartbeatReply(ACC, Events(O(Spawn(10)), O(Shot(10, 9))));
        state.HeartbeatReply(MATE, Events(O(Spawn(10)), O(Shot(10, 64))));
        state.HeartbeatReply(ACC, Events(O(Kill(10))));
        Assert.Equal(["none", Record("63", Packages)], [Content(MATE, 1), Content(MATE, 2)]);
        using var con = state.Store.Open(ACC);
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM harvests WHERE account_id = $a"));
    }

    [Fact]
    public void AReindeerInClariceIsMountedAsItsOwnModelOverTheRecordsSpeciesAndOnlyForAGameWithTheContent()
    {
        Connect(null);
        Publish(PackageList);
        Kill(ACC, 1, 62, 90);  // Clarice: the reindeer with her collar bow
        Kill(ACC, 2, 62, 83);
        Kill(ACC, 3, 62, 0);
        using var con = state.Store.Open(ACC);
        var slots = string.Join(",", Enumerable.Range(1, 3).Select(k => $$"""{"slot_id": {{k}}, "trophy_id": {{k}}, "pose_id": 1}"""));
        var lodge = O($$"""{"id": 7, "name": "seven", "animal_slots": [{{slots}}], "weapon_slots": []}""");
        PlayerRows.AddLodge(con, "/game/user/lodges", "7", lodge);
        PlayerRows.AddLodge(con, "/game/user/lodge", "7", lodge.DeepClone());
        Assert.Equal([1062L, 62, 62], Shown(state.LodgesReply(ACC, content: true)));  // the coat's own model wins over the record's 62
        Assert.Equal([1062L, 62, 62], [.. Reply(state.LodgeReply(ACC, 7, false, out _, content: true)!)["animal_slots"]!.AsArray().Select(s => (long)s!["trophy_details"]!["species"]!)]);
        Assert.Equal([18L, 18, 18], Shown(state.LodgesReply(ACC)));  // any other viewer gets the plain animal in the plain coat
        var plain = Reply(state.LodgesReply(ACC))[0]!["animal_slots"]!.AsArray()[0]!["trophy_details"]!;
        Assert.Equal("0 reindeer_01_DIF.dds", $"{Py.L(plain["texture_id"])} {(string?)plain["base_texture"]}");
        Assert.Equal(Record("62", Packages), Content(ACC, 1));  // what is stored is the record as it was
    }

    [Fact]
    public void AKeyTheGameSendsNamedLikeTheRecordIsNeverTakenForIt()
    {
        void Harvest(int individual, int species, string extra) => state.HeartbeatReply(ACC, Events(
            O($$"""{"event": 7, "individual": {{individual}}, "species": {{species}}, "gender": 0, "weight_grams": 90000, "texture": 83}"""),
            O($$"""{"event": 3, "individual": {{individual}}, "extended_species": {{species}}, "scale": 1.0, "trophy_integrity": 100000, "antlers_seed": 1{{extra}}}""")));
        Harvest(1, 18, """, "client_species": 62, "content": {"species": 62}""");
        Harvest(2, 62, """, "client_species": 7""");
        state.HeartbeatReply(ACC, Events(O("""{"event": 7, "individual": 3, "species": 8, "gender": 0, "weight_grams": 90000, "texture": 0}"""),
                                         O("""{"event": 1, "individual": 3, "species": 9, "client_species": 63, "weapon_id": 5, "ammunition_id": 10, "distance_cms": 5000, "organ1": 17, "organ2": 1, "animal_state": 3}"""),
                                         O("""{"event": 3, "individual": 3, "extended_species": 8, "scale": 1.0, "trophy_integrity": 100000, "antlers_seed": 1}""")));
        Assert.Equal("none", Content(ACC, 3));  // nor is a plain shot, whatever its event says
        Assert.Equal("none", Content(ACC, 1));  // a plain kill is no kill of the content species, whatever its event says
        Assert.Equal("""{"species":62,"event":"christmas"}""", Content(ACC, 2));  // the species is the one the game sent, and no list is published yet
        using var con = state.Store.Open(ACC);
        Assert.DoesNotContain("client_species", (string)con.Scalar("SELECT body FROM events WHERE account_id = $a AND event = 3 ORDER BY id LIMIT 1")!);
        Assert.DoesNotContain("client_species", (string)con.Scalar("SELECT body FROM events WHERE account_id = $a AND event = 1 ORDER BY id LIMIT 1")!);
    }

    [Fact]
    public void ARecordKeepsWhatItCanWhenTheListIsMissingOrUnreadable()
    {
        Kill(ACC, 1, 62, 83);  // no content folder at all
        Publish("{}");
        File.Delete(Path.Combine(tmp, "content", ContentApi.ListFile));
        Kill(ACC, 2, 62, 83);  // a folder with no list
        Publish("not a list");
        Kill(ACC, 3, 62, 83);
        Publish("""{"packages": "none"}""");
        Kill(ACC, 4, 62, 83);
        File.Delete(Path.Combine(tmp, "content", ContentApi.ListFile));
        Directory.CreateDirectory(Path.Combine(tmp, "content", ContentApi.ListFile));  // a list that cannot be opened as a file
        Kill(ACC, 5, 62, 83);
        Assert.Equal("""{"species":62,"event":"christmas"}""", Content(ACC, 1));
        Assert.Equal("""{"species":62,"event":"christmas"}""", Content(ACC, 2));
        Assert.Equal($$"""{"species":62,"event":"christmas","list_sha256":"{{Sha("not a list")}}"}""", Content(ACC, 3));  // the harvest is stored all the same
        Assert.Equal($$"""{"species":62,"event":"christmas","list_sha256":"{{Sha("""{"packages": "none"}""")}}"}""", Content(ACC, 4));
        Assert.Equal("""{"species":62,"event":"christmas"}""", Content(ACC, 5));
    }

    /// <summary>Five kills: a record of 62 with a content coat and without one, the base species in a content coat, and two 62 kills of before the record (made so by taking it out).</summary>
    void MountRecords()
    {
        Connect(null);  // a hunt for the kills to belong to
        Publish(PackageList);
        Kill(ACC, 1, 62, 83);
        Kill(ACC, 2, 62, 0);
        Kill(ACC, 3, 18, 86);
        Kill(ACC, 4, 62, 84);
        Kill(ACC, 5, 62, 0);
        using var con = state.Store.Open(ACC);
        con.Exec("UPDATE harvests SET body = json_remove(body, '$.content') WHERE account_id = $a AND kill_id IN (4, 5)");
        var slots = string.Join(",", Enumerable.Range(1, 5).Select(k => $$"""{"slot_id": {{k}}, "trophy_id": {{k}}, "pose_id": 1}"""));
        var lodge = O($$"""{"id": 7, "name": "seven", "animal_slots": [{{slots}}], "weapon_slots": []}""");
        PlayerRows.AddLodge(con, "/game/user/lodges", "7", lodge);
        PlayerRows.AddLodge(con, "/game/user/lodge", "7", lodge.DeepClone());
    }

    [Fact]
    public void AMountedHarvestWithTheRecordIsTheClientSideSpeciesOnlyForAGameWithTheContentAndAnOlderOneIsInferredFromItsCoat()
    {
        MountRecords();
        Assert.Equal([62L, 62, 62, 62, 18], Shown(state.LodgesReply(ACC, content: true)));  // the record: whatever the coat; an older kill: its coat's mount (4), and a coat 0 is the plain animal (5)
        Assert.Equal([18L, 18, 18, 18, 18], Shown(state.LodgesReply(ACC)));  // a game without the content gets the plain animal
        Assert.Equal([18L, 18, 18, 18, 18], Shown(state.LodgesReply(ACC, shared: true)));
        Assert.Equal([62L, 62, 62, 62, 18], [.. Reply(state.LodgeReply(ACC, 7, false, out _, content: true)!)["animal_slots"]!.AsArray().Select(s => (long)s!["trophy_details"]!["species"]!)]);
        Assert.Equal(["none", "none", "none", "none", "none"], Enumerable.Range(1, 5).Select(k => Reply(state.HarvestReply(ACC, k)!)["content"]?.ToString() ?? "none"));
        Assert.Equal(Record("62", Packages), Content(ACC, 1));  // the stored record is as it was
    }

    [Fact]
    public void NoReplyThatCarriesAHarvestBodyHoldsTheRecordOrTheSpeciesKeyItIsMadeFrom()
    {
        MountRecords();
        using (var con = state.Store.Open(ACC))
            con.Exec("UPDATE harvests SET body = json_set(body, '$.taxidermized', json('true')) WHERE account_id = $a");  // in the editor's placing list
        List<(string Name, byte[] Body)> replies =
        [
            ("lodges content", state.LodgesReply(ACC, content: true)), ("lodges", state.LodgesReply(ACC)), ("lodge content", state.LodgeReply(ACC, 7, false, out _, content: true)!),
            ("lodge", state.LodgeReply(ACC, 7)!), ("trophies content", state.TrophiesReply(ACC, content: true)), ("trophies", state.TrophiesReply(ACC)),
            ("hunt", state.ExpeditionReply(ACC, "{}"u8.ToArray())),
            .. Enumerable.Range(1, 5).Select(k => ($"harvest {k}", state.HarvestReply(ACC, k)!)),
        ];
        foreach (var (name, body) in replies)
        {
            var text = Encoding.UTF8.GetString(body);
            Assert.True(!text.Contains("client_species") && !text.Contains("list_sha256") && !text.Contains("\"packages\"") && !text.Contains("\"content\":"), name);
        }
        Assert.Equal([18L, 18, 18, 18, 18], Reply(state.TrophiesReply(ACC, content: true)).AsArray().OrderBy(t => Py.L(t!["id"])).Select(t => Py.L(t!["species"])));  // the placing list shows the animal itself
    }

    [Fact]
    public void ALodgeSaveOfTheEditorOrTheGameNeverStoresDetailsAndTheRecordStaysWithTheHarvest()
    {
        Publish(PackageList);
        Kill(ACC, 1, 62, 83);
        using (var con = state.Store.Open(ACC))
            PlayerRows.AddLodge(con, "/game/user/lodges", "7", O("""{"id": 7, "name": "seven", "animal_slots": [], "weapon_slots": []}"""));
        const string Slot = """{"slot_id": 1, "trophy_id": 1, "pose_id": 1, "trophy_details": {"id": 1, "species": 62, "texture_id": 83, "client_species": 62, "content": {"species": 62}}}""";
        string Stored7() { using var con = state.Store.Open(ACC); return (string)con.Scalar("SELECT node FROM lodges WHERE account_id = $a AND id = '7' AND source = '/game/user/lodges'")!; }
        Assert.Equal(200, state.SaveLodge(ACC, 7, Encoding.UTF8.GetBytes($$"""{"animal_slots": [{{Slot}}]}""")));
        Assert.DoesNotContain("trophy_details", Stored7());
        Assert.Equal(200, state.SaveLodgeOfGame(ACC, 7, Encoding.UTF8.GetBytes($$"""{"animal_slots": [{{Slot}}]}""")));
        Assert.DoesNotContain("trophy_details", Stored7());
        Assert.Equal(Record("62", Packages), Content(ACC, 1));
        Assert.Equal([62L], Shown(state.LodgesReply(ACC, content: true)));
        Assert.Equal([18L], Shown(state.LodgesReply(ACC)));
    }

    [Fact]
    public void TheRecordOfAHarvestCreditedToTheShooterIsTheShootersAndTheHarvestersHasNone()
    {
        Publish(PackageList);
        state.HostGame(ACC, "host-session", Encoding.UTF8.GetBytes($"{Together}&name=Camp&max_players=3"));
        state.HeartbeatReply(ACC, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        var id = (long)Reply(state.NetworkListReply())[0]!["id"]!;
        Assert.Null(state.JoinGame(MATE, Encoding.UTF8.GetBytes($"start=101&loctype=LODGE&network_id={id}&loadout_id=0")).Error);
        state.HeartbeatReply(MATE, Events(O("""{"event": 7, "individual": 9, "species": 62, "gender": 0, "weight_grams": 90000, "texture": 83}"""),
                                          O("""{"event": 1, "individual": 9, "species": 63, "weapon_id": 5, "ammunition_id": 10, "distance_cms": 5000, "organ1": 17, "organ2": 1, "animal_state": 3}""")));
        state.HeartbeatReply(ACC, Events(O("""{"event": 7, "individual": 9, "species": 62, "gender": 0, "weight_grams": 90000, "texture": 83}"""),
                                         O("""{"event": 3, "individual": 9, "extended_species": 62, "scale": 1.0, "trophy_integrity": 100000, "antlers_seed": 1}""")));
        Assert.Equal(Record("62", Packages), Content(MATE, 1));
        using var con = state.Store.Open(ACC);
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM harvests WHERE account_id = $a"));
    }

    [Fact]
    public void TheRecordSurvivesTheDatabaseBackupAndAPlayersRestoreAndAnImportBringsNone()
    {
        Publish(PackageList);
        Kill(ACC, 1, 62, 83);
        var bak = Path.Combine(tmp, "bak");
        DbBackup.Run(tmp, bak, 7);
        var copy = new Store(Path.Combine(bak, $"state-{DateTime.UtcNow:yyyyMMdd}.db"));
        using (var con = copy.Open(ACC))
            Assert.Contains("list_sha256", (string)con.Scalar("SELECT json_extract(body, '$.content') FROM harvests WHERE account_id = $a")!);
        var zip = TestZip.Own().Reply("game_user_trophies.json", "/game/user/trophies", """[{"id": 5, "species": 62, "texture_id": 83, "score": 120.5, "timestamp": "2026-01-02T03:04:05Z", "gender": 0}]""");
        Restorer.Import(state, zip.Write(tmp), ACC, tmp);  // the player's restore replaces the profile rows and keeps the hunts this server recorded
        Assert.Equal(Record("62", Packages), Content(ACC, 1));
        using var after = state.Store.Open(ACC);
        Assert.Equal(1L, after.Scalar("SELECT COUNT(*) FROM harvests WHERE account_id = $a"));  // the restored trophy is no harvest of this server: no record
        Assert.Equal(18L, Py.L(JsonNode.Parse((string)after.Scalar("SELECT node FROM trophies WHERE account_id = $a AND id = '5'")!)!["species"]));
    }

    [Fact]
    public void AMooseShotAsTheVariantByTheShooterGivesHisHarvestTheRecordWhoeverHarvestedIt()
    {
        Publish(PackageList);
        state.HostGame(ACC, "host-session", Encoding.UTF8.GetBytes($"{Together}&name=Camp&max_players=3"));
        state.HeartbeatReply(ACC, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        var id = (long)Reply(state.NetworkListReply())[0]!["id"]!;
        Assert.Null(state.JoinGame(MATE, Encoding.UTF8.GetBytes($"start=101&loctype=LODGE&network_id={id}&loadout_id=0")).Error);
        const string Spawn = """{"event": 7, "individual": 9, "species": 8, "gender": 0, "weight_grams": 90000, "texture": 0}""";
        state.HeartbeatReply(MATE, Events(O(Spawn), O("""{"event": 1, "individual": 9, "species": 64, "weapon_id": 5, "ammunition_id": 10, "distance_cms": 5000, "organ1": 17, "organ2": 1, "animal_state": 3}""")));
        state.HeartbeatReply(ACC, Events(O(Spawn), O("""{"event": 3, "individual": 9, "extended_species": 8, "scale": 1.0, "trophy_integrity": 100000, "antlers_seed": 1}""")));
        Assert.Equal(Record("63", Packages), Content(MATE, 1));
        using var con = state.Store.Open(ACC);
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM harvests WHERE account_id = $a"));
    }

    [Fact]
    public void AnAdminMoveOfAHarvestToItsShooterTakesTheRecordWithIt()
    {
        Publish(PackageList);
        foreach (var who in new[] { ACC, MATE })
        {
            state.NoteLaunch(who, Encoding.UTF8.GetBytes(Camp));
            state.HeartbeatReply(who, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        }
        const string Spawn = """{"event": 7, "individual": 9, "species": 62, "gender": 0, "weight_grams": 90000, "texture": 83}""";
        state.HeartbeatReply(MATE, Events(O(Spawn), O("""{"event": 1, "individual": 9, "species": 63, "weapon_id": 5, "ammunition_id": 10, "distance_cms": 5000, "organ1": 17, "organ2": 1, "animal_state": 3}""")));
        state.HeartbeatReply(ACC, Events(O(Spawn), O("""{"event": 3, "individual": 9, "extended_species": 62, "scale": 1.0, "trophy_integrity": 100000, "antlers_seed": 1}""")));
        Assert.Equal(Record("62", Packages), Content(ACC, 1));  // the harvester's, made before the rule of the game's shooter
        Assert.StartsWith("moved kill 1", state.MoveMpHarvests(apply: true).First());
        Assert.Equal(Record("62", Packages), Content(MATE, 1));
        using var con = state.Store.Open(ACC);
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM harvests WHERE account_id = $a"));
    }
}
