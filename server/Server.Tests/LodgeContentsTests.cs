using System.IO.Compression;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The lodges of a section save (`lodge_contents`): restored as the account's own rows, and filled afterwards for an account that restored one before it was read.</summary>
public class LodgeContentsTests : StateTestBase
{
    const string Mounted = """{"slot_id": 1, "trophy_id": 9, "trophy_details": {"species": 5, "score": 200.5, "gender": 1}}""";
    const string Contents = """{"61": {"id": 61, "lodge_type_id": 780, "animal_slots": [""" + Mounted + """, {"slot_id": 2}], "weapon_slots": [{"slot_id": 1, "weapon_id": 3}]}, "62": {"id": 62, "lodge_type_id": 790, "animal_slots": [""" + Mounted + """]}}""";

    public LodgeContentsTests()
    {
        var app = APP;  // item 7010 is the rustic lodge layout's gun rack
        app["items"]!.AsArray().Add(O("""
            {"id": 7010, "name": "Rustic Gun Rack", "description": "", "define": "TROPHY_LODGE_RUSTIC_GUNRACK", "type": 40, "group": 19, "cat": 19, "client_type": 4,
             "image": "x", "variationname": null, "units": null, "fit": {}, "inventory": {"slots": [0], "capacity": 0, "weight": 0},
             "price": 50, "silver_price": 100, "notbuyable": 0, "ownMultiple": false, "subcat": {"id": 95}, "hidden": 0}
            """));
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false);
    }

    [Fact]
    public void ARestoredLodgeThatHeldAGunRackKeepsItsWeaponsAndTheGameIsToldToDrawThemOnceTheRackIsOwned()  // #1155: the saved flag is not what the game is sent
    {
        const string rack = """{"61": {"id": 61, "lodge_type_id": 780, "lodge_engine_id": 3, "weapon_slots_unlocked": false, "animal_slots": [], "weapon_slots": [{"slot_id": 500, "weapon_id": 41, "rotation": 0}, {"slot_id": 525, "weapon_id": 42, "rotation": 0}]}}""";
        var uploads = new Uploads(state, tmp) { MinFreeBytes = 0 };
        var player = state.Store.NextServerId();
        state.CreateAccount(player, "player", "76561190000000001");
        using (var con = state.Store.Open(player)) PlayerRows.AddAudit(con, "archive:1001", "public", "claim");
        var id = uploads.Start(player)!;
        uploads.Part(player, id, 0, new MemoryStream(File.ReadAllBytes(Save(rack)))).GetAwaiter().GetResult();
        Assert.Equal("review", uploads.Finish(player, id).GetAwaiter().GetResult().Kind);
        long row;
        using (var con = state.Store.Open(player)) row = (long)con.Scalar("SELECT MAX(id) FROM uploads WHERE account_id = $a")!;
        Assert.Equal("restored", uploads.Approve(row).Kind);

        using (var con = state.Store.Open(player))
            foreach (var weapon in new[] { 41, 42 })
                PlayerRows.AddItem(con, 9000 + weapon, weapon, 0, null, []);
        var lodge = Reply(state.LodgeReply(player, 61)!);
        Assert.Equal([41L, 42L], lodge["weapon_slots"]!.AsArray().Select(w => (long)w!["weapon_id"]!));
        Assert.False((bool)lodge["weapon_slots_unlocked"]!);  // no rack in the inventory yet
        using (var con = state.Store.Open(player))
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 70, 7010, 0, '{}', NULL)");
        lodge = Reply(state.LodgeReply(player, 61)!);
        Assert.True((bool)lodge["weapon_slots_unlocked"]!);
        Assert.Equal(2, lodge["weapon_slots"]!.AsArray().Count);
    }

    string Save(string contents = Contents)
    {
        var path = Path.Combine(tmp, "section-save.zip");
        using var z = ZipFile.Open(path, ZipArchiveMode.Create);
        void Put(string name, string body) { using var w = new StreamWriter(z.CreateEntry("tool_public_sample/" + name).Open()); w.Write(body); }
        Put("json_profile.json", """{"id":1001,"handle":"Sample","hostname":"sample","hunterscore":1}""");
        Put("json_trophies.json", """{"total":1,"trophies":[{"id":99,"trophy_id":3,"ts":1600000000}]}""");
        Put("json_expeditions.json", """{"has_more":false,"expeditions":[{"id":9100,"kills":1,"start_ts":1700000100}]}""");
        Put("json_hunt_details.json", """{"9100":{"stats":null,"kills":[],"expedition":{"id":9100,"reserve":2}}}""");
        Put("json_gallery.json", """{"total":0,"photos":[]}""");
        Put("json_v2_lodges.json", """[{"id":61,"lodge_type_id":780,"name":"Lodge"},{"id":62,"lodge_type_id":790,"name":"Cabin"}]""");
        Put("json_lodge_contents.json", contents);
        return path;
    }

    long Rows(long account, string table, string source)
    {
        using var con = state.Store.Open(account);
        return (long)con.Scalar($"SELECT COUNT(*) FROM {table} WHERE account_id = $a AND source = ?", source)!;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASectionSaveRestoresItsLodgesAsTheAccountsOwnRowsAndKeepsTheMountedAnimals(bool onAClaim)  // a claim's account takes the save as a merge
    {
        var uploads = new Uploads(state, tmp) { MinFreeBytes = 0 };
        var player = state.Store.NextServerId();
        state.CreateAccount(player, "player", "76561190000000001");
        if (onAClaim)
            using (var con = state.Store.Open(player)) PlayerRows.AddAudit(con, "archive:1001", "public", "claim");
        var account = onAClaim ? player : 1001;
        var id = uploads.Start(player)!;
        uploads.Part(player, id, 0, new MemoryStream(File.ReadAllBytes(Save()))).GetAwaiter().GetResult();
        Assert.Equal("review", uploads.Finish(player, id).GetAwaiter().GetResult().Kind);
        long row;
        using (var con = state.Store.Open(player)) row = (long)con.Scalar("SELECT MAX(id) FROM uploads WHERE account_id = $a")!;
        Assert.Equal("restored", uploads.Approve(row).Kind);

        Assert.Equal([2L, 2L], [Rows(account, "lodges", "/game/user/lodges"), Rows(account, "lodges", "/game/user/lodge")]);
        using (var con = state.Store.Open(account))
            PlayerRows.AddItem(con, 9003, 3, 0, null, []);  // the racked weapon: the reply leaves out one the account has no item of
        var lodge = Reply(state.LodgeReply(account, 61)!);  // the account's own row: `GET /game/user/<uid>/lodges/<id>` answers it, no recording is asked
        Assert.Equal(9L, (long)lodge["animal_slots"]![0]!["trophy_id"]!);
        Assert.Equal(3L, (long)lodge["weapon_slots"]![0]!["weapon_id"]!);
        Assert.NotNull(state.LodgeReply(account, 62));
        Assert.Null(state.LodgeReply(account, 63));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARestoredLodgeStoresOnlyTheTrophyIdsTheGameCanReadAsANewLodgeAndInPlaceOfTheEmptyOne(bool replacesTheEmptyLodge)
    {
        const string odd = """{"61": {"id": 61, "lodge_type_id": 780, "animal_slots": [{"slot_id": 1, "trophy_id": {"a": 1}}, {"slot_id": 2, "trophy_id": "abc"}, {"slot_id": 3, "trophy_id": "123"}, {"slot_id": 4, "trophy_id": 4294967296}]}}""";
        var uploads = new Uploads(state, tmp) { MinFreeBytes = 0 };
        var player = state.Store.NextServerId();
        state.CreateAccount(player, "player", "76561190000000001");
        using (var con = state.Store.Open(player))
        {
            PlayerRows.AddAudit(con, "archive:1001", "public", "claim");  // a claim's account takes the save as a merge
            if (replacesTheEmptyLodge)  // the empty lodge the server gave for a lodge item of the type: the saved lodge takes its place
                foreach (var source in new[] { "/game/user/lodges", "/game/user/lodge" })
                    PlayerRows.AddLodge(con, source, "7", JsonNode.Parse("""{"id": 7, "lodge_type_id": 780, "animal_slots": [], "weapon_slots": []}"""));
        }
        var id = uploads.Start(player)!;
        uploads.Part(player, id, 0, new MemoryStream(File.ReadAllBytes(Save(odd)))).GetAwaiter().GetResult();
        Assert.Equal("review", uploads.Finish(player, id).GetAwaiter().GetResult().Kind);
        long row;
        using (var con = state.Store.Open(player)) row = (long)con.Scalar("SELECT MAX(id) FROM uploads WHERE account_id = $a")!;
        Assert.Equal("restored", uploads.Approve(row).Kind);

        using var stored = state.Store.Open(player);
        var lodge = JsonNode.Parse((string)stored.Scalar("SELECT node FROM lodges WHERE account_id = $a AND source = '/game/user/lodge' AND id = ?", replacesTheEmptyLodge ? "7" : "61")!)!;
        var slots = lodge["animal_slots"]!.AsArray();  // the stored row itself, not a reply
        Assert.Equal(4, slots.Count);
        Assert.Null(slots[0]!["trophy_id"]);
        Assert.Null(slots[1]!["trophy_id"]);
        Assert.Equal(123L, (long)slots[2]!["trophy_id"]!);
        Assert.Null(slots[3]!["trophy_id"]);
    }

    [Fact]
    public void TheBackfillFillsAListedLodgeFromTheSavedExtraWritesNothingOnADryRunAndAddsNothingTheSecondTime()
    {
        var account = state.Store.NextServerId();
        state.CreateAccount(account, "backfill");
        using (var con = state.Store.Open(account))
        {
            var saved = JsonNode.Parse(Contents)!.AsObject();
            saved["64"] = JsonNode.Parse("""{"id": 64, "animal_slots": [{"slot_id": 5}]}""");
            PlayerRows.SetExtra(con, "json_lodge_contents.json", saved);
            foreach (var lodge in new[] { 61, 62, 63, 64 })
                PlayerRows.AddLodge(con, "/game/user/lodges", lodge.ToString(), JsonNode.Parse($$"""{"id": {{lodge}}, "name": "listed"}"""));
            PlayerRows.AddLodge(con, "/game/user/lodge", "64", JsonNode.Parse("""{"id": 64, "name": "kept", "animal_slots": []}"""));  // a lodge that has contents is never touched
        }
        Assert.Null(state.LodgeReply(account, 61));

        var dry = state.BackfillLodgeContents(apply: false);
        Assert.Equal([$"account {account} lodge 61: would add, 3 slots", $"account {account} lodge 62: would add, 1 slots"], dry);
        Assert.Equal(1L, Rows(account, "lodges", "/game/user/lodge"));  // nothing written
        Assert.Null(state.LodgeReply(account, 61));

        Assert.Equal([$"account {account} lodge 61: added, 3 slots", $"account {account} lodge 62: added, 1 slots"], state.BackfillLodgeContents(apply: true));
        Assert.Equal(3L, Rows(account, "lodges", "/game/user/lodge"));
        Assert.Equal(9L, (long)Reply(state.LodgeReply(account, 61)!)["animal_slots"]![0]!["trophy_id"]!);
        Assert.Equal("kept", (string)Reply(state.LodgeReply(account, 64)!)["name"]!);
        Assert.Null(state.LodgeReply(account, 63));  // listed, but the save holds no contents for it

        Assert.Empty(state.BackfillLodgeContents(apply: true));  // idempotent
        Assert.Equal(3L, Rows(account, "lodges", "/game/user/lodge"));
    }

    [Fact]
    public void TheBackfillMakesTheBoardRowsOfAnAccountWithoutSavedBestsAgainOnlyWhenItWritesAndNotOnADryRun()
    {
        var account = state.Store.NextServerId();
        state.CreateAccount(account, "backfill");
        using (var con = state.Store.Open(account))
        {
            PlayerRows.SetExtra(con, "json_lodge_contents.json", JsonNode.Parse(Contents)!.AsObject());
            PlayerRows.AddLodge(con, "/game/user/lodges", "61", JsonNode.Parse("""{"id": 61, "name": "listed"}"""));  // no saved bests: the mounted animal of the lodge it gets is a candidate
        }
        long Best()
        {
            using var con = state.Store.Open();
            return (long)con.Scalar("SELECT COUNT(*) FROM bests WHERE account_id = ? AND season = 1 AND kind = 0 AND value = 200.5", account)!;
        }
        Assert.Equal(0L, Best());
        state.BackfillLodgeContents(apply: false);
        Assert.Equal(0L, Best());  // a dry run writes nothing, rows included
        state.BackfillLodgeContents(apply: true);
        Assert.Equal(1L, Best());  // the mounted animal (score 200.5) is on the boards now
    }
}
