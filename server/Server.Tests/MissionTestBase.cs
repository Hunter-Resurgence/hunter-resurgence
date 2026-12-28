using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A community server whose catalogue is made of invented missions, with a few species, weapons, ammunition and sights, and the events of a kill, a spot and a clue.</summary>
public abstract class MissionTestBase : StateTestBase
{
    /// <summary>Missions with these titles: ids 1 to n, each with one objective (id 0) that is its title; `extra` is more JSON of every mission.</summary>
    protected static string Catalogue(IEnumerable<string> titles, string extra = "") =>
        "{\"missions\": [" + string.Join(",", titles.Select((t, i) =>
            $"{{\"id\": {i + 1}, \"title\": {Py.Dumps(JsonValue.Create(t))}, \"dependencies\": [], \"rewards\": [{{\"text\": \"10 gm$\"}}], \"objectives\": [{{\"id\": 0, \"title\": {Py.Dumps(JsonValue.Create(t))}}}]{extra}}}")) + "]}";

    // ids 50 to 53: a rifle and a shotgun, two ammunitions; 60 to 67: weapons of other classes; 70 to 74: ammunition; 80 and 81: sights
    static readonly string[] ExtraSpecies =
    [
        """{"id": 38, "name": "Test Rocky Elk", "define": "ROCKY_MOUNTAIN_ELK"}""",
        """{"id": 3, "name": "Plains Elk"}""", """{"id": 4, "name": "Hill Elk"}""", """{"id": 5, "name": "Test Fox"}""", """{"id": 6, "name": "Spring Pintail"}""", """{"id": 7, "name": "Test Mallard"}""",
        """{"id": 40, "name": "Water Buffalo"}""", """{"id": 41, "name": "Sambar Deer"}""", """{"id": 42, "name": "Rusa Deer"}""", """{"id": 9, "name": "Snow Ptarmigan"}""", """{"id": 10, "name": "Rock Ptarmigan"}""", """{"id": 36, "name": "Forest Wolf"}""", """{"id": 11, "name": "Alpine Roe"}""",
    ];

    static readonly string[] ExtraItems =
    [
        """{"id": 50, "name": "Test Carbine", "cat": 1, "subcat": {"name": "Rifles"}}""", """{"id": 51, "name": "Test Shotgun", "cat": 1, "subcat": {"name": "Shotguns"}}""",
        """{"id": 52, "name": "Test Round", "cat": 3}""", """{"id": 53, "name": "Test Slug Shells", "cat": 3}""",
        """{"id": 60, "name": ".243 Test Rifle", "cat": 1, "subcat": {"name": "Rifles"}}""", """{"id": 61, "name": ".223 Test Rifle", "cat": 1, "subcat": {"name": "Rifles"}}""",
        """{"id": 62, "name": "Test Longbow", "cat": 1, "subcat": {"name": "Bows & Crossbows"}}""", """{"id": 63, "name": "Test Compound Bow", "cat": 1, "subcat": {"name": "Bows & Crossbows"}}""",
        """{"id": 64, "name": "Test Crossbow", "cat": 1, "subcat": {"name": "Bows & Crossbows"}}""", """{"id": 65, "name": "Test Muzzleloader", "cat": 1, "subcat": {"name": "Muzzleloaders"}}""",
        """{"id": 70, "name": "Test Tracer Arrows", "cat": 3}""", """{"id": 71, "name": "Wooden Arrows", "cat": 3}""",
        """{"id": 72, "name": "7mm Test Ammunition (HV)", "cat": 3}""", """{"id": 73, "name": "7mm Test Ammunition (HP)", "cat": 3}""", """{"id": 74, "name": "12 GA Test Buckshot Shells", "cat": 3}""",
        """{"id": 101, "name": "Test Revolver", "cat": 1, "subcat": {"name": "Handguns"}}""", """{"id": 102, "name": "Test Magnum Revolver", "cat": 1, "subcat": {"name": "Handguns"}}""",
        """{"id": 103, "name": "Test Recurve Bow", "cat": 1, "subcat": {"name": "Bows & Crossbows"}}""", """{"id": 104, "name": "Test Heavy Recurve Bow", "cat": 1, "subcat": {"name": "Bows & Crossbows"}}""",
        """{"id": 107, "name": "Test 30 30 Lever Rifle", "cat": 1, "subcat": {"name": "Rifles"}}""", """{"id": 108, "name": "Test 30 06 Lever Rifle", "cat": 1, "subcat": {"name": "Rifles"}}""",
        """{"id": 105, "name": "Test Bolt Rifle", "cat": 1, "subcat": {"name": "Rifles"}}""", """{"id": 106, "name": "Test Maker Bolt Rifle", "cat": 1, "subcat": {"name": "Rifles"}}""",
        """{"id": 66, "name": "Test Bow", "cat": 1, "subcat": {"name": "Bows & Crossbows"}}""", """{"id": 67, "name": "Heavy Test Bow", "cat": 1, "subcat": {"name": "Bows & Crossbows"}}""",
        """{"id": 109, "name": "Test Twin Pistol", "variationname": "Standard", "cat": 1, "subcat": {"name": "Handguns"}}""", """{"id": 110, "name": "Test Twin Pistol", "variationname": "Dusk", "cat": 1, "subcat": {"name": "Handguns"}}""",
        """{"id": 80, "name": "Test Dot", "cat": 2, "subcat": {"name": "Test Sights"}}""", """{"id": 81, "name": "Test Rifle Scope", "cat": 2, "subcat": {"name": "Test Sights"}}""",
    ];

    // places by their English name (docs/server.md, "Missions"): the reserve's first location, where a hunt at a tent is recorded; the tower; a lodge with an umlaut; two campsites of Test Reserve, one's name inside the other's, and one of the second reserve; an
    // interest point with an accent and an apostrophe; a lodge whose title gives its coordinates
    static readonly string[] ExtraPlaces =
    [
        """{"id": 100, "define": "TEST_RESERVE_TENT_MEADOW", "name": "Test Tent Meadow", "type": "LODGE", "reserve": 2, "pos": {"x": 5, "y": 0, "z": 5}}""",
        """{"id": 102, "define": "TEST_HUNTING_TOWER_1", "name": "Tower 2", "type": "HUNTING_TOWER", "reserve": 2, "pos": {"x": 100, "y": 0, "z": 200}}""",
        """{"id": 103, "define": "TEST_RESERVE_ZUERNHUETTE", "name": "Zürnhütte", "type": "LODGE", "reserve": 2, "pos": {"x": 10, "y": 0, "z": 20}}""",
        """{"id": 104, "define": "TEST_RESERVE_CAMPSITE_0", "name": "Upper Test Camp", "type": "CAMPSITE", "reserve": 2, "pos": {"x": 30, "y": 0, "z": 40}}""",
        """{"id": 105, "define": "TEST_RESERVE_CAMPSITE_1", "name": "Test Camp", "type": "CAMPSITE", "reserve": 2, "pos": {"x": 50, "y": 0, "z": 60}}""",
        """{"id": 106, "define": "TEST_SECOND_CAMPSITE_0", "name": "Test Camp", "type": "CAMPSITE", "reserve": 3, "pos": {"x": 70, "y": 0, "z": 80}}""",
        """{"id": 107, "define": "TEST_RESERVE_CAIRN_2", "name": "Zélan's Cairn", "type": "INTEREST", "reserve": 2, "pos": {"x": 90, "y": 0, "z": 100}}""",
        """{"id": 108, "define": "TEST_RESERVE_BRINDLE_LODGE", "name": "Brindle Lodge", "type": "LODGE", "reserve": 2, "pos": {"x": -4633, "y": 0, "z": -11152}}""",
        """{"id": 109, "define": "TEST_RESERVE_RUNE_09", "name": "Whistle Stone", "type": "INTEREST", "reserve": 2, "pos": {"x": -4633, "y": 0, "z": -11152}}""",
    ];

    /// <summary>A state on `file` whose catalogue is made of these missions (the JSON of the catalogue's `missions`) and the species and items above. `permitted`: no ammunition rule
    /// (every kill is permitted), or these ammunition ids only for species 1. `rules`: the operator's `mission_rules.json`; `areas`: its `mission_areas.json`; `facts`: the facts file (its daily missions); `items`: more items (JSON); `listed`: the catalogue's permitted ammunition of species 1, which the rules' reader goes by; `itemDefs`: the install's item definitions (JSON).</summary>
    protected State New(string file, string missions, int[]? permitted = null, JsonObject? rules = null, Facts? facts = null, string[]? items = null, string? itemDefs = null, bool upkeep = true, ItemTexts? itemTexts = null, int[]? listed = null, JsonArray? areas = null, MissionTexts? texts = null)
    {
        var app = APP;
        if (listed is not null)
            app["species"]!.AsArray().Single(s => (int)s!["id"]! == 1)!["ethicalAmmo"] = new JsonArray([.. listed.Select(a => (JsonNode?)a)]);
        app["missions"] = JsonNode.Parse(missions)!["missions"]!.DeepClone();
        if (JsonNode.Parse(missions)!["mission_groups"] is { } groups)
            app["mission_groups"] = groups.DeepClone();
        foreach (var species in ExtraSpecies)
            app["species"]!.AsArray().Add(JsonNode.Parse(species));
        foreach (var item in ExtraItems.Concat(items ?? []))
            app["items"]!.AsArray().Add(JsonNode.Parse(item));
        app["locations"]![0]!["name"] = "Test Lodge";
        app["locations"]![0]!["define"] = "TEST_RESERVE_LODGE";
        foreach (var place in ExtraPlaces)
            app["locations"]!.AsArray().Add(JsonNode.Parse(place));
        var connect = CONNECT;
        connect["ethical"] = permitted is null ? new JsonArray() : new JsonArray([.. Enumerable.Range(0, 59).Select(i => (JsonNode?)new JsonArray([.. permitted.Where(_ => i == 1).Select(a => (JsonNode?)a)]))]);
        connect["species"] = new JsonArray(Enumerable.Range(0, 59).Select(i => (JsonNode?)new JsonObject { ["scale_factor"] = 1.0, ["variant_id"] = i }).ToArray());
        return new State(Path.Combine(tmp, file), Py.DumpBytes(connect), BASE, ICON, app, LOCALE, TEXTURES, itemDefs: itemDefs is null ? null : JsonNode.Parse(itemDefs)!.AsArray(), offline: false, facts: facts ?? FactsWithLists(connect), missionRules: rules, upkeep: upkeep, missionAreas: areas) { ItemTexts = itemTexts ?? ItemTexts.None, Texts = texts ?? MissionTexts.None };
    }

    /// <summary>One kill of a deer (species 1): the spawn, `hits` shots of the same settings (or one for each of `organs`) and the harvest. `pose` is the player's stance with the shot's flag;
    /// `texture` the animal's coat.</summary>
    protected static JsonNode[] Shot(int individual, int weapon = 50, int ammunition = 52, int distance = 15000, long organ = 6, int animalState = 3, int location = 0, int scope = -1,
                                     int value = 100000, int grams = 90000, int hits = 1, int special = 0, int species = 1, int x = 0, int z = 0, int pose = 2048, int gender = 0, long[]? organs = null,
                                     int texture = 0)
    {
        var events = new List<JsonNode> { O($$"""{"event": 7, "individual": {{individual}}, "species": {{species}}, "gender": {{gender}}, "weight_grams": {{grams}}, "texture": {{texture}}, "special": {{special}}}""") };
        for (var i = 0; i < (organs?.Length ?? hits); i++)
            events.Add(O($$"""
                {"event": 1, "individual": {{individual}}, "weapon_id": {{weapon}}, "ammunition_id": {{ammunition}}, "distance_cms": {{distance}}, "organ1": 33, "organ2": {{organs?[i] ?? organ}},
                 "animal_state": {{animalState}}, "location": {{location}}, "scope_id": {{scope}}, "pose": {{pose}}, "species": {{species + 1}}, "x": {{x}}, "z": {{z}}}
                """));
        events.Add(O($$"""{"event": 3, "individual": {{individual}}, "extended_species": {{species}}, "harvest_value": {{value}}, "trophy_integrity": 100000}"""));
        return [.. events];
    }

    /// <summary>An animal (`texture`: its coat) seen from a stand (`location`): its spawn and the spot.</summary>
    protected static JsonNode[] Spot(int individual, int species = 1, int gender = 0, int location = 0, int texture = 0) =>
    [
        O($$"""{"event": 7, "individual": {{individual}}, "species": {{species}}, "gender": {{gender}}, "weight_grams": 90000, "texture": {{texture}}, "special": 0}"""),
        O($$"""{"event": 11, "individual": {{individual}}, "location": {{location}}}"""),
    ];

    static int clues;  // each clue lies somewhere else, as in the game: a heartbeat equal to the one before is that one sent again (#2375)

    /// <summary>A clue (`trackType` 9 is a heard call, 2 footprints, 1 droppings, 0 a blood trail) of an animal that is a deer (species 1) and a male unless said.</summary>
    protected static JsonNode[] Clue(int individual, int trackType, int species = 1, int gender = 0) =>
    [
        O($$"""{"event": 7, "individual": {{individual}}, "species": {{species}}, "gender": {{gender}}, "weight_grams": 90000, "texture": 0, "special": 0}"""),
        O($$"""{"event": 12, "individual": {{individual}}, "track_type": {{trackType}}, "x": {{Interlocked.Increment(ref clues)}}}"""),
    ];

    /// <summary>The player enters (or leaves) a place of the reserve (event 101).</summary>
    protected static JsonNode Enter(string place, string direction = "enter") =>
        O($$"""{"event": 101, "location_name": "{{place}}", "direction": "{{direction}}", "player_x": 1, "player_y": 2, "player_z": 3}""");

    protected void Launch(int reserve = 2) => state.NoteLaunch(ME, System.Text.Encoding.ASCII.GetBytes($"start=101&reserve={reserve}"));

    /// <summary>The operator's `mission_rules.json` of these `"<mission>/<objective>": rule` entries.</summary>
    protected static JsonObject Rules(params (string Key, string Rule)[] entries) => new(entries.Select(e => KeyValuePair.Create(e.Key, (JsonNode?)e.Rule)));

    protected string Completed(long account = ME, State? of = null) => string.Join(",", Reply((of ?? state).MissionsReply(account)!)["completed"]!.AsArray().Select(i => (long)i!));

    protected double Gm(State? of = null, long account = ME) => (of ?? state).Wallet(account)["gm"]!.GetValue<double>();

    protected void ActivateAll(State? of = null) => (of ?? state).MissionCall(ME, "activate_all_available", []);
}
