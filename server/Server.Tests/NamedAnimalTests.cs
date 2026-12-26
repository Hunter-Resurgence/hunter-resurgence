using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>`spawn_named_animals`: the hunt's reply places the animal a named objective asks for, and only an animal of that spawn meets it. Invented catalogue and events.</summary>
public class NamedAnimalTests : MissionTestBase
{
    const string Lake = "Harvest the \"Old Mossback\" by the lake (X: -1.200, Y: 3.400)";
    const string OnTest = ", \"species\": [1], \"reserves\": [2]";  // the mission's own species and reserve

    /// <summary>A server on `file` whose catalogue is these missions (the JSON of `missions`), whose reserve 2 has a deer population and whose reserve 3 a lodge; `on`: the setting.</summary>
    State Make(string file, string missions, bool on = true, JsonObject? rules = null, Action<JsonObject>? connectOf = null, bool write = true, Facts? facts = null)
    {
        var app = APP;
        app["missions"] = JsonNode.Parse(missions)!["missions"]!.DeepClone();
        app["locations"]!.AsArray().Add(O("""{"id": 201, "pos": {"y": 150, "x": 100, "z": 200}, "type": "LODGE", "reserve": 3}"""));
        var connect = CONNECT;
        connect["populations"] = JsonNode.Parse("""[{"index": 101, "animal": "mule_deer", "density_map": "mule_deer", "endangered": false, "spawn_license": 1, "reserve": 2, "groups": [], "random_groups": null}]""");
        connect["spawn"] = new JsonArray();
        connectOf?.Invoke(connect);
        return new State(Path.Combine(tmp, file), Py.DumpBytes(connect), BASE, ICON, app, LOCALE, TEXTURES, offline: false, missionRules: rules, spawnNamedAnimals: on, writeNamedAnimals: write, facts: facts);
    }

    static JsonArray Spawn(byte[] connect) => Reply(connect)["spawn"]!.AsArray();

    void Hunt(State s, int lodge = 101, int reserve = 2) => s.NoteLaunch(ME, System.Text.Encoding.ASCII.GetBytes($"start={lodge}&reserve={reserve}"));

    /// <summary>A kill of the deer at the place of `Lake`'s animal, or of the animal of that `population` anywhere.</summary>
    static JsonNode[] KillOf(int individual, long? population, int x = -1200, int z = 3400)
    {
        var events = Shot(individual, x: x, z: z);
        if (population is { } p)
        {
            events[0]!["population"] = p;
            events[^1]!["server_spawn"] = true;
        }
        return events;
    }

    [Fact]
    public void TestTheStartsReplyHasAnEntryOnlyForAnOpenNamedAnimalOfAnActiveMissionInItsReserve()
    {
        state = Make("entry.db", Catalogue([Lake, "Harvest a Test Deer"], OnTest));
        Hunt(state);
        Assert.Empty(Spawn(state.ConnectReply(ME)));  // nothing is active
        Assert.True(state.MissionCall(ME, "activate", "mission_id=2"u8.ToArray()));  // the mission without a named animal
        Hunt(state);
        Assert.Empty(Spawn(state.ConnectReply(ME)));  // no entry for it
        state.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
        Hunt(state, 201, 3);
        Assert.Empty(Spawn(state.ConnectReply(ME)));  // another reserve
        Hunt(state);
        var entry = Assert.Single(Spawn(state.ConnectReply(ME)))!;
        Assert.Equal(160, (long)entry["population_id"]!);  // reserve 2: (2 - 1) * 100 + 60
        Assert.Equal(1, (long)entry["species"]!);
        Assert.Equal(1, (long)entry["spawn_map_id"]!);
        var (dummy, animal) = (entry["group"]![0]!, entry["group"]![1]!);
        Eq("""[0, 0, 0, 0, -1]""", new JsonArray(dummy["male_count"]!.DeepClone(), dummy["female_count"]!.DeepClone(), dummy["x"]!.DeepClone(), dummy["z"]!.DeepClone(), dummy["texture_id"]!.DeepClone()));
        Eq("""[1, 0, -1200, 3400, -1, 0, 1]""", new JsonArray(animal["male_count"]!.DeepClone(), animal["female_count"]!.DeepClone(), animal["x"]!.DeepClone(), animal["z"]!.DeepClone(),
            animal["texture_id"]!.DeepClone(), animal["radius"]!.DeepClone(), animal["active"]!.DeepClone()));
    }

    [Fact]
    public void TestAHiddenEventMissionPlacesNoNamedAnimal()
    {
        var start = new DateTimeOffset(2030, 10, 1, 0, 0, 0, TimeSpan.Zero);
        var facts = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json")))!;
        facts["events"]!["season"] = O("""{"title": "Season", "missions": [1], "items": [], "community": []}""");
        state = Make("event.db", Catalogue([Lake], OnTest), facts: Facts.Parse(facts.ToJsonString()));
        state.SetSeasonal(new("season", "SEASON", [], start, start.AddDays(10)));
        state.Clock = () => start.ToUnixTimeSeconds();
        Assert.True(state.MissionCall(ME, "activate", "mission_id=1"u8.ToArray()));
        Hunt(state);
        Assert.Single(Spawn(state.ConnectReply(ME)));
        state.Clock = () => start.AddDays(10).ToUnixTimeSeconds();
        Hunt(state);
        Assert.Empty(Spawn(state.ConnectReply(ME)));
    }

    [Fact]
    public void TestAHuntWithNoNamedAnimalGetsTheReplyItGotBeforeAndSoDoesOneWithTheSettingOff()
    {
        var missions = Catalogue([Lake, "Harvest a Test Deer"], OnTest);
        var (on, off) = (Make("on.db", missions), Make("off.db", missions, on: false));
        foreach (var s in new[] { on, off })
        {
            s.MissionCall(ME, "activate", "mission_id=2"u8.ToArray());
            Hunt(s);
        }
        Assert.Equal(Convert.ToHexString(off.ConnectReply(ME)), Convert.ToHexString(on.ConnectReply(ME)));  // the mission with no named animal
        on.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
        off.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
        Assert.Empty(Spawn(off.ConnectReply(ME)));  // off: the guess stands, nothing is placed
        Assert.Single(Spawn(on.ConnectReply(ME)));
    }

    [Fact]
    public void TestOnlyAnAnimalOfTheSpawnMeetsTheObjectiveAtAnyDistanceAndAnotherOfTheSpeciesAtTheSamePlaceDoesNot()
    {
        state = Make("meet.db", Catalogue([Lake], OnTest));
        state.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
        Hunt(state);
        Hb(KillOf(1, population: null));  // an ordinary deer at the place
        Hb(KillOf(2, population: 101));  // an animal of the reserve's own population there
        Hb(KillOf(3, population: 161, x: -1200));  // another named animal's population
        Assert.Equal("", Completed());
        Hb(KillOf(4, population: 160, x: 0, z: 0));  // the spawned animal, 3.6 km away
        Assert.Equal("1", Completed());
    }

    /// <summary>The missions that place an animal are single-player ones, so a multiplayer hunt cannot finish them, whatever it places (#2000, #2402).</summary>
    [Fact]
    public void TestAPlacedAnimalsSinglePlayerMissionStaysOpenWhenItsAnimalIsHarvestedInAMultiplayerHunt()
    {
        state = Make("solo-mp.db", Catalogue([Lake], OnTest + ", \"singleplayer\": true"));
        state.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
        state.HostGame(ME, "host-session", "start=101&loctype=LODGE&reserve=2&time=540&loadout_id=0&name=Camp"u8.ToArray());
        state.ConnectReply(ME, "host-session", "203.0.113.1");
        Hb(KillOf(1, population: 160));
        Assert.Equal("", Completed());
    }

    [Fact]
    public void TestAPlacedGroupHasTheOperatorsCountAndOnlyItsAnimalsMeetTheObjectiveWhereverTheyAreShot()
    {
        var rule = O("""{"1/0": "harvest; species: Test Deer; reserve: Test Reserve; named animal near (-1200, 3400) m, 3 animals, otherwise place TEST_LAKE"}""");
        state = Make("group.db", Catalogue(["Harvest a Test Deer from the herd by the lake"], OnTest), rules: rule);
        state.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
        Hunt(state);
        var entry = Assert.Single(Spawn(state.ConnectReply(ME)))!;
        Assert.Equal(3, (long)entry["group"]![1]!["male_count"]!);  // the herd: three animals in one population
        Assert.Equal(10, (long)entry["group"]![1]!["radius"]!);  // spread around the point, not stacked on it (one animal keeps 0)
        Hb(KillOf(1, population: null));  // an ordinary deer at the lake
        Assert.Equal("", Completed());
        Hb(KillOf(2, population: 160, x: 0, z: 0));  // one of the herd, 3.6 km away
        Assert.Equal("1", Completed());
        Assert.Empty(Spawn(Make("group-off.db", Catalogue(["Harvest a Test Deer from the herd by the lake"], OnTest), on: false, rules: rule).ConnectReply(ME)));  // off: nothing is placed, the place stands
    }

    [Fact]
    public void TestWithPlacementOffAnObjectiveWithOtherwisePlaceIsMetNearItsPointOrByAHunterInTheirPlace()
    {
        var rule = O("""{"1/0": "harvest; species: Test Deer; reserve: Test Reserve; named animal near (-1200, 3400) m, 3 animals, otherwise place TEST_LAKE"}""");
        var missions = Catalogue(["Harvest a Test Deer from the herd by the lake"], OnTest);
        state = Make("off-far.db", missions, on: false, rules: rule);
        state.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
        Hunt(state);
        Hb(KillOf(1, population: null, x: 0, z: 0));  // 3.6 km from the point, in no place
        Assert.Equal("", Completed());
        Hb(Enter("TEST_LAKE"));
        Hb(KillOf(2, population: null, x: 0, z: 0));  // in the place the rule names
        Assert.Equal("1", Completed());
        state = Make("off-near.db", missions, on: false, rules: rule);
        state.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
        Hunt(state);
        Hb(KillOf(3, population: null, x: -1000, z: 3400));  // 200 m from the point, in no place
        Assert.Equal("1", Completed());
    }

    [Fact]
    public void TestTheDryRunWorksOutTheSameIdsInMemoryAndWritesNoFile()
    {
        var rule = O("""{"1/0": "harvest; species: Test Deer; reserve: Test Reserve; named animal near (-1200, 3400) m, 3 animals, otherwise place TEST_LAKE"}""");
        var missions = Catalogue(["Harvest a Test Deer from the herd by the lake"], OnTest);
        var dry = Make("dry-run.db", missions, rules: rule, write: false);
        Assert.False(File.Exists(Path.Combine(tmp, "named_animals.json")));  // the animal is placed in memory only
        dry.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
        state = dry;
        Hunt(dry);
        Hb(KillOf(1, population: 160, x: 0, z: 0));  // the id a placing run gives it, 160
        Assert.Equal("1", Completed());  // judged by the same population
        Assert.False(File.Exists(Path.Combine(tmp, "named_animals.json")));
        Make("written.db", missions, rules: rule);
        Assert.True(File.Exists(Path.Combine(tmp, "named_animals.json")));  // a placing start keeps it
    }

    [Fact]
    public void TestAnObjectiveThatFinishedGetsNoEntryAndAnOrderedOneOnlyOnceTheOnesBeforeItAre()
    {
        var two = "{\"missions\": [{\"id\": 1, \"title\": \"Two\", \"dependencies\": [], \"rewards\": [], \"species\": [1], \"reserves\": [2], \"objectives\": ["
            + "{\"id\": 0, \"title\": \"Harvest a Test Deer\"}, {\"id\": 1, \"title\": \"Then harvest the \\\"Old Mossback\\\" by the lake (X: -1.200, Y: 3.400)\"}]}]}";
        state = Make("order.db", two);
        state.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
        Hunt(state);
        Assert.Empty(Spawn(state.ConnectReply(ME)));  // the first objective is open, the second waits
        Hb(Shot(1));
        Hunt(state);
        Assert.Single(Spawn(state.ConnectReply(ME)));
        Hb(KillOf(2, population: 160));
        Assert.Equal("1", Completed());
        Hunt(state);
        Assert.Empty(Spawn(state.ConnectReply(ME)));  // finished: the animal is gone
    }

    /// <summary>`placed` of each mission of the website's page, by id.</summary>
    static string Placed(State s) => string.Join(" ", s.WebMissions(ME)!["missions"]!.AsArray().Select(m => $"{m!["id"]}:{string.Join(",", m["placed"]!.AsArray().Select(r => (string)r!))}"));

    [Fact]
    public void TestThePageNamesTheReserveOfAPlacedAnimalOnlyWhileItsObjectiveIsOpen()
    {
        // 1: an ordered objective whose animal waits for the first one; 2: no placed animal
        var missions = "{\"missions\": [{\"id\": 1, \"title\": \"Two\", \"dependencies\": [], \"rewards\": [], \"species\": [1], \"reserves\": [2], \"objectives\": ["
            + "{\"id\": 0, \"title\": \"Harvest a Test Deer\"}, {\"id\": 1, \"title\": \"Then harvest the \\\"Old Mossback\\\" by the lake (X: -1.200, Y: 3.400)\"}]}, "
            + "{\"id\": 2, \"title\": \"Fox\", \"dependencies\": [], \"rewards\": [], \"objectives\": [{\"id\": 0, \"title\": \"Harvest a Test Fox\"}]}]}";
        state = Make("page.db", missions);
        Assert.Equal("1: 2:", Placed(state));  // not active
        ActivateAll();
        Assert.Equal("1: 2:", Placed(state));  // the first objective is open, the animal's waits: a hunt would place nothing
        Hunt(state);
        Hb(Shot(1));
        Assert.Equal("1:Test Reserve 2:", Placed(state));
        Hunt(state);
        Hb(KillOf(2, population: 160));
        Assert.Equal("1", Completed());
        Assert.Equal("1: 2:", Placed(state));  // finished
    }

    [Fact]
    public void TestThePageNamesTheReserveOfASpawnRulesAnimalsAndNoneWithTheSettingOff()
    {
        var missions = Catalogue([Pond], OnTest);
        foreach (var on in new[] { true, false })
        {
            state = Make($"page-spawn-{on}.db", missions, on: on, rules: Rules(("1/0", Tracks)));
            state.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
            Assert.Equal(on ? "1:Test Reserve" : "1:", Placed(state));
        }
    }

    /// <summary>A single-hunt mission of the two objectives, active, after a hunt with one `kill`.</summary>
    void OneHunt(string db, string first, string second, JsonNode[] kill)
    {
        state = Make(db, "{\"missions\": [{\"id\": 1, \"title\": \"Two\", \"singleExpedition\": true, \"dependencies\": [], \"rewards\": [], \"species\": [1], \"reserves\": [2], \"objectives\": ["
            + $"{{\"id\": 0, \"title\": \"{first}\"}}, {{\"id\": 1, \"title\": \"{second}\"}}]}}]}}");
        ActivateAll();
        Hunt(state);
        Hb(kill);
    }

    [Fact]
    public void TestThePageNamesTheReserveAgainAfterAHuntThatHarvestedThePlacedAnimalOfAnUnfinishedSingleHuntMission()
    {
        OneHunt("page-single.db", "Harvest the \\\"Old Mossback\\\" by the lake (X: -1.200, Y: 3.400)", "Harvest a Test Fox", KillOf(1, population: 160));
        Assert.Equal("1:Test Reserve", Placed(state));  // the next launch forgets the harvest
        Hunt(state);
        Assert.Single(Spawn(state.ConnectReply(ME)));
    }

    [Fact]
    public void TestThePageNamesNoReserveWhenASingleHuntMissionsNextHuntWaitsForTheFirstObjectiveAgain()
    {
        OneHunt("page-single-ordered.db", "Harvest a Test Deer", "Then harvest the \\\"Old Mossback\\\" by the lake (X: -1.200, Y: 3.400)", Shot(1));
        Assert.Equal("1:", Placed(state));  // the next launch forgets the first objective
        Hunt(state);
        Assert.Empty(Spawn(state.ConnectReply(ME)));
    }

    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));

    /// <summary>Sends a service's requests through the loopback server, whatever host they name.</summary>
    sealed class Via(HttpClient server) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var copy = new HttpRequestMessage(request.Method, request.RequestUri) { Content = request.Content };
            foreach (var h in request.Headers) copy.Headers.TryAddWithoutValidation(h.Key, h.Value);
            return server.SendAsync(copy, ct);
        }
    }

    [Fact]
    public async Task TestTheLauncherReadsOverHttpWhereAnActiveMissionsAnimalIsUntilItIsHarvested()
    {
        state = Make("page-http.db", "{\"missions\": [{\"id\": 1, \"title\": \"Two\", \"dependencies\": [], \"rewards\": [], \"species\": [1], \"reserves\": [2], \"objectives\": ["
            + "{\"id\": 0, \"title\": \"Harvest the \\\"Old Mossback\\\" by the lake (X: -1.200, Y: 3.400)\"}, {\"id\": 1, \"title\": \"Harvest a Test Fox\"}]}]}");
        await using var server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
        var browser = new Resurgence.Services.ServerCookie { Value = state.Store.CreateWebSession(ME, TimeSpan.FromHours(1)), Host = "web.test" };
        var service = new Resurgence.Services.ServerMissionsService(new HttpClient(new Via(server.Http)) { BaseAddress = new Uri("http://web.test/") }, browser,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Resurgence.Services.ServerMissionsService>.Instance);

        async Task<(string State, string Placed)> Read()
        {
            var m = Assert.Single((await service.RegularAsync()).Missions);
            return (m.State, string.Join(",", m.Placed!));
        }

        Assert.Equal(("available", ""), await Read());
        Assert.True((await service.ActivateAsync(1)).Ok);
        Assert.Equal(("active", "Test Reserve"), await Read());
        Hunt(state);
        Assert.Single(Spawn(state.ConnectReply(ME)));  // where the line says, when the hunt starts
        Hb(KillOf(1, population: 160));
        Assert.Equal(("active", ""), await Read());  // its objective is finished, the mission is not
    }

    [Fact]
    public void TestObjectivesNamingTheSameAnimalShareItsPopulationAndAnotherPlaceTakesTheNextOne()
    {
        state = Make("share.db", Catalogue([Lake, Lake.Replace("Harvest the", "Kill the"), Lake.Replace("3.400", "3.500")], OnTest));
        ActivateAll();
        Hunt(state);
        var spawn = Spawn(state.ConnectReply(ME));
        Eq("[160, 161]", new JsonArray(spawn.Select(e => e!["population_id"]!.DeepClone()).ToArray()));
        Hb(KillOf(1, population: 160));
        Assert.Equal("1,2", Completed());  // both objectives that name it
        Assert.Contains("named animals placed (spawn_named_animals): 3 objectives in 2 populations, 0 named-animal objectives keep the 1000 m guess or are never met", state.MissionCoverage());
    }

    [Fact]
    public void TestAnOperatorEntryGivesTheSpeciesGenderCoatReserveAndPlaceOfATitleWithNoQuotes()
    {
        state = Make("rule.db", Catalogue(["Harvest the angry blonde Test Deer near the lake"], ", \"reserves\": [2, 3]"),
            rules: new() { ["1/0"] = "harvest; species: Test Deer; female; coat: blonde; reserve: Test Reserve; named animal near (500, -700) m" });
        state.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
        Hunt(state);
        var animal = Assert.Single(Spawn(state.ConnectReply(ME)))!["group"]![1]!;
        Eq("[0, 1, 500, -700, 6]", new JsonArray(animal["male_count"]!.DeepClone(), animal["female_count"]!.DeepClone(), animal["x"]!.DeepClone(), animal["z"]!.DeepClone(), animal["texture_id"]!.DeepClone()));
        Hb(Shot(1, gender: 1, texture: 6, x: 500, z: -700));  // a female blonde deer at the place: not the spawn
        Assert.Equal("", Completed());
        var spawned = Shot(2, gender: 1, texture: 6);
        spawned[0]!["population"] = 160;
        Hb(spawned);
        Assert.Equal("1", Completed());
    }

    [Fact]
    public void ANamedAnimalInACoatOfALaterContentPackageIsPlacedOnlyForAGameThatHasIt()
    {
        var facts = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json")))!;
        facts["content_coats"]!["1"] = O("""{"event": "christmas", "base_texture": "plain.dds", "coats": [6], "min_content_version": {"6": 17}}""");
        state = Make("coat.db", Catalogue(["Harvest the angry blonde Test Deer near the lake"], ", \"reserves\": [2, 3]"),
            rules: new() { ["1/0"] = "harvest; species: Test Deer; female; coat: blonde; reserve: Test Reserve; named animal near (500, -700) m" }, facts: Facts.Parse(facts.ToJsonString()));
        state.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
        Hunt(state);
        var today = state.Store.CreateToken(ME, launch: "today");
        state.SetSpeciesContent(ME, today, true);  // no version: today's content, not the later package's
        Hunt(state);
        Assert.Empty(Spawn(state.ConnectReply(ME, today)));
        var session = state.Store.CreateToken(ME, launch: "later");
        state.SetSpeciesContent(ME, session, true, new(17, ""));
        Hunt(state);
        Assert.Single(Spawn(state.ConnectReply(ME, session)));
        // hosted on a hunt without event content, the placed coat refuses nobody: a game that lacks it draws another
        state.CreateAccount(2, "mate");
        state.HostGame(ME, session, "start=101&reserve=2&name=Camp&max_players=3"u8.ToArray());
        state.ConnectReply(ME, session, "203.0.113.1");
        state.HeartbeatReply(ME, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        var game = (long)Reply(state.NetworkListReply())[0]!["id"]!;
        Assert.Null(state.JoinGame(2, System.Text.Encoding.ASCII.GetBytes($"start=101&reserve=2&network_id={game}&content_version=16")).Error);
    }

    [Fact]
    public void TestAnIdNeverMovesWhenAnEarlierMissionBecomesPlaceableLater()
    {
        var missions = Catalogue(["Harvest Old Mossback the Test Deer", Lake], OnTest);  // 1: a name with no quotes, not read yet; 2: the lake's animal
        state = Make("keep.db", missions);
        ActivateAll();
        Hunt(state);
        Assert.Equal(160, (long)Assert.Single(Spawn(state.ConnectReply(ME)))!["population_id"]!);
        Hb(KillOf(1, population: 160, x: 0, z: 0));
        Assert.Equal("2", Completed());
        // the operator's entry now places mission 1's animal: it takes the next id, and the harvest of 160 stays mission 2's
        var later = Make("keep.db", missions, rules: new() { ["1/0"] = "harvest; species: Test Deer; reserve: Test Reserve; named animal near (500, -700) m" });
        Assert.Equal(161, (long)Assert.Single(Spawn(later.ConnectReply(ME)))!["population_id"]!);
        Assert.Equal(0, later.ConfirmMissions());
        Assert.StartsWith("would reopen 0 objectives in 0 missions", later.RollbackMissions(apply: false).Last());
        Assert.Equal("2", Completed(of: later));
    }

    [Fact]
    public void TestAnAnimalTheServerCannotPlaceKeepsTheGuessAndGetsNoEntry()
    {
        // 1: no reserve (two listed, none in the title); 2: a coat word of several ids; 3: no species; 4: no place at all
        var missions = Catalogue(["Harvest the \"A\" by the lake (X: 1.200, Y: 3.400)", "Harvest the \"B\" by the lake (X: 1.200, Y: 3.400)",
                                  "Harvest the \"C\" by the lake (X: 1.200, Y: 3.400)", "Harvest the \"D\""], ", \"species\": [1], \"reserves\": [2, 3]");
        var rules = new JsonObject
        {
            ["2/0"] = "harvest; species: Test Deer; coat: albino; reserve: Test Reserve; named animal near (10, 20) m",
            ["3/0"] = "harvest; named animal near (10, 20) m; reserve: Test Reserve",
        };
        state = Make("none.db", missions, rules: rules);
        ActivateAll();
        Hunt(state);
        Assert.Empty(Spawn(state.ConnectReply(ME)));
        Hb(Shot(1, x: 1300, z: 3300));  // within 1000 m of the place of 1: the guess is what meets it
        Assert.Contains("1", Completed().Split(','));
        Assert.Contains("named animals placed (spawn_named_animals): 0 objectives in 0 populations, 4 named-animal objectives keep the 1000 m guess or are never met", state.MissionCoverage());
    }

    [Fact]
    public void TestNoEntryWhenTheSpeciesIsUnlicensedOrNotOnTheReserve()
    {
        var missions = Catalogue([Lake], OnTest);
        state = Make("licence.db", missions, connectOf: c => c["spawn_licenses"] = JsonNode.Parse("[1, 2]"));
        state.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
        Hunt(state);
        Assert.Empty(Spawn(state.ConnectReply(ME)));  // species 1 is 2: not available
        var home = Make("home.db", missions, connectOf: c => c["populations"] = new JsonArray());
        home.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
        Hunt(home);
        Assert.Empty(Spawn(home.ConnectReply(ME)));  // no deer population on the reserve: no density map to name
        var taken = Make("taken.db", missions, connectOf: c => c["populations"]!.AsArray().Add(O("""{"index": 160, "animal": "coyote", "density_map": "coyote", "reserve": 2, "groups": []}""")));
        taken.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
        Hunt(taken);
        Assert.Empty(Spawn(taken.ConnectReply(ME)));  // a row has that id: the entry would replace it
    }

    [Fact]
    public void TestASpotOfTheSpawnedAnimalMeetsASpotObjective()
    {
        state = Make("spot.db", Catalogue(["Spot the \"Old Mossback\" by the lake (X: -1.200, Y: 3.400)"], OnTest));
        state.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
        Hunt(state);
        Assert.Single(Spawn(state.ConnectReply(ME)));
        Hb(Spot(1));
        Assert.Equal("", Completed());
        var spawned = Spot(2);
        spawned[0]!["population"] = 160;
        Hb(spawned);
        Assert.Equal("1", Completed());
    }

    [Fact]
    public void TestTheStartsRecheckTheRollbackAndTheLivePathJudgeAKillTheSame()
    {
        var missions = Catalogue([Lake], OnTest);
        var guess = Make("judge.db", missions, on: false);  // the 1000 m guess finishes it for an ordinary deer
        guess.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
        state = guess;
        Hunt(state);
        Hb(KillOf(1, population: null));
        Assert.Equal("1", Completed());
        var placed = Make("judge.db", missions);
        var dry = placed.RollbackMissions(apply: false).ToList();
        Assert.StartsWith("would reopen 1 objectives in 1 missions", dry.Last());  // the spawn is the only animal that meets it now
        Assert.Equal(0, placed.ConfirmMissions());

        var live = Make("live.db", missions);
        live.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
        state = live;
        Hunt(state);
        Hb(KillOf(2, population: 160, x: 0, z: 0));
        Assert.Equal("1", Completed());
        Assert.StartsWith("would reopen 0 objectives in 0 missions", Make("live.db", missions).RollbackMissions(apply: false).Last());
    }

    [Fact]
    public void TestTheStartsRecheckFinishesAnObjectiveFromAHarvestOfTheSpawnAlreadyMade()
    {
        var missions = Catalogue(["Harvest the \"Old Mossback\" by the lake (X: -1.200, Y: 3.400) while whistling"], OnTest);
        state = Make("later.db", missions);  // not understood: no kill meets it yet
        state.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
        Hunt(state);
        Hb(KillOf(1, population: 160));
        Assert.Equal("", Completed());
        var later = Make("later.db", missions, rules: new() { ["1/0"] = "harvest; species: Test Deer; reserve: Test Reserve; named animal near (-1200, 3400) m" });
        Assert.Equal(1, later.ConfirmMissions());
        Assert.Equal("1", Completed(of: later));
    }

    const long Hunter = 2002;  // an ordinary account: the boards leave the server's own out

    /// <summary>A server whose Christmas event, on the reserve of `Hunt` (the game's number 1), draws the Test Deer as a client-side species (62), with two missions: a `spawn` group's and a named animal's.</summary>
    State MakeChristmas(string file, int[] covers, int minVersion = 0, int[]? own = null, DateTimeOffset? now = null, string group = "spawn 6 Test Deer near (100, 200) m")
    {
        var facts = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json")))!;
        facts["client_species"] = new JsonObject
        {
            ["62"] = O($$"""{"base": 1, "type": "community_62", "event": "christmas"{{(minVersion == 0 ? "" : $", \"min_content_version\": {minVersion}")}}{{(own is null ? "" : $", \"reserves\": [{string.Join(",", own)}]")}}}"""),
        };
        var s = Make(file, Catalogue(["Harvest a Test Deer from the tower", Lake], OnTest), rules: Rules(("1/0", "harvest; species: Test Deer; reserve: Test Reserve; " + group)),
                     connectOf: c =>
                     {
                         c["spawn_licenses"] = new JsonArray(0, 1);
                         c["species"] = new JsonArray(O("""{"scale_factor": 1.0, "variant_id": 0}"""), O("""{"scale_factor": 1.0, "variant_id": 1}"""));  // the trophy is scored with its scale
                     }, facts: Facts.Parse(facts.ToJsonString()));
        var opens = new DateTimeOffset(2031, 12, 19, 0, 0, 0, TimeSpan.Zero);
        s.Clock = () => (now ?? opens.AddDays(1)).ToUnixTimeSeconds();
        s.SetSeasonal(new("christmas", "CHRISTMAS", covers, opens, opens.AddDays(14)));
        s.CreateAccount(Hunter, "alpha");
        return s;
    }

    /// <summary>A new hunt's connect of a game started with a launcher that reported the event's content (`content`), or one that reported nothing.</summary>
    JsonNode ChristmasConnect(State s, bool content = true)
    {
        var session = s.Store.CreateToken(Hunter, launch: content ? "with" : "without");
        if (content)
            s.SetSpeciesContent(Hunter, session, true);
        s.MissionCall(Hunter, "activate_all_available", []);
        s.NoteLaunch(Hunter, "start=101&reserve=2"u8.ToArray());
        return Reply(s.ConnectReply(Hunter, session, "203.0.113.1"));
    }

    [Fact]
    public void TestASpawnGroupIsTheEventsKindWhereTheEventDrawsItAndItsHarvestStillCounts()
    {
        state = MakeChristmas("christmas.db", [1]);
        var plain = ChristmasConnect(state, content: false)["spawn"]!.AsArray();
        Assert.Equal([1L, 1L], plain.Select(e => (long)e!["species"]!));  // the group and the named animal
        var reply = ChristmasConnect(state);
        var spawn = reply["spawn"]!.AsArray();
        var group = plain[0]!.DeepClone();
        group["species"] = 62;
        Eq(group.ToJsonString(), spawn[0]);  // only its species: the same population, animals, place, map and free coat
        Eq(plain[1]!.ToJsonString(), spawn[1]);  // the named animal
        Assert.Equal(1, (long)reply["spawn_licenses"]![62]!);

        // the harvest's own time is the real clock's, so the window is wide
        state.LoadCompetitions(JsonNode.Parse("""[{"id": 1000001, "name": "Test Cup", "from": "2020-01-01T00:00:00Z", "until": "2040-01-01T00:00:00Z", "rule": {"species": 1, "client_species": 62, "metric": "weight"}, "prizes": []}]"""));
        var events = KillOf(1, population: (long)group["population_id"]!, x: 100, z: 200);
        events[0]["species"] = 62;
        events[1]["species"] = 63;  // a shot carries the catalogue id + 1
        events[1]["ammunition_id"] = 10;  // permitted for species 1: the harvest has a score
        events[^1]["extended_species"] = 62;
        var antler = O("""
            {"circumference_h1": 200, "circumference_h2": 180, "circumference_h3": 160, "circumference_h4": 140, "palm_length": 300, "palm_width": 200, "brow_palm_width": 100, "top_palm_width": 100, "top_palm_length": 100,
             "nof_points_excluding_brows": 6, "nof_brow_points": 2, "points": [{"length": 60000, "type": 0}, {"length": 300, "type": 1}, {"length": 300, "type": 2}, {"length": 300, "type": 3}]}
            """);
        var trophy = O("""{"event": 22, "individual": 1, "greatest_spread": 900, "tip_to_tip_spread": 800, "inside_spread_of_main_beams": 700, "weight": 9000, "volume": 200000, "color": 2, "pearling": 1, "coronets": 1, "age_rings": 1, "horn_curve": 1}""");
        (trophy["left_antler"], trophy["right_antler"]) = (antler.DeepClone(), antler.DeepClone());
        state.HeartbeatReply(Hunter, Events([.. events[..^1], trophy, events[^1]]));  // a harvest without a trophy scores 0 and is on no board
        Assert.Equal("1", Completed(Hunter));  // the group's mission; the named animal's stays open
        Assert.Equal(1L, (long)Reply(state.HarvestReply(Hunter, 1)!)["species"]!);
        using var con = state.Store.Open(Hunter);
        Assert.Equal(90.0, (double)con.Scalar("SELECT value FROM competition_entries WHERE account_id = $a AND competition = 1000001")!);
    }

    [Fact]
    public void TestAGroupANamedAnimalSharesStaysAsTheNamedAnimals()
    {
        state = MakeChristmas("shared.db", [1], group: "spawn 1 Test Deer near (-1200, 3400) m, 95 to 119 kg");  // the animal `Lake` names
        var reply = ChristmasConnect(state);
        var entry = Assert.Single(reply["spawn"]!.AsArray())!;
        var animal = entry["group"]![1]!;
        Assert.Equal((1L, 0L, 0L), ((long)entry["species"]!, (long)animal["min_weight"]!, (long)animal["max_weight"]!));
    }

    [Theory]
    [InlineData("the event covers another reserve", new[] { 5 }, 0, null, false)]
    [InlineData("the kind has its own reserves", new[] { 1 }, 0, new[] { 10 }, false)]
    [InlineData("the game's content is older", new[] { 1 }, 1000, null, false)]
    [InlineData("the event is over", new[] { 1 }, 0, null, true)]
    public void TestASpawnGroupStaysAsItIsWhereTheEventsKindIsNotDrawn(string why, int[] covers, int minVersion, int[]? own, bool over)
    {
        state = MakeChristmas("plain.db", covers, minVersion, own, over ? new DateTimeOffset(2032, 2, 1, 0, 0, 0, TimeSpan.Zero) : null);
        var spawn = ChristmasConnect(state)["spawn"]!.AsArray();
        Assert.True(spawn.Count > 0 && spawn.All(e => (long)e!["species"]! == 1), why);
    }

    const string Pond = "Look for the tracks near the pond";
    const string Tracks = "track; clues: footprints x1; footprints of each of Test Deer, Test Wolf within 300 m of (1000, 2000); spawn 6 Test Deer near (1050, 2050) m";

    [Fact]
    public void TestASpawnsWeightsGoIntoTheGroupAndNotIntoItsPopulation()
    {
        State Weighed(string words) => Make("weights.db", Catalogue([Pond], OnTest), rules: Rules(("1/0", Tracks + words)));
        JsonNode Entry(State s)
        {
            s.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
            Hunt(s);
            return Assert.Single(Spawn(s.ConnectReply(ME)))!;
        }
        var free = Entry(Weighed(""));
        Assert.Equal((0L, 0L), ((long)free["group"]![1]!["min_weight"]!, (long)free["group"]![1]!["max_weight"]!));
        state = Weighed(", 95 to 119 kg");  // the same data folder: its `named_animals.json` keeps the id
        var weighed = Entry(state);
        var expected = free.DeepClone();
        expected["group"]![1]!["min_weight"] = 95;
        expected["group"]![1]!["max_weight"] = 119;
        Eq(expected.ToJsonString(), weighed);
        Assert.Contains("near (1050, 2050) m, 95 to 119 kg", state.RuleLines().Single());
    }

    [Fact]
    public void TestOneGroupWithTwoWeightRangesStopsTheStart()
    {
        var e = Assert.Throws<InvalidDataException>(() => Make("two-weights.db", Catalogue([Pond, "Look for the tracks near the pond again"], OnTest),
            rules: Rules(("1/0", Tracks), ("2/0", Tracks + ", 95 to 119 kg"))));
        Assert.Contains("\"2/0\"", e.Message);
        Assert.Contains("other weights", e.Message);
    }

    const string Herd = "harvest; species: Test Deer; reserve: Test Reserve; named animal near (-1200, 3400) m, 6 animals";
    const string Graze = "Harvest a Test Deer from the herd by the lake";

    [Fact]
    public void TestANamedGroupsWeightsGoIntoTheGroupAndNotIntoItsPopulationAndItStaysItsSpecies()
    {
        JsonNode Entry(State s)
        {
            s.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
            Hunt(s);
            return Assert.Single(Spawn(s.ConnectReply(ME)))!;
        }
        var missions = Catalogue([Graze], OnTest);
        State Weighed(string words) => Make("named-weights.db", missions, rules: Rules(("1/0", Herd + words + ", otherwise place TEST_LAKE")));
        var free = Entry(Weighed(""));
        Assert.Equal((0L, 0L), ((long)free["group"]![1]!["min_weight"]!, (long)free["group"]![1]!["max_weight"]!));
        state = Weighed(", 95 to 119 kg");  // the same data folder: its `named_animals.json` keeps the id
        var expected = free.DeepClone();
        expected["group"]![1]!["min_weight"] = 95;
        expected["group"]![1]!["max_weight"] = 119;
        Eq(expected.ToJsonString(), Entry(state));
        var line = state.RuleLines().Single();
        Assert.Contains("named animal near (-1200, 3400) m, 6 animals, 95 to 119 kg, otherwise place TEST_LAKE", line);
        Assert.Equal(state.RuleShapes(), Make("named-weights-back.db", missions, rules: Rules(("1/0", line.Split(" => ")[1]))).RuleShapes());

        state = MakeChristmas("named-christmas.db", [1], group: "named animal near (100, 200) m, 6 animals, 95 to 119 kg");
        var drawn = ChristmasConnect(state)["spawn"]!.AsArray();
        Assert.True(drawn.Count > 0 && drawn.All(e => (long)e!["species"]! == 1), "no event kind");
    }

    [Theory]
    [InlineData("named animal near (-1200, 3400) m, 6 animals, 0 to 5 kg", "a weight in kg")]
    [InlineData("named animal near (-1200, 3400) m, 6 animals, 119 to 95 kg", "above the second")]
    [InlineData("named animal near (-1200, 3400) m, 6 animals, 1 to 1.7 kg", "no condition the server knows")]
    [InlineData("named animal near (-1200, 3400) m, 95 to 119 kg", "no condition the server knows")]
    [InlineData("named animal near (-1200, 3400) m, 1 animals, 95 to 119 kg", "2 animals or more")]
    public void TestABadRangeOfANamedGroupStopsTheStartWithTheEntrysKey(string words, string fragment)
    {
        var e = Assert.Throws<InvalidDataException>(() => Make("named-bad.db", Catalogue([Graze], OnTest), rules: Rules(("1/0", "harvest; species: Test Deer; reserve: Test Reserve; " + words))));
        Assert.Contains("\"1/0\"", e.Message);
        Assert.Contains(fragment, e.Message);
    }

    [Theory]
    [InlineData(", 96 to 119 kg")]
    [InlineData("")]
    public void TestOneNamedGroupWithTwoWeightRangesStopsTheStart(string second)
    {
        var e = Assert.Throws<InvalidDataException>(() => Make("named-two.db", Catalogue([Graze, "Harvest another Test Deer from the herd by the lake"], OnTest),
            rules: Rules(("1/0", Herd + ", 95 to 119 kg"), ("2/0", Herd + second))));
        Assert.Contains("\"2/0\"", e.Message);
        Assert.Contains("other weights", e.Message);
    }

    /// <summary>A footprint of the animal `individual` of `species` found at (x, z).</summary>
    static JsonNode[] Print(int individual, int species, int x, int z) =>
    [
        O($$"""{"event": 7, "individual": {{individual}}, "species": {{species}}, "gender": 0, "weight_grams": 90000, "texture": 0, "special": 0}"""),
        O($$"""{"event": 12, "individual": {{individual}}, "track_type": 2, "x": {{x}}, "z": {{z}}}"""),
    ];

    [Fact]
    public void TestASpawnRuleLoadsAndPrintsBackAsItWasWrittenAndReadsBackAsTheSameRule()
    {
        var missions = Catalogue([Pond]);  // no reserve listed: none is added to the entry, which then prints as written
        var s = Make("spawn-print.db", missions, rules: Rules(("1/0", Tracks)));
        var line = s.RuleLines().Single();
        Assert.EndsWith($"=> {Tracks}", line);
        Assert.Equal(s.RuleShapes(), Make("spawn-print-back.db", missions, rules: Rules(("1/0", line.Split(" => ")[1]))).RuleShapes());
        Assert.DoesNotContain(s.RuleWarnings(), w => w.Contains("never met", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("track; clues: footprints x1; spawn 6 Test Unicorn near (1050, 2050) m", "no species")]
    [InlineData("track; clues: footprints x1; spawn 0 Test Deer near (1050, 2050) m", "a herd size")]
    [InlineData("track; clues: footprints x1; spawn 21 Test Deer near (1050, 2050) m", "a herd size")]
    [InlineData("track; clues: footprints x1; spawn 6 Test Deer near (16385, 2050) m", "no point of the map")]
    [InlineData("track; clues: footprints x1; spawn 6 Test Deer near (1050, -16385) m", "no point of the map")]
    [InlineData("track; clues: footprints x1; spawn 6 Test Deer near (0, 0) m", "no point of the map")]
    [InlineData("track; clues: footprints x1; spawn 6 any species except Test Deer near (1050, 2050) m", "not one species")]
    [InlineData("track; clues: footprints x1; spawn 6 Test Deer near (1050, 2050) m; spawn 2 Test Wolf near (1, 1) m", "one \"spawn\"")]
    [InlineData("harvest; species: Test Deer; named animal near (10, 20) m; spawn 2 Test Wolf near (1, 1) m", "one \"spawn\"")]
    [InlineData("track; clues: footprints x1; spawn 6 Test Deer near (1050, 2050) m, 0 to 5 kg", "a weight in kg")]
    [InlineData("track; clues: footprints x1; spawn 6 Test Deer near (1050, 2050) m, 119 to 95 kg", "above the second")]
    public void TestABadSpawnStopsTheStartWithTheEntrysKey(string rule, string fragment)
    {
        var e = Assert.Throws<InvalidDataException>(() => Make("spawn-bad.db", Catalogue([Pond], OnTest), rules: Rules(("1/0", rule))));
        Assert.Contains("\"1/0\"", e.Message);
        Assert.Contains(fragment, e.Message);
    }

    [Fact]
    public void TestTheConnectOfAHuntInTheReserveHasOneSpawnEntryForTheOpenObjectiveOfAnActiveMissionOnly()
    {
        var missions = Catalogue([Pond], OnTest);
        state = Make("spawn-entry.db", missions, rules: Rules(("1/0", Tracks)));
        Hunt(state);
        Assert.Empty(Spawn(state.ConnectReply(ME)));  // not active
        state.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
        Hunt(state, 201, 3);
        Assert.Empty(Spawn(state.ConnectReply(ME)));  // another reserve
        Hunt(state);
        var entry = Assert.Single(Spawn(state.ConnectReply(ME)))!;
        Assert.Equal(160, (long)entry["population_id"]!);
        Assert.Equal(1, (long)entry["species"]!);
        var group = entry["group"]![1]!;
        Eq("[6, 0, 1050, 2050, -1, 10, 1, 1050, 2050, 21600]", new JsonArray(group["male_count"]!.DeepClone(), group["female_count"]!.DeepClone(), group["x"]!.DeepClone(), group["z"]!.DeepClone(),
            group["texture_id"]!.DeepClone(), group["radius"]!.DeepClone(), group["active"]!.DeepClone(), group["interest_x"]!.DeepClone(), group["interest_z"]!.DeepClone(), group["interest_time"]!.DeepClone()));
        var off = Make("spawn-entry-off.db", missions, on: false, rules: Rules(("1/0", Tracks)));
        off.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
        Hunt(off);
        Assert.Empty(Spawn(off.ConnectReply(ME)));  // off: the objective is open in the reserve and nothing is placed
        Hb(Print(1, 1, 1000, 2000));
        Hb(Print(2, 56, 1000, 2000));
        Assert.Equal("1", Completed());
        Hunt(state);
        Assert.Empty(Spawn(state.ConnectReply(ME)));  // finished
    }

    [Fact]
    public void TestASpawnThatPlacesNothingWarnsAndOneThatPlacesDoesNot()
    {
        const string Warning = "warning spawn: mission 1 objective 0: the spawn places nothing";
        var several = Make("spawn-warn.db", Catalogue([Pond], ", \"species\": [1], \"reserves\": [2, 3]"), rules: Rules(("1/0", Tracks)));  // two reserves, none stated
        Assert.Contains(several.RuleWarnings(), w => w.StartsWith(Warning, StringComparison.Ordinal));
        Assert.Contains(several.MissionCoverage(), w => w.StartsWith(Warning, StringComparison.Ordinal));
        var stated = Make("spawn-warn-ok.db", Catalogue([Pond], ", \"species\": [1], \"reserves\": [2, 3]"), rules: Rules(("1/0", Tracks + "; reserve: Test Reserve")));
        Assert.DoesNotContain(stated.RuleWarnings(), w => w.StartsWith("warning spawn", StringComparison.Ordinal));
        Assert.DoesNotContain(Make("spawn-warn-off.db", Catalogue([Pond], ", \"reserves\": [2, 3]"), on: false, rules: Rules(("1/0", Tracks))).RuleWarnings(), w => w.StartsWith("warning spawn", StringComparison.Ordinal));  // off: placing is not asked for
        // the 20 places of reserve 2 are taken by 20 other points: the 21st group keeps no place
        Directory.CreateDirectory(Path.Combine(tmp, "full"));  // its own named_animals.json: the other tests of the class share the folder
        var full = Make("full/spawn-warn-full.db", Catalogue(Enumerable.Repeat(Pond, 21), OnTest), rules: Rules([.. Enumerable.Range(1, 21).Select(i => ($"{i}/0", $"track; clues: footprints x1; spawn 1 Test Deer near ({i}, 5) m"))]));
        Assert.Single(full.RuleWarnings(), w => w.Contains("places nothing", StringComparison.Ordinal));
    }

    [Fact]
    public void TestASpawnRuleJudgesAsWithoutItOnTheFootprintsOfEachSpeciesWithinItsRadiusInEitherOrder()
    {
        var missions = Catalogue([Pond], OnTest);
        var without = "track; clues: footprints x1; footprints of each of Test Deer, Test Wolf within 300 m of (1000, 2000)";
        foreach (var (name, rule) in new[] { ("with", Tracks), ("without", without) })
            foreach (var order in new[] { false, true })
            {
                state = Make($"spawn-judge-{name}-{order}.db", missions, rules: Rules(("1/0", rule)));
                state.MissionCall(ME, "activate", "mission_id=1"u8.ToArray());
                Hunt(state);
                var (deer, wolf) = (Print(1, 1, 1100, 2000), Print(2, 56, 1000, 2299));
                Hb(order ? wolf : deer);
                Assert.Equal("", Completed());  // one species alone
                Hb(Print(3, order ? 1 : 56, 1000, 2301));  // the other species 301 m away
                Assert.Equal("", Completed());
                Hb(order ? deer : wolf);
                Assert.Equal("1", Completed());  // within 300 m, whichever animal it is
            }
    }
}
