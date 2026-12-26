using System.Text.Json;
using System.Text.Json.Nodes;
using Resurgence.Server;
using Resurgence.Services;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The items the regular missions ask for (GET /catalog/mission-items, docs/server.md, "Mission items"): every objective that names a weapon, an ammunition or a sight lists it, and nothing the rules do not ask for.
/// Invented catalogue: the fixture's items, 400 and 401 two finishes of one priced weapon, 402 a hidden ammunition, mission 4 an event's own.</summary>
public class MissionItemsTests : MissionTestBase
{
    static readonly string[] Titles =
    [
        "Harvest a Test Deer with the Test Carbine",                                      // 1 a weapon
        "Harvest a Test Deer using Test Round ammunition",                                 // 2 an ammunition
        "Harvest a Test Deer using a rifle mounted with a Test Dot sight",                 // 3 a class and a sight
        "Harvest a Test Deer with the Test Carbine using Test Round ammunition",           // 4 an event's: left out
        "Harvest a Test Deer with any shotgun",                                            // 5 a class: no item
        "Harvest a Test Deer",                                                             // 6 nothing
        "Harvest a Test Deer with the Test Priced Rifle using Test Hidden ammunition",   // 7 a weapon with two finishes and a hidden ammunition
        "Harvest a Test Deer with the Test Carbine or the Test Longbow",                    // 8 two weapons
        "Harvest a Test Deer with the Test Carbine in Test Reserve",                        // 9 a weapon, in a reserve
    ];

    static readonly string[] Extra =
    [
        """{"id": 52, "name": "Test Round", "cat": 3, "fit": {"1": [{"id": 50}, {"id": 51}]}}""",  // fired by a rifle and a shotgun: a broad class
        """{"id": 400, "name": "Test Priced Rifle", "variationname": "Wood", "cat": 1, "subcat": {"id": 0, "name": "Rifles"}, "price": 10, "silver_price": 170}""",
        """{"id": 401, "name": "Test Priced Rifle", "variationname": "Camo", "cat": 1, "subcat": {"id": 0, "name": "Rifles"}, "price": 12, "silver_price": 200}""",
        """{"id": 402, "name": "Test Hidden ammunition", "cat": 3, "hidden": 1, "price": 1}""",
        """{"id": 412, "name": "20 GA Test Pump Shotgun", "cat": 1, "subcat": {"id": 1, "name": "Shotguns"}, "price": 12}""",  // a second shotgun of another calibre: "any shotgun" is a class, not one weapon
    ];

    // packs: 1, 2 and 5 together, then 6, 7 and the event's 4 apart; 3 is in none; "Test Reserve" is the fixture's reserve 2
    static string WithPacks(string catalogue) => catalogue[..^1] + ", \"mission_groups\": [{\"id\": 10, \"title\": \"Test Pack\", \"missions\": [1, 2, 5]}, {\"id\": 11, \"title\": \"Other Pack\", \"missions\": [7, 4, 6]}]}";

    JsonNode Page(string file, Facts? facts = null, ItemTexts? texts = null, string? lang = null, string[]? titles = null, string[]? extra = null)
    {
        state = New(file, WithPacks(Catalogue(titles ?? Titles, ", \"reserves\": [2]")), items: extra ?? Extra, facts: facts, itemTexts: texts);
        return state.WebMissionItems(lang)!;
    }

    static string[] Needs(JsonNode page, int mission) =>
        [.. page["missions"]!.AsArray().Where(m => (long)m!["id"]! == mission).SelectMany(m => m!["objectives"]!.AsArray()).SelectMany(o => o!["needs"]!.AsArray())
            .Select(n => $"{n!["kind"]}:{string.Join(",", n["ids"]!.AsArray().Select(i => (long)i!))}")];

    /// <summary>A single-player mission carries `solo`; the others have no such member.</summary>
    [Fact]
    public void TestASinglePlayerMissionIsMarkedSolo()
    {
        var catalogue = JsonNode.Parse(WithPacks(Catalogue(Titles, ", \"reserves\": [2]")))!;
        catalogue["missions"]!.AsArray().Single(m => (long)m!["id"]! == 2)!["singleplayer"] = true;
        state = New("items-solo.db", catalogue.ToJsonString(), items: Extra);

        var missions = state.WebMissionItems()!["missions"]!.AsArray();

        Assert.Equal([2L], missions.Where(m => (bool?)m!["solo"] == true).Select(m => (long)m!["id"]!));
        Assert.All(missions.Where(m => (long)m!["id"]! != 2), m => Assert.False(m!.AsObject().ContainsKey("solo")));
    }

    [Fact]
    public void TestEachObjectiveListsTheItemsItsRuleNames()
    {
        var page = Page("items.db", Facts.Parse("""{"format": 1, "events": {"season": {"title": "Season", "missions": [4], "items": [], "creatures": [], "ethical": {"ammo": [52], "species": [1]}}}}"""));
        Assert.Equal(["weapon:50"], Needs(page, 1));
        Assert.Equal(["ammo:52"], Needs(page, 2));
        Assert.Equal(["sight:80"], Needs(page, 3));  // "a rifle" names no weapon
        Assert.Equal([], Needs(page, 4));  // an event's own mission
        Assert.Equal([], Needs(page, 5));
        Assert.Equal([], Needs(page, 6));
        Assert.Equal(["weapon:400,401"], Needs(page, 7));  // the finishes of one name; the hidden ammunition is not an item of the store
        Assert.Equal(["weapon:50,62"], Needs(page, 8));  // either weapon
        // where the objective is to be done and what animal it names: from the rule, for the page's "next objective is in ..."
        string[] Where(long mission) => [.. page["missions"]!.AsArray().Single(m => (long)m!["id"]! == mission)!["objectives"]![0]!["reserves"]!.AsArray().Select(r => (string)r!)];
        Assert.Equal(["Test Reserve"], Where(9));
        Assert.Equal(["Test Reserve"], Where(1));  // the reserve its mission lists applies to its objectives too
        Assert.Equal("Test Deer", (string?)page["missions"]!.AsArray().Single(m => (long)m!["id"]! == 1)!["objectives"]![0]!["species"]);
        Assert.Equal([1L, 2, 3, 5, 6, 7, 8, 9], page["missions"]!.AsArray().Select(m => (long)m!["id"]!));  // every mission but the event's, whether it needs an item or not
        Assert.Equal(["Harvest a Test Deer with any shotgun", "Harvest a Test Deer"], page["missions"]!.AsArray().Where(m => (long)m!["id"]! is 5 or 6).Select(m => (string)m!["objectives"]![0]!["title"]!));
        Assert.Equal([["Test Reserve"]], page["missions"]!.AsArray().Take(1).Select(m => m!["reserves"]!.AsArray().Select(r => (string)r!).ToArray()));
        // the packs in the catalogue's order, their missions in the pack's order, the event's mission left out of its pack
        Assert.Equal(["Test Pack:1,2,5", "Other Pack:7,6"], page["packs"]!.AsArray().Select(p => $"{p!["title"]}:{string.Join(",", p["missions"]!.AsArray().Select(i => (long)i!))}"));
    }

    /// <summary>The same objectives read from the rules' own words (`coverage --rules`): the page lists exactly the weapons, ammunition and sights those name.</summary>
    [Fact]
    public void TestThePageListsWhatTheRulesAskForAndNothingElse()
    {
        var page = Page("rules.db");
        var lines = state.MissionCoverage(rules: true).ToList();
        // the catalogue's ids of the names the rules print; the hidden ammunition is no item of the store
        var ids = new Dictionary<string, long[]> { ["Test Round"] = [52], ["Test Dot"] = [80], ["Test Hidden ammunition"] = [] };
        long[] Named(string names) => [.. names.Split(", ").SelectMany(n => ids[n]).Order()];
        foreach (var mission in Enumerable.Range(1, Titles.Length))
        {
            var rule = lines.Single(l => l.StartsWith($"mission {mission} objective 0: ", StringComparison.Ordinal) && l.Contains(" => ", StringComparison.Ordinal));
            var parts = rule[(rule.IndexOf(" => ", StringComparison.Ordinal) + 4)..].Split("; ");
            var expected = new List<string>();
            if (lines.SingleOrDefault(l => l.StartsWith($"mission {mission} objective 0: ", StringComparison.Ordinal) && !l.Contains(" => ", StringComparison.Ordinal)) is { } weapons
                && weapons.Split(": ", 3) is [_, "named weapon" or "named weapon + class" or "named finish", var list])
                expected.Add("weapon:" + string.Join(",", list.Split("; ").Select(w => long.Parse(w.Split(' ')[0])).Order()));
            expected.AddRange(parts.Where(p => p.StartsWith("ammunition: ", StringComparison.Ordinal)).Select(p => "ammo:" + string.Join(",", Named(p["ammunition: ".Length..]))));
            expected.AddRange(parts.Where(p => p.StartsWith("sight: ", StringComparison.Ordinal)).Select(p => "sight:" + string.Join(",", Named(p["sight: ".Length..]))));
            expected = [.. expected.Where(e => !e.EndsWith(':'))];
            Assert.Equal(expected.Order(), Needs(page, mission).Order());
        }
    }

    // 410 and 411 two .300 rifles of different models; 413 an ammunition only 414 and 415 fire, 416 one every shotgun fires; 417 a hidden rifle that fires 413; 420 and 421 one model in two calibres, 422 a hidden one that is none of them; 423 and 424 12 GA shotguns of two models, one with a brand before its calibre;
    // 427 an ammunition a handgun (102) and a rifle (60) fire
    static readonly string[] WeaponItems =
    [
        """{"id": 410, "name": ".300 Test Bolt Rifle", "cat": 1, "subcat": {"id": 0, "name": "Rifles"}, "price": 10}""",
        """{"id": 411, "name": ".300 Test Lever Rifle", "cat": 1, "subcat": {"id": 0, "name": "Rifles"}, "price": 12}""",
        """{"id": 413, "name": "Test HMR Round", "cat": 3, "price": 1, "fit": {"1": [{"id": 414}, {"id": 415}, {"id": 417}]}}""",
        """{"id": 414, "name": ".17 Test Bolt Rifle", "cat": 1, "subcat": {"id": 0, "name": "Rifles"}, "price": 10}""",
        """{"id": 415, "name": ".17 Test Lever Rifle", "cat": 1, "subcat": {"id": 0, "name": "Rifles"}, "price": 12}""",
        """{"id": 416, "name": "Test Pellet Cartridge", "cat": 3, "price": 1, "fit": {"1": [{"id": 51}, {"id": 412}]}}""",
        """{"id": 417, "name": ".22 Test Hidden Rifle", "cat": 1, "hidden": 1, "price": 10}""",
        """{"id": 420, "name": ".270 Test Bolt Rifle", "cat": 1, "subcat": {"id": 0, "name": "Rifles"}, "price": 10}""",
        """{"id": 421, "name": ".338 Test Bolt Rifle", "cat": 1, "subcat": {"id": 0, "name": "Rifles"}, "price": 12}""",
        """{"id": 422, "name": ".338 Test Hidden Lever Rifle", "cat": 1, "hidden": 1, "subcat": {"id": 0, "name": "Rifles"}, "price": 12}""",
        """{"id": 423, "name": "Maker 12 GA Test Pump Shotgun", "cat": 1, "subcat": {"id": 1, "name": "Shotguns"}, "price": 12}""",
        """{"id": 424, "name": "12 GA Test Side Shotgun", "cat": 1, "subcat": {"id": 1, "name": "Shotguns"}, "price": 12}""",
        """{"id": 427, "name": "Test Magnum Round", "cat": 3, "price": 1, "fit": {"1": [{"id": 102}, {"id": 60}]}}""",
    ];

    /// <summary>A weapon named by its calibre or model is a need (#1459): `any .300 rifle` lists the .300 rifles (a class of one calibre), `any shotgun` still none (calibres and models differ), an objective that names only an ammunition lists
    /// the weapons that fire it (the hidden one is no item) and none when those are a broad class (the buckshot every shotgun fires).</summary>
    [Fact]
    public void TestACalibreOrModelAndAnAmmunitionOnlyObjectiveNeedAWeapon()
    {
        var page = Page("calibre.db", titles:
        [
            "Harvest a Test Deer with any .300 rifle",                              // 1 one calibre
            "Harvest a Test Deer with any shotgun",                                  // 2 a broad class
            "Harvest a Test Deer using Test HMR Round ammunition",                   // 3 only an ammunition: the rifles that fire it
            "Harvest a Test Deer using Test Pellet Cartridge ammunition",                 // 4 only an ammunition every shotgun fires
            "Harvest a Test Deer with the Test Carbine using Test HMR Round ammunition",  // 5 names a weapon: that weapon only
            "Harvest a Test Deer with any .270 or .338 rifle",                       // 6 one model in two calibres (a hidden .338 of another model does not count)
            "Harvest a Test Deer with any .270 or .223 rifle",                       // 7 two calibres and two models
            "Harvest a Test Deer with any 12 GA shotgun",                            // 8 one calibre in two models, one with a brand before it
            "Harvest a Test Deer with any handgun using Test Magnum Round ammunition", // 9 a broad class, an ammunition one handgun fires
        ], extra: [.. Extra, .. WeaponItems]);
        Assert.Equal(["mission 1 objective 0: class: 410 .300 Test Bolt Rifle; 411 .300 Test Lever Rifle"], state.WeaponLines().Where(l => l.StartsWith("mission 1 ", StringComparison.Ordinal)));  // read as a class, not by name
        Assert.Equal(["weapon:410,411"], Needs(page, 1));
        Assert.Equal([], Needs(page, 2));
        Assert.Equal(["weapon:414,415", "ammo:413"], Needs(page, 3));
        Assert.Equal(["ammo:416"], Needs(page, 4));
        Assert.Equal(["weapon:50"], Needs(page, 5));  // the carbine does not fire the HMR round: no purchase of it finishes the objective
        Assert.Contains("422 .338 Test Hidden Lever Rifle", state.WeaponLines().Single(l => l.StartsWith("mission 6 ", StringComparison.Ordinal)));  // the rule accepts the hidden one, the page does not list it
        Assert.Equal(["weapon:420,421"], Needs(page, 6));
        Assert.Equal([], Needs(page, 7));
        Assert.Equal(["weapon:423,424"], Needs(page, 8));
        Assert.Equal(["weapon:102", "ammo:427"], Needs(page, 9));
        Assert.Equal(["50:weapon", "102:weapon", "410:weapon", "411:weapon", "413:ammo", "414:weapon", "415:weapon", "416:ammo", "420:weapon", "421:weapon", "423:weapon", "424:weapon", "427:ammo"], page["items"]!.AsArray().Select(i => $"{i!["id"]}:{i["kind"]}"));  // the new weapons are items of the list, the hidden rifle and the shotguns are not
    }

    [Fact]
    public void TestAMissionPaysItsGmAndEmAndAnItemHasTodaysPricesAndIsListedOnce()
    {
        var page = Page("prices.db");
        Assert.All(page["missions"]!.AsArray(), m => Assert.Equal((10, 0), ((long)m!["gms"]!, (long)m["ems"]!)));  // "10 gm$"
        var items = page["items"]!.AsArray();
        Assert.Equal(items.Count, items.Select(i => (long)i!["id"]!).Distinct().Count());
        var wood = items.Single(i => (long)i!["id"]! == 400)!;
        Assert.Equal(("Test Priced Rifle", "Wood", "weapon", 10L, 170L, true), ((string)wood["name"]!, (string)wood["variant"]!, (string)wood["kind"]!, (long)wood["ems"]!, (long)wood["gms"]!, (bool)wood["buyable"]!));
        Assert.Equal([50L, 52, 62, 80, 400, 401], items.Select(i => (long)i!["id"]!));
    }

    // German: the two finishes of the priced rifle have each a name of their own, the carbine's is the original's; everything else stays English
    static readonly ItemTexts German = new(new(
        new() { ["de"] = new() { ["i50.name"] = "Testkarabiner" } },
        new() { ["de"] = new() { ["i400.name"] = "Testbüchse", ["i400.variant"] = "Holz", ["i401.name"] = "Testbüchse II", ["i52.name"] = "Testpatrone" } }));

    [Fact]
    public void TestTheItemsNamesAndVariantsAreInThePlayersLanguageAndTheGroupStaysEnglish()
    {
        var page = Page("texts.db", texts: German, lang: "de");
        var items = page["items"]!.AsArray();
        JsonNode Item(long id) => items.Single(i => (long)i!["id"]! == id)!;

        Assert.Equal(("Testkarabiner", "Test Carbine"), ((string)Item(50)["name"]!, (string)Item(50)["group"]!));
        Assert.Equal(("Testpatrone", "Test Round"), ((string)Item(52)["name"]!, (string)Item(52)["group"]!));
        Assert.Equal(("Testbüchse", "Holz", "Test Priced Rifle"), ((string)Item(400)["name"]!, (string)Item(400)["variant"]!, (string)Item(400)["group"]!));
        Assert.Equal(("Testbüchse II", "Camo", "Test Priced Rifle"), ((string)Item(401)["name"]!, (string)Item(401)["variant"]!, (string)Item(401)["group"]!));  // the group ties the finishes together, the names may differ
        Assert.Equal("Test Longbow", (string)Item(62)["name"]!);  // no text: English
        Assert.Equal("Test Carbine", (string)Page("english.db", texts: German)["items"]!.AsArray().Single(i => (long)i!["id"]! == 50)!["name"]!);  // no language: English
        Assert.Equal("Testpatrone", (string)state.PermittedAmmo("de")["ammo"]!.AsArray().Single(a => (long)a!["id"]! == 52)!["name"]!);
        Assert.Equal("Test Round", (string)state.PermittedAmmo()["ammo"]!.AsArray().Single(a => (long)a!["id"]! == 52)!["name"]!);
        state.LoadStoreItems(JsonNode.Parse("""{"items": {"52": {"buyable": false}}}"""));  // taken out of the store, it still exists
        Assert.Contains(state.PermittedAmmo()["ammo"]!.AsArray(), a => (long)a!["id"]! == 52);
    }

    static string[] Groups(JsonNode page) => [.. page["items"]!.AsArray().Select(i => $"{i!["id"]}:{i["group"]}")];

    /// <summary>101 `Test Revolver` and 102 `Test Magnum Revolver` are one item while every objective takes both (#2088); one that names the magnum alone tells them apart.</summary>
    [Fact]
    public void TestAMagnumVariantIsOneItemUntilAnObjectiveTellsThemApart()
    {
        Assert.Equal(["101:Test Revolver", "102:Test Revolver"], Groups(Page("magnum.db", titles: ["Harvest a Test Deer with the Test Revolver"])));
        Assert.Equal(["101:Test Revolver", "102:Test Magnum Revolver"], Groups(Page("apart.db", titles: ["Harvest a Test Deer with the Test Revolver", "Harvest a Test Deer with the Test Magnum Revolver"])));
    }

    [Fact]
    public async Task TestTheSignedInPlayerGetsTheRevolversAsOneItem()
    {
        Page("magnum-http.db", titles: ["Harvest a Test Deer with the Test Revolver"]);
        var cfg = new JsonObject(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
        await using var server = await Loopback.StartAsync(new Replay.Game(cfg, state, tmp), tmp);

        var reply = await server.SendAsync("GET", "web.test", "/catalog/mission-items", [("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}")]);

        Assert.Equal(200, reply.Status);
        Assert.Equal(["101:Test Revolver", "102:Test Revolver"], Groups(JsonNode.Parse(reply.Body)!));
    }

    // 430, 431 and 433: slug shells of two gauges and a silver one; 424 (WeaponItems) fires the 12 GA ones, 432 the 16 GA one
    static readonly string[] SlugItems =
    [
        """{"id": 430, "name": "12 GA Test Slug Shells", "cat": 3, "price": 1, "fit": {"1": [{"id": 424}]}}""",
        """{"id": 431, "name": "16 GA Test Slug Shells", "cat": 3, "price": 1, "fit": {"1": [{"id": 432}]}}""",
        """{"id": 432, "name": "16 GA Test Upright Shotgun", "cat": 1, "subcat": {"id": 1, "name": "Shotguns"}, "price": 12}""",
        """{"id": 433, "name": "Silver 12 GA Test Slug Shells", "cat": 3, "price": 1, "fit": {"1": [{"id": 424}]}}""",
    ];

    static readonly string[] SlugTitles =
    [
        "Harvest a Test Deer with the 12 GA Test Side Shotgun using slugs",
        "Harvest a Test Deer with any shotgun using slugs",
        "Harvest a Test Deer using slugs",
    ];

    void SlugState(string file, int[]? permitted) =>
        state = New(file, WithPacks(Catalogue(SlugTitles)), permitted: permitted, listed: permitted, items: [.. Extra, .. WeaponItems, .. SlugItems]);

    /// <summary>A named weapon keeps only the ammunition it fires (#1932); a broad class keeps every one (53, the fixture's slug with no weapon to fire it, too). The deer permits them all here, the silver one as well.</summary>
    [Fact]
    public void TestOnlyAmmunitionTheNamedWeaponFiresIsNeeded()
    {
        SlugState("fit.db", [53, 430, 431, 433]);
        var page = state.WebMissionItems()!;
        Assert.Equal(["weapon:424", "ammo:430,433"], Needs(page, 1));
        Assert.Equal(["ammo:53,430,431,433"], Needs(page, 2));
    }

    /// <summary>Ammunition the kills on the objective's animal are judged as not permitting is left out (#2095), the silver one here; the items list follows.</summary>
    [Fact]
    public void TestAmmunitionNotPermittedOnTheAnimalIsNotNeeded()
    {
        SlugState("species.db", [430, 431]);
        var page = state.WebMissionItems()!;
        Assert.Equal(["weapon:424", "ammo:430"], Needs(page, 1));
        Assert.Equal(["ammo:430,431"], Needs(page, 2));
        Assert.DoesNotContain(page["items"]!.AsArray(), i => (long)i!["id"]! is 53 or 433);
    }

    /// <summary>With no weapon named, the weapons are those that fire a permitted ammunition: the 16 GA gun's slug is not permitted here, so it is no way to finish the objective.</summary>
    [Fact]
    public void TestAWeaponThatFiresOnlyUnpermittedAmmunitionIsNotNeeded()
    {
        SlugState("weapons.db", [430]);
        Assert.Equal(["weapon:424", "ammo:430"], Needs(state.WebMissionItems()!, 3));
    }

    /// <summary>A title that names only ammunition the animal does not permit has no `permitted` condition: the kill counts with it, so it stays the need.</summary>
    [Fact]
    public void TestAmmunitionATitleNamesAloneStaysThoughNotPermitted()
    {
        state = New("named.db", Catalogue(["Harvest a Test Deer using Test Round ammunition"]), permitted: [53], listed: [53], items: Extra);

        Assert.DoesNotContain("permitted", state.RuleLines().Single(), StringComparison.Ordinal);
        Assert.Equal(["ammo:52"], Needs(state.WebMissionItems()!, 1));
    }

    /// <summary>A calibre named by its ammunition is every weapon that fires it (#2087): a player who has one of them is ready for those missions, and the other weapon's row counts and earns only what nothing else does.</summary>
    [Fact]
    public void TestAWeaponOfTheCalibreIsEnoughAndTheOtherGetsNothingForItsMissions()
    {
        var catalogue = Catalogue(["Harvest a Test Deer using 7mm Test Round ammunition", "Harvest a male Test Deer using 7mm Test Round ammunition", "Harvest a Test Deer with the 7mm Test Break Action Rifle"]);
        state = New("calibre.db", catalogue[..^1] + """, "mission_groups": [{"id": 10, "title": "First", "missions": [1]}, {"id": 11, "title": "Second", "missions": [2]}, {"id": 12, "title": "Third", "missions": [3]}]}""", items:
        [
            """{"id": 460, "name": "7mm Test Bullpup Rifle", "cat": 1, "subcat": {"id": 0, "name": "Rifles"}, "silver_price": 100}""",
            """{"id": 461, "name": "7mm Test Break Action Rifle", "cat": 1, "subcat": {"id": 0, "name": "Rifles"}, "silver_price": 100}""",
            """{"id": 462, "name": "7mm Test Round", "cat": 3, "fit": {"1": [{"id": 460}, {"id": 461}]}, "silver_price": 5}""",
        ]);
        var page = state.WebMissionItems()!;
        Assert.Equal(["weapon:460,461", "ammo:462"], Needs(page, 1));
        Assert.Equal(["weapon:460,461", "ammo:462"], Needs(page, 2));
        Assert.Equal(["weapon:461"], Needs(page, 3));

        var reply = page.Deserialize<ServerMissionItems>(JsonSerializerOptions.Web)!;
        var data = new MissionNeeds([.. reply.Packs!.Select(p => new NeedPack(p.Id, p.Title, p.Missions))],
            [.. reply.Missions!.Select(m => new NeedMission(m.Id, m.Title, m.Gms, m.Ems, m.Reserves, [.. m.Objectives.Select(o => new NeedObjective(o.Id, o.Title, [.. o.Needs.Select(n => new Need(n.Kind, n.Ids))]))]))],
            [.. reply.Items!.Select(i => new NeedItem(i.Id, i.Name, i.Variant, i.Kind, i.Ems, i.Gms, i.Buyable, i.Unlimited, i.Group))]);
        var evaluation = data.Evaluate(new HashSet<int>(), new HashSet<int> { 460, 462 }, new HashSet<int>());

        Assert.Equal([MissionState.Ready, MissionState.Ready, MissionState.Locked], new[] { 1, 2, 3 }.Select(i => evaluation.States[i]));
        var breakAction = evaluation.Rows.Single(r => r.Group.Name == "7mm Test Break Action Rifle");
        Assert.Equal([3], breakAction.Missions);
        Assert.Equal(10, breakAction.Earns);
        Assert.Equal([1, 2], evaluation.Rows.Single(r => r.Group.Name == "7mm Test Bullpup Rifle").Missions.Order());  // an owned item: all it serves
    }

    /// <summary>Which animals of an objective's title have a card (#1959): the ones its rule asks for, by whole words, the longest name first, each once; the card carries the score range and the suggested taxidermy score.</summary>
    [Fact]
    public void TestATitlesAnimalsGetACardEachAndOtherWordsStayText()
    {
        string[] titles =
        [
            "Harvest a Test Deer or a Test Fox",
            "Harvest any animal",
            "Harvest a Test Deer and then another Test Deer",
            "Harvest two Test Foxes",            // a plural
            "Harvest a Test Mallard",            // no score range
            "Harvest a Test Deer at dawn",       // translated: the name lies in the longer one of an animal not asked for
            "Then arrive at Test Deer Bay",      // judged by the place alone
            "Start at Test Deer Lodge",
        ];
        static Dictionary<string, Dictionary<string, string>> German(Dictionary<string, string> texts) => new() { ["de"] = texts };
        state = New("animals.db", Catalogue(titles), facts: Facts.Parse("""{"format": 1, "variants": {"1": {"min_score": 10, "max_score": 110, "css_multiplier": 1}, "5": {"min_score": 12, "max_score": 24, "css_multiplier": 1}}}"""),
            texts: new MissionTexts(German(new() { ["m6.o0"] = "Erlege einen Sika Hirsch am Hirsch Turm, keine Hirsche" }), []),
            itemTexts: new ItemTexts(new MissionTexts(German(new() { ["s1.name"] = "Hirsch (typisch)", ["s5.name"] = "Sika Hirsch" }), [])));

        static string[] Named(JsonNode page, int mission)
        {
            var objective = page["missions"]!.AsArray().Single(m => (long)m!["id"]! == mission)!["objectives"]![0]!;
            return [.. (objective["animals"]?.AsArray() ?? []).Select(a => $"{((string)objective["title"]!).Substring((int)a!["at"]!, (int)a["length"]!)}={a["species"]}")];
        }
        var page = state.WebMissionItems()!;
        Assert.Equal(["Test Deer=1", "Test Fox=5"], Named(page, 1));
        Assert.Equal([], Named(page, 2));
        Assert.Equal(["Test Deer=1"], Named(page, 3));
        Assert.Equal([], Named(page, 4));
        Assert.Equal([], Named(page, 5));
        Assert.Equal([], Named(page, 7));
        Assert.Equal([], Named(page, 8));
        Assert.Equal(["1:Test Deer 10-110 100", "5:Test Fox 12-24 22.8"], page["species"]!.AsArray().Select(s => $"{s!["id"]}:{s["name"]} {s["min"]}-{s["max"]} {s["taxidermy"]}"));

        var german = state.WebMissionItems("de")!;
        Assert.Equal(["Hirsch=1"], Named(german, 6));
        Assert.Equal("Erlege einen Sika Hirsch am ".Length, (int)german["missions"]![5]!["objectives"]![0]!["animals"]![0]!["at"]!);  // the card is on the one that stands alone
        Assert.Equal("Hirsch", (string)german["species"]!.AsArray().Single(s => (long)s!["id"]! == 1)!["name"]!);
        // an asked animal the title's names do not show gets its card after the title, from the rule; a named one, any animal and a place do not
        static string Unnamed(JsonNode page, int mission) => page["missions"]!.AsArray().Single(m => (long)m!["id"]! == mission)!["objectives"]![0]!["unnamed"]?.ToJsonString() ?? "";
        Assert.Equal(["", "", "", "[5]", "", "", "", ""], Enumerable.Range(1, titles.Length).Select(m => Unnamed(page, m)));
    }

    /// <summary>A name the text writes as it stands is marked in it, also where the language's file ends it with a space; the objective's other animal gets its label; a rule of more than three animals gets none.</summary>
    [Fact]
    public void TestMarkedNamesAndLabelsShareAnObjectiveUpToThreeAnimals()
    {
        static Dictionary<string, Dictionary<string, string>> German(Dictionary<string, string> texts) => new() { ["de"] = texts };
        state = New("labels.db",
            Catalogue(["Harvest a Test Deer or a Test Fox", "Harvest a Test Deer or a Test Fox or a Test Mallard", "Harvest a Test Deer or a Test Fox or a Test Mallard or a Plains Elk"]),
            facts: Facts.Parse("""{"format": 1, "variants": {"1": {"min_score": 10, "max_score": 110, "css_multiplier": 1}, "3": {"min_score": 10, "max_score": 110, "css_multiplier": 1}, "5": {"min_score": 10, "max_score": 110, "css_multiplier": 1}, "7": {"min_score": 10, "max_score": 110, "css_multiplier": 1}}}"""),
            texts: new MissionTexts(German(new() { ["m1.o0"] = "Erlege einen Hirsch oder Füchse", ["m2.o0"] = "Erlege etwas", ["m3.o0"] = "Erlege etwas" }), []),
            itemTexts: new ItemTexts(new MissionTexts(German(new() { ["s1.name"] = "Hirsch ", ["s5.name"] = "Fuchs" }), [])));

        var page = state.WebMissionItems("de")!;
        JsonNode Objective(int mission) => page["missions"]![mission]!["objectives"]![0]!;

        Assert.Equal("""[{"at":13,"length":6,"species":1}]""", Objective(0)["animals"]!.ToJsonString());
        Assert.Equal("[5]", Objective(0)["unnamed"]!.ToJsonString());
        Assert.Equal("[1,5,7]", Objective(1)["unnamed"]!.ToJsonString());
        Assert.Null(Objective(2)["unnamed"]);
        Assert.Equal("Hirsch", (string)page["species"]!.AsArray().Single(s => (long)s!["id"]! == 1)!["name"]!);
    }

    /// <summary>A rule that asks for nearly every animal names none: no chips and no cards.</summary>
    [Fact]
    public void TestARuleForAnyAnimalButOneNamesNoAnimalAfterTheTitle()
    {
        state = New("many.db", Catalogue(["Harvest any animal except a Test Fox"]), facts: Facts.Parse("""{"format": 1, "variants": {"1": {"min_score": 10, "max_score": 110, "css_multiplier": 1}, "3": {"min_score": 10, "max_score": 110, "css_multiplier": 1}, "4": {"min_score": 10, "max_score": 110, "css_multiplier": 1}, "6": {"min_score": 10, "max_score": 110, "css_multiplier": 1}, "7": {"min_score": 10, "max_score": 110, "css_multiplier": 1}}}"""));

        var page = state.WebMissionItems()!;

        Assert.Null(page["missions"]![0]!["objectives"]![0]!["unnamed"]);
        Assert.Empty(page["species"]!.AsArray());
    }

    /// <summary>A name whose ending the language changed, or that lies in another animal's name, is not marked (no word stems): the card comes from the rule's own animal, after the title.</summary>
    [Theory]
    [InlineData("de", "Rothirsch", "Erlege die Spur eines Rothirsches")]
    [InlineData("fi", "Kettu", "Kaada kaksi kettua")]
    [InlineData("hu", "Róka", "Ejts el egy rókát")]
    [InlineData("pl", "Lis", "Upoluj lisa lub zobacz listek")]
    [InlineData("cs", "Liška", "Ulovte lišku")]
    [InlineData("ru", "Лисица", "Добудьте лисицу")]
    [InlineData("tr", "Tilki", "Bir tilkiyi avlayın")]
    [InlineData("de", "Hirsch", "Erlege einen Sika-Hirsch beim Hirschrudel")]
    [InlineData("ru", "Олень", "Добудьте северного оленя")]
    public void TestAnInflectedNameStaysTextAndTheRulesAnimalGetsTheCard(string lang, string name, string title)
    {
        static Dictionary<string, Dictionary<string, string>> Of(string lang, string key, string text) => new() { [lang] = new() { [key] = text } };
        state = New("inflected.db", Catalogue(["Harvest a Test Deer"]), facts: Facts.Parse("""{"format": 1, "variants": {"1": {"min_score": 10, "max_score": 110, "css_multiplier": 1}}}"""),
            texts: new MissionTexts(Of(lang, "m1.o0", title), []), itemTexts: new ItemTexts(new MissionTexts(Of(lang, "s1.name", name), [])));

        var page = state.WebMissionItems(lang)!;
        var objective = page["missions"]![0]!["objectives"]![0]!;
        Assert.Equal(title, (string)objective["title"]!);
        Assert.Null(objective["animals"]);
        Assert.Equal("[1]", objective["unnamed"]!.ToJsonString());
        Assert.Equal(name, (string)page["species"]![0]!["name"]!);
    }

    /// <summary>A mission of an event on an animal the event possesses is judged with the event's list: the silver slug stays and the normal one goes; a regular mission the other way round (#2095).</summary>
    [Fact]
    public void TestAnEventsMissionKeepsTheAmmunitionTheEventsAnimalsPermit()
    {
        state = New("silver.db", WithPacks(Catalogue([SlugTitles[2], SlugTitles[2]])), permitted: [430], listed: [430], items: [.. Extra, .. WeaponItems, .. SlugItems],
            facts: Facts.Parse("""{"format": 1, "events": {"season": {"title": "Season", "missions": [2], "items": [], "creatures": [], "ethical": {"ammo": [433], "species": [1]}}}, "species_rules": {"1": {"ammo": [430]}}}"""));
        state.SetSeasonal(new("season", "SEASON", [], EventStart, EventStart.AddDays(10)));
        state.Clock = () => EventStart.ToUnixTimeSeconds();
        var page = state.WebMissionItems()!;

        Assert.Equal(["weapon:424", "ammo:430"], Needs(page, 1));
        Assert.Equal(["weapon:424", "ammo:433"], Needs(page, 2));
    }

    [Fact]
    public async Task TestTheSignedInPlayerGetsTheFilteredAmmunition()
    {
        SlugState("http.db", [430, 431]);
        var cfg = new JsonObject(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
        await using var server = await Loopback.StartAsync(new Replay.Game(cfg, state, tmp), tmp);

        var reply = await server.SendAsync("GET", "web.test", "/catalog/mission-items", [("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}")]);

        Assert.Equal(200, reply.Status);
        Assert.Equal(["weapon:424", "ammo:430"], Needs(JsonNode.Parse(reply.Body)!, 1));
    }

    static readonly DateTimeOffset EventStart = new(2031, 3, 10, 0, 0, 0, TimeSpan.Zero);

    // missions 3 (in no pack) and 4 (in "Other Pack") are the event's own; it runs for ten days
    void EventState(string file, long sinceStart)
    {
        Page(file, Facts.Parse("""{"format": 1, "events": {"season": {"title": "Season", "missions": [3, 4], "items": [], "creatures": [], "ethical": {"ammo": [52], "species": [1]}}}}"""));
        state.SetSeasonal(new("season", "SEASON", [], EventStart, EventStart.AddDays(10)));
        state.Clock = () => EventStart.ToUnixTimeSeconds() + sinceStart;
    }

    static string[] Packs(JsonNode page) => [.. page["packs"]!.AsArray().Select(p => $"{p!["id"]} {p["title"]}:{string.Join(",", p["missions"]!.AsArray().Select(i => (long)i!))}")];

    /// <summary>An event's own missions are listed while its window is open (#2099), one in no catalogue pack in a pack of its own, and the reply ends with the window.</summary>
    [Fact]
    public void TestAnEventsMissionIsListedWhileTheEventRuns()
    {
        EventState("open.db", 3600);
        var page = state.WebMissionItems()!;

        Assert.Equal(["sight:80"], Needs(page, 3));
        Assert.Equal(["weapon:50", "ammo:52"], Needs(page, 4));
        Assert.Equal(["10 Test Pack:1,2,5", "11 Other Pack:7,4,6", "-3 Harvest a Test Deer using a rifle mounted with a Test Dot sight:3"], Packs(page));
        Assert.Equal("2031-03-20T00:00:00Z", (string?)page["until"]);
        Assert.Equal([3L, 4], page["missions"]!.AsArray().Where(m => (string?)m!["until"] == "2031-03-20T00:00:00Z").Select(m => (long)m!["id"]!));
    }

    /// <summary>A mission an earlier event named too is listed while the later one runs.</summary>
    [Fact]
    public void TestARunningEventListsAMissionAnotherEventNamesToo()
    {
        Page("reused.db", Facts.Parse("""{"format": 1, "events": {"past": {"title": "Past", "missions": [3], "items": []}, "season": {"title": "Season", "missions": [3, 4], "items": []}}}"""));
        state.SetSeasonal(new("season", "SEASON", [], EventStart, EventStart.AddDays(10)));
        state.Clock = () => EventStart.ToUnixTimeSeconds();

        Assert.Equal([1L, 2, 3, 4, 5, 6, 7, 8, 9], state.WebMissionItems()!["missions"]!.AsArray().Select(m => (long)m!["id"]!));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(10 * 86400)]
    public void TestAnEventsMissionIsGoneOutsideItsWindow(long sinceStart)
    {
        EventState("closed.db", sinceStart);
        var page = state.WebMissionItems()!;

        Assert.DoesNotContain(page["missions"]!.AsArray(), m => (long)m!["id"]! is 3 or 4);
        Assert.Equal(["10 Test Pack:1,2,5", "11 Other Pack:7,6"], Packs(page));
        Assert.Null(page["until"]);
    }

    [Fact]
    public async Task TestTheSignedInPlayerGetsTheEventsMissionOnlyWhileItRuns()
    {
        EventState("event-http.db", 3600);
        var cfg = new JsonObject(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
        await using var server = await Loopback.StartAsync(new Replay.Game(cfg, state, tmp), tmp);
        var cookie = $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}";
        async Task<long[]> Listed()
        {
            var reply = await server.SendAsync("GET", "web.test", "/catalog/mission-items", [("Cookie", cookie)]);
            Assert.Equal(200, reply.Status);
            return [.. JsonNode.Parse(reply.Body)!["missions"]!.AsArray().Select(m => (long)m!["id"]!)];
        }

        var during = await Listed();
        state.Clock = () => EventStart.ToUnixTimeSeconds() + 10 * 86400;
        var after = await Listed();

        Assert.Equal([1L, 2, 3, 4, 5, 6, 7, 8, 9], during);
        Assert.Equal([1L, 2, 5, 6, 7, 8, 9], after);
    }

    [Fact]
    public void TestTheReplyEndsWhenTheEarliestSaleOnAListedItemEnds()
    {
        var page = Page("sales.db");
        Assert.Null(page["until"]);  // no sale

        state.LoadStoreSales(JsonNode.Parse("""[{"name": "Test Sale", "from": "2000-01-01T00:00:00Z", "until": "2999-01-01T00:00:00Z", "percent": 50, "currencies": ["em", "gm"], "items": [400]}]"""));
        page = state.WebMissionItems()!;

        Assert.Equal("2999-01-01T00:00:00Z", (string?)page["until"]);
        Assert.Equal((85L, 200L), ((long)page["items"]!.AsArray().Single(i => (long)i!["id"]! == 400)!["gms"]!, (long)page["items"]!.AsArray().Single(i => (long)i!["id"]! == 401)!["gms"]!));  // the sale is in the price, for the rifle in it only
    }
}

/// <summary>The same over a whole catalogue: the invented sample, and privately the real one as the live server loads it (<see cref="LiveCatalogue"/>: the install's permitted lists, which differ from the catalogue's).</summary>
public class MissionItemsCatalogueTests(MissionCaseSources sources) : IClassFixture<MissionCaseSources>, IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory("mission-items").FullName;  // gets a copy of the real catalogue and the operator's rules

    public void Dispose() => DeleteDir(dir);

    [Theory]
    [InlineData("sample")]
    [InlineData("real")]
    public void TestNoListedAmmunitionIsRefusedOnItsAnimalOrUnfiredByItsWeapon(string source)
    {
        State state;
        JsonObject app;
        if (source == "real")
        {
            if (LiveCatalogue.Load(dir) is not { } live)
            {
                Assert.Skip(LiveCatalogue.Missing);
                return;
            }
            (state, app) = live;
        }
        else
            (state, app) = (sources[source].Engine, sources[source].App);
        var page = state.WebMissionItems()!;
        static string Animal(JsonNode? name) => ((string)name!).Split(" (")[0];
        var permitted = state.PermittedAmmo()["species"]!.AsArray().GroupBy(s => Animal(s!["name"]))
            .ToDictionary(g => g.Key, g => g.SelectMany(s => s!["ammo"]!.AsArray()).Select(a => (long)a!).ToHashSet());
        var asks = state.RuleLines().Where(l => l.Contains("; permitted", StringComparison.Ordinal)).Select(l => l[..l.IndexOf(':')].Replace(" (override)", "", StringComparison.Ordinal)).ToHashSet();
        var fit = app["items"]!.AsArray().ToDictionary(i => (long)i!["id"]!,
            i => (i!["fit"]?["1"] as JsonArray ?? []).Select(f => (long)f!["id"]!).ToArray());

        var wrong = new List<string>();
        foreach (var mission in page["missions"]!.AsArray())
            foreach (var objective in mission!["objectives"]!.AsArray())
            {
                var needs = objective!["needs"]!.AsArray().Select(n => (Kind: (string)n!["kind"]!, Ids: n["ids"]!.AsArray().Select(i => (long)i!).ToArray())).ToList();
                var weapons = needs.Where(n => n.Kind == "weapon").SelectMany(n => n.Ids).ToHashSet();
                var judged = asks.Contains($"mission {mission["id"]} objective {objective["id"]}");
                foreach (var id in needs.Where(n => n.Kind == "ammo").SelectMany(n => n.Ids))
                    if (weapons.Count > 0 && !fit[id].Any(weapons.Contains)
                        || judged && objective["species"] is { } species && permitted.TryGetValue(Animal(species), out var list) && !list.Contains(id))
                        wrong.Add($"mission {mission["id"]} objective {objective["id"]}: ammunition {id}");
            }
        Assert.Empty(wrong);
    }
}

/// <summary>The merge over a whole catalogue: the invented sample, and privately the real one as the live server loads it (<see cref="LiveCatalogue"/>: without the install's item definitions the rules accept other weapons).</summary>
public class MissionItemsGroupCatalogueTests(MissionCaseSources sources) : IClassFixture<MissionCaseSources>, IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory("mission-items").FullName;  // gets a copy of the real catalogue and the operator's rules

    public void Dispose() => DeleteDir(dir);

    [Theory]
    [InlineData("sample")]
    [InlineData("real")]
    public void TestOnlyTheTwoRevolversAreMergedByTheMagnumWord(string source)
    {
        State state;
        JsonObject app;
        if (source == "real")
        {
            if (LiveCatalogue.Load(dir) is not { } live)
            {
                Assert.Skip(LiveCatalogue.Missing);
                return;
            }
            (state, app) = live;
        }
        else
            (state, app) = (sources[source].Engine, sources[source].App);
        var page = state.WebMissionItems()!;
        var names = app["items"]!.AsArray().ToDictionary(i => (long)i!["id"]!, i => (string)i!["name"]!);

        var merged = page["items"]!.AsArray().GroupBy(i => ((string)i!["kind"]!, (string)i!["group"]!))
            .Select(g => string.Join(" + ", g.Select(i => names[(long)i!["id"]!]).Distinct().Order(StringComparer.Ordinal)))
            .Where(n => n.Contains(" + ", StringComparison.Ordinal));

        Assert.Equal(source == "real" ? [".44 Magnum Revolver + .44 Revolver"] : ["Test Magnum Revolver + Test Revolver"], merged);
    }
}
