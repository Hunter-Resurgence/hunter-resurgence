using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Resurgence.Server;
using static Resurgence.Server.Replay;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Loadouts: read and saved through the real HTTP pipeline on both hosts of the current build, put on at a launch, and made by a purchase.</summary>
[Collection("ProcessState")]  // a test captures the console, which every log line goes to
public class LoadoutTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    const long OWNER = 8, VIEWER = 9;
    const string V2 = "apiv2.test", Web = "game_web.test", Api = "api.test";  // API v2, the game web host (`/v1/...`) and the old build's API host
    const string VndType = "application/vnd.game_data.user.loadout+json; type=collection";
    string owner = "", viewer = "";
    Loopback server = null!;

    /// <summary>Item 811 is the loadout slot, 15 an ammunition (category 3); a bundle of three slots.</summary>
    internal static JsonObject Catalogue()
    {
        var app = APP;
        foreach (var (id, cat, price) in new[] { (811, 41, 10), (15, 3, 5) })
            app["items"]!.AsArray().Add(O($$"""
                {"id": {{id}}, "name": "Test Item {{id}}", "description": "", "define": "TEST_ITEM_{{id}}", "type": 41, "group": 13, "cat": {{cat}}, "client_type": 4,
                 "image": "x", "variationname": null, "units": null, "fit": {}, "inventory": {"slots": [0, 1, 8], "capacity": 0, "weight": 1},
                 "price": {{price}}, "silver_price": 100, "notbuyable": 0, "ownMultiple": true, "subcat": {"id": 0}, "hidden": 0}
                """));
        app["bundles"] = new JsonArray(O("""{"id": 293, "name": "Test Loadout Bundle", "price": 25, "items": [811, 811, 811]}"""));
        return app;
    }

    State Start(JsonObject? connect = null, bool unlimitedAmmo = false) =>
        new(Db, Py.DumpBytes(connect ?? Fixtures.CONNECT), BASE, ICON, Catalogue(), LOCALE, TEXTURES, offline: false) { UnlimitedAmmo = unlimitedAmmo };

    /// <summary>The owner has two rifles in the backpack and the lodge, a scope, two dogs, an ammunition, and a placed item.</summary>
    public async ValueTask InitializeAsync()
    {
        state = Start();
        state.CreateAccount(OWNER, "owner");
        state.CreateAccount(VIEWER, "viewer");
        (owner, viewer) = (state.Store.CreateToken(OWNER), state.Store.CreateToken(VIEWER));
        using (var con = state.Store.Open(OWNER))
        {
            con.Begin();
            foreach (var (guid, item, slot) in new[] { (301, 5, 3), (302, 5, 0), (303, 2, 5), (304, 700, 0), (305, 700, 29), (306, 610, 23), (307, 15, 0) })
                PlayerRows.AddItem(con, guid, item, slot, null, new JsonObject());
            con.Commit();
        }
        server = await Loopback.StartAsync(new Game(Cfg, state, tmp), tmp);
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    static (string, string) Bearer(string token) => ("Authorization", "Bearer " + token);

    /// <summary>A request as the page sends a save: JSON under the content type given, the JWT as a Bearer token.</summary>
    async Task<Reply> Call(string method, string host, string path, string? token, string body = "", string type = "text/plain") =>
        await server.SendAsync(method, host, path, [("Content-Type", type), .. token is null ? [] : new[] { Bearer(token) }], Encoding.UTF8.GetBytes(body));

    async Task<JsonArray> Read(string host, string path, string token)
    {
        var reply = await Call("GET", host, path, token);
        Assert.Equal(200, reply.Status);
        return JsonNode.Parse(reply.Body)!.AsArray();
    }

    List<long> Ids(long account)
    {
        using var con = state.Store.Open(account);
        return [.. con.Rows("SELECT id FROM loadouts WHERE account_id = $a ORDER BY id").Select(r => (long)r[0])];
    }

    /// <summary>{guid: slot} of the account's items, the loadout items (811) left out.</summary>
    string Slots(long account = OWNER) =>
        Py.Dumps(new JsonObject(state.Inventory(account).Where(i => (long)i!["item_id"]! != 811).Select(i => KeyValuePair.Create((string)i!["guid"]!, (JsonNode?)i["slot"]!.DeepClone()))
            .OrderBy(p => long.Parse(p.Key))));

    static string Items(params string[] entries) => $$"""{"name": "My hunt", "color": 3, "items": [{{string.Join(", ", entries)}}]}""";

    Task<Reply> Launch(string host, string path, string type, string body, string token) =>
        server.SendAsync("POST", host, path, [("Content-Type", type), Bearer(token)], Encoding.UTF8.GetBytes(body));

    [Fact]
    public async Task TestTheOwnLoadoutsAreReadOnBothHosts()
    {
        state.GrantItems(OWNER, 811, 2);
        foreach (var (host, path, type) in new[] { (V2, "/game/user/loadout", VndType), (Web, "/v1/game/user/loadout?locale=en_US", "application/json") })
        {
            var reply = await Call("GET", host, path, owner);
            Assert.Equal(("state", 200), (reply.Source, reply.Status));
            Assert.Equal(type, reply.Headers.Single(h => h.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Value);
            var list = JsonNode.Parse(reply.Body)!.AsArray();
            Eq("""[["owner's Loadout #1", 0, []], ["owner's Loadout #2", 0, []]]""", new JsonArray(list.Select(l => (JsonNode?)T(l!["name"], l["color"], l["items"])).ToArray()));
            Assert.Equal("name,color,items,id", string.Join(",", list[0]!.AsObject().Select(p => p.Key)));
            Assert.Equal(Ids(OWNER), list.Select(l => (long)l!["id"]!));  // ascending by id
            Eq("[]", await Read(host, path, viewer));  // nobody else's
        }
        Assert.Equal(401, (await Call("GET", V2, "/game/user/loadout", null)).Status);
        Assert.Equal(401, (await Call("GET", V2, "/game/user/loadout", "unknown")).Status);
        Assert.Contains("\"errorCode\": 5", Encoding.UTF8.GetString((await Call("GET", Web, "/v1/game/user/loadout", null)).Body));  // the web API's own token-expired answer
    }

    [Fact]
    public async Task TestASavedLoadoutReplacesNameColorAndItemsWhateverTheContentType()
    {
        state.GrantItems(OWNER, 811, 2);
        var ids = Ids(OWNER);
        var other = await Read(V2, "/game/user/loadout", owner);
        foreach (var (host, prefix, type, name) in new[] { (V2, "", "json", "My hunt"), (Web, "/v1", "application/json", "Second"), (V2, "", "text/plain", "Third") })
        {
            var reply = await Call("PUT", host, $"{prefix}/game/user/loadout/{ids[0]}", owner,
                Items("""{"slot_id": 3, "item_id": 5}""", """{"slot_id": 29, "item_id": 700, "item_guid": 304}""").Replace("My hunt", name), type);
            Assert.Equal(("state", 200), (reply.Source, reply.Status));
            var saved = $$"""{"name": "{{name}}", "color": 3, "items": [{"slot_id": 3, "item_id": 5, "item_guid": null}, {"slot_id": 29, "item_id": 700, "item_guid": 304}], "id": {{ids[0]}}}""";
            Eq(saved, JsonNode.Parse(reply.Body));
            var list = await Read(V2, "/game/user/loadout", owner);
            Eq(saved, list[0]);
            Eq(other[1], list[1]);  // the other loadout is not touched
        }
    }

    [Fact]
    public async Task TestASaveAsTheCorrectedPageSendsItIsStoredAndOneWithoutTokenIsDenied()
    {
        state.GrantItems(OWNER, 811);
        var id = Ids(OWNER)[0];
        var before = await Read(Web, "/v1/game/user/loadout?locale=en_US", owner);
        var path = $"/v1/game/user/loadout/{id}?locale=en_US";
        const string body = """{"name":"Deer rifle","color":3,"items":[{"slot_id":3,"item_id":5},{"slot_id":29,"item_id":700,"item_guid":304},{"slot_id":1,"item_id":15}]}""";
        // as the page's own script sends it: no token at all
        var denied = await Call("PUT", Web, path, null, body, "application/json; charset=UTF-8");
        Assert.Equal(("denied", 200), (denied.Source, denied.Status));
        Assert.Contains("\"errorCode\": 5", Encoding.UTF8.GetString(denied.Body));
        Eq(before, await Read(Web, "/v1/game/user/loadout?locale=en_US", owner));
        // as the served (corrected) script sends it: the player's token as a Bearer
        var reply = await Call("PUT", Web, path, owner, body, "application/json; charset=UTF-8");
        Assert.Equal(("state", 200), (reply.Source, reply.Status));
        Assert.Equal("application/json", reply.Headers.Single(h => h.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Value);
        var saved = $$"""{"name": "Deer rifle", "color": 3, "items": [{"slot_id": 3, "item_id": 5, "item_guid": null}, {"slot_id": 29, "item_id": 700, "item_guid": 304}, {"slot_id": 1, "item_id": 15, "item_guid": null}], "id": {{id}}}""";
        Eq(saved, JsonNode.Parse(reply.Body));
        Eq($"[{saved}]", await Read(Web, "/v1/game/user/loadout?locale=en_US", owner));
    }

    [Fact]
    public async Task TestASaveOfAnotherAccountsOrAnUnknownLoadoutIsRefused()
    {
        state.GrantItems(OWNER, 811);
        state.GrantItems(VIEWER, 811);
        var (mine, theirs) = (Ids(OWNER)[0], Ids(VIEWER)[0]);
        var before = await Read(V2, "/game/user/loadout", owner);
        string[] saves = [Items(), Items("""{"slot_id": 3, "item_id": 5}""")];
        foreach (var body in saves)
        {
            Assert.Equal(404, (await Call("PUT", V2, $"/game/user/loadout/{theirs}", owner, body)).Status);  // the viewer's
            Assert.Equal(404, (await Call("PUT", V2, "/game/user/loadout/99999", owner, body)).Status);
            Assert.Equal(404, (await Call("PUT", V2, "/game/user/loadout/99999999999999999999", owner, body)).Status);
            Assert.Equal(401, (await Call("PUT", V2, $"/game/user/loadout/{mine}", null, body)).Status);
            Assert.Equal(401, (await Call("PUT", V2, $"/game/user/loadout/{mine}", "unknown", body)).Status);
        }
        Assert.Contains("\"errorCode\": 404", Encoding.UTF8.GetString((await Call("PUT", Web, $"/v1/game/user/loadout/{theirs}", owner, saves[0])).Body));
        Eq(before, await Read(V2, "/game/user/loadout", owner));
        Assert.Equal("viewer's Loadout #1", (string)(await Read(V2, "/game/user/loadout", viewer))[0]!["name"]!);
    }

    [Fact]
    public async Task TestABodyThatIsNotAsSentChangesNothing()
    {
        state.GrantItems(OWNER, 811);
        var path = $"/game/user/loadout/{Ids(OWNER)[0]}";
        var many = string.Join(", ", Enumerable.Repeat("""{"slot_id": 3, "item_id": 5}""", 201));
        string[] bodies =
        [
            "", "[]", "not json", "null", """{"color": 1, "items": []}""",
            """{"name": "x", "color": 1, "items": []}""", $$"""{"name": "{{new string('a', 51)}}", "color": 1, "items": []}""", """{"name": 5, "color": 1, "items": []}""",
            """{"name": "ok", "color": 12, "items": []}""", """{"name": "ok", "color": -1, "items": []}""", """{"name": "ok", "color": "1", "items": []}""",
            """{"name": "ok", "color": 1.5, "items": []}""", """{"name": "ok", "items": []}""",
            """{"name": "ok", "color": 1}""", """{"name": "ok", "color": 1, "items": {}}""", $$"""{"name": "ok", "color": 1, "items": [{{many}}]}""",
        ];
        var before = await Read(V2, "/game/user/loadout", owner);
        foreach (var body in bodies)
            Assert.True((await Call("PUT", V2, path, owner, body)).Status == 400, body);
        Eq(before, await Read(V2, "/game/user/loadout", owner));
        // the limits themselves are fine
        Assert.Equal(200, (await Call("PUT", V2, path, owner, $$"""{"name": "{{new string('a', 50)}}", "color": 11, "items": [{"slot_id": 1, "item_id": 5, "item_guid": null}]}""")).Status);
        Assert.Equal(200, (await Call("PUT", V2, path, owner, """{"name": "ab", "color": 0, "items": []}""")).Status);
    }

    /// <summary>An entry that is no usable item is left out, the rest is saved (#1105: one refused entry used to lose the whole kit); item 0 is a real item.</summary>
    [Fact]
    public async Task TestAnEntryThatIsNoUsableItemIsLeftOutAndTheRestIsSaved()
    {
        state.GrantItems(OWNER, 811);
        var id = Ids(OWNER)[0];
        var reply = await Call("PUT", V2, $"/game/user/loadout/{id}", owner, Items(
            """{"slot_id": 3, "item_id": 5}""", "5", """{"slot_id": "3", "item_id": 5}""", """{"slot_id": 3}""", """{"slot_id": 4, "item_id": "5"}""", """{"slot_id": 4, "item_id": -1}""",
            """{"slot_id": 29, "item_id": 700, "item_guid": "x"}""", """{"slot_id": 0, "item_id": 5}""", """{"slot_id": 23, "item_id": 5}""", """{"slot_id": 12, "item_id": 0}"""));
        Assert.Equal(200, reply.Status);
        Eq("""[{"slot_id": 3, "item_id": 5, "item_guid": null}, {"slot_id": 12, "item_id": 0, "item_guid": null}]""", JsonNode.Parse(reply.Body)!["items"]);
        Eq(JsonNode.Parse(reply.Body)!["items"], (await Read(V2, "/game/user/loadout", owner))[0]!["items"]);
    }

    [Fact]
    public async Task TestTheRestoredLoadoutsGetNewIdsAndAnotherRestoreReplacesThem()
    {
        const string saved = """
            [{"name": "Kit A", "color": 3, "items": [{"slot_id": 3, "item_id": 5, "item_guid": null}, {"slot_id": 29, "item_id": 700, "item_guid": 304}], "id": 4242},
             7, {"name": "Kit B", "color": 11, "items": [], "id": 4243}, {"name": 5, "color": 1.5, "items": "x", "id": 4244}]
            """;
        var path = TestZip.Own().Reply("game_user_loadout.json", "/game/user/loadout", saved).Write(tmp);
        var account = Restorer.Import(state, path, null, tmp).Account;
        var token = state.Store.CreateToken(account);
        var list = await Read(V2, "/game/user/loadout", token);
        Eq("""[["Kit A", 3], ["Kit B", 11], ["", 0]]""", new JsonArray(list.Select(l => (JsonNode?)T(l!["name"], l["color"])).ToArray()));  // a name, color or items of the wrong kind is read as none
        Eq("""[{"slot_id": 3, "item_id": 5, "item_guid": null}, {"slot_id": 29, "item_id": 700, "item_guid": 304}]""", list[0]!["items"]);
        var ids = list.Select(l => (long)l!["id"]!).ToList();
        Assert.True(ids[0] < ids[1] && !ids.Contains(4242) && !ids.Contains(4243), "new ids");
        Assert.Empty(await Read(V2, "/game/user/loadout", owner));  // not the owner's

        // the saved loadouts are the restore's: an edit goes with the next restore, the loadout of an item got since comes back beside them
        Assert.Equal(200, (await Call("PUT", V2, $"/game/user/loadout/{ids[0]}", token, Items())).Status);
        state.GrantItems(account, 811);
        Assert.Equal(4, (await Read(V2, "/game/user/loadout", token)).Count);
        Restorer.Import(state, path, account, tmp);
        Eq("""["Kit A", "Kit B", "", "sample's Loadout #4"]""", new JsonArray((await Read(V2, "/game/user/loadout", token)).Select(l => l!["name"]!.DeepClone()).ToArray()));
    }

    [Fact]
    public void TestTheSchemaOfVersion11ReadsTheRestoredLoadoutsOfEveryAccount()
    {
        var file = Path.Combine(tmp, "v11.db");
        var store = new Store(file);
        foreach (var (id, name) in new[] { (5L, "Kit A"), (6L, "Kit B") })
            store.CreateAccount(id, "h" + id, new JsonObject(), seed: con =>
                PlayerRows.SetExtra(con, "game_user_loadout.json", JsonNode.Parse($$"""[{"name": "{{name}}", "color": 2, "items": [{"slot_id": 3, "item_id": 5, "item_guid": null}]}, {"name": 5, "color": "x", "items": 3}, 4]""")));
        store.CreateAccount(7, "h7", new JsonObject(), seed: con => PlayerRows.SetExtra(con, "game_user_loadout.json", JsonNode.Parse("""{"slots": [1, 2]}""")));
        using (var con = store.Open())
        {
            con.Exec("DROP TABLE loadouts");
            con.Exec("DROP TABLE missions");
            con.Exec("DROP TABLE mission_prefs");
            con.Exec("DROP TABLE daily_missions");
            con.Exec("DROP TABLE claim_lookups");
            con.Exec("DROP TABLE claims");
            con.Exec("PRAGMA user_version = 11");
        }
        var migrated = new Store(file);
        string Rows(long account)
        {
            using var con = migrated.Open(account);
            return string.Join(";", con.Rows("SELECT name, color, entries FROM loadouts WHERE account_id = $a ORDER BY id").Select(r => string.Join("|", r)));
        }
        Assert.Equal("""Kit A|2|[{"slot_id":3,"item_id":5,"item_guid":null}];|0|[]""", Rows(5));  // a loadout without a name or color is kept with defaults; a non-object is not
        Assert.Equal("""Kit B|2|[{"slot_id":3,"item_id":5,"item_guid":null}];|0|[]""", Rows(6));
        Assert.Equal("", Rows(7));  // a file that is not a list
        using var check = migrated.Open();
        Assert.Equal((long)Store.Version, check.Scalar("PRAGMA user_version"));
    }

    /// <summary>What the server prints while <paramref name="act"/> runs, trimmed.</summary>
    static async Task<string> Logged(Func<Task> act)
    {
        var (old, output) = (Console.Out, new StringWriter());
        Console.SetOut(output);
        try { await act(); }
        finally { Console.SetOut(old); }
        return output.ToString().Trim();
    }

    static string Counts(int entries, int weapons = 0, int scopes = 0, int ammunition = 0, int gear = 0, int backpack = 0, int dog = 0, int clothing = 0) =>
        $"entries {entries} (weapons {weapons}, scopes {scopes}, ammunition {ammunition}, gear {gear}, backpack {backpack}, dog {dog}, clothing {clothing})";

    [Fact]
    public async Task TestASaveOfEveryEquippedItemIsStoredReadBackInOrderAndPutOnAtALaunch()
    {
        state.GrantItems(OWNER, 811);
        var id = Ids(OWNER)[0];
        // (guid, item, slot): the clothing, the three weapons, scopes and ammunition, two backpack items; the dog (guid 304) is the owner's own row
        (long Guid, long Item, long Slot)[] rows =
        [
            (401, 286, 18), (402, 287, 19), (403, 288, 20), (404, 289, 21), (405, 290, 22), (406, 175, 24), (407, 763, 33), (408, 1128, 34),
            (301, 5, 2), (409, 6, 3), (410, 7, 4), (303, 2, 5), (411, 3, 6), (412, 4, 7), (307, 15, 8), (413, 16, 9), (414, 17, 10), (415, 20, 1), (416, 21, 1),
            (417, 0, 12), (418, 0, 1), (304, 700, 29),  // item 0, the wind indicator every account owns: in a gear slot and in the backpack, as in the reporting player's save (#1105)
        ];
        using (var con = state.Store.Open(OWNER))
        {
            con.Begin();
            foreach (var (guid, item, _) in rows.Where(r => r.Guid >= 400))
                PlayerRows.AddItem(con, guid, item, 0, null, new JsonObject());
            con.Commit();
        }
        var entries = rows.Select(r => "{\"slot_id\": " + r.Slot + ", \"item_id\": " + r.Item + (r.Item == 700 ? ", \"item_guid\": " + r.Guid : "") + "}").ToArray();

        Reply? reply = null;
        var line = await Logged(async () => reply = await Call("PUT", Web, $"/v1/game/user/loadout/{id}?locale=en_US", owner, Items(entries), "application/json; charset=UTF-8"));
        Assert.Equal(("state", 200), (reply!.Source, reply.Status));
        Assert.Equal($"loadout save: account {OWNER} loadout {id} 200 " + Counts(22, weapons: 3, scopes: 3, ammunition: 3, gear: 1, backpack: 3, dog: 1, clothing: 5), line);
        Assert.DoesNotContain("owner", line);  // no handle

        var stored = (await Read(Web, "/v1/game/user/loadout?locale=en_US", owner))[0]!["items"]!.AsArray();
        Assert.Equal(rows.Select(r => (r.Slot, r.Item)), stored.Select(e => ((long)e!["slot_id"]!, (long)e["item_id"]!)));  // every entry, in the order sent
        Assert.Equal(304L, (long)stored[^1]!["item_guid"]!);

        state.NoteLaunch(OWNER, Encoding.ASCII.GetBytes($"start=100&reserve=2&loadout_id={id}"));
        var slotOf = state.Inventory(OWNER).ToDictionary(i => long.Parse(i!["guid"]!.ToString()), i => long.Parse(i!["slot"]!.ToString()));  // the inventory sends its guids as text
        Assert.Equal(rows.Select(r => (r.Guid, r.Slot)), rows.Select(r => (r.Guid, slotOf[r.Guid])));
    }

    [Fact]
    public async Task TestEverySaveIsOneLogLineWithItsOutcomeAndSlotGroups()
    {
        state.GrantItems(OWNER, 811);
        var id = Ids(OWNER)[0];
        var many = string.Join(", ", Enumerable.Repeat("""{"slot_id": 3, "item_id": 5}""", 201));
        (string Body, long Loadout, string Outcome, string Counts)[] cases =
        [
            ("""{"name": "ok", "color": 1, "items": [{"slot_id": 3, "item_id": 5}, {"slot_id": 35, "item_id": 5}, {"slot_id": 11, "item_id": 5}, {"slot_id": 32, "item_id": 5}, {"slot_id": 24, "item_id": 5}]}""", id,
             "200", Counts(5, weapons: 1, gear: 1, backpack: 1, dog: 1)),
            ("""{"name": "ok", "color": 1, "items": [{"slot_id": 3, "item_id": 5}]}""", 99999, "404", Counts(1, weapons: 1)),
            ("""{"name": "x", "color": 1, "items": [{"slot_id": 3, "item_id": 5}]}""", id, "400 name", Counts(1, weapons: 1)),
            ("""{"name": "ok", "color": 12, "items": [{"slot_id": 18, "item_id": 5}]}""", id, "400 colour", Counts(1, clothing: 1)),
            ("""{"name": "ok", "color": 1, "items": {}}""", id, "400 items count", Counts(0)),
            ($$"""{"name": "ok", "color": 1, "items": [{{many}}]}""", id, "400 items count", Counts(201, weapons: 201)),
            ("""{"name": "ok", "color": 1, "items": [{"slot_id": 12, "item_id": 0}]}""", id, "200", Counts(1, gear: 1)),
            ("""{"name": "ok", "color": 1, "items": [{"slot_id": 23, "item_id": 5}, {"slot_id": 0, "item_id": 5}]}""", id, "200", Counts(2) + " skipped 2 (slot 23: slot, slot 0: slot)"),
            ("""{"name": "ok", "color": 1, "items": [{"slot_id": 18, "item_id": -1}, {"slot_id": 3}, {"slot_id": 5, "item_id": "2"}]}""", id, "200",
             Counts(3, weapons: 1, scopes: 1, clothing: 1) + " skipped 3 (slot 18: item_id, slot 3: item_id, slot 5: item_id)"),
            ("""{"name": "ok", "color": 1, "items": [{"slot_id": 29, "item_id": 700, "item_guid": "x"}, 5]}""", id, "200", Counts(2, dog: 1) + " skipped 2 (slot 29: item_guid, item)"),
            ("not json", id, "400 body", Counts(0)),
        ];
        foreach (var (body, loadout, outcome, counts) in cases)
        {
            var line = await Logged(() => { state.SaveLoadout(OWNER, loadout, Encoding.UTF8.GetBytes(body)); return Task.CompletedTask; });
            Assert.Equal($"loadout save: account {OWNER} loadout {loadout} {outcome} {counts}", line);
        }
    }

    // ---- at a launch

    [Fact]
    public async Task TestALaunchPutsTheLoadoutOnTheItemSlots()
    {
        state.GrantItems(OWNER, 811, 2);
        var ids = Ids(OWNER);
        // two rifles and a third entry for a rifle the owner has not, the scope, the second dog by its guid, and an item in the backpack
        Assert.Equal(200, (await Call("PUT", V2, $"/game/user/loadout/{ids[0]}", owner, Items(
            """{"slot_id": 2, "item_id": 5}""", """{"slot_id": 3, "item_id": 5}""", """{"slot_id": 4, "item_id": 5}""", """{"slot_id": 5, "item_id": 2}""",
            """{"slot_id": 29, "item_id": 700, "item_guid": 304}""", """{"slot_id": 8, "item_id": 10}"""))).Status);
        Assert.Equal(200, (await Call("PUT", V2, $"/game/user/loadout/{ids[1]}", owner, Items("""{"slot_id": 4, "item_id": 5}"""))).Status);
        Eq("""{"100": 0, "200": 1, "301": 3, "302": 0, "303": 5, "304": 0, "305": 29, "306": 23, "307": 0}""", JsonNode.Parse(Slots()));

        var launch = await Launch(Api, "/v1/Launch/start", "application/x-www-form-urlencoded", $"start=100&loctype=LODGE&reserve=2&time=480&loadout_id={ids[0]}", owner);
        Assert.Equal(("state", 200), (launch.Source, launch.Status));
        // the entry for a third rifle is skipped; the placed item stays; the dog of the guid is on, the other one is off
        Eq("""{"100": 0, "200": 8, "301": 2, "302": 3, "303": 5, "304": 29, "305": 0, "306": 23, "307": 0, "310": 0, "311": 0}""", JsonNode.Parse(Slots()));  // 310 and 311: the launch's refill of the owner's ammunition

        // the current build's start of a session, the loadout id in its JSON body
        var session = await Launch(Web, "/v1/session/start_single_player?locale=en_US", "application/json",
            $$"""{"oauth_access_token": "{{owner}}", "time": 480, "loadout_id": {{ids[1]}}, "lodge_id": 101, "reserve": 2}""", owner);
        Assert.Equal(("state", 200), (session.Source, session.Status));
        Eq("""{"100": 0, "200": 0, "301": 4, "302": 0, "303": 0, "304": 0, "305": 0, "306": 23, "307": 0, "310": 0, "311": 0}""", JsonNode.Parse(Slots()));
    }

    [Fact]
    public void TestALaunchWithNoLoadoutOrOneThatIsNotTheAccountsChangesNothing()
    {
        state.GrantItems(OWNER, 811);
        state.GrantItems(VIEWER, 811);
        var theirs = Ids(VIEWER)[0];
        Assert.Equal(200, state.SaveLoadout(VIEWER, theirs, Encoding.UTF8.GetBytes(Items("""{"slot_id": 2, "item_id": 5}"""))).Status);
        var mine = Ids(OWNER)[0];
        Assert.Equal(200, state.SaveLoadout(OWNER, mine, Encoding.UTF8.GetBytes(Items("""{"slot_id": 2, "item_id": 5}"""))).Status);
        state.NoteLaunch(OWNER, "start=100&reserve=2"u8.ToArray());  // the first launch refills the owner's ammunition: its rows are in `before`
        var before = Slots();
        var viewerBefore = Slots(VIEWER);
        foreach (var form in new[] { "", "loadout_id=", "loadout_id=0", "loadout_id=abc", $"loadout_id={theirs}", $"loadout_id={mine + 1000}", "loadout_id=99999999999999999999", "loadout_id=-1" })
        {
            state.NoteLaunch(OWNER, Encoding.ASCII.GetBytes("start=100&reserve=2&" + form));
            Assert.Equal(before, Slots());
        }
        state.NoteLaunch(OWNER, Encoding.ASCII.GetBytes($"start=100&reserve=2&loadout_id={mine}"));  // its own does
        Assert.NotEqual(before, Slots());
        Assert.Equal(viewerBefore, Slots(VIEWER));  // the viewer's items were never part of it
    }

    [Fact]
    public async Task TestATutorialLaunchDoesNotPutTheLoadoutOn()
    {
        state.GrantItems(OWNER, 811);
        var id = Ids(OWNER)[0];
        Assert.Equal(200, (await Call("PUT", V2, $"/game/user/loadout/{id}", owner, Items("""{"slot_id": 2, "item_id": 5}"""))).Status);
        var before = Slots();
        var started = await Launch(Web, "/v1/session/start_tutorial?locale=en_US", "application/json", $$"""{"oauth_access_token": "{{owner}}", "tutorial_id": 0, "loadout_id": {{id}}}""", owner);
        Assert.Equal(("state", 200), (started.Source, started.Status));
        Assert.Equal(before, Slots());
    }

    [Fact]
    public void TestARestoredEntryOfAPlacedItemsSlotOrBelowOneIsSkipped()
    {
        state.GrantItems(OWNER, 811);
        var id = Ids(OWNER)[0];
        using (var con = state.Store.Open(OWNER))  // a restore keeps the entries as they were saved
            con.Exec("UPDATE loadouts SET entries = ? WHERE account_id = $a AND id = ?",
                     """[{"slot_id": 23, "item_id": 5}, {"slot_id": 0, "item_id": 5}, {"slot_id": -2, "item_id": 5}, {"slot_id": 4, "item_id": 5}]""", id);
        state.NoteLaunch(OWNER, Encoding.ASCII.GetBytes($"start=100&reserve=2&loadout_id={id}"));
        Eq("""{"100": 0, "200": 0, "301": 4, "302": 0, "303": 0, "304": 0, "305": 0, "306": 23, "307": 0, "309": 0, "310": 0}""", JsonNode.Parse(Slots()));  // only the placed item is in slot 23; 309 and 310 are the refilled ammunition
    }

    [Fact]
    public void TestAnEntryWithNoFreeItemIsSkipped()
    {
        state.GrantItems(OWNER, 811);
        var id = Ids(OWNER)[0];
        // a rifle that is not owned, a dog of a guid the owner has not, a dog of a guid of another item, and the only scope twice
        Assert.Equal(200, state.SaveLoadout(OWNER, id, Encoding.UTF8.GetBytes(Items(
            """{"slot_id": 2, "item_id": 404}""", """{"slot_id": 29, "item_id": 700, "item_guid": 999}""", """{"slot_id": 30, "item_id": 700, "item_guid": 303}""",
            """{"slot_id": 5, "item_id": 2}""", """{"slot_id": 6, "item_id": 2}"""))).Status);
        state.NoteLaunch(OWNER, Encoding.ASCII.GetBytes($"start=100&reserve=2&loadout_id={id}"));
        Eq("""{"100": 0, "200": 0, "301": 0, "302": 0, "303": 5, "304": 0, "305": 0, "306": 23, "307": 0, "309": 0, "310": 0}""", JsonNode.Parse(Slots()));
    }

    [Fact]
    public void TestUnlimitedAmmunitionFillsSeveralSlotsFromOneRow()
    {
        state.GrantItems(OWNER, 811);
        var id = Ids(OWNER)[0];
        var entries = new[] { """{"slot_id": 8, "item_id": 15}""", """{"slot_id": 9, "item_id": 15}""", """{"slot_id": 10, "item_id": 15}""", """{"slot_id": 3, "item_id": 5}""", """{"slot_id": 4, "item_id": 5}""", """{"slot_id": 6, "item_id": 5}""" };
        Assert.Equal(200, state.SaveLoadout(OWNER, id, Encoding.UTF8.GetBytes(Items(entries))).Status);
        var form = Encoding.ASCII.GetBytes($"start=100&reserve=2&loadout_id={id}");
        long[] Ammo(State s) => [.. s.Inventory(OWNER).Where(i => (long)i!["item_id"]! == 15).Select(i => (long)i!["slot"]!).Order()];

        state.NoteLaunch(OWNER, form);
        Assert.Equal([8L], Ammo(state));  // one row: the first slot has it, the others find none

        var connect = Fixtures.CONNECT;
        connect["inventory"]!["active_services"] = O("""{"UNLIMITED_AMMO": 4102444800}""");
        var unlimited = Start(connect);
        unlimited.NoteLaunch(OWNER, form);
        Assert.Equal([8L, 9, 10], Ammo(unlimited));  // cloned for the other two slots; a rifle is not an ammunition
        Assert.Equal(2, unlimited.Inventory(OWNER).Count(i => (long)i!["item_id"]! == 5 && (long)i["slot"]! > 0));
    }

    [Theory]  // #2344: the boxes are guid 901 (0 rounds) and 902 (a full one), both of item 15 in the lodge
    [InlineData("\"item_id\": 15", false, 902)]                      // no box named: the lowest number has no rounds
    [InlineData("\"item_id\": 15, \"item_guid\": 901", false, 902)]   // the empty box named
    [InlineData("\"item_id\": 15", true, 901)]                        // unlimited ammunition: as before
    public void TestALaunchTakesABoxWithRoundsBeforeAnEmptyOne(string entry, bool unlimited, long taken)
    {
        Assert.Equal([taken], LaunchWithBoxes(unlimited, [(901, 0), (902, 20)], $$"""{"slot_id": 8, {{entry}}}"""));
    }

    [Theory]  // free ammunition (item 10, three boxes of 10): the refill after the loadout only tops up the total, so it must not leave the empty box in the slot, nor fill another box first
    [InlineData(10, 10, 10, 902)]
    [InlineData(9, 10, 10, 902)]
    [InlineData(0, 3, 10, 903)]
    public void TestALaunchPassesOverAnEmptyBoxOfFreeAmmunition(long second, long third, long fourth, long taken)
    {
        WithFreeAmmo();
        var id = SetLoadout([(901, 0), (902, second), (903, third), (904, fourth)], 10, """{"slot_id": 8, "item_id": 10}""");
        state.NoteLaunch(OWNER, Encoding.ASCII.GetBytes($"start=100&reserve=2&loadout_id={id}"));
        using var con = state.Store.Open(OWNER);
        var row = con.Rows("SELECT guid, units FROM items WHERE account_id = $a AND slot = 8").Single();
        Assert.Equal((taken, 10L), ((long)row[0], (long)row[1]));
    }

    const string SlotEntry = """{"slot_id": 8, "item_id": 15}""", BackpackEntry = """{"slot_id": 1, "item_id": 15}""";

    [Theory]  // the backpack entry must not keep the full box from the weapon, whichever comes first
    [InlineData(true)]
    [InlineData(false)]
    public void TestTheAmmunitionSlotGetsTheBoxWithRoundsBeforeTheBackpack(bool backpackFirst)
    {
        var entries = backpackFirst ? $"{BackpackEntry}, {SlotEntry}" : $"{SlotEntry}, {BackpackEntry}";
        Assert.Equal([901L, 902], LaunchWithBoxes(false, [(901, 0), (902, 20)], entries));
        using var con = state.Store.Open(OWNER);
        Assert.Equal(8L, (long)con.Scalar("SELECT slot FROM items WHERE account_id = $a AND guid = 902")!);
        Assert.Equal(1L, (long)con.Scalar("SELECT slot FROM items WHERE account_id = $a AND guid = 901")!);
    }

    [Theory]  // free ammunition: the refill fills the ammunition slot, then the rest the hunter carries, then the lodge
    [InlineData(true)]
    [InlineData(false)]
    public void TestTheRefillFillsTheCarriedBoxesBeforeTheLodge(bool backpackFirst)
    {
        WithFreeAmmo();
        const string slot = """{"slot_id": 8, "item_id": 10, "item_guid": 903}""", backpack = """{"slot_id": 1, "item_id": 10, "item_guid": 902}""";
        var id = SetLoadout([(901, 0), (902, 3), (903, 2), (904, 10)], 10, backpackFirst ? $"{backpack}, {slot}" : $"{slot}, {backpack}");
        state.NoteLaunch(OWNER, Encoding.ASCII.GetBytes($"start=100&reserve=2&loadout_id={id}"));
        using var con = state.Store.Open(OWNER);
        Assert.Equal([(901L, 0L), (902, 10), (903, 10), (904, 10)], con.Rows("SELECT guid, units FROM items WHERE account_id = $a AND item_id = 10 ORDER BY guid").Select(r => ((long)r[0], (long)r[1])));
    }

    [Fact]
    public void TestAStaleEntryLeavesTheBoxWithRoundsToTheEntryThatNamesNone()
    {
        Assert.Equal([902L], LaunchWithBoxes(false, [(901, 0), (902, 20)], """{"slot_id": 30, "item_id": 15, "item_guid": 999}, {"slot_id": 29, "item_id": 15}"""));
        using var con = state.Store.Open(OWNER);
        Assert.Equal(29L, (long)con.Scalar("SELECT slot FROM items WHERE account_id = $a AND guid = 902")!);
    }

    [Fact]
    public void TestAnEntryWithoutABoxLeavesTheFullBoxAnotherEntryNames() =>
        Assert.Equal([901L, 902], LaunchWithBoxes(false, [(901, 0), (902, 20)],
            """{"slot_id": 29, "item_id": 15}, {"slot_id": 30, "item_id": 15, "item_guid": 902}"""));

    [Fact]
    public void TestAnEntryThatNamesAVanishedBoxTakesOneWithRounds() =>
        Assert.Equal([902L], LaunchWithBoxes(false, [(901, 0), (902, 20)], """{"slot_id": 8, "item_id": 15, "item_guid": 999}"""));

    [Fact]
    public void TestAnEmptyBoxIsTakenWhenItIsTheOnlyOne() =>
        Assert.Equal([901L], LaunchWithBoxes(false, [(901, 0)], """{"slot_id": 8, "item_id": 15}"""));

    [Fact]
    public void TestAnEntryThatNamesAnEmptyBoxLeavesTheFullBoxAnotherEntryNames() =>
        Assert.Equal([901L, 902], LaunchWithBoxes(false, [(901, 0), (902, 20)],
            """{"slot_id": 29, "item_id": 15, "item_guid": 901}, {"slot_id": 30, "item_id": 15, "item_guid": 902}"""));

    /// <summary>A State whose catalogue has the free ammunition item 10 (boxes of 10), and a loadout for the owner.</summary>
    void WithFreeAmmo()
    {
        var app = Catalogue();
        app["items"]!.AsArray().Add(O("""
            {"id": 10, "name": "Test Free Ammo", "description": "", "define": "TEST_ITEM_10", "type": 2, "group": 1, "cat": 3, "client_type": 1, "image": "x",
             "variationname": null, "units": {"count": 10}, "fit": {}, "inventory": {"slots": [0, 1, 8], "capacity": 0, "weight": 1}}
            """));
        state = new(Db, Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false);
        state.GrantItems(OWNER, 811, 1);
    }

    /// <summary>The owner's only boxes of the item become these, and his first loadout these entries; the loadout's id.</summary>
    long SetLoadout((long Guid, long Units)[] boxes, long item, string entries)
    {
        var id = Ids(OWNER)[0];
        using var con = state.Store.Open(OWNER);
        con.Exec("DELETE FROM items WHERE account_id = $a AND item_id = ?", item);
        foreach (var (guid, units) in boxes)
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, ?, ?, 0, '{}', ?)", guid, item, units);
        con.Exec("UPDATE loadouts SET entries = ? WHERE account_id = $a AND id = ?", $"[{entries}]", id);
        return id;
    }

    /// <summary>Give the owner these boxes of item 15 and no other, launch with a loadout of these entries; the boxes that left the lodge, by number.</summary>
    List<long> LaunchWithBoxes(bool unlimited, (long Guid, long Units)[] boxes, string entries)
    {
        state.GrantItems(OWNER, 811, 1);
        var id = SetLoadout(boxes, 15, entries);
        Start(unlimitedAmmo: unlimited).NoteLaunch(OWNER, Encoding.ASCII.GetBytes($"start=100&reserve=2&loadout_id={id}"));
        using var check = state.Store.Open(OWNER);
        return [.. check.Rows("SELECT guid FROM items WHERE account_id = $a AND item_id = 15 AND slot <> 0 ORDER BY guid").Select(r => (long)r[0])];
    }

    [Fact]
    public void TestTheUnlimitedAmmoSettingAloneClonesTheAmmunitionForTheOtherSlots()
    {
        state.GrantItems(OWNER, 811);
        var id = Ids(OWNER)[0];
        Assert.Equal(200, state.SaveLoadout(OWNER, id, Encoding.UTF8.GetBytes(Items(
            """{"slot_id": 8, "item_id": 15}""", """{"slot_id": 9, "item_id": 15}""", """{"slot_id": 10, "item_id": 15}"""))).Status);
        Start(unlimitedAmmo: true).NoteLaunch(OWNER, Encoding.ASCII.GetBytes($"start=100&reserve=2&loadout_id={id}"));
        Assert.Equal([8L, 9, 10], state.Inventory(OWNER).Where(i => (long)i!["item_id"]! == 15).Select(i => (long)i!["slot"]!).Order());
    }

    // ---- purchases

    [Fact]
    public void TestAPurchaseOfTheLoadoutItemOrItsBundleAddsOneLoadoutPerUnit()
    {
        Eq("""{"price": 20.0, "success": true}""", Reply(state.BuyReply(OWNER, "item_id=811&amount=2&wallet=GOLD"u8.ToArray())));
        Assert.Equal(["owner's Loadout #1", "owner's Loadout #2"], Names());
        Assert.NotNull(state.WebBuy(OWNER, 293, true, 1));
        Assert.Equal(5, Names().Count);
        Assert.Equal("owner's Loadout #5", Names()[^1]);
        Eq("137.0", state.Wallet(OWNER)["em"]);  // 182 - 20 - 25
        Assert.Equal(5, state.Inventory(OWNER).Count(i => (long)i!["item_id"]! == 811));  // a loadout for each unit owned

        // what is refused creates nothing
        Eq("""{"success": false}""", Reply(state.BuyReply(OWNER, "item_id=811&amount=100&wallet=GOLD"u8.ToArray())));
        Assert.Null(state.WebBuy(OWNER, 293, true, 2));
        Assert.Equal(5, Names().Count);
        Assert.Empty(Names(VIEWER));
        state.GrantItems(VIEWER, 811);
        Assert.Equal(["viewer's Loadout #1"], Names(VIEWER));
    }

    List<string> Names(long account = OWNER)
    {
        using var con = state.Store.Open(account);
        return [.. con.Rows("SELECT name FROM loadouts WHERE account_id = $a ORDER BY id").Select(r => (string)r[0])];
    }
}

/// <summary>Every unit of the loadout item an account owns has a loadout, whatever way its profile came (#1402): a zip of its own backup, a public zip, an archive claim and the fill of a claim over a restored backup,
/// and the start-up step for the accounts a public restore left short. Saved loadouts and accounts with more loadouts than units are never touched.</summary>
public class LoadoutRestoreTests : StateTestBase
{
    const long Player = 2000000001;

    public LoadoutRestoreTests() => state = new State(Db, Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, LoadoutTests.Catalogue(), LOCALE, TEXTURES, offline: false);

    /// <summary>The inventory reply of `units` copies of the loadout item.</summary>
    static string Inventory(int units) =>
        $$"""{"811":[{{string.Join(",", Enumerable.Range(0, units).Select(i => $$"""{"id":{{9800 + i}},"slot":0,"units":null,"metadata":{},"location":null}"""))}}]}""";

    static string Saved(params string[] names) =>
        $"[{string.Join(",", names.Select((n, i) => $$"""{"name":"{{n}}","color":{{i + 3}},"items":[{"slot_id":3,"item_id":5}],"id":{{500 + i}}}"""))}]";

    /// <summary>The account's loadouts as `name/color/number of items`, ascending by id.</summary>
    string[] Loadouts(long account)
    {
        using var con = state.Store.Open(account);
        return [.. con.Rows("SELECT name, color, json_array_length(entries) FROM loadouts WHERE account_id = $a ORDER BY id").Select(r => $"{r[0]}/{r[1]}/{r[2]}")];
    }

    TestZip Own(int units, string? saved = null)
    {
        var zip = TestZip.Own().Replace("Inventory_dict.json", Inventory(units));
        return saved is null ? zip : zip.Reply("game_user_loadout.json", "/game/user/loadout", saved);
    }

    int zips;

    string[] Import(TestZip zip, long account = 1001)
    {
        Restorer.Import(state, zip.Write(tmp, $"backup{zips++}.zip"), null, tmp);
        return Loadouts(account);
    }

    [Fact]
    public void TestABackupWithFewerLoadoutsThanUnitsGetsTheMissingOnesEmptyAndKeepsTheSavedOne() =>
        Assert.Equal(["Mine/3/1", "sample's Loadout #2/0/0", "sample's Loadout #3/0/0"], Import(Own(3, Saved("Mine"))));

    [Fact]
    public void TestABackupWithUnitsAndNoLoadoutAtAllGetsOneEmptyLoadoutPerUnit() =>
        Assert.Equal(["sample's Loadout #1/0/0", "sample's Loadout #2/0/0"], Import(Own(2)));

    [Fact]
    public void TestABackupWithMoreLoadoutsThanUnitsOrNoUnitKeepsThemAllAndAddsNone()
    {
        Assert.Equal(["A/3/1", "B/4/1", "C/5/1"], Import(Own(1, Saved("A", "B", "C"))));
        Assert.Equal(["A/3/1", "B/4/1"], Import(Own(0, Saved("A", "B"))));  // the same account again: a restore replaces its loadouts
    }

    [Fact]
    public void TestAPublicZipGetsAnEmptyLoadoutForEachUnit() =>
        Assert.Equal(["user-1001's Loadout #1/0/0", "user-1001's Loadout #2/0/0"], Import(TestZip.Public().Replace("Inventory_dict.json", Inventory(2))));

    [Fact]
    public void TestARestoreAgainDoesNotAddLoadoutsTwice()
    {
        var zip = Own(2);
        Assert.Equal(Import(zip), Import(zip));
    }

    void MakeArchive(string inventory)
    {
        using var con = new SqliteConnection($"Data Source={Path.Combine(tmp, "archive.db")};Pooling=False");
        con.Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT); INSERT INTO meta VALUES ('format', '1');"
            + "CREATE TABLE player(uid INTEGER PRIMARY KEY, handle TEXT NOT NULL, hostname TEXT NOT NULL, hunterscore INTEGER NOT NULL);"
            + "CREATE UNIQUE INDEX player_hostname ON player(hostname);"
            + "CREATE TABLE reply(uid INTEGER NOT NULL, path TEXT NOT NULL, endpoint TEXT NOT NULL, params TEXT NOT NULL, status INTEGER NOT NULL, body BLOB NOT NULL, PRIMARY KEY(uid, path));"
            + "INSERT INTO player VALUES (3001, 'Alpha', 'alpha', 500);"
            + "INSERT INTO reply VALUES (3001, 'Public_user_getByHostname__hostname=Alpha.json', '/v1/Public_user/getByHostname', '{\"hostname\":\"Alpha\"}', 200, CAST('{\"id\":3001,\"handle\":\"Alpha\",\"hostname\":\"alpha\",\"hunterscore\":500}' AS BLOB));"
            + "INSERT INTO reply VALUES (3001, 'Inventory_dict__user_id=3001.json', '/v1/Inventory/dict', '{\"user_id\":\"3001\"}', 200, CAST($inventory AS BLOB));";
        cmd.Parameters.AddWithValue("$inventory", Encoding.UTF8.GetBytes(inventory));
        cmd.ExecuteNonQuery();
    }

    Claims Claims()
    {
        state.CreateAccount(Player, "player", "76561190000001000");
        return new(state, new Archive(Path.Combine(tmp, "archive.db")), tmp) { Alert = _ => { } };
    }

    [Fact]
    public void TestAnArchiveClaimGetsAnEmptyLoadoutForEachUnit()
    {
        MakeArchive(Inventory(2));
        Assert.Equal("restored", Claims().Claim(Player, "alpha", useOldName: true, confirmOverwrite: false).Kind);
        Assert.Equal(["Alpha's Loadout #1/0/0", "Alpha's Loadout #2/0/0"], Loadouts(Player));
    }

    [Fact]
    public void TestTheFillOfAClaimOverARestoredBackupAddsTheMissingLoadoutsAndKeepsTheBackupsOwn()
    {
        MakeArchive(Inventory(0));
        var claims = Claims();
        using (var con = state.Store.Open(Player))
        {
            con.Begin();  // the account's own backup: two units of the loadout item and one saved loadout
            PlayerRows.ClearModel(con);
            PlayerRows.AddItem(con, 7001, 811, 0, null, []);
            PlayerRows.AddItem(con, 7002, 811, 0, null, []);
            con.Exec("INSERT INTO loadouts (account_id, name, color, entries) VALUES ($a, 'mine', 3, '[{\"slot_id\":3,\"item_id\":5}]')");
            PlayerRows.AddAudit(con, new string('b', 64), "my-account", "restored: 2");
            con.Commit();
        }
        Assert.Equal("restored", claims.Claim(Player, "alpha", useOldName: true, confirmOverwrite: false).Kind);
        Assert.Equal(["mine/3/1", "player's Loadout #2/0/0"], Loadouts(Player));
    }

    /// <summary>The database as the live one was: accounts that own units of the loadout item and the restore that left them no loadout row, one with all its loadouts, one with more loadouts than units.</summary>
    [Fact]
    public void TestTheFirstStartAddsTheMissingRowsOnceAndLeavesEveryOtherLoadoutAlone()
    {
        var file = Path.Combine(tmp, "live.db");
        List<string> saved;  // every column of the saved loadouts, before the first start
        using (var con = new Store(file).Open())
        {
            con.Begin();
            foreach (var (id, units, loadouts) in new[] { (1L, 1, 0), (2L, 2, 0), (3L, 2, 2), (4L, 0, 3), (5L, 3, 1) })
            {
                con.Exec("INSERT INTO accounts (id, steam_id64, handle, created_ts, account) VALUES (?, ?, ?, 0, '{}')", id, "7656119000000000" + id, "h" + id);
                for (var u = 0; u < units; u++)
                    con.Sharing(id).Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata) VALUES ($a, ?, 811, 0, '{}')", id * 10 + u);
                for (var l = 0; l < loadouts; l++)
                    con.Sharing(id).Exec("INSERT INTO loadouts (account_id, name, color, entries) VALUES ($a, ?, 4, '[{\"slot_id\":3,\"item_id\":5}]')", $"saved {id}.{l}");
            }
            con.Exec("DELETE FROM schema_marks WHERE version = 1402");  // a database that never ran the step
            saved = [.. Enumerable.Range(1, 5).SelectMany(id => con.Sharing(id).Rows("SELECT * FROM loadouts WHERE account_id = $a ORDER BY id").Select(r => string.Join("|", r)))];
            con.Commit();
        }
        string Rows()
        {
            using var con = new Store(file).Open();
            return string.Join(";", Enumerable.Range(1, 5).SelectMany(id => con.Sharing(id).Rows("SELECT * FROM loadouts WHERE account_id = $a ORDER BY id").Select(r => string.Join("|", r))));
        }
        string first = "";
        var lines = ConsoleLines(() => first = Rows());
        Assert.Equal("loadouts: 5 empty loadouts added for 3 accounts that own more loadout slots than loadouts", Assert.Single(lines, l => l.StartsWith("loadouts:")));
        Assert.Equal(["1:1", "2:2", "3:2", "4:3", "5:3"], first.Split(';').GroupBy(r => r.Split('|')[1]).Select(g => $"{g.Key}:{g.Count()}"));
        Assert.Equal(saved, first.Split(';').Where(saved.Contains));  // every saved row is there, in every column as before
        Assert.Equal(5, first.Split(';').Length - saved.Count);
        Assert.Contains("|2|h2's Loadout #1|0|[]", first);
        Assert.Contains("|5|h5's Loadout #2|0|[]", first);
        Assert.Contains("|5|h5's Loadout #3|0|[]", first);
        string second = "";
        Assert.DoesNotContain(ConsoleLines(() => second = Rows(), mayBeEmpty: true), l => l.StartsWith("loadouts:"));  // the second start adds none
        Assert.Equal(first, second);
    }
}
