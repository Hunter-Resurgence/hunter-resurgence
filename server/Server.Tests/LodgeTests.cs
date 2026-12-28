using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Replay;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Lodge edits and trophy visibility, and the lodges of any account, through the real HTTP pipeline on both hosts of the current build.</summary>
public class LodgeTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    const long OWNER = 8, VIEWER = 9;
    string owner = "", viewer = "";
    Loopback server = null!;

    public async ValueTask InitializeAsync()
    {
        var app = APP;  // item 780 is the store's rustic lodge (item type 32)
        app["items"]!.AsArray().Add(O("""
            {"id": 780, "name": "Rustic Lodge", "description": "", "define": "TROPHY_LODGE_RUSTIC", "type": 32, "group": 19, "cat": 19, "client_type": 4,
             "image": "x", "variationname": null, "units": null, "fit": {}, "inventory": {"slots": [0], "capacity": 0, "weight": 0},
             "price": 50, "silver_price": 100, "notbuyable": 0, "ownMultiple": true, "subcat": {"id": 87}, "hidden": 0}
            """));
        app["items"]!.AsArray().Add(O("""
            {"id": 7011, "name": "Classy Gun Rack", "description": "", "define": "TROPHY_LODGE_CLASSY_GUNRACK", "type": 40, "group": 19, "cat": 19, "client_type": 4,
             "image": "x", "variationname": null, "units": null, "fit": {}, "inventory": {"slots": [0], "capacity": 0, "weight": 0},
             "price": 50, "silver_price": 100, "notbuyable": 0, "ownMultiple": false, "subcat": {"id": 95}, "hidden": 0}
            """));
        app["items"]!.AsArray().Add(O("""
            {"id": 7010, "name": "Rustic Gun Rack", "description": "", "define": "TROPHY_LODGE_RUSTIC_GUNRACK", "type": 40, "group": 19, "cat": 19, "client_type": 4,
             "image": "x", "variationname": null, "units": null, "fit": {}, "inventory": {"slots": [0], "capacity": 0, "weight": 0},
             "price": 50, "silver_price": 100, "notbuyable": 0, "ownMultiple": false, "subcat": {"id": 95}, "hidden": 0}
            """));
        state = new State(Db, Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false);
        state.CreateAccount(OWNER, "owner");
        state.CreateAccount(VIEWER, "viewer");
        (owner, viewer) = (state.Store.CreateToken(OWNER), state.Store.CreateToken(VIEWER));
        state.Store.AddFriend(OWNER, VIEWER);  // the other player the lodge reads below are made by: a friend (a board alone shows no lodge, #1340)
        state.Store.AddFriend(VIEWER, OWNER);
        using (var con = state.Store.Open(OWNER))
        {
            con.Begin();
            foreach (var id in new[] { 3, 4 })
            {
                var lodge = O($$"""{"id": {{id}}, "name": "lodge {{id}}", "locked": false, "style_id": 1, "animal_slots": [], "weapon_slots": []}""");
                PlayerRows.AddLodge(con, "/game/user/lodges", id.ToString(), lodge);
                PlayerRows.AddLodge(con, "/game/user/lodge", id.ToString(), lodge.DeepClone());
            }
            foreach (var weapon in new[] { 5, 6, 7, 9, 41, 42, 43, 44 })  // what the tests rack: the reply leaves out a weapon the account has no item of
                PlayerRows.AddItem(con, 9000 + weapon, weapon, 0, null, []);
            PlayerRows.AddTrophy(con, "/game/user/trophies", "21", O("""{"id": 21, "species": 1, "hidden": false}"""));
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "21", O("""{"id": 21, "species": 1, "hidden": false}"""));
            con.Exec("INSERT INTO harvests (account_id, kill_id, body) VALUES ($a, 30, ?)", """{"species": 2, "score": 5, "taxidermized": true}""");  // only a taxidermized harvest is in the trophy list (TaxidermyTests: a mounted one that is not still shows in its lodge)
            con.Commit();
        }
        server = await Loopback.StartAsync(new Game(Cfg, state, tmp), tmp);
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    /// <summary>A request as the game sends an edit: JSON as text/plain (or the type given), the JWT as a Bearer token.</summary>
    async Task<(int Status, string Body)> Call(string method, string host, string path, string? token, string body = "", string type = "text/plain")
    {
        var reply = await server.SendAsync(method, host, path, [("Content-Type", type), .. token is null ? [] : new[] { ("Authorization", "Bearer " + token) }],
                                           Encoding.UTF8.GetBytes(body));
        return (reply.Status, Encoding.UTF8.GetString(reply.Body));
    }

    /// <summary>The owner gets a trophy of each id: a lodge reply holds only slots whose trophy the account has.</summary>
    void Owns(params long[] ids)
    {
        using var con = state.Store.Open(OWNER);
        foreach (var id in ids)
            PlayerRows.AddTrophy(con, "/game/user/trophies", $"{id}", O($$"""{"id": {{id}}, "species": 1, "hidden": false}"""));
    }

    const string V2 = "apiv2.test", Web = "game_web.test";  // the current build's two hosts: API v2 and the game web host (`/v1/...`)

    async Task<JsonNode> Read(string host, string path, string token)
    {
        var (status, body) = await Call("GET", host, path, token);
        Assert.Equal(200, status);
        return JsonNode.Parse(body)!;
    }

    const string Slots = """
        {"name": "my cabin",
         "animal_slots": [{"slot_id": 0, "trophy_id": 21, "pose_id": 2, "rotation": 90, "base_texture": "", "is_skull": false, "junk": {"a": 1}},
                          {"slot_id": 1, "trophy_id": 30, "pose_id": 1, "rotation": 0, "base_texture": "skull_01", "is_skull": true},
                          {"slot_id": 2, "trophy_id": null, "pose_id": null, "rotation": 0, "base_texture": null, "is_skull": false}],
         "weapon_slots": [{"slot_id": 0, "weapon_id": 5, "rotation": 1.5}]}
        """;

    const string Json = "application/json";  // the game's own saves (`POST /v1/game/user/lodges/<id>`) are JSON with this type, unlike the editor page's text/plain

    [Fact]
    public async Task TestALodgeReplyLeavesOutARackedWeaponTheOwnerHasNoItemOfAndKeepsTheStoredRow()  // #2268: the editor's Gun Racks tab breaks on one
    {
        using (var con = state.Store.Open(VIEWER))  // on a visit the owner's inventory decides, not the visitor's
            PlayerRows.AddItem(con, 71, 8, 0, null, []);
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/3", owner,
            """{"weapon_slots": [{"slot_id": 500, "weapon_id": 5, "rotation": 0}, {"slot_id": 501, "weapon_id": 8, "rotation": 0}]}"""));
        string Stored()
        {
            using var con = state.Store.Open(OWNER);
            return (string)con.Scalar("SELECT node FROM lodges WHERE account_id = $a AND id = '3' AND source = '/game/user/lodge'")!;
        }
        var before = Stored();
        foreach (var token in new[] { owner, viewer })
            Eq("""[{"slot_id": 500, "weapon_id": 5, "rotation": 0}]""", (await Read(V2, $"/game/user/{OWNER}/lodges/3", token))["weapon_slots"]!);
        Assert.Equal(before, Stored());
        Assert.Contains("\"weapon_id\": 8", before);
    }

    [Fact]
    public async Task TestLeavingALodgeKeepsTheNameAndStyleTheGameEchoes()
    {
        // the game sends the name and style it read when it loaded the lodge: stored as they are, they stay
        Assert.Equal((200, ""), await Call("POST", Web, "/v1/game/user/lodges/3", owner, """{"name": "left lodge", "style_id": 4}""", Json));
        var one = await Read(V2, $"/game/user/{OWNER}/lodges/3", viewer);
        Eq("""["lodge 3", 1]""", T(one["name"], one["style_id"]));
        Assert.Equal((200, """{"errorCode": 404}"""), await Call("POST", Web, "/v1/game/user/lodges/3", viewer, """{"name": "x", "style_id": 1}""", Json));  // own lodges only
        Assert.Equal((200, """{"errorCode": 404}"""), await Call("POST", Web, "/v1/game/user/lodges/99", owner, """{"name": "x"}""", Json));
        Assert.Equal(200, (await Call("POST", Web, "/v1/game/user/lodges/3", null, """{"name": "x"}""", Json)).Status);  // the web API's token-expired answer
        // what the editor saved is not undone by a save of the game that still has the old values
        Assert.Equal((200, ""), await Call("PUT", Web, "/v1/game/user/lodges/3/settings", owner, """{"name": "renamed", "style_id": 5}"""));
        Assert.Equal((200, ""), await Call("POST", Web, "/v1/game/user/lodges/3", owner, """{"name": "lodge 3", "style_id": 1}""", Json));
        var after = await Read(V2, $"/game/user/{OWNER}/lodges/3", viewer);
        Eq("""["renamed", 5]""", T(after["name"], after["style_id"]));
    }

    [Fact]
    public async Task TestAPoseSetInTheLodgeIsStoredWhenTheGameSavesOnLeavingAndSurvivesTheEditor()  // #1179: the game's save was answered and dropped, so a new trophy's pose went back to the default
    {
        Owns(22);
        // the editor places trophy 21 in slot 0 (a trophy it places is saved with pose 0) and the skull 30 in slot 1
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/3", owner,
            """{"name": "lodge 3", "animal_slots": [{"slot_id": 0, "trophy_id": 21, "pose_id": 0, "base_texture": "", "is_skull": false}, {"slot_id": 1, "trophy_id": 30, "base_texture": "skull_01", "is_skull": true}], "weapon_slots": []}"""));
        // the player picks pose 4 for the trophy and turns it in the lodge, then walks out: the game's body as its log shows it (a skull has no pose)
        Assert.Equal((200, ""), await Call("POST", Web, "/v1/game/user/lodges/3", owner,
            """{"name": "lodge 3", "style_id": 1, "animal_slots": [{"is_skull": false, "pose_id": 4, "rotation": 45.5, "slot_id": 0, "trophy_id": 21}, {"is_skull": true, "slot_id": 1, "trophy_id": 30, "base_texture": "skull_01"}]}""", Json));
        var slots = (await Read(V2, $"/game/user/{OWNER}/lodges/3", viewer))["animal_slots"]!;  // read the next day, by a friend
        Eq("""[4, 45.5, "", false, 21]""", T(slots[0]!["pose_id"], slots[0]!["rotation"], slots[0]!["base_texture"], slots[0]!["is_skull"], slots[0]!["trophy_details"]!["id"]));
        Eq("""[null, "skull_01", true]""", T(slots[1]!["pose_id"], slots[1]!["base_texture"], slots[1]!["is_skull"]));
        // the editor opens again and saves what it loaded (the pose is in it), with one more trophy it places
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/3", owner,
            """{"name": "lodge 3", "animal_slots": [{"slot_id": 0, "trophy_id": 21, "pose_id": 4, "rotation": 45.5, "base_texture": "", "is_skull": false}, {"slot_id": 1, "trophy_id": 30, "base_texture": "skull_01", "is_skull": true}, {"slot_id": 2, "trophy_id": 22, "pose_id": 0, "base_texture": "", "is_skull": false}]}"""));
        slots = (await Read(V2, $"/game/user/{OWNER}/lodges/3", viewer))["animal_slots"]!;
        Eq("""[4, 45.5, 0]""", T(slots[0]!["pose_id"], slots[0]!["rotation"], slots[2]!["pose_id"]));
        // the player poses the trophy the editor placed (the editor saved it with pose 0) and walks out: the pose comes with the game's save
        Assert.Equal((200, ""), await Call("POST", Web, "/v1/game/user/lodges/3", owner,
            """{"name": "lodge 3", "style_id": 1, "animal_slots": [{"is_skull": false, "pose_id": 2, "slot_id": 0, "trophy_id": 21, "rotation": 45.5}, {"is_skull": true, "slot_id": 1, "trophy_id": 30, "base_texture": "skull_01"}, {"is_skull": false, "pose_id": 7, "slot_id": 2, "trophy_id": 22}]}""", Json));
        slots = (await Read(V2, $"/game/user/{OWNER}/lodges/3", viewer))["animal_slots"]!;
        Eq("""[2, 7]""", T(slots[0]!["pose_id"], slots[2]!["pose_id"]));
    }

    [Fact]
    public async Task TestAGameSaveWithoutPoseOrSlotsKeepsWhatIsStoredAndOneThatIsNotAsSentChangesNothing()
    {
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/3", owner,
            """{"animal_slots": [{"slot_id": 0, "trophy_id": 21, "pose_id": 3, "rotation": 90, "base_texture": "", "is_skull": false}], "weapon_slots": [{"slot_id": 500, "weapon_id": 5, "rotation": 1.5}]}"""));
        var before = await Read(V2, $"/game/user/{OWNER}/lodges/3", viewer);
        // an empty lodge's save has no arrays (only the name and style), a weapon-only save has no animal slots: the stored ones stay
        Assert.Equal((200, ""), await Call("POST", Web, "/v1/game/user/lodges/3", owner, """{"name": "lodge 3", "style_id": 1}""", Json));
        Assert.Equal((200, ""), await Call("POST", Web, "/v1/game/user/lodges/3", owner, """{"name": "lodge 3", "style_id": 1, "weapon_slots": [{"slot_id": 500, "weapon_id": 5}]}""", Json));
        Eq(before, await Read(V2, $"/game/user/{OWNER}/lodges/3", viewer));  // the weapon's rotation is carried, the animal slot untouched
        // the same trophy saved without keys keeps the stored ones (pose, rotation, texture), as the editor's and the game's saves always have
        Assert.Equal((200, ""), await Call("POST", Web, "/v1/game/user/lodges/3", owner, """{"animal_slots": [{"slot_id": 0, "trophy_id": 21}]}""", Json));
        var kept = await Read(V2, $"/game/user/{OWNER}/lodges/3", viewer);
        Eq("""[3, 90]""", T(kept["animal_slots"]![0]!["pose_id"], kept["animal_slots"]![0]!["rotation"]));
        Eq(before, kept);
        foreach (var body in new[] { """{"animal_slots": [{"trophy_id": 21, "pose_id": 9}]}""", """{"animal_slots": [{"slot_id": 0, "trophy_id": 21, "pose_id": "9"}]}""", """{"weapon_slots": "x"}""" })
        {
            Assert.Equal((200, """{"errorCode": 400}"""), await Call("POST", Web, "/v1/game/user/lodges/3", owner, body, Json));
            Eq(before, await Read(V2, $"/game/user/{OWNER}/lodges/3", viewer));
        }
        Assert.Equal((200, ""), await Call("POST", Web, "/v1/game/user/lodges/3", owner, "name=x&style_id=1", "application/x-www-form-urlencoded"));  // no slots: nothing to store
        Eq(before, await Read(V2, $"/game/user/{OWNER}/lodges/3", viewer));
        // a body the web host's rewrite left as the game sent it (JSON) is read the same way
        Assert.Equal((200, ""), await Call("POST", "api.test", "/v1/game/user/lodges/3", owner, """{"name": "x", "animal_slots": [{"is_skull": false, "pose_id": 6, "slot_id": 0, "trophy_id": 21}]}""", Json));
        var posed = (await Read(V2, $"/game/user/{OWNER}/lodges/3", viewer))["animal_slots"]![0]!;
        Eq("""[6, 90]""", T(posed["pose_id"], posed["rotation"]));
    }

    [Fact]
    public async Task TestAGameSaveUpdatesTheSlotsItSendsAndKeepsTheOthers()  // the game sends only the items it built: a trophy it has no details or model for is missing from its save, and must stay mounted
    {
        Owns(22);
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/3", owner,
            """{"animal_slots": [{"slot_id": 0, "trophy_id": 21, "pose_id": 1, "rotation": 10, "base_texture": "", "is_skull": false}, {"slot_id": 1, "trophy_id": 30, "pose_id": 2, "rotation": 20, "base_texture": "", "is_skull": false}]}"""));
        // the game saves slot 1 only (with a BOM and leading space, as a body may come), with a new pose
        Assert.Equal((200, ""), await Call("POST", "api.test", "/v1/game/user/lodges/3", owner, "\uFEFF \n" + """{"name": "x", "animal_slots": [{"is_skull": false, "pose_id": 5, "slot_id": 1, "trophy_id": 30}]}""", Json));
        var slots = (await Read(V2, $"/game/user/{OWNER}/lodges/3", viewer))["animal_slots"]!.AsArray();
        Eq("""[[0, 21, 1, 10], [1, 30, 5, 20]]""", new JsonArray(slots.Select(s => (JsonNode?)T(s!["slot_id"], s["trophy_id"], s["pose_id"], s["rotation"])).ToArray()));
        // the same through the web host's form, with a slot the lodge did not have
        Assert.Equal((200, ""), await Call("POST", Web, "/v1/game/user/lodges/3", owner, """{"animal_slots": [{"is_skull": false, "pose_id": 6, "slot_id": 4, "trophy_id": 22}]}""", Json));
        slots = (await Read(V2, $"/game/user/{OWNER}/lodges/3", viewer))["animal_slots"]!.AsArray();
        Eq("""[[0, 1], [1, 5], [4, 6]]""", new JsonArray(slots.Select(s => (JsonNode?)T(s!["slot_id"], s["pose_id"])).ToArray()));
        // the editor's PUT still removes (a trophy taken down)
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/3", owner, """{"animal_slots": [{"slot_id": 1, "trophy_id": 30, "pose_id": 5, "base_texture": "", "is_skull": false}]}"""));
        Eq("""[[1, 5]]""", new JsonArray(((await Read(V2, $"/game/user/{OWNER}/lodges/3", viewer))["animal_slots"]!.AsArray()).Select(s => (JsonNode?)T(s!["slot_id"], s["pose_id"])).ToArray()));
    }

    [Fact]
    public async Task TestAGameSaveThatMergesToMoreThanTheCapIsRefusedAndStoresNothing()
    {
        string Slots(int from, int n) => "[" + string.Join(",", Enumerable.Range(from, n).Select(i => $$"""{"slot_id": {{i}}, "trophy_id": 21}""")) + "]";
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/3", owner, $$"""{"animal_slots": {{Slots(0, 200)}}}"""));
        var before = await Read(V2, $"/game/user/{OWNER}/lodges/3", viewer);
        Assert.Equal((200, """{"errorCode": 400}"""), await Call("POST", Web, "/v1/game/user/lodges/3", owner, $$"""{"animal_slots": {{Slots(200, 1)}}}""", Json));  // a 201st slot id
        Eq(before, await Read(V2, $"/game/user/{OWNER}/lodges/3", viewer));
        Assert.Equal((200, ""), await Call("POST", Web, "/v1/game/user/lodges/3", owner, $$"""{"animal_slots": {{Slots(199, 1)}}}""", Json));  // a stored one: 200 slots still
        Assert.Equal(200, (await Read(V2, $"/game/user/{OWNER}/lodges/3", viewer))["animal_slots"]!.AsArray().Count);
    }

    [Theory]  // #1913: lodge 3 holds trophy 21 and weapons 5 and 9, lodge 4 trophy 30 and weapons 6 and 9 (9 in the same slot of both); 40 and 7 are in no lodge
    [InlineData("""[{"slot_id": 1, "trophy_id": 21}]""", """[{"slot_id": 502, "weapon_id": 5}]""", false)]   // lodge 3's trophies and weapons
    [InlineData(null, """[{"slot_id": 502, "weapon_id": 5}, {"slot_id": 501, "weapon_id": 9}]""", false)]   // weapons only
    [InlineData("""[{"slot_id": 0, "trophy_id": 30}, {"slot_id": 1, "trophy_id": 21}]""", """[{"slot_id": 500, "weapon_id": 6}, {"slot_id": 501, "weapon_id": 9}, {"slot_id": 502, "weapon_id": 5}]""", false)]   // both lodges' items: its own do not clear the save
    [InlineData("""[{"slot_id": 0, "trophy_id": 30, "pose_id": 7}, {"slot_id": 4, "trophy_id": 40}]""", """[{"slot_id": 500, "weapon_id": 6, "rotation": 2}, {"slot_id": 501, "weapon_id": 9}, {"slot_id": 502, "weapon_id": 7}]""", true)]   // its own, shared and unplaced items
    [InlineData(null, null, true)]   // nothing in the save
    public async Task TestAGameSaveOfAnotherLodgesContentsStoresNothing(string? animals, string? weapons, bool stored)
    {
        Owns(40);
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/3", owner, """{"animal_slots": [{"slot_id": 1, "trophy_id": 21}], "weapon_slots": [{"slot_id": 502, "weapon_id": 5}, {"slot_id": 501, "weapon_id": 9}]}""", Json));
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/4", owner, """{"animal_slots": [{"slot_id": 0, "trophy_id": 30}], "weapon_slots": [{"slot_id": 500, "weapon_id": 6}, {"slot_id": 501, "weapon_id": 9}]}""", Json));
        var before = (await Read(V2, $"/game/user/{OWNER}/lodges/4", viewer)).ToJsonString();
        var body = new JsonObject { ["name"] = "x" };
        if (animals is not null) body["animal_slots"] = JsonNode.Parse(animals);
        if (weapons is not null) body["weapon_slots"] = JsonNode.Parse(weapons);
        Assert.Equal((200, ""), await Call("POST", "api.test", "/v1/game/user/lodges/4", owner, body.ToJsonString(), Json));
        var after = await Read(V2, $"/game/user/{OWNER}/lodges/4", viewer);
        if (!stored || animals is null) Assert.Equal(before, after.ToJsonString());
        else Eq("[7, 2, 2, 3]", T(after["animal_slots"]![0]!["pose_id"], after["weapon_slots"]![0]!["rotation"], after["animal_slots"]!.AsArray().Count, after["weapon_slots"]!.AsArray().Count));
    }

    [Theory]  // #1913: lodge 4 holds everything lodge 3 does, in other slots
    [InlineData("""{"animal_slots": [{"slot_id": 19, "trophy_id": 21}]}""")]
    [InlineData("""{"weapon_slots": [{"slot_id": 500, "weapon_id": 5}]}""")]
    public async Task TestAGameSaveOfItemsTheLodgeHoldsInOtherSlotsStoresNothing(string save)
    {
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/3", owner, """{"animal_slots": [{"slot_id": 19, "trophy_id": 21}], "weapon_slots": [{"slot_id": 500, "weapon_id": 5}]}""", Json));
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/4", owner, """{"animal_slots": [{"slot_id": 5, "trophy_id": 21}, {"slot_id": 19, "trophy_id": 30}], "weapon_slots": [{"slot_id": 500, "weapon_id": 6}, {"slot_id": 501, "weapon_id": 5}]}""", Json));
        var before = (await Read(V2, $"/game/user/{OWNER}/lodges/4", viewer)).ToJsonString();
        Assert.Equal((200, ""), await Call("POST", "api.test", "/v1/game/user/lodges/4", owner, save, Json));
        Assert.Equal(before, (await Read(V2, $"/game/user/{OWNER}/lodges/4", viewer)).ToJsonString());
    }

    [Fact]
    public async Task TestAGameSaveFollowsAnEditorsMoveAndARefusedOneIsLogged()
    {
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/3", owner, """{"animal_slots": [{"slot_id": 0, "trophy_id": 21}]}""", Json));
        var line = ConsoleText(() => Assert.Equal(200, state.SaveLodgeOfGame(OWNER, 4, """{"animal_slots": [{"slot_id": 0, "trophy_id": 21}], "weapon_slots": [{"slot_id": 500, "weapon_id": 5}]}"""u8.ToArray())));
        Assert.Equal($"lodges: account {OWNER} lodge 4 game save ignored (2 slot(s)): it holds what lodge 3 stores", line.Trim());
        // moved in the editor: the trophy is lodge 4's now
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/3", owner, """{"animal_slots": []}""", Json));
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/4", owner, """{"animal_slots": [{"slot_id": 0, "trophy_id": 21}]}""", Json));
        Assert.Equal((200, ""), await Call("POST", "api.test", "/v1/game/user/lodges/4", owner, """{"animal_slots": [{"slot_id": 0, "trophy_id": 21, "pose_id": 3}]}""", Json));
        Assert.Equal(3, (int)(await Read(V2, $"/game/user/{OWNER}/lodges/4", viewer))["animal_slots"]![0]!["pose_id"]!);
    }

    [Fact]
    public async Task TestAGameSaveFindsAStoredSlotWhoseIdsAreText()  // a lodge restored before #1091 can store `"7"` where the game sends 7
    {
        using (var con = state.Store.Open(OWNER))
        {
            con.Begin();
            var lodge = O("""{"id": 6, "name": "six", "animal_slots": [{"slot_id": "7", "trophy_id": "21", "pose_id": 3, "trophy_details": {"id": 21, "own": "restored"}}], "weapon_slots": [{"slot_id": "500", "weapon_id": "5", "rotation": 1.5}]}""");
            PlayerRows.AddLodge(con, "/game/user/lodges", "6", lodge);
            PlayerRows.AddLodge(con, "/game/user/lodge", "6", lodge.DeepClone());
            con.Commit();
        }
        Assert.Equal((200, ""), await Call("POST", "api.test", "/v1/game/user/lodges/6", owner,
            """{"animal_slots": [{"is_skull": false, "pose_id": 4, "slot_id": 7, "trophy_id": 21}], "weapon_slots": [{"slot_id": 500, "weapon_id": 5}]}""", Json));
        var one = await Read(V2, $"/game/user/{OWNER}/lodges/6", viewer);
        Eq("""[1, 4, "restored", 1, 1.5]""", T(one["animal_slots"]!.AsArray().Count, one["animal_slots"]![0]!["pose_id"], one["animal_slots"]![0]!["trophy_details"]!["own"], one["weapon_slots"]!.AsArray().Count, one["weapon_slots"]![0]!["rotation"]));
    }

    [Fact]
    public async Task TestSavedSlotsAreReadByAFriendWithTheirTrophies()
    {
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/3", owner, Slots));
        foreach (var (host, prefix) in new[] { (V2, ""), (Web, "/v1") })
        {
            var one = await Read(host, $"{prefix}/game/user/{OWNER}/lodges/3", viewer);  // a friend reads it
            Eq("""[3, "my cabin", 1]""", T(one["id"], one["name"], one["style_id"]));
            Eq("""
                [{"slot_id": 0, "trophy_id": 21, "pose_id": 2, "rotation": 90, "base_texture": "", "is_skull": false,
                  "trophy_details": {"id": 21, "species": 1, "hidden": false, "lodge_id": 3, "slot_id": 0, "pose_id": 2, "antlers_seed": 31375}},
                 {"slot_id": 1, "trophy_id": 30, "pose_id": 1, "rotation": 0, "base_texture": "skull_01", "is_skull": true,
                  "trophy_details": {"id": 30, "hidden": false, "species": 2, "score": 5, "species_define": null, "score_type": null, "is_skull": null, "gender": null, "weight": null,
                                     "scale": null, "reserve_id": null, "timestamp": null, "texture_id": null, "base_texture": null, "fur_texture": null, "antlers_seed": 31375,
                                     "antlers_score_percentage": null, "holed": null, "lodge_id": 3, "slot_id": 1, "pose_id": 1}}]
                """, one["animal_slots"]);
            Eq("""[{"slot_id": 0, "weapon_id": 5, "rotation": 1.5}]""", one["weapon_slots"]);
            var list = (await Read(host, $"{prefix}/game/user/{OWNER}/lodges", viewer)).AsArray();
            Eq("""[[3, "my cabin"], [4, "lodge 4"]]""", new JsonArray(list.Select(l => (JsonNode?)T(l!["id"], l["name"])).ToArray()));
            Eq(one, list[0]);  // the list row is edited too
        }
    }

    [Fact]
    public async Task TestOneTrophyInTwoSlotsOfDifferentPosesIsSentWithTheSameAntlerValues()  // #1424: a trophy shows one rack on every mount only if the reply gives the game the same seed and percentage for every one
    {
        using (var con = state.Store.Open(OWNER))
            con.Exec("INSERT INTO harvests (account_id, kill_id, body) VALUES ($a, 40, ?)", """{"species": 1, "score": 190.9448, "antlers_seed": 57342, "antlers_score_percentage": 0.9076, "taxidermized": true}""");
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/3", owner,
            """{"animal_slots": [{"slot_id": 0, "trophy_id": 40, "pose_id": 1, "rotation": 0, "base_texture": "", "is_skull": false}, {"slot_id": 1, "trophy_id": 40, "pose_id": 2, "rotation": 0, "base_texture": "", "is_skull": false}]}"""));
        foreach (var (host, prefix) in new[] { (V2, ""), (Web, "/v1") })
        {
            var slots = (await Read(host, $"{prefix}/game/user/{OWNER}/lodges/3", viewer))["animal_slots"]!.AsArray();
            Eq("""[[1, 57342, 0.9076], [2, 57342, 0.9076]]""", new JsonArray(slots.Select(s => (JsonNode?)T(s!["pose_id"], s["trophy_details"]!["antlers_seed"], s["trophy_details"]!["antlers_score_percentage"])).ToArray()));
        }
    }

    [Fact]
    public async Task TestSettingsKeepLockedAndAreNotSentToOtherPlayers()
    {
        Assert.Equal((200, ""), await Call("PUT", Web, "/v1/game/user/lodges/4/settings", owner, """{"name": "mine", "locked": true, "style_id": 7}"""));
        var list = await Read(V2, $"/game/user/{OWNER}/lodges", owner);  // the owner's own list keeps it
        Eq("""[[3, "lodge 3", false, 1], [4, "mine", true, 7]]""", new JsonArray(list.AsArray().Select(l => (JsonNode?)T(l!["id"], l["name"], l["locked"], l["style_id"])).ToArray()));
        Eq(list[1], await Read(Web, $"/v1/game/user/{OWNER}/lodges/4", owner));
        Eq("[3]", new JsonArray((await Read(V2, $"/game/user/{OWNER}/lodges", viewer)).AsArray().Select(l => (JsonNode?)(long)l!["id"]!).ToArray()));  // another player is not offered it (#1299)
        foreach (var (host, prefix) in new[] { (V2, ""), (Web, "/v1") })
            Assert.Equal(404, (await Call("GET", host, $"{prefix}/game/user/{OWNER}/lodges/4", viewer)).Status);  // on both routes, not the replay's 200 `null` of /v1
        Assert.Equal(200, (await Call("GET", V2, $"/game/user/{OWNER}/lodges/3", viewer)).Status);
    }

    const long HOSTP = 3101, GUESTP = 3200, STRANGER = 3190;  // by account id on the hunterscore board, places 103, 202 and 192: the host is past the top 100 and more than 50 places from each of the others, so they do not see him by rank
    const string Camp = "start=101&loctype=LODGE&reserve=2&time=540&loadout_id=0";

    /// <summary>The accounts 3001 to 3200 and, for the host and the guest, one unlocked and one locked lodge each, named "&lt;id&gt; lodge &lt;n&gt;".</summary>
    void Pair()
    {
        for (var id = 3001; id <= 3200; id++) state.CreateAccount(id, $"p{id}");
        foreach (var id in new[] { HOSTP, GUESTP })
        {
            using var con = state.Store.Open(id);
            con.Begin();
            foreach (var (lodge, locked) in new[] { (1, "false"), (2, "true") })
            {
                var row = O($$"""{"id": {{lodge}}, "name": "{{id}} lodge {{lodge}}", "locked": {{locked}}, "style_id": 0, "animal_slots": [], "weapon_slots": []}""");
                PlayerRows.AddLodge(con, "/game/user/lodges", lodge.ToString(), row);
                PlayerRows.AddLodge(con, "/game/user/lodge", lodge.ToString(), row.DeepClone());
            }
            con.Commit();
        }
    }

    [Fact]
    public async Task TestPlayersOfOneMultiplayerGameReadEachOthersUnlockedLodgesWhileBothAreInIt()  // #1299
    {
        Pair();
        var (host, guest, stranger) = (state.Store.CreateToken(HOSTP), state.Store.CreateToken(GUESTP), state.Store.CreateToken(STRANGER));
        async Task<string> Names(string token, long of) => string.Join(",", (await Read(V2, $"/game/user/{of}/lodges", token)).AsArray().Select(l => (string)l!["name"]!));
        async Task Join()
        {
            var id = (long)Reply(state.NetworkListReply())[0]!["id"]!;
            Assert.Null(state.JoinGame(GUESTP, Encoding.UTF8.GetBytes($"{Camp}&network_id={id}&loadout_id=0")).Error);
        }

        state.HostGame(HOSTP, "host-session", Encoding.UTF8.GetBytes($"{Camp}&name=Camp&max_players=3"));
        state.HeartbeatReply(HOSTP, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        Assert.Equal("", await Names(guest, HOSTP));  // not in a game together, not friends, not on a board for each other: the empty reply
        await Join();

        Assert.Equal("3101 lodge 1", await Names(guest, HOSTP));  // in it: the unlocked lodge, both ways
        Assert.Equal("3200 lodge 1", await Names(host, GUESTP));
        Assert.Equal("3101 lodge 1,3101 lodge 2", await Names(host, HOSTP));  // his own list keeps the locked one
        Assert.Equal("", await Names(stranger, HOSTP));  // a player of no game is still out
        foreach (var (apiHost, prefix) in new[] { (V2, ""), (Web, "/v1") })
        {
            Assert.Equal("3101 lodge 1", (string)(await Read(apiHost, $"{prefix}/game/user/{HOSTP}/lodges/1", guest))["name"]!);
            Assert.Equal(404, (await Call("GET", apiHost, $"{prefix}/game/user/{HOSTP}/lodges/2", guest)).Status);  // the locked one: not found on both routes
        }
        Assert.Equal(404, (await Call("GET", V2, $"/game/user/{HOSTP}/profile", guest)).Status);  // every other read keeps its rule

        state.NoteLaunch(GUESTP, Encoding.UTF8.GetBytes(Camp));  // he leaves for a hunt of his own
        Assert.Equal("", await Names(guest, HOSTP));
        Assert.Equal("", await Names(host, GUESTP));

        await Join();
        Assert.Equal("3101 lodge 1", await Names(guest, HOSTP));
        state.NoteLaunch(HOSTP, Encoding.UTF8.GetBytes(Camp));  // the host's own hunt ends the game for everyone
        Assert.Equal("", await Names(guest, HOSTP));

        state.Store.AddFriend(HOSTP, STRANGER);  // friends are as before, in a game or not
        state.Store.AddFriend(STRANGER, HOSTP);
        Assert.Equal("3101 lodge 1", await Names(stranger, HOSTP));
    }

    [Fact]
    public async Task TestOnlyAJoinerWhoseLauncherReportedItsPatchesForThisJoinIsToldHisGameLoadsALodge()  // #1311: the door page shows a joining player the tabs only then
    {
        Pair();
        var (host, guest, stranger) = (state.Store.CreateToken(HOSTP), state.Store.CreateToken(GUESTP), state.Store.CreateToken(STRANGER));
        async Task<bool> Told(string token) => (bool)JsonNode.Parse((await Call("GET", Web, "/v1/game/user/lodge_join", token)).Body)!["lodge_join"]!;
        string Join(string extra = "")
        {
            var id = (long)Reply(state.NetworkListReply())[0]!["id"]!;
            var joined = state.JoinGame(GUESTP, Encoding.UTF8.GetBytes($"{Camp}&network_id={id}&loadout_id=0{extra}"));
            Assert.Null(joined.Error);
            return joined.Session!;
        }
        state.HostGame(HOSTP, "host-session", Encoding.UTF8.GetBytes($"{Camp}&name=Camp&max_players=3"));
        state.HeartbeatReply(HOSTP, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        Assert.False(await Told(guest));  // in no game yet
        Assert.False(state.SetLodgeJoin(GUESTP, "any", true));  // a report from a player of no game changes nothing

        var first = Join();  // the launcher has not reported (the game started with a refused patch, an older launcher, another game build)
        Assert.False(await Told(guest));
        Join("&lodge_join=1");  // a claim in the join form is not read any more
        Assert.False(await Told(guest));

        // a new join: the report of the first one arrives late and changes nothing
        var second = Join();
        Assert.False(state.SetLodgeJoin(GUESTP, first, true));
        Assert.False(await Told(guest));
        Assert.True(state.SetLodgeJoin(GUESTP, second, true));  // the launcher's report after the start
        Assert.True(await Told(guest));
        // the same join started again with another process (the player kit) that refused a patch: reported again, now false
        Assert.True(state.SetLodgeJoin(GUESTP, second, false));
        Assert.False(await Told(guest));
        Assert.True(state.SetLodgeJoin(GUESTP, second, true));
        Assert.False(await Told(host));  // the host's game loads lodges on its own
        Assert.False(state.SetLodgeJoin(HOSTP, "host-session", true));
        Assert.False(await Told(stranger));  // a player of no game
        Assert.Equal(JsonNode.Parse("""{"errorCode": 5}""")!["errorCode"]!.GetValue<int>(), (int)JsonNode.Parse((await Call("GET", Web, "/v1/game/user/lodge_join", null)).Body)!["errorCode"]!);  // no token: the expired-token reply

        state.NoteLaunch(GUESTP, Encoding.UTF8.GetBytes(Camp));  // a hunt of his own: no longer in the game
        Assert.False(await Told(guest));
        Join();  // a new join starts without a report, never from the last one
        Assert.False(await Told(guest));
    }

    [Fact]
    public async Task TestTheLauncherReportsItsLodgePatchesWithItsOwnPostAndOnlyThatWay()
    {
        Pair();
        string Cookie(long who) => $"{SignIn.SessionCookie}={state.Store.CreateWebSession(who, TimeSpan.FromHours(1))}";
        async Task<Reply> Report(long who, string form, bool own = true) => await server.SendAsync("POST", "web.test", "/auth/lodge_join",
            [.. own ? new[] { ("X-Requested-With", "XMLHttpRequest") } : [], ("Content-Type", "application/x-www-form-urlencoded"), ("Cookie", Cookie(who))], Encoding.UTF8.GetBytes(form));
        state.HostGame(HOSTP, "host-session", Encoding.UTF8.GetBytes($"{Camp}&name=Camp&max_players=3"));
        state.HeartbeatReply(HOSTP, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        var id = (long)Reply(state.NetworkListReply())[0]!["id"]!;
        var session = state.JoinGame(GUESTP, Encoding.UTF8.GetBytes($"{Camp}&network_id={id}&loadout_id=0")).Session!;
        Assert.Equal(400, (await Report(GUESTP, $"session={session}&ok=1", own: false)).Status);  // not from a page of this server
        Assert.False(state.LodgeJoinOf(GUESTP));
        Assert.Equal(401, (await server.SendAsync("POST", "web.test", "/auth/lodge_join", [("X-Requested-With", "XMLHttpRequest")], [])).Status);
        Assert.False((bool)JsonNode.Parse((await Report(GUESTP, "ok=1")).Body)!["lodge_join"]!);  // no session named
        Assert.False((bool)JsonNode.Parse((await Report(GUESTP, "session=" + new string('a', 40) + "&ok=1")).Body)!["lodge_join"]!);  // another join's
        Assert.False(state.LodgeJoinOf(GUESTP));
        var told = await Report(GUESTP, $"session={session}&ok=1");
        Assert.Equal(200, told.Status);
        Assert.True((bool)JsonNode.Parse(told.Body)!["lodge_join"]!);
        Assert.True(state.LodgeJoinOf(GUESTP));
        await Report(GUESTP, $"session={session}&ok=0");
        Assert.False(state.LodgeJoinOf(GUESTP));
        Assert.False((bool)JsonNode.Parse((await Report(HOSTP, "session=host-session&ok=1")).Body)!["lodge_join"]!);  // the host needs none
    }

    [Fact]
    public async Task TestTheDoorPagesFriendsTabReadsAFriendsUnlockedLodgesOutsideAnyGame()  // #1311: Me/friends names the friend, his lodges answer the friend alone (no game, no board)
    {
        Pair();
        var (host, stranger) = (state.Store.CreateToken(HOSTP), state.Store.CreateToken(STRANGER));
        async Task<string> Friends(string token) => string.Join(",", JsonNode.Parse((await Call("POST", Web, "/v1/Me/friends", token, "{}", "application/json")).Body)!["friends"]!.AsArray().Select(f => (long)f!["id"]!));
        Assert.Equal("", await Friends(stranger));
        Assert.Equal("", string.Join(",", (await Read(V2, $"/game/user/{HOSTP}/lodges", stranger)).AsArray()));  // not yet a friend: the empty reply
        state.Store.AddFriend(HOSTP, STRANGER);
        state.Store.AddFriend(STRANGER, HOSTP);
        Assert.Equal(HOSTP.ToString(), await Friends(stranger));
        Assert.Equal("3101 lodge 1", string.Join(",", (await Read(V2, $"/game/user/{HOSTP}/lodges", stranger)).AsArray().Select(l => (string)l!["name"]!)));  // the locked one is left out
        Assert.Equal(404, (await Call("GET", V2, $"/game/user/{HOSTP}/lodges/2", stranger)).Status);
        Assert.Equal("3101 lodge 1,3101 lodge 2", string.Join(",", (await Read(V2, $"/game/user/{HOSTP}/lodges", host)).AsArray().Select(l => (string)l!["name"]!)));  // the owner keeps both
    }

    [Fact]
    public async Task TestAPlayerABoardShowsGetsTheEmptyReplyOfAnUnknownIdOnBothRoutesUntilHeIsAFriend()  // #1340
    {
        Pair();
        var stranger = state.Store.CreateToken(STRANGER);  // place 192 of the hunterscore board; the owner (8) is place 1: in the top 100 every board shows, so `CanSee` is true
        Assert.True(state.CanSee(STRANGER, OWNER));
        foreach (var (host, prefix) in new[] { (V2, ""), (Web, "/v1") })
            foreach (var path in new[] { "lodges", "lodges/3" })
            {
                var unknown = await Call("GET", host, $"{prefix}/game/user/55/{path}", stranger);
                Assert.Equal(unknown, await Call("GET", host, $"{prefix}/game/user/{OWNER}/{path}", stranger));  // not a new status or body: walking ids still finds nothing
                Assert.Equal(200, (await Call("GET", host, $"{prefix}/game/user/{OWNER}/{path}", owner)).Status);  // while the owner reads his own
            }
        state.Store.AddFriend(OWNER, STRANGER);
        state.Store.AddFriend(STRANGER, OWNER);
        Eq("[3, 4]", new JsonArray((await Read(V2, $"/game/user/{OWNER}/lodges", stranger)).AsArray().Select(l => (JsonNode?)(long)l!["id"]!).ToArray()));
        Assert.Equal(200, (await Call("GET", Web, $"/v1/game/user/{OWNER}/lodges/3", stranger)).Status);
    }

    [Fact]
    public async Task TestALodgeLockedInOneOfItsTwoRowsIsNotSentToAnotherPlayerAndTheOwnerKeepsIt()  // a restore or a backfill can leave the list row and the contents row apart
    {
        using (var con = state.Store.Open(OWNER))
        {
            con.Begin();
            PlayerRows.AddLodge(con, "/game/user/lodges", "8", O("""{"id": 8, "name": "locked in the list", "locked": true, "style_id": 1, "animal_slots": [], "weapon_slots": []}"""));
            PlayerRows.AddLodge(con, "/game/user/lodge", "8", O("""{"id": 8, "name": "locked in the list", "style_id": 1, "animal_slots": [{"slot_id": 0, "trophy_id": 21, "pose_id": 1, "rotation": 0, "base_texture": "", "is_skull": false}], "weapon_slots": []}"""));
            PlayerRows.AddLodge(con, "/game/user/lodges", "9", O("""{"id": 9, "name": "locked in its contents", "locked": false, "style_id": 1, "animal_slots": [], "weapon_slots": []}"""));
            PlayerRows.AddLodge(con, "/game/user/lodge", "9", O("""{"id": 9, "name": "locked in its contents", "locked": true, "style_id": 1, "animal_slots": [{"slot_id": 0, "trophy_id": 21, "pose_id": 1, "rotation": 0, "base_texture": "", "is_skull": false}], "weapon_slots": []}"""));
            PlayerRows.AddLodge(con, "/game/user/lodges", "010", O("""{"id": 10, "name": "locked as 010", "locked": true, "style_id": 1, "animal_slots": [], "weapon_slots": []}"""));  // a restored id spelled with a zero: the same lodge as 10
            PlayerRows.AddLodge(con, "/game/user/lodge", "10", O("""{"id": 10, "name": "locked as 010", "style_id": 1, "animal_slots": [{"slot_id": 0, "trophy_id": 21, "pose_id": 1, "rotation": 0, "base_texture": "", "is_skull": false}], "weapon_slots": []}"""));
            PlayerRows.AddLodge(con, "/game/user/lodges", "11", O("""{"id": 11, "name": "locked, no contents", "locked": true, "style_id": 1, "animal_slots": [], "weapon_slots": []}"""));  // a list row with no contents row
            con.Commit();
        }
        foreach (var (host, prefix) in new[] { (V2, ""), (Web, "/v1") })
        {
            Eq("[3, 4]", new JsonArray((await Read(host, $"{prefix}/game/user/{OWNER}/lodges", viewer)).AsArray().Select(l => (JsonNode?)(long)l!["id"]!).ToArray()));
            foreach (var id in new[] { 8, 9, 10 })
            {
                Assert.Equal(404, (await Call("GET", host, $"{prefix}/game/user/{OWNER}/lodges/{id}", viewer)).Status);
                Assert.Equal(1, (await Read(host, $"{prefix}/game/user/{OWNER}/lodges/{id}", owner))["animal_slots"]!.AsArray().Count);  // the owner gets the contents
            }
            Assert.Equal(404, (await Call("GET", host, $"{prefix}/game/user/{OWNER}/lodges/11", viewer)).Status);  // locked, and no contents to find: still not found, not the replay's `null` of /v1
            Eq("[3, 4, 8, 9, 10, 11]", new JsonArray((await Read(host, $"{prefix}/game/user/{OWNER}/lodges", owner)).AsArray().Select(l => (JsonNode?)(long)l!["id"]!).ToArray()));
        }
    }

    [Fact]
    public async Task TestAGameThatExpiredWithoutADisconnectGivesNoRightEvenToTheFirstRequestAfterIt()  // nothing else prunes the session before the lodge read
    {
        Pair();
        var now = Py.Now();
        state.Clock = () => now;
        var guest = state.Store.CreateToken(GUESTP);
        state.HostGame(HOSTP, "host-session", Encoding.UTF8.GetBytes($"{Camp}&name=Camp&max_players=3"));
        state.HeartbeatReply(HOSTP, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        var id = (long)Reply(state.NetworkListReply())[0]!["id"]!;
        Assert.Null(state.JoinGame(GUESTP, Encoding.UTF8.GetBytes($"{Camp}&network_id={id}&loadout_id=0")).Error);
        Assert.Single((await Read(V2, $"/game/user/{HOSTP}/lodges", guest)).AsArray());
        now += Games.Grace + 1;  // neither player has sent anything since: the host's grace is over
        Assert.Empty((await Read(V2, $"/game/user/{HOSTP}/lodges", guest)).AsArray());
    }

    [Fact]
    public async Task TestAGunRackLodgeSavesItsWeaponsAndTheGameIsToldToDrawThemWhileTheRackIsOwned()  // the game reads `weapon_slots` only when `weapon_slots_unlocked` is true (#1155)
    {
        var lodge = O("""{"id": 7, "name": "racks", "locked": false, "style_id": 0, "lodge_engine_id": 3, "animal_slots": [], "weapon_slots": []}""");  // layout 3: the rustic one, whose rack item is 7010 here
        using (var con = state.Store.Open(OWNER))
        {
            PlayerRows.AddLodge(con, "/game/user/lodges", "7", lodge);
            PlayerRows.AddLodge(con, "/game/user/lodge", "7", lodge.DeepClone());
        }
        const string Weapons = """[{"slot_id": 500, "weapon_id": 41, "rotation": 0}, {"slot_id": 525, "weapon_id": 42, "rotation": 1.5}]""";  // a wall slot and a cabinet slot of the layout
        Assert.False((bool)(await Read(V2, $"/game/user/{OWNER}/lodges/7", viewer))["weapon_slots_unlocked"]!);  // no rack owned: the game would hide them
        using (var con = state.Store.Open(OWNER))
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 70, 7010, 0, '{}', NULL)");
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/7", owner, $$"""{"name": "racks", "weapon_slots": {{Weapons}}}"""));
        var one = await Read(V2, $"/game/user/{OWNER}/lodges/7", viewer);
        Assert.True((bool)one["weapon_slots_unlocked"]!);
        Eq(Weapons, one["weapon_slots"]);  // saved
        Assert.True((bool)(await Read(Web, $"/v1/game/user/{OWNER}/lodges/7", viewer))["weapon_slots_unlocked"]!);
        using (var con = state.Store.Open(OWNER))
            con.Exec("DELETE FROM items WHERE account_id = $a AND guid = 70");
        Assert.False((bool)(await Read(V2, $"/game/user/{OWNER}/lodges/7", viewer))["weapon_slots_unlocked"]!);  // a rack no longer owned
    }

    [Theory]  // #2227: the reply and both saves read one layout number from the two rows (3: the rustic one, its rack not owned; 99: unknown to the catalogue)
    [InlineData("7", "\"3\"", "\"3\"", true)]   // text in both rows
    [InlineData("7", "3", null, true)]          // only the list row names it
    [InlineData("7", "3", "\"x\"", true)]       // the single's value is no number
    [InlineData("7", "\"x\"", "3", true)]       // the list's value is no number
    [InlineData("07", "3", null, true)]         // a restored list row whose id is the same number
    [InlineData("7", "99", "3", true)]          // the rows differ: the single lodge's wins
    [InlineData("7", "3", "99", false)]
    public async Task TestTheLayoutNumberOfEitherRowHidesAndKeepsTheWeapons(string listId, string? list, string? one, bool hidden)
    {
        const string Weapons = """[{"slot_id": 500, "weapon_id": 41, "rotation": 0}]""";
        const string Sent = """[{"slot_id": 500, "weapon_id": 44, "rotation": 2}]""";
        using (var con = state.Store.Open(OWNER))
            foreach (var (path, row, engine) in new[] { ("/game/user/lodges", listId, list), ("/game/user/lodge", "7", one) })
            {
                var lodge = O($$"""{"id": 7, "name": "l", "locked": false, "style_id": 0, "weapon_slots_unlocked": true, "animal_slots": [], "weapon_slots": {{Weapons}}}""");
                if (engine is not null) lodge["lodge_engine_id"] = JsonNode.Parse(engine);
                PlayerRows.AddLodge(con, path, row, lodge);
            }
        async Task<JsonNode> Reply() => await Read(V2, $"/game/user/{OWNER}/lodges/7", viewer);
        Assert.Equal(!hidden, (bool)(await Reply())["weapon_slots_unlocked"]!);
        Assert.Equal((200, ""), await Call("POST", "api.test", "/v1/game/user/lodges/7", owner, $$"""{"weapon_slots": {{Sent}}}""", Json));
        Eq(hidden ? Weapons : Sent, (await Reply())["weapon_slots"]);
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/7", owner, """{"weapon_slots": []}"""));
        Eq(hidden ? Weapons : "[]", (await Reply())["weapon_slots"]);
    }

    [Theory]  // #2227: slot 2 is a full body mount in layout 3, not in layout 1; the rows differ and the single lodge's wins
    [InlineData(3, 1, false)]
    [InlineData(1, 3, true)]
    public async Task TestASaveOfRowsNamingTwoLayoutsFlagsTheSlotsForTheSinglesLayout(int list, int one, bool fullBody)
    {
        using (var con = state.Store.Open(OWNER))
            foreach (var (path, engine) in new[] { ("/game/user/lodges", list), ("/game/user/lodge", one) })
                PlayerRows.AddLodge(con, path, "7", O($$"""{"id": 7, "name": "l", "locked": false, "style_id": 0, "lodge_engine_id": {{engine}}, "animal_slots": [], "weapon_slots": []}"""));
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/7", owner, """{"animal_slots": [{"slot_id": 2, "trophy_id": 21}]}"""));
        using var after = state.Store.Open(OWNER);
        Assert.All(after.Rows("SELECT node FROM lodges WHERE account_id = $a AND id = '7'"),
            r => Assert.Equal(fullBody, (bool)JsonNode.Parse((string)r[0])!["animal_slots"]![0]!["is_full_body"]!));
    }

    [Fact]
    public async Task TestASaveWithoutTheGunRackKeepsTheStoredWeapons()  // #2189: the game is told to hide them, so its saves carry none
    {
        const string Weapons = """[{"slot_id": 500, "weapon_id": 41, "rotation": 0}, {"slot_id": 525, "weapon_id": 42, "rotation": 1.5}]""";
        const string Animals = """[{"slot_id": 1, "trophy_id": 21, "pose_id": 4}]""";
        using (var con = state.Store.Open(OWNER))
            foreach (var (id, engine) in new[] { (7, 3), (8, 99), (9, 3) })  // 3: the rustic layout, whose rack item is 7010 here; 99: unknown to the catalogue
            {
                var lodge = O($$"""{"id": {{id}}, "name": "l", "locked": false, "style_id": 0, "lodge_engine_id": {{engine}}, "animal_slots": [], "weapon_slots": {{(id == 9 ? "[{\"slot_id\": 501, \"weapon_id\": 43}]" : Weapons)}}}""");
                PlayerRows.AddLodge(con, "/game/user/lodges", $"{id}", lodge);
                PlayerRows.AddLodge(con, "/game/user/lodge", $"{id}", lodge.DeepClone());
            }
        async Task<JsonNode> Put(int id)
        {
            Assert.Equal((200, ""), await Call("PUT", V2, $"/game/user/lodges/{id}", owner, $$"""{"name": "moved", "animal_slots": {{Animals}}, "weapon_slots": []}"""));
            return await Read(V2, $"/game/user/{OWNER}/lodges/{id}", viewer);
        }
        async Task<JsonNode> Post(int id, string weapons)
        {
            Assert.Equal((200, ""), await Call("POST", "api.test", $"/v1/game/user/lodges/{id}", owner, $$"""{"animal_slots": {{Animals}}, "weapon_slots": {{weapons}}}""", Json));
            return await Read(V2, $"/game/user/{OWNER}/lodges/{id}", viewer);
        }

        var one = await Put(7);
        Eq(Weapons, one["weapon_slots"]);
        Assert.Equal(("moved", 21), ((string)one["name"]!, (int)one["animal_slots"]![0]!["trophy_id"]!));  // the rest of the save is applied
        Eq(Weapons, (await Post(7, "[]"))["weapon_slots"]);
        one = await Post(7, """[{"slot_id": 500, "weapon_id": 44, "rotation": 2}]""");
        Eq(Weapons, one["weapon_slots"]);
        Assert.Single(one["animal_slots"]!.AsArray());
        // another lodge's weapon still marks the whole game save as that lodge's (#1913), rack or not
        Assert.Equal(200, (await Call("POST", "api.test", "/v1/game/user/lodges/7", owner, """{"animal_slots": [{"slot_id": 2, "trophy_id": 22}], "weapon_slots": [{"slot_id": 501, "weapon_id": 43}]}""", Json)).Status);
        Assert.Equal(21, (int)Assert.Single((await Read(V2, $"/game/user/{OWNER}/lodges/7", viewer))["animal_slots"]!.AsArray())!["trophy_id"]!);

        Eq("[]", (await Put(8))["weapon_slots"]);  // ownership unknown: stored as sent

        using (var con = state.Store.Open(OWNER))
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 70, 7010, 0, '{}', NULL)");
        Eq("""[{"slot_id": 500, "weapon_id": 44, "rotation": 2}, {"slot_id": 525, "weapon_id": 42, "rotation": 1.5}]""",
            (await Post(7, """[{"slot_id": 500, "weapon_id": 44, "rotation": 2}]"""))["weapon_slots"]);  // the rack owned: the game's save updates its slots
        Assert.Equal(2, (await Post(7, "[]"))["weapon_slots"]!.AsArray().Count);  // and takes none down, as before
        Eq("[]", (await Put(7))["weapon_slots"]);  // the editor's empty list does
    }

    [Fact]
    public async Task TestAnUnknownLayoutKeepsItsStoredFlagAndAnotherLayoutsRackDoesNotUnlockALodge()
    {
        using (var con = state.Store.Open(OWNER))
        {
            foreach (var (id, engine, flag) in new[] { (8, 2, true), (9, 3, false), (10, 1, false) })  // layout 2: none in the catalogue; 3 (rustic) and 1 (classy) have a rack item
            {
                var lodge = O($$"""{"id": {{id}}, "name": "l", "locked": false, "style_id": 0, "lodge_engine_id": {{engine}}, "weapon_slots_unlocked": {{(flag ? "true" : "false")}}, "animal_slots": [], "weapon_slots": []}""");
                PlayerRows.AddLodge(con, "/game/user/lodges", id.ToString(), lodge);
                PlayerRows.AddLodge(con, "/game/user/lodge", id.ToString(), lodge.DeepClone());
            }
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 71, 7011, 0, '{}', NULL)");  // the classy rack only
        }
        Assert.True((bool)(await Read(V2, $"/game/user/{OWNER}/lodges/8", viewer))["weapon_slots_unlocked"]!);  // an unknown layout: the stored flag stays, rack or none
        Assert.False((bool)(await Read(V2, $"/game/user/{OWNER}/lodges/9", viewer))["weapon_slots_unlocked"]!);  // a rustic lodge, only the classy rack owned
        Assert.True((bool)(await Read(V2, $"/game/user/{OWNER}/lodges/10", viewer))["weapon_slots_unlocked"]!);  // the classy lodge: its own rack
    }

    [Fact]
    public async Task TestAHiddenTrophyIsLeftOutOfThePublicViewsAndStaysMounted()
    {
        await Call("PUT", V2, "/game/user/lodges/3", owner, Slots);
        Assert.Equal(1, (int)state.PublicTrophies(OWNER, 1)["total"]!);  // the restored Trophy/list row; the harvest made here is not a competition trophy
        foreach (var (host, path) in new[] { (V2, "/game/user/trophies/21"), (Web, "/v1/game/user/trophies/30") })  // a restored trophy and a harvest made here
            Assert.Equal((200, ""), await Call("PUT", host, path, owner, """{"hidden": true}"""));
        Assert.Equal(0, (int)state.PublicTrophies(OWNER, 1)["total"]!);
        Eq("[true, true]", new JsonArray(Reply(state.TrophiesReply(OWNER)).AsArray().Select(t => (JsonNode?)t!["hidden"]!.DeepClone()).ToArray()));
        using (var con = state.Store.Open(OWNER))
            Assert.True((bool)JsonNode.Parse((string)con.Scalar("SELECT node FROM trophies WHERE account_id = $a AND source = '/v1/Trophy/list'")!)!["hidden"]!);  // the trophy list's row too
        var slots = (await Read(V2, $"/game/user/{OWNER}/lodges/3", viewer))["animal_slots"]!;
        Eq("[21, 30]", T(slots[0]!["trophy_details"]!["id"], slots[1]!["trophy_details"]!["id"]));
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/trophies/21", owner, """{"hidden": false}"""));
        Assert.Equal(1, (int)state.PublicTrophies(OWNER, 1)["total"]!);
    }

    [Fact]
    public async Task TestEditsNeedTheOwnersTokenAndAKnownLodgeOrTrophy()
    {
        var before = await Read(V2, $"/game/user/{OWNER}/lodges", viewer);
        Assert.Equal(401, (await Call("PUT", V2, "/game/user/lodges/3", null, Slots)).Status);
        Assert.Equal(401, (await Call("PUT", V2, "/game/user/trophies/21", "unknown", """{"hidden": true}""")).Status);
        Assert.Equal(200, (await Call("PUT", Web, "/v1/game/user/lodges/3", null, Slots)).Status);  // the web API's own token-expired answer
        Assert.Equal(404, (await Call("PUT", V2, "/game/user/lodges/3", viewer, Slots)).Status);  // the viewer has no lodge 3: it edits its own rows only
        Assert.Equal(404, (await Call("PUT", V2, "/game/user/lodges/99", owner, Slots)).Status);
        Assert.Equal(404, (await Call("PUT", V2, "/game/user/lodges/99999999999999999999/settings", owner, """{"locked": true}""")).Status);
        Assert.Equal(404, (await Call("PUT", V2, "/game/user/trophies/99", owner, """{"hidden": true}""")).Status);
        Assert.Equal(404, (await Call("PUT", V2, "/game/user/trophies/30", viewer, """{"hidden": true}""")).Status);
        Eq(before, await Read(V2, $"/game/user/{OWNER}/lodges", viewer));
        Assert.Equal(1, (int)state.PublicTrophies(OWNER, 1)["total"]!);
    }

    [Theory]
    [InlineData("/game/user/lodges/3", "")]
    [InlineData("/game/user/lodges/3", "[]")]
    [InlineData("/game/user/lodges/3", """{"name": 5}""")]
    [InlineData("/game/user/lodges/3", """{"animal_slots": {}}""")]
    [InlineData("/game/user/lodges/3", """{"animal_slots": [{"trophy_id": 1}]}""")]
    [InlineData("/game/user/lodges/3", """{"weapon_slots": [{"slot_id": 0, "rotation": {"x": 1}}]}""")]
    [InlineData("/game/user/lodges/3/settings", """{"locked": "yes"}""")]
    [InlineData("/game/user/lodges/3", """{"name": null}""")]
    [InlineData("/game/user/lodges/3/settings", """{"locked": null}""")]
    [InlineData("/game/user/lodges/3", """{"animal_slots": [{"slot_id": 0, "trophy_id": "7"}]}""")]
    [InlineData("/game/user/lodges/3/settings", """{"style_id": "1"}""")]
    [InlineData("/game/user/trophies/21", """{}""")]
    [InlineData("/game/user/trophies/21", """{"hidden": 1}""")]
    [InlineData("/game/user/trophies/21", "not json")]
    public async Task TestABodyThatIsNotAsSentChangesNothing(string path, string body)
    {
        var before = await Read(V2, $"/game/user/{OWNER}/lodges", viewer);
        var (status, reply) = await Call("PUT", V2, path, owner, body);
        Assert.Equal(400, status);
        Assert.Contains("bad_request", reply);
        Assert.Equal((200, """{"errorCode": 400}"""), await Call("PUT", Web, "/v1" + path, owner, body));  // the web API's shape of the same refusal
        Eq(before, await Read(V2, $"/game/user/{OWNER}/lodges", viewer));
        Assert.Equal(1, (int)state.PublicTrophies(OWNER, 1)["total"]!);
    }

    [Fact]
    public async Task TestALodgeHasLimitsOnItsNameAndSlots()
    {
        var before = await Read(V2, $"/game/user/{OWNER}/lodges", viewer);
        string Slots(int n) => "[" + string.Join(",", Enumerable.Range(0, n).Select(i => $$"""{"slot_id": {{i}}, "trophy_id": 21}""")) + "]";
        foreach (var body in new[] { $$"""{"name": "{{new string('x', 101)}}"}""", $$"""{"animal_slots": {{Slots(201)}}}""", $$"""{"weapon_slots": {{Slots(201)}}}""",
                                     $$"""{"animal_slots": [{"slot_id": 0, "base_texture": "{{new string('x', 101)}}"}]}""" })
            Assert.Equal(400, (await Call("PUT", V2, "/game/user/lodges/3", owner, body)).Status);
        Eq(before, await Read(V2, $"/game/user/{OWNER}/lodges", viewer));
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/3", owner, $$"""{"name": "{{new string('x', 100)}}", "animal_slots": {{Slots(200)}}}"""));
        Assert.Equal(200, (await Read(V2, $"/game/user/{OWNER}/lodges/3", viewer))["animal_slots"]!.AsArray().Count);
    }

    [Fact]
    public async Task TestASaveKeepsWhatTheGameDoesNotSendOfTheStoredSlots()
    {
        using (var con = state.Store.Open(OWNER))
        {
            con.Begin();
            PlayerRows.AddTrophy(con, "/game/user/trophies", "22", O("""{"id": 22, "species": 3, "hidden": false}"""));
            var lodge = O("""
                {"id": 5, "name": "five", "lodge_engine_id": 3, "animal_slots": [{"slot_id": 1, "trophy_id": 21, "pose_id": 1, "is_full_body": true, "trophy_details": {"id": 21, "own": "restored"}},
                                                          {"slot_id": 2, "trophy_id": 30, "pose_id": 1, "is_full_body": true, "trophy_details": {"id": 30, "own": "restored"}}], "weapon_slots": []}
                """);
            PlayerRows.AddLodge(con, "/game/user/lodges", "5", lodge);
            PlayerRows.AddLodge(con, "/game/user/lodge", "5", lodge.DeepClone());
            con.Commit();
        }
        // the game saves a lodge when the player leaves it: slot 1 as it was, slot 2 with another trophy, slot 5 is new
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/5", owner,
            """{"animal_slots": [{"slot_id": 1, "trophy_id": 21, "pose_id": 3}, {"slot_id": 2, "trophy_id": 22, "pose_id": 1}, {"slot_id": 5, "trophy_id": 30, "pose_id": 1}]}"""));
        var slots = (await Read(V2, $"/game/user/{OWNER}/lodges/5", viewer))["animal_slots"]!;
        Eq("""[3, true, 0, "restored"]""", T(slots[0]!["pose_id"], slots[0]!["is_full_body"], slots[0]!["rotation"], slots[0]!["trophy_details"]!["own"]));
        Eq("""[true, 22]""", T(slots[1]!["is_full_body"], slots[1]!["trophy_details"]!["id"]));  // another trophy: the platform's flag, the new trophy's details
        Eq("""[false, 30]""", T(slots[2]!["is_full_body"], slots[2]!["trophy_details"]!["id"]));  // a new slot: its type's flag (a small wall plaque), nothing else stored
    }

    /// <summary>Store lodge 5 (layout 3: slots 1-3 are platform large (7), 4 is full body platform (9), 5-7 large wall plaques (2), 8 a small one (3)) empty, save these slots, read them back.</summary>
    async Task<JsonNode> SaveFive(string slots)
    {
        using (var con = state.Store.Open(OWNER))
        {
            con.Begin();
            var lodge = O("""{"id": 5, "name": "five", "lodge_engine_id": 3, "animal_slots": [], "weapon_slots": []}""");
            PlayerRows.AddLodge(con, "/game/user/lodges", "5", lodge);
            PlayerRows.AddLodge(con, "/game/user/lodge", "5", lodge.DeepClone());
            con.Commit();
        }
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/5", owner, $$"""{"animal_slots": {{slots}}}"""));
        return (await Read(V2, $"/game/user/{OWNER}/lodges/5", viewer))["animal_slots"]!;
    }

    [Fact]
    public async Task TestASavedSlotGetsItsFullBodyFlagFromItsTypeAndRotatableOnesARotation()
    {
        var slots = await SaveFive("""[{"slot_id": 1, "trophy_id": 21}, {"slot_id": 2, "trophy_id": 21}, {"slot_id": 5, "trophy_id": 21}, {"slot_id": 4, "trophy_id": 21, "rotation": 90}, {"slot_id": 8, "trophy_id": 21}]""");
        Eq("""[[true, 0], [true, 0], [false, null], [true, 90], [false, null]]""", new JsonArray(slots.AsArray().Select(s => (JsonNode?)T(s!["is_full_body"], s["rotation"])).ToArray()));
        // a trophy moved from the wall plaque (slot 5) to the platform (slot 2) takes the platform's flag
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/5", owner, """{"animal_slots": [{"slot_id": 2, "trophy_id": 21, "pose_id": 1}]}"""));
        Eq("""[true]""", new JsonArray((await Read(V2, $"/game/user/{OWNER}/lodges/5", viewer))["animal_slots"]!.AsArray().Select(s => (JsonNode?)s!["is_full_body"]!.DeepClone()).ToArray()));
    }

    [Fact]
    public async Task TestTheStartFixesStoredSlotsOnceAndAgainChangesNothing()
    {
        using (var con = state.Store.Open(OWNER))
        {
            con.Begin();
            var lodge = O("""{"id": 5, "name": "five", "lodge_engine_id": 3, "animal_slots": [{"slot_id": 2, "trophy_id": 21}, {"slot_id": 4, "trophy_id": 21, "is_full_body": false}, {"slot_id": 5, "trophy_id": 21, "is_full_body": false}], "weapon_slots": []}""");
            PlayerRows.AddLodge(con, "/game/user/lodges", "5", O("""{"id": 5, "name": "five", "lodge_engine_id": 3}"""));
            lodge.Remove("lodge_engine_id");  // the single's row may not name the layout
            PlayerRows.AddLodge(con, "/game/user/lodge", "5", lodge);
            con.Commit();
        }
        string Rows()
        {
            using var con = state.Store.Open(OWNER);
            return string.Join("|", con.Rows("SELECT node FROM lodges WHERE account_id = $a AND id = '5' ORDER BY n").Select(r => (string)r[0]));
        }
        var before = Rows();
        state.BackfillLodges();
        var once = Rows();
        Assert.NotEqual(before, once);
        Eq("""[[true, 0], [true, 0], [false, null]]""", new JsonArray(Read2(once).Select(s => (JsonNode?)T(s["is_full_body"], s["rotation"])).ToArray()));
        state.BackfillLodges();
        Assert.Equal(once, Rows());
    }

    [Fact]
    public async Task TestEverySlotTypeOfLayoutSixGetsItsFullBodyFlag()
    {
        // layout 6 has a slot of each of the ten types: slot id -> type 7:2, 12:3, 1:4, 8:6 (the reported hogs' platform), 2:7, 6:8, 5:9, 3:10, 55:11, 15:12
        var types = new (int Slot, int Type)[] { (7, 2), (12, 3), (1, 4), (8, 6), (2, 7), (6, 8), (5, 9), (3, 10), (55, 11), (15, 12) };
        using (var con = state.Store.Open(OWNER))
        {
            con.Begin();
            var lodge = O("""{"id": 6, "name": "six", "lodge_engine_id": 6, "animal_slots": [], "weapon_slots": []}""");
            PlayerRows.AddLodge(con, "/game/user/lodges", "6", lodge);
            PlayerRows.AddLodge(con, "/game/user/lodge", "6", lodge.DeepClone());
            con.Commit();
        }
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/6", owner, $$"""{"animal_slots": [{{string.Join(", ", types.Select(t => $$"""{"slot_id": {{t.Slot}}, "trophy_id": 21}"""))}}]}"""));
        var slots = (await Read(V2, $"/game/user/{OWNER}/lodges/6", viewer))["animal_slots"]!.AsArray();
        Assert.Equal(types.Length, slots.Count);
        foreach (var (slot, (id, type)) in slots.Zip(types))
            Assert.True((bool)slot!["is_full_body"]! == type is 4 or 6 or 7 or 8 or 9, $"slot {id} of type {type}");
    }

    [Fact]
    public void TestAStoredFlagThatIsNoBooleanIsRewrittenAndAnUnknownLayoutIsLeftAlone()
    {
        string[] sources = ["/game/user/lodges", "/game/user/lodge"];
        var rows = new Dictionary<string, string>
        {
            ["1"] = """{"id": 1, "lodge_engine_id": 6, "animal_slots": [{"slot_id": 8, "trophy_id": 21, "is_full_body": 1}, {"slot_id": 7, "trophy_id": 21, "is_full_body": "false"}, {"slot_id": 1, "trophy_id": 21, "is_full_body": {"x": 1}}, {"slot_id": 2, "trophy_id": 21, "is_full_body": null}]}""",
            ["2"] = """{"id": 2, "lodge_engine_id": 99, "animal_slots": [{"slot_id": 8, "trophy_id": 21, "is_full_body": 1},  {"slot_id": 7,"trophy_id": 21}]}""",
            ["3"] = """{"id": 3, "lodge_engine_id": 1e30, "animal_slots": [{"slot_id": 8, "trophy_id": 21}]}""",
            ["4"] = """{"id": 4, "lodge_engine_id": "6", "animal_slots": [{"slot_id": 8, "trophy_id": 21}]}""",
        };
        using (var con = state.Store.Open(OWNER))
        {
            con.Begin();
            foreach (var (id, text) in rows)
                foreach (var source in sources)
                    PlayerRows.AddLodge(con, source, id, O(text));
            con.Commit();
        }
        string Stored(string id)
        {
            using var con = state.Store.Open(OWNER);
            return string.Join("|", con.Rows("SELECT node FROM lodges WHERE account_id = $a AND id = ? ORDER BY n", id).Select(r => (string)r[0]));
        }
        var untouched = new[] { "2", "3", "4" }.ToDictionary(id => id, Stored);
        state.BackfillLodges(OWNER);
        foreach (var source in Enumerable.Range(0, 2))
            Eq("""[true, false, true, true]""", new JsonArray(JsonNode.Parse(Stored("1").Split('|')[source])!["animal_slots"]!.AsArray().Select(x => (JsonNode?)x!["is_full_body"]!.DeepClone()).ToArray()));
        foreach (var (id, before) in untouched)
            Assert.Equal(before, Stored(id));  // a layout the catalogue lacks, one too big or not a number: byte for byte as stored
    }

    static IEnumerable<JsonObject> Read2(string rows) => JsonNode.Parse(rows.Split('|')[1])!["animal_slots"]!.AsArray().OfType<JsonObject>();

    JsonArray Mounts() => new(Reply(state.TrophiesReply(OWNER)).AsArray().OrderBy(t => (long)t!["id"]!)
        .Select(t => (JsonNode?)T(t!["lodge_id"], t["slot_id"], t["pose_id"])).ToArray());

    [Fact]
    public void TestTrophiesComeNewestFirstAndUndatedLast()
    {
        using (var con = state.Store.Open(OWNER))
        {
            con.Begin();
            PlayerRows.AddTrophy(con, "/game/user/trophies", "22", O("""{"id": 22, "species": 3, "hidden": false, "timestamp": 1700000000}"""));
            PlayerRows.AddTrophy(con, "/game/user/trophies", "23", O("""{"id": 23, "species": 3, "hidden": false, "timestamp": "2020-01-01T00:00:00Z"}"""));
            PlayerRows.AddTrophy(con, "/game/user/trophies", "24", O("""{"id": 24, "species": 3, "hidden": false, "timestamp": 99999999999999999999999}"""));  // an unreadable date: undated
            con.Exec("UPDATE harvests SET body = ? WHERE account_id = $a AND kill_id = 30", """{"species": 2, "taxidermized": true, "timestamp": "2026-05-01T10:00:00Z"}""");
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "41", O("""{"id": 41, "name": "old", "hidden": false, "ts": 100}"""));
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "42", O("""{"id": 42, "name": "new", "hidden": false, "ts": 200}"""));
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "43", O("""{"id": 43, "name": "huge", "hidden": false, "ts": 99999999999999999999999, "competition_id": 99999999999999999999999}"""));
            con.Commit();
        }
        // the harvest made here is before the older restored rows; row 21 has no date
        Eq("[30, 22, 23, 21, 24]", new JsonArray(Reply(state.TrophiesReply(OWNER)).AsArray().Select(t => (JsonNode?)t!["id"]!.DeepClone()).ToArray()));
        Eq("""["new", "old", "", "huge"]""", new JsonArray(((JsonArray)state.PublicTrophies(OWNER, 1)["rows"]!).Select(t => (JsonNode?)t!["name"]!.DeepClone()).ToArray()));
        var huge = ((JsonArray)state.PublicTrophies(OWNER, 1)["rows"]!)[3]!;
        Eq("""["", null]""", T(huge["date"], huge["competitionId"]));  // an unreadable date and id show nothing
    }

    [Fact]
    public async Task TestHalloween2022AwardsOfTheOriginalShowTheirOwnYear()
    {
        using (var con = state.Store.Open(OWNER))
        {
            con.Begin();
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "51", O("""{"id": 51, "trophy_id": 1756, "name": "Halloween 2026 Run", "image": "https://www.test/content/trophies/halloween_2026_mission.png", "hidden": false, "ts": 1666000000}"""));  // 2022-10
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "52", O("""{"id": 52, "trophy_id": 1756, "name": "Halloween 2026 Run", "image": "halloween_2026_mission", "hidden": false, "ts": 1790000000}"""));  // 2026
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "53", O("""{"id": 53, "trophy_id": 2044, "name": "Halloween 2026 Run", "image": "halloween_2026_mission", "hidden": false, "ts": 1666000000}"""));  // another id
            con.Commit();
        }
        var rows = ((JsonArray)state.PublicTrophies(OWNER, 1)["rows"]!).OfType<JsonObject>().Take(3).ToList();  // newest first: 2026, then the two of 2022
        Eq("""["Halloween 2026 Run", "Halloween 2022 Run", "Halloween 2026 Run"]""", new JsonArray(rows.Select(t => (JsonNode?)t["name"]!.DeepClone()).ToArray()));
        Eq("""["halloween_2026_mission", "halloween_2022_mission", "halloween_2026_mission"]""", new JsonArray(rows.Select(t => (JsonNode?)t["image"]!.DeepClone()).ToArray()));
        var list = Reply(state.TrophyListReply(OWNER, [])!)["trophies"]!.AsArray().Where(t => (long)t!["id"]! >= 51).ToList();
        Eq("""["https://gameserver.test/content/trophies/halloween_2022_mission.png", "halloween_2026_mission", "halloween_2026_mission"]""", new JsonArray(list.Select(t => (JsonNode?)t!["image"]!.DeepClone()).ToArray()));
        Eq("""["Halloween 2022 Run", "Halloween 2026 Run", "Halloween 2026 Run"]""", new JsonArray(list.Select(t => (JsonNode?)t!["name"]!.DeepClone()).ToArray()));
    }

    [Fact]
    public async Task TestAwardPicturesAreOnTheGameWebHostsRoute()
    {
        using (var con = state.Store.Open(OWNER))
        {
            con.Begin();
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "61", O("""{"id": 61, "name": "a", "image": "https://static.test/static/img/trophies/Bow_Event_Gold.png", "hidden": false, "ts": 1}"""));  // the static host's form
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "62", O("""{"id": 62, "name": "b", "image": "https://www.test/content/trophies/Bow_Event_Gold.png", "hidden": false, "ts": 2}"""));  // the game web host's form, under the original's name
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "63", O("""{"id": 63, "name": "c", "image": "halloween_2026_campaign_gold.png", "hidden": false, "ts": 3}"""));  // a bare file name
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "64", O("""{"id": 64, "name": "d", "image": "https://cdn.test/other/x.png", "hidden": false, "ts": 4}"""));  // another address
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "65", O("""{"id": 65, "name": "e", "image": "https://static.test/static/img/trophies/a/b.png", "hidden": false, "ts": 5}"""));  // not a file of the folder
            con.Commit();
        }
        var list = Reply(state.TrophyListReply(OWNER, [])!)["trophies"]!.AsArray().Where(t => (long)t!["id"]! >= 61).ToList();
        Eq("""["https://gameserver.test/content/trophies/Bow_Event_Gold.png", "https://gameserver.test/content/trophies/Bow_Event_Gold.png", "halloween_2026_campaign_gold.png", "https://cdn.test/other/x.png", "https://static.test/static/img/trophies/a/b.png"]""", new JsonArray(list.Select(t => (JsonNode?)t!["image"]!.DeepClone()).ToArray()));
    }

    [Fact]
    public async Task TestHalloween2022AwardsGetTheirYearAndTheRoutesAddressInOneRow()
    {
        using (var con = state.Store.Open(OWNER))
        {
            con.Begin();
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "71", O("""{"id": 71, "trophy_id": 1761, "name": "Halloween 2026 Campaign Gold", "image": "https://static.test/static/img/trophies/halloween_2026_campaign_gold.png", "hidden": false, "ts": 1666000000}"""));  // the static host's form
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "72", O("""{"id": 72, "trophy_id": 1761, "name": "Halloween 2026 Campaign Gold", "image": "halloween_2026_campaign_gold.png", "hidden": false, "ts": 1666000001}"""));  // a bare file name keeps its form
            con.Commit();
        }
        var list = Reply(state.TrophyListReply(OWNER, [])!)["trophies"]!.AsArray().Where(t => (long)t!["id"]! >= 71).ToList();
        Eq("""["https://gameserver.test/content/trophies/halloween_2022_campaign_gold.png", "halloween_2022_campaign_gold.png"]""", new JsonArray(list.Select(t => (JsonNode?)t!["image"]!.DeepClone()).ToArray()));
        Eq("""["Halloween 2022 Campaign Gold", "Halloween 2022 Campaign Gold"]""", new JsonArray(list.Select(t => (JsonNode?)t!["name"]!.DeepClone()).ToArray()));
    }

    [Fact]
    public async Task TestTrophyRowsSayWhereTheyAreMountedNow()
    {
        using (var con = state.Store.Open(OWNER))
        {
            con.Begin();
            PlayerRows.AddTrophy(con, "/game/user/trophies", "22", O("""{"id": 22, "species": 3, "hidden": false, "lodge_id": 5, "slot_id": 1, "pose_id": 1}"""));
            PlayerRows.AddTrophy(con, "/game/user/trophies", "23", O("""{"id": 23, "species": 3, "hidden": false, "lodge_id": 99, "slot_id": 4, "pose_id": 2}"""));  // a lodge the account has not
            var lodge = O("""{"id": 5, "name": "five", "animal_slots": [{"slot_id": 0, "trophy_id": 21, "pose_id": 1}, {"slot_id": 1, "trophy_id": 22, "pose_id": 1}], "weapon_slots": []}""");
            PlayerRows.AddLodge(con, "/game/user/lodges", "5", lodge);
            PlayerRows.AddLodge(con, "/game/user/lodge", "5", lodge.DeepClone());
            con.Commit();
        }
        Eq("""[[5, 0, 1], [5, 1, 1], [99, 4, 2], [null, null, null]]""", Mounts());  // trophies 21, 22, 23 and the harvest 30
        // 22 is taken down, the harvest is mounted in its slot and 21 turns
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/5", owner, """{"animal_slots": [{"slot_id": 0, "trophy_id": 21, "pose_id": 3}, {"slot_id": 1, "trophy_id": 30, "pose_id": 1}]}"""));
        Eq("""[[5, 0, 3], [null, null, null], [99, 4, 2], [5, 1, 1]]""", Mounts());
        var listed = Reply(Encoding.UTF8.GetBytes((await Call("GET", V2, "/game/user/trophies", owner)).Body)).AsArray();
        Eq("""[5, 1, 1]""", T(listed[3]!["lodge_id"], listed[3]!["slot_id"], listed[3]!["pose_id"]));  // `/game/user/trophies` sends them
    }

    [Fact]
    public async Task TestAnAnimalOfARestoredLodgeIsInTheEditorsListOnceAndCanBeHidden()
    {
        using (var con = state.Store.Open(OWNER))
        {
            con.Begin();  // a public restore has no `/game/user/trophies`: 21 has a row, 40 only its lodge's details, 41 no details at all
            var lodge = O("""
                {"id": 6, "name": "six", "animal_slots": [{"slot_id": 0, "trophy_id": 21, "pose_id": 1, "trophy_details": {"id": 21, "species": 1}},
                                                          {"slot_id": 1, "trophy_id": 40, "pose_id": 2, "trophy_details": {"species": 7, "species_define": "ELK", "score": 9.5, "is_skull": true}},
                                                          {"slot_id": 2, "trophy_id": 41, "pose_id": 1}], "weapon_slots": []}
                """);
            PlayerRows.AddLodge(con, "/game/user/lodges", "6", lodge);
            PlayerRows.AddLodge(con, "/game/user/lodge", "6", lodge.DeepClone());
            con.Commit();
        }
        var listed = Reply(Encoding.UTF8.GetBytes((await Call("GET", V2, "/game/user/trophies", owner)).Body)).AsArray();
        Eq("[21, 40, 30]", new JsonArray(listed.Select(t => (JsonNode?)t!["id"]!.DeepClone()).ToArray()));
        Eq("""[7, "ELK", 9.5, true, false, 6, 1, 2]""", T(listed[1]!["species"], listed[1]!["species_define"], listed[1]!["score"], listed[1]!["is_skull"], listed[1]!["hidden"], listed[1]!["lodge_id"], listed[1]!["slot_id"], listed[1]!["pose_id"]));
        // the player moves 40 to another slot and takes 21 down: the game's save drops the slots' details, the list keeps the animals
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/6", owner, """{"animal_slots": [{"slot_id": 5, "trophy_id": 40, "pose_id": 1}]}"""));
        listed = Reply(Encoding.UTF8.GetBytes((await Call("GET", V2, "/game/user/trophies", owner)).Body)).AsArray();
        Eq("""[[21, null], [40, 5], [30, null]]""", new JsonArray(listed.Select(t => (JsonNode?)T(t!["id"], t["slot_id"])).ToArray()));
        Eq("\"ELK\"", (await Read(V2, $"/game/user/{OWNER}/lodges/6", viewer))["animal_slots"]![0]!["trophy_details"]!["species_define"]);
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/trophies/40", owner, """{"hidden": true}"""));
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/trophies/40", owner, """{"hidden": true}"""));  // twice: still one row
        Assert.Equal(404, (await Call("PUT", V2, "/game/user/trophies/41", owner, """{"hidden": true}""")).Status);
        listed = Reply(Encoding.UTF8.GetBytes((await Call("GET", V2, "/game/user/trophies", owner)).Body)).AsArray();
        Eq("[[21, false], [40, true], [30, false]]", new JsonArray(listed.Select(t => (JsonNode?)T(t!["id"], t["hidden"])).ToArray()));
    }

    [Fact]
    public async Task TestAnAnimalOfARestoredLodgeCanBeHiddenBeforeAnySave()
    {
        using (var con = state.Store.Open(OWNER))
        {
            con.Begin();
            var lodge = O("""{"id": 7, "name": "seven", "animal_slots": [{"slot_id": 0, "trophy_id": 50, "pose_id": 1, "trophy_details": {"species": 7}}], "weapon_slots": []}""");
            PlayerRows.AddLodge(con, "/game/user/lodges", "7", lodge);
            PlayerRows.AddLodge(con, "/game/user/lodge", "7", lodge.DeepClone());
            con.Commit();
        }
        Assert.Equal(404, (await Call("PUT", V2, "/game/user/trophies/51", owner, """{"hidden": true}""")).Status);
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/trophies/50", owner, """{"hidden": true}"""));
        var listed = Reply(Encoding.UTF8.GetBytes((await Call("GET", V2, "/game/user/trophies", owner)).Body)).AsArray();
        Eq("[[21, false], [50, true], [30, false]]", new JsonArray(listed.Select(t => (JsonNode?)T(t!["id"], t["hidden"])).ToArray()));
    }

    [Fact]
    public async Task TestAJsonContentTypeIsNotTurnedIntoAFormOnTheGameWebHost()
    {
        Assert.Equal((200, ""), await Call("PUT", Web, "/v1/game/user/lodges/3/settings", owner, """{"name": "json", "locked": true, "style_id": null}""", "application/json; charset=UTF-8"));
        Assert.Equal((200, ""), await Call("PUT", Web, "/v1/game/user/trophies/21", owner, """{"hidden": true}""", "application/json"));
        var lodge = await Read(Web, $"/v1/game/user/{OWNER}/lodges/3", owner);
        Eq("""["json", true, null]""", T(lodge["name"], lodge["locked"], lodge["style_id"]));
        Assert.Equal(0, (int)state.PublicTrophies(OWNER, 1)["total"]!);
    }

    [Fact]
    public async Task TestALodgeOfAnUnknownAccountIsTheEmptyReplyAndTheEditsAreRepeatable()
    {
        Assert.Equal((200, "[]"), await Call("GET", V2, "/game/user/55/lodges", viewer));
        Assert.Equal(404, (await Call("GET", V2, "/game/user/55/lodges/3", viewer)).Status);
        Assert.Equal(404, (await Call("GET", V2, $"/game/user/{OWNER}/lodges/99", viewer)).Status);
        Assert.Equal(401, (await Call("GET", V2, $"/game/user/{OWNER}/lodges", null)).Status);
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/3", owner, Slots));
        var once = await Read(V2, $"/game/user/{OWNER}/lodges/3", viewer);
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/3", owner, Slots));
        Eq(once, await Read(V2, $"/game/user/{OWNER}/lodges/3", viewer));
        Assert.Equal((200, ""), await Call("PUT", V2, "/game/user/lodges/3", owner, """{"animal_slots": [], "weapon_slots": []}"""));  // a lodge emptied; the name stays
        var emptied = await Read(V2, $"/game/user/{OWNER}/lodges/3", owner);
        Eq("""["my cabin", [], []]""", T(emptied["name"], emptied["animal_slots"], emptied["weapon_slots"]));
    }

    [Fact]
    public async Task TestTheOwnListIsTheTokensAccountsLodgesOnBothHosts()
    {
        foreach (var (host, path) in new[] { (V2, "/game/user/lodges"), (Web, "/v1/game/user/lodges") })
        {
            var own = await Read(host, path, owner);
            Eq("[3, 4]", new JsonArray(own.AsArray().Select(l => (JsonNode?)l!["id"]!.DeepClone()).ToArray()));
            Eq(await Read(V2, $"/game/user/{OWNER}/lodges", viewer), own);  // the rows of the list by user id
            Eq("[]", await Read(host, path, viewer));  // a new account starts with none
        }
        Assert.Equal(401, (await Call("GET", V2, "/game/user/lodges", "unknown")).Status);
        Assert.Equal((200, """{"errorCode": 5, "message": "token expired"}"""), await Call("GET", Web, "/v1/game/user/lodges", null));
        Eq(Reply(state.TrophiesReply(OWNER)), await Read(Web, "/v1/game/user/trophies", owner));  // the editor's trophy list, on the current build too
    }

    [Fact]
    public async Task TestTheLodgePagesCatalogueIsServedToEveryoneOnBothHosts()
    {
        foreach (var (host, prefix) in new[] { (V2, ""), (Web, "/v1") })
        {
            var type = await Read(host, $"{prefix}/gameengine/trophylodge/lodge/3", owner);
            Eq("""[3, "rustic.png", "TROPHY_LODGE_RUSTIC"]""", T(type["id"], type["image_url"], type["item_define"]));
            Assert.Equal(54, (await Read(host, $"{prefix}/gameengine/trophylodge/animal", owner)).AsArray().Count);
            foreach (var kind in new[] { "skull", "weapon", "slot/animal", "slot/weapon", "lodge/1", "lodge/5", "lodge/6" })
                Assert.NotEmpty((await Read(host, $"{prefix}/gameengine/trophylodge/{kind}", owner)).ToJsonString());
        }
        Assert.Equal(200, (await Call("GET", V2, "/gameengine/trophylodge/slot/weapon", null)).Status);  // no token
        Assert.Equal(404, (await Call("GET", V2, "/gameengine/trophylodge/lodge/2", owner)).Status);  // a layout there is none of
    }

    void LodgeItem(long account, long guid)
    {
        using var con = state.Store.Open(account);
        con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, ?, 780, 0, '{}', NULL)", guid);
    }

    long LodgesOf(long account)
    {
        using var con = state.Store.Open(account);
        return (long)con.Scalar("SELECT COUNT(*) FROM lodges WHERE account_id = $a AND source = '/game/user/lodges' AND CAST(json_extract(node, '$.lodge_type_id') AS INTEGER) = 780")!;
    }

    /// <summary>The start's backfill runs beside players (#2102): what it saw before it took the write lock may be out of date by then, as after a restore of the account.</summary>
    [Fact]
    public void TheBackfillWorksOutAgainInsideItsTransactionWhatTheAccountLacks()
    {
        state.CreateAccount(5, "meanwhile");
        LodgeItem(5, 1);
        var looked = new List<long>();
        state.BackfillLodges(looked: account =>
        {
            looked.Add(account);
            LodgeItem(account, 2);
            state.BackfillLodges(account);  // what a restore of the account does when it has written
        });
        Assert.Equal([5L], looked);  // only an account with something to write gets a transaction
        Assert.Equal(2, LodgesOf(5));
    }

    [Fact]
    public async Task ABackfillStoppedMidwayLeavesNoAccountHalfDoneAndTheNextOneFinishes()
    {
        state.CreateAccount(5, "one");
        state.CreateAccount(11, "two");
        LodgeItem(5, 1);
        LodgeItem(11, 1);
        var seen = 0;
        Assert.Throws<OperationCanceledException>(() => state.BackfillLodges(looked: _ => { if (++seen == 2) throw new OperationCanceledException(); }));
        Assert.Equal(1, LodgesOf(5) + LodgesOf(11));
        var waiting = LodgesOf(5) == 0 ? 5L : 11L;
        Assert.Empty((await Read(V2, "/game/user/lodges", state.Store.CreateToken(waiting))).AsArray());  // a request before its turn: the lodges as they were
        state.BackfillLodges();
        Assert.Equal((1L, 1L), (LodgesOf(5), LodgesOf(11)));
        Assert.Single((await Read(V2, "/game/user/lodges", state.Store.CreateToken(waiting))).AsArray());
    }

    [Fact]
    public void AfterListeningAnAccountTheBackfillCannotWriteIsReportedAndTheRestGoesOn()
    {
        state.CreateAccount(5, "stuck");
        state.CreateAccount(11, "fine");
        LodgeItem(5, 1);
        LodgeItem(11, 1);
        using (var con = state.Store.Open())
            con.Script("CREATE TRIGGER stuck BEFORE INSERT ON lodges WHEN new.account_id = 5 BEGIN SELECT RAISE(ABORT, 'boom'); END");
        var lines = ConsoleLines(() => StartPasses.AfterListening(state, tmp, Cfg, lodges: true, new StartLog(Console.Out)));
        Assert.Contains(lines, l => l.StartsWith("lodges: account 5 left as it was", StringComparison.Ordinal) && l.Contains("boom", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("start: after listening: lodge backfill: ", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("start passes: missions checked", StringComparison.Ordinal));
        Assert.Equal((0L, 1L), (LodgesOf(5), LodgesOf(11)));
        Assert.True(state.LiveReferrals);
    }

    [Fact]
    public async Task TestTheStartAddsTheMissingLodgesOfOwnedLodgeItemsOnce()
    {
        state.CreateAccount(5, "broken");
        state.CreateAccount(11, "matching");
        state.CreateAccount(14, "both");
        foreach (var (account, item, guid) in new[] { (VIEWER, 780, 1), (5, 780, 1), (11, 780, 1), (14, 780, 1), (14, 780, 2), (14, 846, 3) })  // 846: the tropical lodge
        {
            using var con = state.Store.Open(account);
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, ?, ?, 0, '{}', NULL)", guid, item);
        }
        foreach (var (account, id, type, source) in new[] { (11L, "9", "\"780\"", "/game/user/lodges"), (11, "9", "", "/game/user/lodge"), (14, "03", "780.0", "/game/user/lodges"), (14, "3.0", "780", "/game/user/lodge") })
        {
            using var con = state.Store.Open(account);  // the type is only in the list row as a text for 11; 14's lodge is "03" in the list and "3.0" in the detail
            PlayerRows.AddLodge(con, source, id, O($$"""{"id": {{(long)double.Parse(id)}}, "name": "mine", {{(type == "" ? "" : $"\"lodge_type_id\": {type},")}} "animal_slots": []}"""));
        }
        using (var con = state.Store.Open(5))
            con.Exec("INSERT INTO lodges (account_id, source, id, node) VALUES ($a, '/game/user/lodges', '1', '{')");  // unreadable: that account is skipped, the others go on
        string Rows(long account)
        {
            using var con = state.Store.Open(account);
            return string.Join("|", con.Rows("SELECT source, node FROM lodges WHERE account_id = $a ORDER BY n").Select(r => r[0] + " " + r[1]));
        }
        var (before11, before5) = (Rows(11), Rows(5));
        state.BackfillLodges();
        state.BackfillLodges();  // idempotent
        Assert.Equal([before11, before5], [Rows(11), Rows(5)]);  // the matching pair and the unreadable account are untouched
        long Count(long account, int type = 780)
        {
            using var con = state.Store.Open(account);
            return (long)con.Scalar("SELECT COUNT(*) FROM lodges WHERE account_id = $a AND source = '/game/user/lodges' AND CAST(json_extract(node, '$.lodge_type_id') AS INTEGER) = ?", type)!;
        }
        Assert.Equal([1, 2, 1], [Count(VIEWER), Count(14), Count(14, 846)]);  // a plain grant; two items and one lodge with both rows: exactly one more; and the other type's lodge
        var made = (await Read(V2, "/game/user/lodges", viewer)).AsArray().Single()!;
        Eq("""["Rustic Lodge", 780, false]""", T(made["name"], made["lodge_type_id"], made["locked"]));
        var madeId = (long)made["id"]!;
        Assert.True(madeId >= 10_000_000);  // the global counter (#1337); account 14 has its own grant too, and which of the two takes the first id is the order the accounts are read in
        Eq("""[[], []]""", T((await Read(V2, $"/game/user/{VIEWER}/lodges/{madeId}", owner))["animal_slots"], (await Read(V2, $"/game/user/{VIEWER}/lodges/{madeId}", owner))["weapon_slots"]));
    }

    [Fact]
    public async Task TestALodgeBoughtInTheStoreIsListedEnteredAndEdited()
    {
        Eq("""{"price": 100.0, "success": true}""", Reply(state.BuyReply(OWNER, "item_id=780&amount=2&wallet=GOLD"u8.ToArray())));
        var list = (await Read(V2, "/game/user/lodges", owner)).AsArray();
        Eq("[3, 4, 10000000, 10000001]", new JsonArray(list.Select(l => (JsonNode?)l!["id"]!.DeepClone()).ToArray()));  // the server's lodges take one counter for all accounts, from 10,000,000 (#1337)
        Eq("""[10000000, "Rustic Lodge", 3, 780, "TROPHY_LODGE_RUSTIC", false, 0]""",
           T(list[2]!["id"], list[2]!["name"], list[2]!["lodge_engine_id"], list[2]!["lodge_type_id"], list[2]!["lodge_type_define"], list[2]!["locked"], list[2]!["style_id"]));
        var entered = await Read(Web, $"/v1/game/user/{OWNER}/lodges/10000001", viewer);  // another player enters it too
        Eq("""[10000001, [], []]""", T(entered["id"], entered["animal_slots"], entered["weapon_slots"]));
        Assert.Equal((200, ""), await Call("PUT", Web, "/v1/game/user/lodges/10000001", owner, Slots));
        var edited = await Read(V2, $"/game/user/{OWNER}/lodges/10000001", owner);
        Eq("""["my cabin", 21]""", T(edited["name"], edited["animal_slots"]![0]!["trophy_id"]));
        Assert.Empty((await Read(V2, "/game/user/lodges", viewer)).AsArray());  // the other account has none
    }

    [Fact]
    public void TestTheSchemaOfVersion8IsMigratedToTheHiddenHarvests()
    {
        var file = Path.Combine(tmp, "v8.db");
        using (var con = new Store(file).Open())
        {
            con.Exec("ALTER TABLE harvests DROP COLUMN hidden");
            con.Exec("DROP TABLE loadouts");
            con.Exec("DROP TABLE wallet_log");
            con.Exec("DROP TABLE missions");
            con.Exec("DROP TABLE mission_prefs");
            con.Exec("DROP TABLE daily_missions");
            con.Exec("DROP TABLE claim_lookups");
            con.Exec("DROP TABLE claims");
            con.Exec("PRAGMA user_version = 8");
        }
        var migrated = new Store(file);
        migrated.CreateAccount(5, "five", new JsonObject());
        using var check = migrated.Open(5);
        check.Exec("INSERT INTO harvests (account_id, kill_id, body) VALUES ($a, 1, '{}')");
        Assert.Equal(0L, check.Scalar("SELECT hidden FROM harvests WHERE account_id = $a"));
        Assert.Equal((long)Store.Version, check.Scalar("PRAGMA user_version"));
    }
}
