using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Replay;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The server's starting data without data files: a fake install (tiny files in a temp folder) and a small facts file.</summary>
[Collection("ProcessState")]  // a test swaps the process-wide Console.Out
public class InstallTests : IDisposable
{
    const string SAMPLE = """
        {"account": {"account_id": 999, "avatar": 5, "avatar_id": 5, "avatar_url": "https://sample.example/a.jpg", "face": 3,
                     "gender": 1, "handle": "sample_person", "hostname": "sample_person", "hunterscore": 6000, "membership": 2,
                     "fullbody_avatar": 888, "user_id": 998},
         "account_info": {"email": "sample@example.test", "steam_id": "steam-sample", "uuid": "u-1", "user_id": 998},
         "network": {"handle": "sample_person", "ip": "203.0.113.9", "host": 998, "user_id": 998},
         "config": {"domains": {"main": "sample.example"}},
         "boost": {"boost": [{"item": {"id": 8}, "own": true}]},
         "user_stats": {"achievement_stats": [{"category_id": 1, "group_id": 2, "id": 3, "triggers": {"a": 41}, "value": 77}],
                        "bust_through_score": 9, "user_stats": {"animal": {"0": {"kills": 5}}, "distance": 12345}},
         "expedition": {"expedition_id": 123, "lodge": 900, "x": -1.0, "y": 2.0, "z": 3.0},
         "inventory": {"items": [{"item_id": 1, "slot": 3, "guid": "55", "metadata": {}, "units": null}],
                       "infos": [{"item_id": 1, "units": -2}], "active_services": {"UNLIMITED_AMMO": 0}},
         "wallet": {"em": 4321, "gm": 25},
         "skills": {"spotting": [6, 3], "tracking": [2, 1], "weapon": {"1000": 4}},
         "spawn": [{"population_id": 1}], "competitions": [{"id": 1}],
         "ethical": [[14, 15], [15]], "species": [{"scale_factor": 1.0}, {"scale_factor": 0.8}]}
        """;

    const string ITEMS = """
        [{"id": 257, "define": "TEST_SHOTGUN", "cat": "WEAPON", "group": "ITEM_GROUP_WEAPON", "type": "WEAPON", "name": "Test Shotgun",
          "price": 0, "units": -2, "inventory": {"weight": 3500}},
         {"id": 14, "define": "TEST_SHELLS", "cat": "AMMO", "group": "ITEM_GROUP_AMMO", "type": "AMMO", "name": "Test Shells",
          "price": 4, "silver_price": 68, "units": 30, "unit_name": "shells", "inventory": {"weight": 850}, "sponsor_image": "brand.jpg",
          "extra": {"ammo": {"velocity_falloff": 1, "penetration_factor": 22, "wounding_factor": 28, "ammo_velocity": 400, "mass": 0.02}}},
         {"id": 15, "define": "TEST_SLUGS", "cat": "AMMO", "group": "ITEM_GROUP_AMMO", "type": "AMMO", "client_type": "SPECIAL",
          "name": "Test Slugs", "price": 9, "units": 10, "unit_name": "slugs"},
         {"id": 500, "define": "TEST_BARE_TOP", "name": "Bare Top", "price": 5, "extra": {"arm_type": 1}, "inventory": {"weight": 10}},
         {"id": 501, "define": "TEST_SLEEVED_TOP", "name": "Sleeved Top", "price": 5, "extra": {"arm_type": 0}, "inventory": {"weight": 10}},
         {"id": 600, "define": "TEST_DOG", "cat": "DOGS", "group": "ITEM_GROUP_DOGS", "type": "DOG", "name": "Test Dog", "price": 9},
         {"id": 601, "define": "TEST_COLLAR", "cat": "DOGS", "group": "ITEM_GROUP_DOGS", "type": "DOG_COLLARS", "name": "Test Collar", "price": 9},
         {"id": 602, "define": "TEST_VEST", "cat": "DOGS", "group": "ITEM_GROUP_DOGS", "type": "DOG_VEST", "name": "Test Vest", "price": 9},
         {"id": 603, "define": "TEST_DOG_BACKPACK", "cat": "DOGS", "group": "ITEM_GROUP_DOGS", "type": "DOG_BACKPACK", "name": "Test Dog Backpack", "price": 9},
         {"id": 604, "define": "TEST_TREAT", "cat": "DOGS", "group": "ITEM_GROUP_DOGS", "type": "DOG_TREAT", "name": "Test Treat", "price": 9},
         {"id": 605, "define": "TEST_GPS", "cat": "DOGS", "group": "ITEM_GROUP_DOGS", "type": "DOG_COLLARS", "client_type": "DOG_GPS", "name": "Test GPS", "price": 9}]
        """;

    const string SPECIES = """[{"id": 0, "name": "Test Deer", "define": "TEST_DEER", "short": "deer", "ethical": {"ammo": ["X"]}}]""";

    const string FACTS = """
        {"format": 1, "animals": ["deer", "turkey"], "families": {"turkey": [1], "bc_deer": [0, 100]},
         "species_rules": {"0": {"ammo": [14, 15]}, "1": {"ammo": [15]}},
         "reserves": [{"id": 1, "name": "Test Reserve", "species": [0, 1],
           "populations": [
             {"index": 0, "animal": "deer", "endangered": false, "license": 1, "groups": [{"x": 5, "z": 6, "radius": 7, "males": 8, "females": 9}],
              "random": {"males": 1, "females": 2, "min_size": 3, "max_size": 4, "avg_size": 5, "max_males": 6, "max_females": 7, "radius": 8, "single_gender": 0}},
             {"index": 900, "reserve": -1, "animal": "dog_x", "density": "dog_y", "endangered": true, "license": 0,
              "groups": [{"x": 0, "z": 0, "radius": 0, "males": 1, "females": 0, "enabled": 1}]}]}],
         "locations": [{"id": 900, "reserve": 1, "type": "LODGE", "x": 10, "y": 20, "z": 30}],
         "types": {"WEAPON": {"id": 1, "slots": [0, 2], "capacity": 0}, "AMMO": {"id": 3, "slots": [0, 8], "capacity": 0}},
         "groups": {"ITEM_GROUP_WEAPON": 1, "ITEM_GROUP_AMMO": 3}, "categories": {"WEAPON": 1, "AMMO": 3},
         "client_types": {"SPECIAL": 77}, "labels": {"pose_stand": "Standing"}, "textures": {"2": "albino"},
         "start": {"items": [257, 14, 404], "wallet": {"em": 1000, "gm": 0}}}
        """;

    static readonly JsonObject Cfg = new(HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));

    readonly string tmp = Directory.CreateTempSubdirectory("install").FullName;
    readonly string install;
    readonly JsonObject cfg;
    readonly Facts facts = Facts.Parse(FACTS);

    public InstallTests()
    {
        install = Path.Combine(tmp, "install");
        Directory.CreateDirectory(Path.Combine(install, "game", "archives"));
        File.WriteAllText(Path.Combine(install, "game", Install.ConnectSample), SAMPLE);
        var items = Encoding.UTF8.GetBytes(ITEMS);
        var species = Encoding.UTF8.GetBytes(SPECIES);
        File.WriteAllBytes(Path.Combine(install, "game", "archives", "pc0.arc"), [.. items, .. species]);
        using (var w = new BinaryWriter(File.Create(Path.Combine(install, "game", "archives", "pc0.tab"))))
        {
            w.Write(0x800u);
            w.Write(ArcList.NameHash("item.json")); w.Write(0u); w.Write((uint)items.Length); w.Write(0u);
            w.Write(ArcList.NameHash("species.json")); w.Write((uint)items.Length); w.Write((uint)species.Length); w.Write(0u);
        }
        cfg = (JsonObject)Cfg.DeepClone();
        cfg["install_dir"] = install;
    }

    public void Dispose() => DeleteDir(tmp);

    JsonObject Template() => JsonNode.Parse(Install.Connect(cfg, facts, Install.ItemDefinitions(install))!)!.AsObject();

    [Fact]
    public void TheSampleAccountIsReplacedByANeutralOne()
    {
        var text = Encoding.UTF8.GetString(Install.Connect(cfg, facts, Install.ItemDefinitions(install))!);
        foreach (var leak in new[] { "sample", "203.0.113.9", "steam-sample", "u-1", "998", "999", "888", "80271", "6000" })
            Assert.DoesNotContain(leak, text);
        var c = Template();
        Eq($$"""{"user_id": {{Install.LocalUserId}}, "handle": "{{Install.LocalHandle}}", "hunterscore": 0, "membership": 0, "face": 3, "gender": 1}""",
           new JsonObject
           {
               ["user_id"] = c["account"]!["user_id"]!.DeepClone(), ["handle"] = c["account"]!["handle"]!.DeepClone(),
               ["hunterscore"] = c["account"]!["hunterscore"]!.DeepClone(), ["membership"] = c["account"]!["membership"]!.DeepClone(),
               ["face"] = c["account"]!["face"]!.DeepClone(), ["gender"] = c["account"]!["gender"]!.DeepClone()
           });
        Assert.Equal("https://game_web.test/media/avatar/256/1.png", (string)c["account"]!["avatar_url"]!);
        Eq("""{"domains": {"main": "https://game_web.test", "subdomains": {"avatar": "https://game_web.test/media/avatar/", "static": "https://game_web.test/"}}, "enable_logging": false, "nat": {"pt_server": {"ip": "web.test", "port": 10000}}}""", c["config"]);
        Eq("""{"achievement_stats": [{"category_id": 1, "group_id": 2, "id": 3, "triggers": {"a": 0}, "value": 0}], "bust_through_score": 0, "user_stats": {"animal": {}, "collectables": {}, "daily_missions": {}, "distance": 0, "duration": 0, "weapon": {}}}""", c["user_stats"]);
        Eq("""[{"item": {"id": 8}, "own": false}]""", c["boost"]!["boost"]);
        Eq("[]", c["spawn"]);
        Eq("[]", c["competitions"]);
        Eq("""{"UNLIMITED_AMMO": 0}""", c["inventory"]!["active_services"]);
        Eq("""[{"item_id": 1, "units": -2}]""", c["inventory"]!["infos"]);  // game data stays
        Eq("[[14, 15], [15]]", c["ethical"]);
    }

    [Fact]
    public void ThePunchThroughServerIsNatHostWhenSetAndNeverTheGameHost()
    {
        cfg["nat_host"] = "nat.test";
        Assert.Equal("nat.test", (string)Template()["config"]!["nat"]!["pt_server"]!["ip"]!);
    }

    [Fact]
    public void ANewAccountStartsWithTheFactsStartKit()
    {
        var c = Template();
        // 404 has no definition: no units; 14 comes as a full stack; the stack of -2 units is none
        Eq("""[{"item_id": 257, "slot": 2, "guid": "1", "metadata": {}, "units": null}, {"item_id": 14, "slot": 8, "guid": "2", "metadata": {}, "units": 30}, {"item_id": 404, "slot": 0, "guid": "3", "metadata": {}, "units": null}]""", c["inventory"]!["items"]);
        Eq("""{"em": 1000, "gm": 0}""", c["wallet"]);
        Eq("""{"spotting": [1, 1], "tracking": [1, 1], "weapon": {}}""", c["skills"]);
    }

    [Fact]
    public void ASecondKitItemOfATypeWaitsInTheBackpack()
    {
        var two = Facts.Parse(FACTS.Replace("[257, 14, 404]", "[257, 257]"));
        var c = JsonNode.Parse(Install.Connect(cfg, two, Install.ItemDefinitions(install))!)!;
        Eq("""[{"item_id": 257, "slot": 2, "guid": "1", "metadata": {}, "units": null}, {"item_id": 257, "slot": 0, "guid": "2", "metadata": {}, "units": null}]""", c["inventory"]!["items"]);
    }

    [Fact]
    public void AStoredKitItemWaitsInTheInventoryEvenWithItsSlotFree()
    {
        var stored = Facts.Parse(FACTS.Replace("[257, 14, 404]", "[14], \"stored\": [257]"));
        var c = JsonNode.Parse(Install.Connect(cfg, stored, Install.ItemDefinitions(install))!)!;
        Eq("""[{"item_id": 14, "slot": 8, "guid": "1", "metadata": {}, "units": 30}, {"item_id": 257, "slot": 0, "guid": "2", "metadata": {}, "units": null}]""", c["inventory"]!["items"]);
    }

    [Fact]
    public void TheShippedStartKitOwnsTheDefaultClothingOfTheInventoryPage()
    {
        // the page fills an empty body, legs or feet slot with its default (188, 39, 59) found among the owned items; without it the page cannot be closed
        foreach (var id in new long[] { 188, 39, 59 })
            Assert.Contains(id, Facts.Default.Start().Items);
    }

    [Fact]
    public void TheShippedStartKitIsTheOriginalsFreeStartAndItsFreeAmmunitionIsThreeBoxes()
    {
        var (items, _) = Facts.Default.Start();
        foreach (var id in new long[] { 257, 5, 14, 10, 69, 113, 1, 497, 498, 499, 512, 525, 513 })  // both weapons, their ammunition, the binoculars, the blue Arctic set
            Assert.Contains(id, items);
        Assert.Equal(items.Length, items.Distinct().Count());
        var (ammo, boxes) = Facts.Default.FreeAmmo();
        Assert.Equal([10L, 14, 69, 113], ammo);
        Assert.Equal(3, boxes);
        Assert.All(ammo, id => Assert.Contains(id, items));
        Assert.Equal([812L], Facts.Default.FreeItems());  // the original's refill list beside the free ammunition: the water bottle
        Assert.Contains(812L, Facts.Default.StartStored());  // the kit's bottle is the free one every hunt refills
    }

    [Fact]
    public void TheShippedStartKitStoresTheEventShotgunItsSilverSlugsAndBustThrough()
    {
        Assert.Contains(1143L, Facts.Default.StartStored());
        Assert.Contains(1142L, Facts.Default.StartStored());
        Assert.Contains(65L, Facts.Default.StartStored());  // the Bust Through minigame
        Assert.Contains(811L, Facts.Default.StartStored());  // the inventory loadout, a second one for every account from before version 5
        Assert.Equal([811L], Facts.Default.StartOneMore()[5]);
        Assert.Equal(5, Facts.Default.StartVersion());
    }

    [Fact]
    public void NoSampleInTheInstallIsNoTemplate()
    {
        File.Delete(Path.Combine(install, "game", Install.ConnectSample));
        Assert.Null(Install.Connect(cfg, facts, Install.ItemDefinitions(install)));
    }

    [Fact]
    public void TheCatalogueComesFromTheArchivesAndTheFacts()
    {
        var app = Install.Application(install, facts, Install.ItemDefinitions(install));
        Eq("""[{"id": 0, "name": "Test Deer", "define": "TEST_DEER", "short": "deer"}]""", app["species"]);
        Eq("""[{"id": 1, "name": "Test Reserve"}]""", app["reserves"]);
        Eq("""[{"id": 900, "type": "LODGE", "reserve": 1, "pos": {"x": 10, "y": 20, "z": 30}}]""", app["locations"]);
        var items = app["items"]!.AsArray();
        Eq("""{"id": 257, "type": 1, "group": 1, "cat": 1, "client_type": 1, "price": 0, "notbuyable": 1, "units": null, "inventory": {"weight": 3500, "slots": [0, 2], "capacity": 0, "inbackpack": true, "slotUnlock": null}}""",
           Pick(items[0]!, "id", "type", "group", "cat", "client_type", "price", "notbuyable", "units", "inventory"));
        Eq("""{"name": "Test Shells", "notbuyable": 0, "units": {"count": 30, "name": "shells"}, "sponsor_image": "brand.jpg", "silver_price": 68}""",
           Pick(items[1]!, "name", "notbuyable", "units", "sponsor_image", "silver_price"));
        Assert.Equal(77, (int)items[2]!["client_type"]!);  // an explicit client type comes from the table, else it is the type
    }

    [Fact]
    public void AnAdminCommandsStateLeavesThePhotoNamesAloneAndTheServersStartRenamesThem()  // #1199
    {
        var first = LoadState(cfg, tmp)!;
        using (var con = first.Store.Open(first.LocalAccount))
            con.Exec("INSERT INTO photos (id, account_id, photo_type, file) VALUES (5, $a, 2, '5-2.jpg')");  // a name from before the photos' token names
        string File5()
        {
            using var con = first.Store.Open(first.LocalAccount);
            return (string)con.Scalar("SELECT file FROM photos WHERE account_id = $a AND id = 5")!;
        }
        LoadState(cfg, tmp, upkeep: false);  // an admin command: no photo or avatar migration
        Assert.Equal("5-2.jpg", File5());
        LoadState(cfg, tmp);  // the server's start
        Assert.NotEqual("5-2.jpg", File5());
    }

    [Fact]
    public void ABuiltTopDefinitionCarriesItsArmType()
    {
        var state = LoadState(cfg, tmp)!;
        Assert.Equal(1, (int)state.ItemInfo(500)!["arm_type"]!);  // bare-armed: the game adds the arms
        Assert.Equal(0, (int)state.ItemInfo(501)!["arm_type"]!);  // own sleeves
        Assert.False(state.ItemInfo(14)!.ContainsKey("arm_type"));  // an item without one has none, not a null
    }

    [Fact]
    public void ABuiltAmmoDefinitionCarriesTheBallisticsTheGameNeeds()
    {
        var state = LoadState(cfg, tmp)!;
        Eq("""{"velocity_falloff": 1, "penetration_factor": 22, "wounding_factor": 28, "ammo_velocity": 400, "mass": 0.02}""",
           Pick(state.ItemInfo(14)!, "velocity_falloff", "penetration_factor", "wounding_factor", "ammo_velocity", "mass"));
        Assert.Null(state.ItemInfo(15)!["velocity_falloff"]);  // a definition without any stays without
    }

    /// <summary>The game's inventory page lists a dog item (group 18) under "Dog Equipment" on the Dog tab when its `fitItems` is not empty, under "Dogs" on the Equipment tab when it is empty:
    /// a collar, a vest and a backpack fit the dogs, the dog and its treats fit nothing.</summary>
    [Fact]
    public void ABuiltDogCollarAndVestFitTheDogsSoThePageListsThemAsDogEquipment()
    {
        var state = LoadState(cfg, tmp)!;
        foreach (var (id, type, fit) in new[] { (600, 25, "[]"), (601, 26, "[600]"), (602, 27, "[600]"), (603, 30, "[600]"), (604, 28, "[]"), (605, 26, "[600]") })  // the treats stay with the dogs, as in the original; the GPS is a collar by type, its client type 29 is its own
        {
            var info = state.ItemInfo(id)!;
            Eq($"[18, 12, {type}, {fit}]", T(info["group"], info["cat"], info["type"], info["fitItems"]));
        }
        Assert.Equal(29, (int)state.ItemInfo(605)!["client_type"]!);
    }

    static JsonObject Pick(JsonNode n, params string[] keys) =>
        new(keys.Select(k => KeyValuePair.Create(k, n[k]?.DeepClone())));

    [Fact]
    public void ReservePopulationsAndAmmoAreTheClientsRows()
    {
        var ethical = (JsonArray)JsonNode.Parse("[[14, 15], [15]]")!;
        var body = JsonNode.Parse(facts.ReserveConnect(1, ethical)!)!;
        Eq("""[{"species_id": "0", "ammo": [14, 15]}, {"species_id": "1", "ammo": [15]}]""", body["species_ammo"]);
        var deer = body["populations"]![0]!;
        Eq("""{"key": "facts-0", "index": 0, "animal": "deer", "density_map": "deer", "endangered": false, "spawn_license": 1, "active_start": null, "active_end": null, "reserve": 1, "groups": [{"pos_x": 5, "pos_z": 6, "radius": 7, "males": 8, "females": 9, "enabled": null, "feature": -1, "texture_id": -1, "min_weight": null, "max_weight": null, "health": null, "wounded": null, "smell_sense_scale": null, "hearing_sense_scale": null, "vision_sense_scale": null}], "random_groups": {"males": 1, "females": 2, "min_group_size": 3, "max_group_size": 4, "average_group_size": 5, "max_males_in_group": 6, "max_females_in_group": 7, "radius": 8, "single_gender_group": 0}}""", deer);
        var dog = body["populations"]![1]!;  // a row of every reserve keeps reserve -1 and its own density map
        Assert.Equal((-1, "dog_y", 1), ((int)dog["reserve"]!, (string)dog["density_map"]!, (int)dog["groups"]![0]!["enabled"]!));
        Assert.Null(dog["random_groups"]);
        Assert.Null(facts.ReserveConnect(2, ethical));
    }

    [Fact]
    public void TheFactsFileOfTheRepositoryLoadsAndCoversEveryReserve()
    {
        var f = Facts.Default;
        Assert.NotEmpty(f.Animals);
        Assert.Equal(Enumerable.Range(1, 12), f.Reserves);
        Assert.Equal("weight_lb", f.Families[4]);
        var ethical = new JsonArray(Enumerable.Range(0, 100).Select(_ => (JsonNode?)new JsonArray(1)).ToArray());
        foreach (var r in f.Reserves)
        {
            var body = JsonNode.Parse(f.ReserveConnect(r, ethical)!)!;
            Assert.NotEmpty(body["populations"]!.AsArray());
            Assert.All(body["populations"]!.AsArray(), p => Assert.Contains((int)p!["reserve"]!, new[] { r, -1 }));
            Assert.All(body["species_ammo"]!.AsArray(), s => Assert.Equal("[1]", Py.Dumps(s!["ammo"])));
        }
    }

    [Fact]
    public async Task ServerStartsWithoutDataFilesAndConnectsANewAccount()
    {
        var state = LoadState(cfg, tmp)!;
        Assert.Equal(Install.LocalUserId, state.LocalAccount);
        await using var server = await Loopback.StartAsync(new Game(cfg, state, Path.Combine(tmp, "mirror")));
        var form = new[] { ("Content-Type", "application/x-www-form-urlencoded") };
        await server.SendAsync("POST", "api.test", LAUNCH_START, form, Encoding.ASCII.GetBytes("start=900&reserve=3&loctype=LODGE"));
        var r = await server.SendAsync("POST", "gameserver.test", Replay.CONNECT);
        Assert.Equal((200, "state"), (r.Status, r.Source));
        Assert.Contains(("Content-Type", "application/json"), r.Headers);
        var reply = JsonNode.Parse(r.Body)!;
        Assert.Equal(Install.LocalHandle, (string)reply["account"]!["handle"]!);
        Assert.NotEmpty(reply["inventory"]!["items"]!.AsArray());  // the facts file's start kit
        Assert.NotNull(reply["wallet"]!["em"]);
        Assert.All(reply["populations"]!.AsArray(), p => Assert.Contains((int)p!["reserve"]!, new[] { 3, -1 }));  // the facts file's reserve 3
        Assert.NotEmpty(reply["species_ammo"]!.AsArray());
        Assert.NotNull(state.ItemInfo(14));  // the catalogue is built from the install's archives
    }

    /// <summary>The real app tells the request log its web host (#1895): a successful poll writes no line, another request does.</summary>
    [Fact]
    public async Task ASuccessfulPollOfTheWebHostWritesNoLineInTheRunningServer()
    {
        cfg["offline_mode"] = false;  // the polls are a community server's routes
        var state = LoadState(cfg, tmp)!;
        await using var server = await Loopback.StartAsync(new Game(cfg, state, Path.Combine(tmp, "mirror")), console: true);
        var (old, output) = (Console.Out, new StringWriter());
        Console.SetOut(output);
        try
        {
            Assert.Equal(200, (await server.SendAsync("GET", "web.test", "/stats/online")).Status);
            await server.SendAsync("GET", "web.test", "/nope");
        }
        finally
        {
            Console.SetOut(old);
        }
        Assert.DoesNotContain("/stats/online", output.ToString());
        Assert.Contains(" GET web.test/nope", output.ToString());
    }

    /// <summary>The connect route's two console lines (#1052): the reply written, and a connect that throws (here a broken table), which the game gets as an empty 500.</summary>
    [Fact]
    public async Task AConnectIsLoggedByTheRouteWhenItIsAnsweredAndWhenItThrows()
    {
        var state = LoadState(cfg, tmp)!;
        await using var server = await Loopback.StartAsync(new Game(cfg, state, Path.Combine(tmp, "mirror")), console: true);
        var (old, output) = (Console.Out, new StringWriter());
        Console.SetOut(output);
        try
        {
            await server.SendAsync("POST", "gameserver.test", Replay.CONNECT);
            using (var con = state.Store.Open())
                con.Exec("ALTER TABLE expeditions RENAME TO gone");
            await Assert.ThrowsAsync<InvalidOperationException>(() => server.SendAsync("POST", "gameserver.test", Replay.CONNECT));  // HTTP 500, no game reply
        }
        finally
        {
            Console.SetOut(old);
        }
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).Where(l => l.StartsWith("state ") || l.StartsWith("error ")).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Matches($@"\Astate  200 POST gameserver\.test{System.Text.RegularExpressions.Regex.Escape(Replay.CONNECT)} \d+ bytes, type application/json, encoding none, transfer content-length \d+, \d+ ms, first byte \{{, json(, err 0)?\z", lines[0]);
        Assert.DoesNotContain("sample_person", lines[0]);
        Assert.Matches($@"\Aerror  500 POST gameserver\.test{System.Text.RegularExpressions.Regex.Escape(Replay.CONNECT)} 0 bytes, no reply, \d+ ms, SqliteException: ", lines[1]);
    }

    [Fact]
    public void NoSampleIsNoState()
    {
        Assert.Equal(Install.LocalUserId, SampleAccount(cfg));
        File.Delete(Path.Combine(install, "game", Install.ConnectSample));
        Assert.Null(SampleAccount(cfg));
        Assert.Null(LoadState(cfg, tmp));
    }

    const string Missions = """{"missions": [{"id": 1, "title": "m", "dependencies": [], "rewards": [], "objectives": [{"id": 0, "title": "Harvest while whistling"}]}]}""";

    string DataDir() => Directory.CreateDirectory(Path.Combine(tmp, "data")).FullName;

    [Fact]
    public void ACommunityServerReadsTheMissionRulesBesideTheCatalogueFileOnly()
    {
        cfg["offline_mode"] = false;
        cfg["data_dir"] = DataDir();
        var file = Path.Combine(DataDir(), State.MissionRulesFile);
        File.WriteAllText(file, """{"1/0": "harvest"}""");
        Assert.Equal(0, LoadState(cfg, Directory.CreateDirectory(Path.Combine(tmp, "a")).FullName)!.OverriddenObjectives);  // no catalogue file: the rules file is not read
        File.WriteAllText(Path.Combine(DataDir(), "catalogue.json"), Missions);
        Assert.Equal(1, LoadState(cfg, Directory.CreateDirectory(Path.Combine(tmp, "b")).FullName)!.OverriddenObjectives);
        File.WriteAllText(file, """{"9/0": "harvest"}""");
        Assert.StartsWith("mission_rules.json \"9/0\": ", Assert.Throws<InvalidDataException>(() => LoadState(cfg, Directory.CreateDirectory(Path.Combine(tmp, "c")).FullName)).Message);
    }

    /// <summary>#2122: the shapes of the game's places. The warning is only for a server with a rule that asks for a place.</summary>
    [Fact]
    public void ACommunityServerReadsTheMissionAreasAndWarnsOnceWithoutThem()
    {
        cfg["offline_mode"] = false;
        cfg["data_dir"] = DataDir();
        File.WriteAllText(Path.Combine(DataDir(), "catalogue.json"), Missions);
        (State State, string[] Lines) Load(string folder)
        {
            var log = new StringWriter();
            var state = LoadState(cfg, Directory.CreateDirectory(Path.Combine(tmp, folder)).FullName, log)!;
            return (state, [.. log.ToString().Split('\n').Where(l => l.StartsWith(State.MissionAreasFile, StringComparison.Ordinal))]);
        }
        Assert.Empty(Load("a").Lines);  // no objective asks for a place
        File.WriteAllText(Path.Combine(DataDir(), State.MissionRulesFile), """{"1/0": "harvest; place: TEST_MARSH"}""");
        Assert.StartsWith("mission_areas.json: WARNING not found in data_dir, ", Assert.Single(Load("b").Lines));
        var file = Path.Combine(DataDir(), State.MissionAreasFile);
        File.WriteAllText(file, """[{"define": "TEST_MARSH", "type": "polygon", "points": [{"x": 0, "z": 0}, {"x": 9, "z": 0}, {"x": 9, "z": 9}]}]""");
        var (loaded, lines) = Load("c");
        Assert.Equal(1, loaded.MissionAreas);
        Assert.Empty(lines);
        File.WriteAllText(file, $"[{File.ReadAllText(file)[1..^1]}, {File.ReadAllText(file)[1..^1].Replace("TEST_MARSH", "TEST_MRASH")}]");
        Assert.StartsWith("mission_areas.json: WARNING no harvest, spot or clue objective asks for TEST_MRASH: ", Assert.Single(Load("e").Lines));
        File.WriteAllText(file, """[{"define": "TEST_MARSH", "type": "circle"}]""");
        Assert.StartsWith("mission_areas.json shape 1: ", Assert.Throws<InvalidDataException>(() => Load("d")).Message);
    }

    /// <summary>The three reply files the game gets as they are on disk: an operator's formatting and a non-ASCII text stay byte for byte.</summary>
    [Fact]
    public async Task TheDataFilesAreTheRepliesOfThreeEndpointsByteForByte()
    {
        cfg["data_dir"] = DataDir();
        var avatars = Encoding.UTF8.GetBytes("[ {\"id\": 1000000, \"url\": \"https://cdn.test/256/1000000.png\", \"name\": \"Zo\u00eb\"} ]");
        var challenges = Encoding.UTF8.GetBytes("[\n  {\"id\": 1, \"title\": \"Caf\u00e9\", \"objectives\": \"[]\"}\n]\n");
        var catalogue = Encoding.UTF8.GetBytes("{ \"season\": 7,\n  \"missions\": [{\"id\": 1, \"title\": \"m\u00e9\", \"dependencies\": [], \"rewards\": [], \"objectives\": [{\"id\": 0, \"title\": \"Harvest while whistling\"}]}] }");
        File.WriteAllBytes(Path.Combine(DataDir(), "avatars.json"), avatars);
        File.WriteAllBytes(Path.Combine(DataDir(), "challenges.json"), challenges);
        File.WriteAllBytes(Path.Combine(DataDir(), "catalogue.json"), catalogue);
        var log = new StringWriter();
        var state = LoadState(cfg, tmp, log)!;
        Assert.Equal(["catalogue.json: read from data_dir (" + catalogue.Length + " bytes)", "avatars.json: read from data_dir (" + avatars.Length + " bytes)", "challenges.json: read from data_dir (" + challenges.Length + " bytes)"],
            log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).Where(l => l.Contains("data_dir")));
        await using var server = await Loopback.StartAsync(new Game(cfg, state, Path.Combine(tmp, "mirror")));  // a local server sends all three unchanged
        foreach (var (path, file) in new[] { (APPLICATION, catalogue), (AVATARS, avatars), (CHALLENGES, challenges) })
        {
            var reply = await server.SendAsync("POST", "api.test", path);
            Assert.Equal((200, "data"), (reply.Status, reply.Source));
            Assert.Equal(file, reply.Body);
        }
        cfg["offline_mode"] = false;  // a community server: the challenge definitions as they are, the catalogue with the season, the avatars as the state lists them
        var community = LoadState(cfg, Directory.CreateDirectory(Path.Combine(tmp, "community")).FullName)!;
        await using var online = await Loopback.StartAsync(new Game(cfg, community, Path.Combine(tmp, "mirror")));
        Assert.Equal(challenges, (await online.SendAsync("POST", "api.test", CHALLENGES)).Body);
        var application = JsonNode.Parse((await online.SendAsync("POST", "api.test", APPLICATION)).Body)!;
        Assert.Equal(("mé", true), (((string)application["missions"]![0]!["title"]!), application["season"] is not null));
        Assert.Equal(1000000, (long)JsonNode.Parse((await online.SendAsync("POST", "api.test", AVATARS)).Body)![0]!["id"]!);
    }

    [Fact]
    public async Task WithoutDataFilesTheStartLogsAWarningPerFileAndTheThreeEndpointsAreMisses()
    {
        cfg["data_dir"] = DataDir();
        cfg["offline_mode"] = false;
        var log = new StringWriter();
        var state = LoadState(cfg, tmp, log)!;
        var warnings = log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).Where(l => l.Contains("WARNING")).Select(l => l[..l.IndexOf(':')]);
        Assert.Equal(["catalogue.json", "avatars.json", "challenges.json"], warnings);
        Assert.NotNull(state.ItemInfo(14));  // the install's catalogue still builds the store's items
        await using var server = await Loopback.StartAsync(new Game(cfg, state, Path.Combine(tmp, "mirror")));
        foreach (var path in new[] { APPLICATION, AVATARS, CHALLENGES })
        {
            var reply = await server.SendAsync("POST", "api.test", path);
            Assert.Equal(("miss", "null"), (reply.Source, Encoding.ASCII.GetString(reply.Body)));
        }
    }

    /// <summary>HAR recordings are no longer read: one in an old `recordings_dir` with another catalogue changes nothing.</summary>
    [Fact]
    public async Task AHarInTheOldRecordingsFolderIsIgnored()
    {
        cfg["data_dir"] = DataDir();
        cfg["recordings_dir"] = Directory.CreateDirectory(Path.Combine(tmp, "recordings")).FullName;
        File.WriteAllBytes(Path.Combine(DataDir(), "challenges.json"), "[]"u8.ToArray());
        var har = new JsonObject
        {
            ["log"] = new JsonObject
            {
                ["entries"] = new JsonArray(new JsonObject
                {
                    ["request"] = new JsonObject { ["method"] = "POST", ["url"] = "https://api.test" + APPLICATION },
                    ["response"] = new JsonObject { ["status"] = 200, ["headers"] = new JsonArray(), ["content"] = new JsonObject { ["text"] = """{"recorded": "catalogue"}""" } },
                }, new JsonObject
                {
                    ["request"] = new JsonObject { ["method"] = "POST", ["url"] = "https://api.test" + CHALLENGES },
                    ["response"] = new JsonObject { ["status"] = 200, ["headers"] = new JsonArray(), ["content"] = new JsonObject { ["text"] = """[{"recorded": "challenge"}]""" } },
                })
            }
        };
        File.WriteAllText(Path.Combine((string)cfg["recordings_dir"]!, "catalogue" + ".h" + "ar"), har.ToJsonString());
        File.WriteAllText(Path.Combine(DataDir(), "catalogue.json"), Missions);
        var state = LoadState(cfg, tmp)!;
        await using var server = await Loopback.StartAsync(new Game(cfg, state, Path.Combine(tmp, "mirror")));
        Assert.Equal("[]", Encoding.ASCII.GetString((await server.SendAsync("POST", "api.test", CHALLENGES)).Body));  // the data file's, not the recording's
        Assert.DoesNotContain("recorded", Encoding.ASCII.GetString((await server.SendAsync("POST", "api.test", APPLICATION)).Body));
        File.Delete(Path.Combine(DataDir(), "catalogue.json"));
        var without = LoadState(cfg, Directory.CreateDirectory(Path.Combine(tmp, "without")).FullName)!;
        await using var other = await Loopback.StartAsync(new Game(cfg, without, Path.Combine(tmp, "mirror")));
        Assert.Equal("miss", (await other.SendAsync("POST", "api.test", APPLICATION)).Source);  // no data file: the recording is no stand-in
    }

    [Fact]
    public void ADataFileThatIsNotJsonStopsTheStartNamingTheFile()
    {
        cfg["data_dir"] = DataDir();
        File.WriteAllText(Path.Combine(DataDir(), "avatars.json"), "[1,");
        Assert.StartsWith("avatars.json: not JSON: ", Assert.Throws<InvalidDataException>(() => LoadState(cfg, tmp)).Message);
    }

    /// <summary>`null` is what the documented conversion writes when a recording holds no reply of the endpoint: valid JSON, but no reply.</summary>
    [Theory]
    [InlineData("catalogue.json", "null", "not a JSON object")]
    [InlineData("catalogue.json", "[]", "not a JSON object")]
    [InlineData("avatars.json", "null", "not a JSON list")]
    [InlineData("avatars.json", "{}", "not a JSON list")]
    [InlineData("challenges.json", "\"x\"", "not a JSON list")]
    public void ADataFileOfTheWrongShapeStopsTheStartNamingTheFile(string file, string json, string why)
    {
        cfg["data_dir"] = DataDir();
        File.WriteAllText(Path.Combine(DataDir(), file), json);
        Assert.Equal($"{file}: {why}", Assert.Throws<InvalidDataException>(() => LoadState(cfg, tmp)).Message);
    }
}
