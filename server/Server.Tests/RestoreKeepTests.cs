using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>#1473: a restore keeps the items the account bought in the store here (a bow 6101, a sight 6102, a stack 6103, a lamp 6104 that is limited to one, a lodge 780 that is limited to one, a bundle 21),
/// refunds the ones its limits or its lodges refuse, leaves the wallet alone, and `admin restore-repair` gives back what the restores before the change lost.
/// ME owns the start items 512 (guid 100) and 10 (guid 200) and has 182 em$ and 33 gm$; the zip's lodge is 61.</summary>
public partial class RestoreKeepTests : StateTestBase
{
    static JsonObject Item(int id, string name, string fields) => O($$"""
        {"id": {{id}}, "name": "{{name}}", "description": "", "define": "TEST_{{id}}", "type": 1, "group": 1, "cat": 7, "client_type": 99, "image": "x", "variationname": null, "fit": {},
         "inventory": {"slots": [0], "capacity": 0, "weight": 1}, "subcat": {"id": 0}, "hidden": 0, "notbuyable": 0, {{fields}}}
        """);

    /// <summary>The store items of these tests, added to a catalogue (`ownMultiple` false is a limit of one copy).</summary>
    internal static void AddStoreItems(JsonObject app)
    {
        var items = app["items"]!.AsArray();
        items.Add(Item(6101, "Test Bow", "\"price\": 100, \"silver_price\": 1700, \"ownMultiple\": false"));
        items.Add(Item(6102, "Test Sight", "\"price\": 10, \"silver_price\": 170, \"ownMultiple\": true"));
        items.Add(Item(6103, "Test Refill", "\"price\": 5, \"silver_price\": 85, \"ownMultiple\": true, \"units\": {\"count\": 25, \"name\": \"uses\"}"));
        items.Add(Item(6104, "Test Lamp", "\"price\": 20, \"silver_price\": 300, \"ownMultiple\": false"));
        items.Add(Item(6106, "Test Spare", "\"price\": 100, \"silver_price\": 1700, \"ownMultiple\": true"));
        items.Add(Item(744, "Test Taxidermy", "\"price\": 40, \"ownMultiple\": true"));
        var bolt = Item(6120, "Test Bolt", "\"price\": 10, \"silver_price\": 170, \"ownMultiple\": true, \"units\": {\"count\": 10, \"name\": \"rounds\"}");
        (bolt["type"], bolt["cat"], bolt["client_type"]) = (3, 3, 3);  // an ammunition, the real catalogue's types
        items.Add(bolt);
        items.Add(Item(6109, "Test Pack A", "\"price\": 30, \"ownMultiple\": true"));
        items.Add(Item(6110, "Test Pack B", "\"price\": 30, \"ownMultiple\": true"));
        items.Add(O("""
            {"id": 780, "name": "Rustic Lodge", "description": "", "define": "TROPHY_LODGE_RUSTIC", "type": 32, "group": 19, "cat": 13, "client_type": 32, "image": "x", "variationname": null, "units": null, "fit": {},
             "inventory": {"slots": [0], "capacity": 0, "weight": 0}, "price": 50, "silver_price": 100, "notbuyable": 0, "ownMultiple": false, "subcat": {"id": 87}, "hidden": 0}
            """));
        app["bundles"] = JsonNode.Parse("""[{"id": 21, "name": "Test Pack", "price": 60.0, "items": [6109, 6110]}, {"id": 22, "name": "Test Single", "price": 60.0, "items": [6104, 6107]}]""");
        items.Add(Item(6107, "Test Other", "\"price\": 10, \"ownMultiple\": true"));
    }

    public RestoreKeepTests()
    {
        var app = APP;
        AddStoreItems(app);
        app["items"]!.AsArray().Add(O("""
            {"id": 500, "name": "Test Ammo", "description": "", "define": "TEST_AMMO", "type": 3, "group": 1, "cat": 1, "client_type": 3, "image": "ammo", "variationname": null, "units": {"count": 50}, "fit": {},
             "inventory": {"slots": [0, 1], "capacity": 0, "weight": 10}}
            """));
        var missions = app["missions"] as JsonArray ?? [];
        app["missions"] = missions;
        foreach (var (mission, reward) in ((int, string)[])[(1201, "Test Sight"), (1301, "Test Refill")])  // event missions, for the generated histories
            missions.Add(O($$"""{"id": {{mission}}, "title": "Test {{mission}}", "dependencies": [], "rewards": [{"text": "{{reward}}"}], "objectives": [{"id": 0, "title": "Harvest a Test Deer"}]}"""));
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false);
        state.Give(ME, "em", 1000);
        state.Give(ME, "gm", 5000);
    }

    void Buy(long item, bool gms = false, int count = 1) => Assert.NotNull(state.WebBuy(ME, item, false, count, gms));

    /// <summary>A backup with a wallet of 5,000 em$ and 2,000 gm$ (nothing of the account's wallet is under it) and these extra copies (slot 0) and, as the one lodge, `lodge` (a JSON object, null: the default untyped lodge 61).</summary>
    string Zip(string inventory = "", string? lodge = null, bool wallet = true)
    {
        var zip = wallet ? TestZip.Own("\"ems\":5000.0,\"gms\":2000.0") : TestZip.Public();  // a public zip has no wallet: the account's stays
        if (inventory != "")
            zip.Replace("Inventory_dict.json", $$"""{"500":[{"id":9001,"slot":1,"units":3,"metadata":{},"location":null}], {{inventory}}}""");
        if (lodge is not null)
            zip.Replace("game_user_1001_lodges.json", $"[{lodge}]");
        return zip.Write(tmp);
    }

    static string Copy(long id, long guid, string units = "0") => $"\"{id}\":[{{\"id\":{guid},\"slot\":0,\"units\":{units},\"metadata\":{{}},\"location\":null}}]";

    List<(long Guid, long Item, long Slot, object Units)> Held(long account = ME)
    {
        using var con = state.Store.Open(account);
        return [.. con.Rows("SELECT guid, item_id, slot, units FROM items WHERE account_id = $a ORDER BY guid").Select(r => ((long)r[0], (long)r[1], (long)r[2], r[3]))];
    }

    long[] Owned(long item) => [.. Held().Where(i => i.Item == item).Select(i => i.Guid)];

    object? One(string sql, params object[] args)
    {
        using var con = state.Store.Open(ME);
        return con.Scalar(sql, args);
    }

    /// <summary>The rows of `purchases` as `guid currency paid restored`.</summary>
    string Marks(params long[] guids)
    {
        using var con = state.Store.Open(ME);
        return string.Join(", ", guids.Select(g => con.Rows("SELECT currency, paid, restored FROM purchases WHERE account_id = $a AND guid = ?", g) is [var r] ? $"{g} {r[0]} {r[1]} {r[2]}" : $"{g} none"));
    }

    string[] LodgeIds(long account = ME)
    {
        using var con = state.Store.Open(account);
        return [.. con.Rows("SELECT id FROM lodges WHERE account_id = $a AND source = ? ORDER BY CAST(id AS INTEGER)", State.LodgeList).Select(r => (string)r[0])];
    }

    /// <summary>The account's lodges of that type (a lodge counts once by id).</summary>
    long LodgesOfType(long type)
    {
        using var con = state.Store.Open(ME);
        return (long)con.Scalar("SELECT COUNT(DISTINCT id) FROM lodges WHERE account_id = $a AND json_extract(node, '$.lodge_type_id') = ?", type)!;
    }

    string Node(string id, string source = State.LodgeOne)
    {
        using var con = state.Store.Open(ME);
        return (string)con.Scalar("SELECT node FROM lodges WHERE account_id = $a AND source = ? AND id = ?", source, id)!;
    }

    /// <summary>The state again, with no limit on the lodge item 780.</summary>
    void AllowManyLodges() => ChangeCatalogue(app => app["items"]!.AsArray().First(i => (long)i!["id"]! == 780)!["ownMultiple"] = true);

    /// <summary>The state again, on the same database, with the store items changed.</summary>
    void ChangeCatalogue(Action<JsonObject> change)
    {
        var app = APP;
        AddStoreItems(app);
        change(app);
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false);
    }

    [Theory]
    [InlineData(null)]  // the lodge is kept
    [InlineData("""{"id": 61, "lodge_type_id": 780, "name": "Zip lodge", "animal_slots": [], "weapon_slots": []}""")]  // the restore brings a lodge of its type
    public void TestALodgeRowThatIsNullDoesNotStopARestore(string? restored)
    {
        Buy(780);  // lodge 10,000,000
        using (var con = state.Store.Open(ME))
            Assert.Equal(1, con.Exec("UPDATE lodges SET node = 'null' WHERE account_id = $a AND id = '10000000' AND source = ?", State.LodgeOne));

        Restorer.Import(state, Zip(lodge: restored), ME, tmp);

        Assert.Equal(restored is null, LodgeIds().Contains("10000000"));
    }

    [Theory]
    [InlineData(true)]  // an own backup
    [InlineData(false)]  // a public zip
    public void TestARestoreThatBringsALodgeItemWithoutItsLodgeThenRunAgainKeepsTheUsedLodge(bool wallet)
    {
        AllowManyLodges();
        Buy(780);  // lodge 10,000,000
        Assert.Equal(200, state.SaveLodge(ME, 10000000, """{"name": "mine", "animal_slots": [], "weapon_slots": []}"""u8.ToArray()));

        var zip = Zip(Copy(780, 9400), wallet: wallet);
        Restorer.Import(state, zip, ME, tmp);  // the zip's copy gets a new empty lodge
        Restorer.Import(state, zip, ME, tmp);

        Assert.Contains("10000000", LodgeIds());
        Assert.DoesNotContain("10000001", LodgeIds());
        Assert.Equal("mine", (string)JsonNode.Parse(Node("10000000"))!["name"]!);
    }

    const string Renamed = """{"name": "newer", "animal_slots": [], "weapon_slots": []}""";
    const string Zeros = """{"animal_slots": [{"slot_id": 1, "trophy_id": 0, "pose_id": 0}, {"slot_id": 2, "trophy_id": 0, "pose_id": 0}], "weapon_slots": [{"slot_id": 500, "weapon_id": 0, "rotation": 0}]}""";

    [Theory]
    [InlineData(true, Renamed, "10000000")]  // the fuller of two used lodges
    [InlineData(false, Renamed, "10000001")]  // alike: the newer
    [InlineData(false, null, "10000000")]  // a newer lodge nothing was done with
    [InlineData(false, Zeros, "10000000")]  // a slot holding 0 is empty
    public void TestWithOneCopyLeftTheMostUsedLodgeStays(bool olderHoldsATrophy, string? newer, string kept)
    {
        AllowManyLodges();
        Buy(780);  // lodge 10,000,000
        Buy(780);  // 10,000,001
        using (var con = state.Store.Open(ME))
        {
            con.Exec("INSERT INTO harvests (account_id, kill_id, body) VALUES ($a, 30, ?)", """{"species": 2, "score": 5, "taxidermized": true}""");
            con.Exec("DELETE FROM items WHERE account_id = $a AND guid = (SELECT MAX(guid) FROM items WHERE account_id = $a AND item_id = 780)");  // more lodges than copies
        }
        var trophy = olderHoldsATrophy ? """{"slot_id": 1, "trophy_id": 30, "pose_id": 0}""" : "";
        Assert.Equal(200, state.SaveLodge(ME, 10000000, System.Text.Encoding.UTF8.GetBytes($$"""{"name": "older", "animal_slots": [{{trophy}}], "weapon_slots": []}""")));
        if (newer is not null)
            Assert.Equal(200, state.SaveLodge(ME, 10000001, System.Text.Encoding.UTF8.GetBytes(newer)));

        Restorer.Import(state, Zip(), ME, tmp);  // the zip's lodge 61 is of no type

        Assert.Equal(["61", kept], LodgeIds());
    }

    [Fact]
    public void TestAnUploadKeepsTheItemsBoughtHereAndTheStartKitIsNotDuplicated()
    {
        Buy(6101);
        Buy(6102, gms: true);
        var result = Restorer.Import(state, Zip(), ME, tmp);
        Assert.Contains("bought here, put back: 2 kept, 0 dropped, not refunded", result.Report);
        var (bow, sight) = (Owned(6101).Single(), Owned(6102).Single());
        Assert.Equal(0L, Held().Single(i => i.Guid == bow).Slot);  // kept copies go to the lodge
        Assert.Equal("9001 gm 0 1", Marks(9001));  // the zip's copy is marked restored
        Assert.Equal($"{bow} em 100 0, {sight} gm 170 0", Marks(bow, sight));  // tied to what was paid, not restored
        Assert.Equal((1, 1), (Owned(512).Length, Owned(10).Length));  // the kit is as a new account's: one each
        Eq("""{"em": 5000.0, "gm": 2000.0}""", state.Wallet(ME));  // the zip's wallet, no refund, no floor
        var (offer, _, why) = state.WebSell(ME, bow);  // a kept copy sells back for what it cost
        Assert.Equal(("em", 40L, ""), (offer?.Currency, offer?.Refund, why));
    }

    [Fact]
    public void TestAStackBoughtHereAddsItsUnitsToTheRestoredOnes()
    {
        Buy(6103, count: 2);  // two boxes of 25
        Restorer.Import(state, Zip(Copy(6103, 9301, "7")), ME, tmp);
        var rows = Held().Where(i => i.Item == 6103).ToList();
        Assert.Equal([7L, 25L, 25L], rows.Select(r => Convert.ToInt64(r.Units)).Order());  // 57 units in all
        Assert.All(rows, r => Assert.Equal(0L, r.Slot));
        Assert.Equal(2, rows.Count(r => r.Guid != 9301));
    }

    [Fact]
    public void TestACopyOverItsLimitIsRefundedInTheCurrencyPaidWhenTheRestoreKeepsTheWallet()
    {
        Buy(6101);                // 100 em$
        Buy(6104, gms: true);     // 300 gm$
        var (em, gm) = ((double)state.Wallet(ME)!["em"]!, (double)state.Wallet(ME)!["gm"]!);
        var result = Restorer.Import(state, Zip($"{Copy(6101, 9201)}, {Copy(6104, 9202)}", wallet: false), ME, tmp);  // a public zip: the account's wallet stays
        Assert.Equal([9201L], Owned(6101));  // only the restored copies: one of each is the limit
        Assert.Equal([9202L], Owned(6104));
        Eq(JsonNode.Parse($$"""{"em": {{em + 100}}, "gm": {{gm + 300}}}"""), state.Wallet(ME));  // each price back in its own currency
        Assert.Contains("bought here, put back: 0 kept, 2 refunded (100 em, 300 gm)", result.Report);
        using var con = state.Store.Open(ME);
        Assert.Equal(["em|100|[6101]", "gm|300|[6104]"], con.Rows("SELECT currency, amount, item_ids FROM wallet_log WHERE account_id = $a AND summary LIKE ? ORDER BY n", State.REFUNDED + "%")
            .Select(r => $"{r[0]}|{r[1]}|{r[2]}"));
        // each refund names the payment it gives back
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM wallet_log r WHERE r.account_id = $a AND r.summary LIKE ? AND NOT EXISTS (SELECT 1 FROM wallet_log p WHERE p.account_id = $a "
                                    + "AND p.summary = ? AND p.item_ids = r.item_ids AND r.refund = '[[' || p.n || ']]')", State.REFUNDED + "%", State.PAYMENT));
    }

    [Fact]
    public void TestACopyOverItsLimitIsDroppedWithoutARefundWhenTheZipsWalletReplacesTheAccountsAndAKeptOneStays()
    {
        Buy(6101);
        Buy(6104, gms: true);
        Buy(6102);
        var result = Restorer.Import(state, Zip($"{Copy(6101, 9201)}, {Copy(6104, 9202)}"), ME, tmp);
        Assert.Equal([9201L], Owned(6101));
        Assert.Equal([9202L], Owned(6104));
        Assert.Single(Owned(6102));
        Eq("""{"em": 5000.0, "gm": 2000.0}""", state.Wallet(ME));  // the zip's wallet exactly
        Assert.Contains("bought here, put back: 1 kept, 2 dropped, not refunded", result.Report);
        using var con = state.Store.Open(ME);
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM wallet_log WHERE account_id = $a AND summary LIKE ?", State.REFUNDED + "%"));
    }

    [Fact]
    public void TestAStackKeepsAFractionalUnitsAndAnAmmunitionIsNeverOverTheLimitWhateverTheSettings()
    {
        var app = APP;
        AddStoreItems(app);
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false) { UnlimitedAmmo = true, UnlimitedFuel = true, AllLicenses = true };
        using (var con = state.Store.Open(ME))
        {
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 700, 6103, 0, '{}', 12.5)");
            con.Exec("INSERT INTO purchases (account_id, guid, item_id, currency, paid, ts, restored) VALUES ($a, 700, 6103, 'em', 5, 1, 0)");
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 701, 6120, 0, '{}', 10)");
            con.Exec("INSERT INTO purchases (account_id, guid, item_id, currency, paid, ts, restored) VALUES ($a, 701, 6120, 'gm', 170, 1, 0)");
        }
        var result = Restorer.Import(state, Zip(wallet: false), ME, tmp);
        Assert.Contains("2 kept, 0 refunded", result.Report);
        Assert.Equal(12.5, Convert.ToDouble(Held().Single(i => i.Item == 6103).Units));  // not turned into NULL
        Assert.Single(Held(), i => i.Item == 6120);
    }

    [Fact]
    public void TestABundlesItemsAreKeptLikeAnyPurchase()
    {
        Assert.NotNull(state.WebBuy(ME, 21, true, 1));  // a bundle: each copy has its share of the price in `purchases` (#1729)
        Assert.Equal((1, 1), (Owned(6109).Length, Owned(6110).Length));
        Restorer.Import(state, Zip(), ME, tmp);
        Assert.Equal((1, 1), (Owned(6109).Length, Owned(6110).Length));
    }

    [Fact]
    public void TestABoughtLodgeOfATypeTheRestoreHasIsRefundedItsTrophiesComeBackUnmountedAndItsIdIsRetired()
    {
        Buy(780);  // lodge 10,000,000
        Assert.Equal(["10000000"], LodgeIds());
        using (var con = state.Store.Open(ME))
            con.Exec("INSERT INTO harvests (account_id, kill_id, body) VALUES ($a, 30, ?)", """{"species": 2, "score": 5, "taxidermized": true}""");
        Assert.Equal(200, state.SaveLodge(ME, 10000000, """{"animal_slots": [{"slot_id": 1, "trophy_id": 30, "pose_id": 0}], "weapon_slots": []}"""u8.ToArray()));  // a harvest made here, mounted in it
        Assert.Equal(10000000L, JsonNode.Parse(state.TrophiesReply(ME))!.AsArray().Single(t => (long)t!["id"]! == 30)!["lodge_id"]!.GetValue<long>());
        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE restore_keep SET lodge_last = 0");  // a lodge granted before the counter was kept: only the refund's retirement guards its id
        var restoredLodge = """{"id": 61, "name": "Restored", "lodge_type_id": 780, "locked": false, "style_id": 1, "animal_slots": [{"slot_id": 1, "trophy_id": 81}], "weapon_slots": []}""";
        var em = (double)state.Wallet(ME)!["em"]!;
        var result = Restorer.Import(state, Zip(lodge: restoredLodge, wallet: false), ME, tmp);  // the account's wallet stays: the lodge is refunded
        Assert.Contains("bought here, put back: 0 kept, 1 refunded (50 em, 0 gm)", result.Report);
        Assert.Empty(Owned(780));
        Assert.Equal(["61"], LodgeIds());  // the restored lodge only, and no second one made for the item
        Assert.Equal(1L, LodgesOfType(780));
        Assert.Equal(81L, JsonNode.Parse(Node("61", State.LodgeList))!["animal_slots"]![0]!["trophy_id"]!.GetValue<long>());  // the restored lodge keeps its trophies
        var harvest = JsonNode.Parse(state.TrophiesReply(ME))!.AsArray().Single(t => (long)t!["id"]! == 30)!;
        Assert.Null(harvest["lodge_id"]);  // the harvest is a trophy again, in no lodge
        Assert.Equal(em + 50, (double)state.Wallet(ME)!["em"]!);
        Buy(780);
        Assert.Equal(["61", "10000001"], LodgeIds());  // the retired id is not handed out again
    }

    [Fact]
    public void TestABoughtLodgeTheRestoreHasNoTypeOfIsKeptWithItsIdAndItsTrophiesAndNoSecondLodgeIsMade()
    {
        Buy(780);
        using (var con = state.Store.Open(ME))
            con.Exec("INSERT INTO harvests (account_id, kill_id, body) VALUES ($a, 30, ?)", """{"species": 2, "score": 5, "taxidermized": true}""");
        Assert.Equal(200, state.SaveLodge(ME, 10000000, """{"name": "mine", "animal_slots": [{"slot_id": 1, "trophy_id": 30, "pose_id": 0}], "weapon_slots": []}"""u8.ToArray()));
        var (list, one) = (Node("10000000", State.LodgeList), Node("10000000"));
        var other = state.Store.NextServerId();
        state.CreateAccount(other, "other", "76561190000000777");
        Assert.NotNull(state.WebBuy(other, 780, false, 1));  // another player's lodge: 10,000,001
        var bought = Owned(780).Single();
        var result = Restorer.Import(state, Zip(), ME, tmp);  // the zip's lodge 61 is of no type
        Assert.Contains("bought here, put back: 1 kept, 0 dropped, not refunded", result.Report);
        Assert.Equal(["61", "10000000"], LodgeIds());  // the restored id as restored, the bought lodge's own id
        Assert.Equal((list, one), (Node("10000000", State.LodgeList), Node("10000000")));  // both rows as they were: its name and its mounted harvest
        Assert.Equal(1L, LodgesOfType(780));  // the lodge pass made none for the kept item
        Assert.Equal($"{Owned(780).Single()} em 50 0", Marks(Owned(780).Single()));
        Assert.Equal(10000000L, JsonNode.Parse(state.TrophiesReply(ME))!.AsArray().Single(t => (long)t!["id"]! == 30)!["lodge_id"]!.GetValue<long>());
        Assert.Equal(["10000001"], LodgeIds(other));
        Assert.NotEqual(0L, bought);
    }

    [Fact]
    public void TestABoughtLodgeStaysBesideARestoredItemWithoutALodge()
    {
        Buy(780);  // lodge 10,000,000
        var result = Restorer.Import(state, Zip(Copy(780, 9400)), ME, tmp);  // the item without a lodge row, as a claim brings it
        Assert.Contains("bought here, put back: 1 kept, 0 dropped", result.Report);
        Assert.Equal(2, Owned(780).Length);  // a lodge item has no limit
        Assert.Equal(["10000000", "10000001"], LodgeIds().Where(i => i != "61"));
        Assert.Equal(2L, LodgesOfType(780));
    }

    // ---- admin restore-repair

    /// <summary>What a restore before this change did: the bought copies, their marks and the account's lodges are gone, the audit row says the profile was replaced, and the payments are older than it. The wallet keeps its balance (the floor refilled gm$).</summary>
    void OldRestore()
    {
        using var con = state.Store.Open(ME);
        con.Begin();
        con.Exec("DELETE FROM items WHERE account_id = $a AND (item_id >= 6000 OR item_id = 780)");
        con.Exec("DELETE FROM purchases WHERE account_id = $a");
        con.Exec("DELETE FROM lodges WHERE account_id = $a");
        con.Exec("UPDATE wallet_log SET ts = ts - 1000 WHERE account_id = $a");
        PlayerRows.AddAudit(con, "abc", "my-account", "account: profile replaced\n");
        con.Exec("UPDATE restore_audit SET ts = ts - 500 WHERE account_id = $a");  // before the rule started (`restore_keep.since`, when the store was made)
        con.Commit();
    }

    /// <summary>The JSON lines of a run as (item lines, lines of each kind of restore, total line).</summary>
    static (JsonObject[] Items, JsonObject[] Modes, JsonObject Total) Parts(IEnumerable<string> lines)
    {
        var all = lines.Select(l => JsonNode.Parse(l)!.AsObject()).ToArray();
        return (all.Where(l => l.ContainsKey("item")).ToArray(), all.Where(l => !l.ContainsKey("item") && l.ContainsKey("restore")).ToArray(), all[^1]);
    }

    [Fact]
    public void TestTheRepairGivesBackWhatARestoreLostOnceRefundsNothingAndCountsWhatItLeavesByKindOfRestore()
    {
        Buy(6101);
        Buy(6102, gms: true);
        Buy(6104, gms: true);
        Buy(6106);
        Buy(6103);  // a stack: a copy used up leaves no trace, so none is given back
        Buy(744);   // a paid service
        Assert.NotNull(state.WebBuy(ME, 21, true, 1));  // a bundle of two items
        Assert.NotNull(state.WebBuy(ME, 22, true, 1));  // a bundle that gave one item (the other is owned): the payment lists one item, at a price that is not its own
        Assert.NotNull(state.WebSell(ME, Owned(6106).Single()).Balance);  // sold back before the restore: not given back
        OldRestore();
        var wallet = state.Wallet(ME)!.ToJsonString();

        var dry = Parts(state.RepairRestores(apply: false));
        Assert.Equal([6101L, 6102L, 6104L], dry.Items.Select(l => (long)l["item"]!));
        Assert.All(dry.Items, l => Assert.Equal(("my-account", 1, 1, 0), ((string)l["restore"]!, (int)l["count"]!, (int)l["given"]!, (int)l["overLimit"]!)));
        Assert.Equal("Test Bow", (string)dry.Items[0]["name"]!);
        var mode = Assert.Single(dry.Modes);  // the kind of restore that lost them
        Assert.Equal(("my-account", 1, 3, 0, 1, 1, 2), ((string)mode["restore"]!, (int)mode["accounts"]!, (int)mode["given"]!, (int)mode["skippedOverLimit"]!, (int)mode["skippedConsumables"]!, (int)mode["skippedServices"]!, (int)mode["skippedBundles"]!));
        Assert.Equal((1, 3, 2, false), ((int)dry.Total["accounts"]!, (int)dry.Total["given"]!, (int)dry.Total["skippedBundles"]!, (bool)dry.Total["applied"]!));
        Assert.Empty(Owned(6101));  // a dry run writes nothing

        var done = Parts(state.RepairRestores(apply: true, undo: TextWriter.Null));
        Assert.Equal(dry.Items.Select(l => l.ToJsonString()), done.Items.Select(l => l.ToJsonString()));  // the same lines
        Assert.Equal((1, 1, 1), (Owned(6101).Length, Owned(6102).Length, Owned(6104).Length));
        Assert.Equal((0, 0, 0, 1), (Owned(6106).Length, Owned(6103).Length, Owned(6109).Length, Owned(744).Length));  // the service's copy was never lost here: not given twice
        Assert.Equal(wallet, state.Wallet(ME)!.ToJsonString());  // no refund, and no gm$ taken back
        Assert.Equal($"{Owned(6101).Single()} em 100 0, {Owned(6102).Single()} gm 170 0", Marks(Owned(6101).Single(), Owned(6102).Single()));  // bought here again: they sell back, and a restore keeps them
        using (var con = state.Store.Open(ME))  // and each names its payment
            Assert.Equal(2L, con.Scalar("SELECT COUNT(*) FROM purchases b JOIN wallet_log p ON p.account_id = $a AND p.n = b.payment AND p.item_ids = '[' || b.item_id || ']' "
                                        + "WHERE b.account_id = $a AND b.guid IN (?, ?)", Owned(6101).Single(), Owned(6102).Single()));
        var (offer, _, why) = state.WebSell(ME, Owned(6102).Single());
        Assert.Equal(("gm", 68L, ""), (offer?.Currency, offer?.Refund, why));

        var again = Parts(state.RepairRestores(apply: true, undo: TextWriter.Null));
        Assert.Empty(again.Items);  // a second run lists nothing
        Assert.Equal((0, 0), ((int)again.Total["accounts"]!, (int)again.Total["given"]!));
    }

    [Fact]
    public void TestASaleBeforeTheRestoreRemovesTheCopyThatWasSoldAndNotAnotherOne()
    {
        Buy(6102, gms: true);  // 170 gm$; sold back it pays 68 gm$
        Buy(6102);             // 10 em$ (the same item, another currency)
        var guid = Owned(6102)[1];
        Assert.NotNull(state.WebSell(ME, guid).Balance);  // the em$ copy sold: 4 em$ back
        // a sale of a copy this log cannot tie to a bought one (a restored copy sold for 4 em$... in gm$): removes none of the bought ones
        using (var con = state.Store.Open(ME))
            con.Exec("INSERT INTO wallet_log (account_id, ts, currency, amount, after, summary, item_ids) VALUES ($a, ?, 'gm', 5, 5, ?, '[6101]')", (long)Py.Now(), State.SOLD + "Test Bow");
        Buy(6101);
        OldRestore();
        var done = Parts(state.RepairRestores(apply: true, undo: TextWriter.Null));
        Assert.Equal([(6101L, 1), (6102L, 1)], done.Items.Select(l => ((long)l["item"]!, (int)l["given"]!)));  // the gm$ sight stays given back, the sold em$ one is not
        Assert.Equal("gm", One("SELECT currency FROM purchases WHERE account_id = $a AND item_id = 6102"));
    }

    [Fact]
    public void TestTheRepairIgnoresARestoreThatAlreadyKeptWhatWasBought()
    {
        Buy(6101);
        Buy(6102, gms: true);
        Restorer.Import(state, Zip(Copy(6101, 9201)), ME, tmp);  // the bow is dropped (limit), the sight kept: a restore of this version
        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE wallet_log SET ts = ts - 1000 WHERE account_id = $a");  // the payments are older than the restore, as they would be
        var (items, wallet) = (Held().Count, state.Wallet(ME)!.ToJsonString());
        var run = Parts(state.RepairRestores(apply: true, undo: TextWriter.Null));
        Assert.Empty(run.Items);  // nothing to list: not given twice
        Assert.Equal((items, wallet), (Held().Count, state.Wallet(ME)!.ToJsonString()));
    }

    [Fact]
    public void TestTheRepairLeavesACopyOverItsLimitAndALodgeOfATypeTheAccountHasAndRefundsNothing()
    {
        Buy(6101);
        Buy(780);  // lodge 10,000,000
        Buy(6102);
        OldRestore();
        using (var con = state.Store.Open(ME))  // the restore left a bow (the limit is one) and a lodge of the rustic type
        {
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 9201, 6101, 0, '{}', NULL)");
            con.Exec("INSERT INTO lodges (account_id, source, id, node) VALUES ($a, ?, '61', ?)", State.LodgeList, """{"id": 61, "lodge_type_id": 780, "name": "Restored"}""");
        }
        var wallet = state.Wallet(ME)!.ToJsonString();
        var run = Parts(state.RepairRestores(apply: true, undo: TextWriter.Null));
        Assert.Equal([780L, 6101L, 6102L], run.Items.Select(l => (long)l["item"]!));
        Assert.Equal([(0, 1), (0, 1), (1, 0)], run.Items.Select(l => ((int)l["given"]!, (int)l["overLimit"]!)));
        Assert.Equal([9201L], Owned(6101));  // the restored bow only
        Assert.Empty(Owned(780));
        Assert.Equal(["61"], LodgeIds());  // no lodge made for the item left
        Assert.Single(Owned(6102));
        Assert.Equal(wallet, state.Wallet(ME)!.ToJsonString());  // no em$ or gm$ row: nothing is refunded
        Assert.Equal((2, 1), ((int)run.Total["skippedOverLimit"]!, (int)run.Total["given"]!));
        Assert.Empty(Parts(state.RepairRestores(apply: true, undo: TextWriter.Null)).Items);  // the left copies are not listed again
    }

    [Fact]
    public void TestTheRepairMakesALostLodgeAgainUnderANewIdFromTheCounter()
    {
        Buy(780);  // lodge 10,000,000, the highest id: once it is gone the plain counter would give it again
        OldRestore();
        Assert.Empty(LodgeIds());
        var run = Parts(state.RepairRestores(apply: true, undo: TextWriter.Null));
        Assert.Equal((780L, 1), ((long)run.Items[0]["item"]!, (int)run.Items[0]["given"]!));
        Assert.Equal(["10000001"], LodgeIds());  // never the old id, never one below 10,000,000
        Assert.Equal(1L, LodgesOfType(780));
        Assert.Equal(10000001L, One("SELECT lodge_last FROM restore_keep"));
    }

    [Fact]
    public void TestTheLodgeCounterStartsAtTheHighestLodgeIdAnAccountHoldsAndARenumberRaisesIt()
    {
        Buy(780);  // 10,000,000
        var file = state.Store.Backup();
        using (var con = new Store(file).Open())
            con.Exec("DROP TABLE restore_keep");  // a database from before the table
        using var check = new Store(file).Open();
        Assert.Equal(10000000L, check.Scalar("SELECT lodge_last FROM restore_keep"));  // a lodge granted before it never gives its id back once it is deleted
    }

    [Fact]
    public void TestAKeptLodgeIsEmptiedOfWhatTheAccountNoLongerHoldsAndItsRackKeepsTheWeaponTypes()
    {
        Buy(6101);
        const long oldBow = 6101;  // the copy's guid happens to equal its type's id, which is what the rack names
        using (var con = state.Store.Open(ME))
        {
            con.Exec("UPDATE purchases SET guid = ? WHERE account_id = $a AND guid = ?", oldBow, Owned(6101).Single());
            con.Exec("UPDATE items SET guid = ? WHERE account_id = $a AND item_id = 6101", oldBow);
        }
        Buy(780);
        using (var con = state.Store.Open(ME))
            con.Exec("INSERT INTO harvests (account_id, kill_id, body) VALUES ($a, 30, ?)", """{"species": 2, "score": 5, "taxidermized": true}""");
        Assert.Equal(200, state.SaveLodge(ME, 10000001 - 1, System.Text.Encoding.UTF8.GetBytes(
            $$"""{"animal_slots": [{"slot_id": 1, "trophy_id": 30, "pose_id": 0}, {"slot_id": 2, "trophy_id": 77, "pose_id": 0}], "weapon_slots": [{"slot_id": 500, "weapon_id": 6101, "rotation": 0}, {"slot_id": 501, "weapon_id": 4242, "rotation": 0}, {"slot_id": 502, "weapon_id": 4242.5, "rotation": 0}]}""")));
        // the restore brings another copy under the old bow's guid (a restored copy sharing it) and one item the rack could name by its id
        Restorer.Import(state, Zip(Copy(6106, oldBow), wallet: false), ME, tmp);
        var node = JsonNode.Parse(Node("10000000"))!;
        Assert.NotEqual(oldBow, Owned(6101).Single());  // the kept bow has a new guid
        Assert.Equal(6101L, node["weapon_slots"]![0]!["weapon_id"]!.GetValue<long>());  // still the type, not renamed to that guid
        Assert.Null(node["weapon_slots"]![1]!["weapon_id"]);  // names nothing the account owns
        Assert.Null(node["weapon_slots"]![2]!["weapon_id"]);  // read as the reply reads it (4242): nothing the account owns either
        Assert.Equal(30L, node["animal_slots"]![0]!["trophy_id"]!.GetValue<long>());  // a harvest made here stays mounted
        Assert.Null(node["animal_slots"]![1]!["trophy_id"]);  // a trophy of an earlier restore that this one lacks
    }

    /// <summary>The account's skill rows as `kind key xp`, for the keys asked.</summary>
    double Xp(string kind, long key) => Convert.ToDouble(One("SELECT xp FROM skills WHERE account_id = $a AND kind = ? AND key = ?", kind, key));

    void Sql(string sql, params object[] args)
    {
        using var con = state.Store.Open(ME);
        con.Exec(sql, args);
    }

    [Fact]
    public void TestAnUploadRaisesSkillsTheBackupHoldsHigherAndNeverLowersOne()
    {
        using (var con = state.Store.Open(ME))  // the zip holds tracking 1.5 and spotting 2 for every species, weapon 200 at 10.2
        {
            PlayerRows.SetSkill(con, "tracking", 5, Skills.Xp(3));
            PlayerRows.SetSkill(con, "spotting", 5, Skills.Xp(1.2));
            PlayerRows.SetSkill(con, "weapon", 200, Skills.Xp(12));
        }
        var zip = Zip();
        var result = Restorer.Import(state, zip, ME, tmp);
        Assert.Contains("skills: kept 2 higher rows of the account", result.Report);
        Assert.Equal((Skills.Xp(3), Skills.Xp(2), Skills.Xp(12)), (Xp("tracking", 5), Xp("spotting", 5), Xp("weapon", 200)));
        Restorer.Import(state, zip, ME, tmp);
        Assert.Equal((Skills.Xp(3), Skills.Xp(2), Skills.Xp(12)), (Xp("tracking", 5), Xp("spotting", 5), Xp("weapon", 200)));
    }

    [Theory]
    [InlineData(true)]  // an own backup
    [InlineData(false)]  // a public zip
    public void TestAnUploadKeepsTheItemsGivenHereOnceAndAGivenCopyOverItsLimitIsDropped(bool wallet)
    {
        Assert.True(state.GrantItems(ME, 6101));  // one only: the zip brings its own
        Assert.True(state.GrantItems(ME, 6106, 2));
        var zip = Zip(Copy(6101, 9201), wallet: wallet);

        var result = Restorer.Import(state, zip, ME, tmp);

        Assert.Contains("got here, put back: 2", result.Report);
        Assert.Equal([9201L], Owned(6101));
        Assert.Equal(2, Owned(6106).Length);
        Restorer.Import(state, zip, ME, tmp);
        Assert.Equal((1, 2, 1, 1), (Owned(6101).Length, Owned(6106).Length, Owned(512).Length, Owned(10).Length));
    }

    [Fact]
    public void TestAnUploadKeepsGearWithoutARecordButNoMoreOfAStackThanWasGiven()
    {
        Assert.True(state.GrantItems(ME, 6120));  // one box of an ammunition given
        Sql("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 700, 6106, 0, '{}', NULL)");  // gear an operator gave before grants left a record
        Sql("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 701, 6120, 0, '{}', 10)");  // a free box the server made
        Sql("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 702, 6120, 0, '{\"__clone\": \"launch\"}', 10)");  // and a hunt's copy

        var zip = Zip();
        Restorer.Import(state, zip, ME, tmp);
        Restorer.Import(state, zip, ME, tmp);

        Assert.Equal((1, 1), (Owned(6106).Length, Owned(6120).Length));
        Assert.Equal((1, 1), (Owned(512).Length, Owned(10).Length));  // the start kit's copies are not counted as got here
    }

    /// <summary>What a restore made before #1924 left: the items got here gone, no line in its report about them.</summary>
    void DroppedByAnOlderRestore(params long[] items)
    {
        foreach (var item in items) Sql("DELETE FROM items WHERE account_id = $a AND item_id = ?", item);
        Sql("DELETE FROM lodges WHERE account_id = $a");
        OldRestore();
    }

    [Fact]
    public void TestTheRepairDoesNotGiveBackWhatAReferralTakeBackLetGo()
    {
        Assert.True(state.GrantItems(ME, 6101));
        DroppedByAnOlderRestore(6101);
        Sql("INSERT INTO referral_takebacks (account_id, ts, record) VALUES ($a, 1, '{\"goneItems\": [6101]}')");

        Assert.Empty(Parts(state.RepairRestores(apply: false)).Items);
    }

    [Fact]
    public void TestTheRepairGivesBackTheItemsGotHereOnceAndItsUndoTakesThemBack()
    {
        Assert.True(state.GrantItems(ME, 6101));
        Assert.True(state.GrantItems(ME, 6106, 2));
        Assert.True(state.GrantItems(ME, 6120));
        Assert.True(state.GrantItems(ME, 780));
        DroppedByAnOlderRestore(6101, 6106, 6120, 780);
        Sql("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 700, 6106, 0, '{}', NULL)");  // one given back by hand since
        var before = (string.Join(";", Held()), string.Join(";", LodgeIds()));

        var dry = Parts(state.RepairRestores(apply: false));
        Assert.Equal([(780L, 1), (6101L, 1), (6106L, 1)], dry.Items.Select(l => ((long)l["item"]!, (int)l["given"]!)));
        Assert.All(dry.Items, l => Assert.Equal("got here", (string)l["from"]!));
        Assert.Equal((1, 3, 1), ((int)dry.Total["accounts"]!, (int)dry.Total["given"]!, (int)dry.Total["skippedConsumables"]!));
        Assert.Equal(before, (string.Join(";", Held()), string.Join(";", LodgeIds())));

        var undo = new StringWriter();
        var done = Parts(state.RepairRestores(apply: true, undo: undo));
        Assert.Equal(dry.Items.Select(l => l.ToJsonString()), done.Items.Select(l => l.ToJsonString()));
        Assert.Equal((1, 2, 1), (Owned(6101).Length, Owned(6106).Length, Owned(780).Length));
        Assert.Single(LodgeIds());
        Assert.Empty(Parts(state.RepairRestores(apply: true, undo: TextWriter.Null)).Items);

        var lines = undo.ToString().Split('\n');
        Assert.Equal("""{"restored":3,"skipped":0,"applied":false}""", state.UndoRepair(lines, apply: false)[^1]);
        Assert.Equal("""{"restored":3,"skipped":0,"applied":true}""", state.UndoRepair(lines, apply: true)[^1]);
        Assert.Equal(before, (string.Join(";", Held()), string.Join(";", LodgeIds())));
        Assert.Equal("""{"restored":0,"skipped":3,"applied":true}""", state.UndoRepair(lines, apply: true)[^1]);
        Assert.Equal(3, Parts(state.RepairRestores(apply: false)).Items.Length);  // the restore is judged again
    }

    [Fact]
    public void TestTheRepairGivesNothingBackAfterARestoreThatKeptWhatWasGotHere()
    {
        Assert.True(state.GrantItems(ME, 6106));
        Restorer.Import(state, Zip(), ME, tmp);
        Sql("DELETE FROM items WHERE account_id = $a AND item_id = 6106");  // taken away by an operator afterwards
        Assert.Empty(Parts(state.RepairRestores(apply: true, undo: TextWriter.Null)).Items);
    }

    // ---- review round 1 of #2342

    /// <summary>A copy the schema step that made `purchases` could not mark (the account had paid for the item too) is not taken for one got here.</summary>
    [Theory]
    [InlineData(false, "profile replaced")]
    [InlineData(true, "profile replaced")]  // and one given since the old restore is still kept
    [InlineData(false, "created")]  // `import backup` made the account
    [InlineData(true, "created")]
    public void TestACopyOfAnOldRestoreThatTheBackfillLeftWithoutARowIsNotAdded(bool givenSince, string header)
    {
        var zip = Zip(Copy(6106, 9201));
        Restorer.Import(state, zip, ME, tmp);
        Buy(6106);
        Sql("UPDATE restore_audit SET ts = ts - 2000 WHERE account_id = $a");  // the restore and the purchase are older than `purchases`
        Sql("UPDATE restore_audit SET report = replace(report, ?, '') WHERE account_id = $a", State.GotHerePutBack);
        Sql("UPDATE restore_audit SET report = replace(report, 'account: profile replaced', ?) WHERE account_id = $a", "account: " + header);
        Sql("UPDATE wallet_log SET ts = ts - 1000 WHERE account_id = $a");
        Sql("DELETE FROM purchases WHERE account_id = $a");
        using (var con = state.Store.Open())
            con.Script(Store.RestoredBackfill);
        if (givenSince) Assert.True(state.GrantItems(ME, 6106));

        Restorer.Import(state, zip, ME, tmp);

        Assert.Equal(givenSince ? 2 : 1, Owned(6106).Length);
    }

    [Fact]
    public void TestGivenCopiesOfAStartItemStayThroughAnyNumberOfRestores()
    {
        Assert.True(state.GrantItems(ME, 512, 3));
        var zip = Zip();
        for (var run = 0; run < 4; run++)
        {
            Restorer.Import(state, zip, ME, tmp);
            Assert.Equal(3, Owned(512).Length);
        }
    }

    [Fact]
    public void TestAGivenCopyOfAStartItemStaysWhenTheKitsCopyIsGone()
    {
        Sql("DELETE FROM items WHERE account_id = $a AND item_id = 512");
        Assert.True(state.GrantItems(ME, 512));
        Restorer.Import(state, Zip(), ME, tmp);
        Assert.Single(Owned(512));
    }

    [Fact]
    public void TestAKitARestoreAddedIsNotKeptNextToTheCopyOfALaterBackup()
    {
        Restorer.Import(state, Zip(), ME, tmp);  // the zip holds no 512: the kit's pass adds it
        var second = TestZip.Own().Replace("Inventory_dict.json", $$"""{{{Copy(512, 9201)}}}""").Write(tmp, "second.zip");
        Restorer.Import(state, second, ME, tmp);
        Assert.Equal([9201L], Owned(512));
    }

    [Fact]
    public void TestTheUndoLeavesACopyThatOnlyReusesTheGuidAndKeepsItsPaymentHandled()
    {
        Buy(6106);
        OldRestore();
        var undo = new StringWriter();
        state.RepairRestores(apply: true, undo: undo);
        var guid = Assert.Single(Owned(6106));
        Sql("DELETE FROM items WHERE account_id = $a AND item_id = 6106");  // sold
        Sql("DELETE FROM purchases WHERE account_id = $a AND guid = ?", guid);
        Sql("UPDATE wallet_log SET ts = ts - 1000 WHERE account_id = $a");
        Buy(6106);
        Sql("UPDATE purchases SET ts = ts + 1 WHERE account_id = $a AND guid = ?", guid);
        Assert.Equal([guid], Owned(6106));
        Sql("UPDATE pending SET body = ? WHERE account_id = $a", """{"newer": 1}""");  // ids of delivered updates are used again
        var pending = (long)One("SELECT COUNT(*) FROM pending WHERE account_id = $a")!;

        var lines = state.UndoRepair(undo.ToString().Split('\n'), apply: true);

        Assert.Equal([guid], Owned(6106));
        Assert.Equal("""{"restored":0,"skipped":1,"applied":true}""", lines[^1]);
        Assert.Contains(lines, l => l.Contains("\"skipped\""));
        Assert.Contains(lines, l => l.Contains("\"kept\""));
        Assert.Equal(pending, (long)One("SELECT COUNT(*) FROM pending WHERE account_id = $a")!);
        Assert.Empty(Parts(state.RepairRestores(apply: false)).Items);
    }

    [Fact]
    public void TestTheRepairListsWhatItCannotDecideForAnAccountThatWasGivenTheItemAgain()
    {
        Assert.True(state.GrantItems(ME, 6106));
        DroppedByAnOlderRestore(6106);
        Assert.True(state.GrantItems(ME, 6106));  // given again since

        var (items, _, total) = Parts(state.RepairRestores(apply: false));

        var line = Assert.Single(items);
        Assert.Equal((0, 1), ((int)line["given"]!, (int)line["undecided"]!));
        Assert.Equal(1, (int)total["undecided"]!);
    }

    [Fact]
    public void TestNothingARevokeTookIsGivenBackByTheRepairOrARestore()
    {
        Assert.True(state.GrantItems(ME, 6106));
        Assert.True(state.GrantItems(ME, 6120));
        using (var con = state.Store.Open(ME))
        {
            con.Begin();
            state.ResetToStart(con, ME, "sample", keepWallet: true);
            con.Commit();
        }
        Sql("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 700, 6120, 0, '{}', 10)");  // a free box since
        OldRestore();
        Assert.Empty(Parts(state.RepairRestores(apply: false)).Items);
        Assert.Equal(0, (int)Parts(state.RepairRestores(apply: false)).Total["skippedConsumables"]!);
        Sql("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 700, 6120, 0, '{}', 10)");
        Restorer.Import(state, Zip(), ME, tmp);
        Assert.Empty(Owned(6120));
    }

    [Fact]
    public void TestAnOwnBackupKeepsTheCommunityPrizesRecordWithItsTrophy()
    {
        Sql("INSERT INTO event_prizes (event, account_id, level, em, ts) VALUES ('campaign', $a, 1, 150, 1)");
        using (var con = state.Store.Open(ME))
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "77", O("""{"id": 77, "name": "Test Lantern", "prize": "campaign", "ts": 1}"""));

        Restorer.Import(state, Zip(), ME, tmp);

        Assert.Equal((1L, 1L), ((long)One("SELECT COUNT(*) FROM event_prizes WHERE account_id = $a")!, (long)One("SELECT COUNT(*) FROM trophies WHERE account_id = $a AND node LIKE '%Test Lantern%'")!));
    }

    // ---- review round 2 of #2342

    /// <summary>A fill made since the rules replaced nothing, so the copies an older restore left without a row are still in doubt.</summary>
    [Fact]
    public void TestAFillSinceTheRulesLeavesAnOldRestoresCopiesInDoubt()
    {
        var zip = Zip(Copy(6106, 9201));
        Restorer.Import(state, zip, ME, tmp);
        Buy(6106);
        Sql("UPDATE restore_audit SET ts = ts - 2000, report = replace(report, ?, '') WHERE account_id = $a", State.GotHerePutBack);
        Sql("UPDATE wallet_log SET ts = ts - 1000 WHERE account_id = $a");
        Sql("DELETE FROM purchases WHERE account_id = $a");
        using (var con = state.Store.Open())
            con.Script(Store.RestoredBackfill);
        using (var con = state.Store.Open(ME))
            PlayerRows.AddAudit(con, "archive:1", "public by handle", "account: profile kept, only what it had no row for was added\n");

        Restorer.Import(state, zip, ME, tmp);

        Assert.Single(Owned(6106));
    }

    /// <summary>A start item given once, dropped by an older restore whose kit pass added the kit's copy back.</summary>
    void GiftOfAStartItemDroppedByAnOlderRestore()
    {
        Assert.True(state.GrantItems(ME, 512));
        Sql("DELETE FROM items WHERE account_id = $a AND item_id = 512");
        Sql("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 900, 512, 0, '{}', NULL)");
        OldRestore();
    }

    [Fact]
    public void TestTheKitsCopyDoesNotPassForAGiftAnOlderRestoreDropped()
    {
        GiftOfAStartItemDroppedByAnOlderRestore();
        var line = Assert.Single(Parts(state.RepairRestores(apply: false)).Items);
        Assert.Equal((512L, 1), ((long)line["item"]!, (int)line["given"]!));
    }

    [Theory]
    [InlineData(true)]  // the operator gave it back with a record
    [InlineData(false)]  // and without one
    public void TestAGiftOfAStartItemReturnedByHandIsNotDoubled(bool recorded)
    {
        GiftOfAStartItemDroppedByAnOlderRestore();
        if (recorded) Assert.True(state.GrantItems(ME, 512));
        else Sql("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 901, 512, 0, '{}', NULL)");

        Restorer.Import(state, TestZip.Own().Replace("Inventory_dict.json", $$"""{{{Copy(512, 9201)}}}""").Write(tmp, "second.zip"), ME, tmp);

        Assert.Equal(2, Owned(512).Length);  // the zip's and the returned one
    }

    [Fact]
    public void TestAStartItemAnOlderClaimPutBackIsNotGivenAgain()
    {
        Assert.True(state.GrantItems(ME, 512));
        Sql("DELETE FROM items WHERE account_id = $a AND item_id = 512 AND guid = 100");  // the claim put the given copy back, so its kit pass added none
        OldRestore();
        Sql("UPDATE restore_audit SET report = report || ? WHERE account_id = $a", "items won or given here, put back: 1\n");

        Assert.Empty(Parts(state.RepairRestores(apply: false)).Items.Where(l => (int)l["given"]! > 0));
        Restorer.Import(state, Zip(), ME, tmp);
        Assert.Single(Owned(512));
    }

    // ---- second review of #2342

    void RestoreWith(string copies, bool wallet = true)
    {
        File.Delete(Path.Combine(tmp, "backup.zip"));
        Restorer.Import(state, Zip(copies, wallet: wallet), ME, tmp);
    }

    static string Other => Copy(6107, 9299);

    [Theory]
    [InlineData(true, true)]  // given here; own backups
    [InlineData(true, false)]  // given here; public zips
    [InlineData(false, true)]  // bought, and the zip's wallet replaces the account's: no refund
    public void TestAnItemHeldOnceSurvivesABackupWithItFollowedByOneWithout(bool given, bool wallet)
    {
        if (given) Assert.True(state.GrantItems(ME, 6101));
        else Buy(6101);

        RestoreWith(Copy(6101, 9201), wallet);
        Assert.Single(Owned(6101));
        RestoreWith(Other, wallet);

        Assert.Single(Owned(6101));
    }

    [Fact]
    public void TestAGiftDoesNotComeBackAfterItsPlaceTakerWasSold()
    {
        Assert.True(state.GrantItems(ME, 6101));
        RestoreWith(Copy(6101, 9201));
        Sql("UPDATE wallet_log SET ts = ts - 10 WHERE account_id = $a");
        Assert.NotNull(state.WebSell(ME, Owned(6101).Single()).Balance);
        RestoreWith(Copy(6101, 9202));

        RestoreWith(Other);

        Assert.Empty(Owned(6101));
    }

    [Fact]
    public void TestAnItemTheRepairLeftOverItsLimitSurvivesABackupWithoutIt()
    {
        Assert.True(state.GrantItems(ME, 6101));
        DroppedByAnOlderRestore(6101);
        Sql("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 950, 6101, 0, '{}', 0)");  // the old restore's backup copy
        Sql("INSERT INTO purchases (account_id, guid, item_id, currency, paid, ts, restored) VALUES ($a, 950, 6101, 'gm', 0, 1, 1)");
        Assert.Equal(1, (int)Assert.Single(Parts(state.RepairRestores(apply: true, undo: TextWriter.Null)).Items)["overLimit"]!);

        RestoreWith(Other);

        Assert.Single(Owned(6101));
    }

    [Fact]
    public void TestTheStackOfABundleWithoutARowIsKeptAndDoesNotHideAGift()
    {
        Sql("INSERT INTO wallet_log (account_id, ts, currency, amount, after, summary, item_ids) VALUES ($a, ?, 'em', -60, 0, ?, '[6103,6106]')", Store.Now(), State.PAYMENT);
        Sql("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 960, 6103, 0, '{}', 7)");

        RestoreWith(Other);

        Assert.Equal([7L], Held().Where(i => i.Item == 6103).Select(i => Convert.ToInt64(i.Units)));
    }

    [Fact]
    public void TestTheRestoreReportNamesWhatIsLeftOut()
    {
        Sql("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 961, 6103, 0, '{}', 7)");  // a stack no record names
        File.Delete(Path.Combine(tmp, "backup.zip"));

        var result = Restorer.Import(state, Zip(), ME, tmp);

        Assert.Matches("left out: .*Test Refill x1", result.Report);
    }

    [Fact]
    public void TestTheRepairsDryRunShowsRestoredCopiesThatMayBeTheReturnedItem()
    {
        Assert.True(state.GrantItems(ME, 6106));
        DroppedByAnOlderRestore(6106);
        Sql("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 962, 6106, 0, '{}', 0)");
        Sql("INSERT INTO purchases (account_id, guid, item_id, currency, paid, ts, restored) VALUES ($a, 962, 6106, 'gm', 0, 1, 1)");

        Assert.Equal(1, (int)Assert.Single(Parts(state.RepairRestores(apply: false)).Items)["restored"]!);
    }

    [Fact]
    public void TestAMissionCompletedBeforeARestoreGivesNothingAgainAfterIt()
    {
        Sql("INSERT INTO missions (account_id, mission_id, state, objectives, since, seen, kept) VALUES ($a, 1201, 3, '[]', 0, 0, '[]')");
        state.MissionRewardsCatchUp(apply: true);
        Assert.Single(Owned(6102));

        RestoreWith(Other);
        state.MissionRewardsCatchUp(apply: true);

        Assert.Single(Owned(6102));
    }

    [Fact]
    public void TestARestoreByAnOlderServerInBetweenDoesNotDoubleAStartItem()
    {
        RestoreWith(Other);
        // the older server's restore: its kit copy has no mark
        Sql("DELETE FROM purchases WHERE account_id = $a");
        using (var con = state.Store.Open(ME))
            PlayerRows.AddAudit(con, "abc", "my-account", "account: profile replaced\n");

        RestoreWith(Copy(512, 9201));

        Assert.Single(Owned(512));
    }

    [Fact]
    public void TestATrophyRowThatCannotBeReadDoesNotStopARestore()
    {
        using (var con = state.Store.Open(ME))
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "78", O("""{"id": 78, "name": {"a": 1}}"""));

        RestoreWith(Other);
    }

    // ---- third review: the count in time order, lodges

    const string ZipLodge = """{"id": 61, "lodge_type_id": 780, "name": "Zip lodge", "animal_slots": [{"trophy_id": 30}], "weapon_slots": []}""";

    void RestoreWithLodge(string? lodge, bool wallet = true)
    {
        File.Delete(Path.Combine(tmp, "backup.zip"));
        Restorer.Import(state, Zip(Other, lodge, wallet), ME, tmp);
    }

    [Theory]
    [InlineData(true)]  // given
    [InlineData(false)]  // bought, the zip's wallet replaces the account's
    public void TestALodgeGotHereStaysEmptyWhenABackupWithItIsFollowedByOneWithout(bool given)
    {
        if (given) Assert.True(state.GrantItems(ME, 780));
        else Buy(780);
        RestoreWithLodge(ZipLodge);

        RestoreWithLodge(null);

        Assert.Equal((1, 1L), (Owned(780).Length, LodgesOfType(780)));
        using var con = state.Store.Open(ME);
        var mine = con.Rows("SELECT node FROM lodges WHERE account_id = $a AND source = ?", State.LodgeOne).Select(r => JsonNode.Parse((string)r[0])!).Single(n => (long?)n["lodge_type_id"] == 780);
        Assert.True((long)mine["id"]! >= State.ServerLodgeBase);  // the server's own, not the backup's
        Assert.Empty(mine["animal_slots"]!.AsArray());
    }

    [Fact]
    public void TestALodgeIsNotASecondOneWhereTheNextBackupBringsOne()
    {
        Assert.True(state.GrantItems(ME, 780));
        RestoreWithLodge(ZipLodge);

        RestoreWithLodge(ZipLodge);

        Assert.Equal(1L, LodgesOfType(780));
    }

    [Fact]
    public void TestARefundedOrRevokedLodgeDoesNotComeBack()
    {
        Buy(780);
        RestoreWithLodge(ZipLodge, wallet: false);  // the claim or public zip pays it back
        RestoreWithLodge(null);
        Assert.Equal(0L, LodgesOfType(780));

        Assert.True(state.GrantItems(ME, 780));
        Sql("UPDATE wallet_log SET ts = ts - 10 WHERE account_id = $a");
        Sql("INSERT OR REPLACE INTO restore_repairs (account_id, payment, ts, given) VALUES ($a, 0, ?, 0)", Store.Now());  // a revoke
        RestoreWithLodge(ZipLodge);
        RestoreWithLodge(null);
        Assert.Equal(0L, LodgesOfType(780));
    }

    [Theory]
    [InlineData(true)]  // the record of a gift the account already held: nothing was handed over
    [InlineData(false)]  // a backup's copy sold, then the item got here
    public void TestTheCountOfAnItemHeldOnceIsTakenInTimeOrder(bool extraRecord)
    {
        if (extraRecord)
        {
            Assert.True(state.GrantItems(ME, 6101));
            Sql("INSERT INTO present_prizes (event, account_id, level, item, gm, ts) VALUES ('e', $a, 1, 6101, 0, ?)", Store.Now());
        }
        RestoreWith(Copy(6101, 9201));
        Sql("UPDATE wallet_log SET ts = ts - 10 WHERE account_id = $a");
        Sql("UPDATE present_prizes SET ts = ts - 10 WHERE account_id = $a");
        Assert.NotNull(state.WebSell(ME, Owned(6101).Single()).Balance);
        if (!extraRecord)
        {
            Sql("UPDATE wallet_log SET ts = ts - 10 WHERE account_id = $a");
            Assert.True(state.GrantItems(ME, 6101));
        }
        RestoreWith(Copy(6101, 9202));

        RestoreWith(Other);

        Assert.Equal(extraRecord ? 0 : 1, Owned(6101).Length);
    }

    [Fact]
    public void TestTheRepairGivesNoSecondCopyForAPaymentAKeptCopyStandsFor()
    {
        Buy(6106);
        DroppedByAnOlderRestore(6106);
        Sql("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 970, 6106, 0, '{}', 0)");  // the kept copy, without a row
        using (var con = state.Store.Open(ME))
            PlayerRows.AddAudit(con, "abc", "my-account", "account: profile replaced\ngot here, put back: 1\n");

        Assert.Empty(Parts(state.RepairRestores(apply: false)).Items.Where(l => (long)l["item"]! == 6106 && (int)l["given"]! > 0));
    }

    [Fact]
    public void TestABundleCopyThatWasSoldIsNotCounted()
    {
        Sql("INSERT INTO wallet_log (account_id, ts, currency, amount, after, summary, item_ids) VALUES ($a, ?, 'em', -60, 0, ?, '[6103,6106]')", Store.Now(), State.PAYMENT);
        Sql("INSERT INTO wallet_log (account_id, ts, currency, amount, after, summary, item_ids) VALUES ($a, ?, 'em', 5, 0, 'Sold: Test Refill', '[6103]')", Store.Now());
        Sql("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 971, 6103, 0, '{}', 7)");

        RestoreWith(Other);

        Assert.Empty(Owned(6103));
    }

    [Theory]
    [InlineData(true, 2)]  // the backup lacks the type: both come back
    [InlineData(false, 2)]  // the backup brings one of it: that one and one of the account's
    public void TestTwoLodgesOfATypeGotHereStayTwo(bool lacking, int lodges)
    {
        Assert.True(state.GrantItems(ME, 780, 2));
        RestoreWithLodge(ZipLodge);
        Assert.Equal(2L, LodgesOfType(780));

        RestoreWithLodge(lacking ? null : ZipLodge);

        Assert.Equal((long)lodges, LodgesOfType(780));
    }

    // ---- the special rewards of Hard daily missions (#1518)

    [Fact]
    public void TestASpecialRewardHeldOnceSurvivesABackupWithItFollowedByOneWithout()
    {
        using (var con = state.Store.Open(ME))
            state.GiveSpecialItem(con, 6101);

        RestoreWith(Copy(6101, 9201));
        RestoreWith(Other);

        Assert.Single(Owned(6101));
    }

    // ---- the real catalogue's limits

    [Theory]
    [InlineData(true)]  // own backups
    [InlineData(false)]  // public zips
    public void TestAStartKitHatWithALimitOfOneStaysExactlyOne(bool wallet)
    {
        var hat = Item(512, "Test Hat", "\"ownMultiple\": false");
        hat["client_type"] = 10;
        ChangeCatalogue(app => app["items"]!.AsArray().Add(hat));
        foreach (var copies in (string[])[Copy(512, 9401), Other, Other, Copy(512, 9402), Other])
        {
            RestoreWith(copies, wallet);
            Assert.Single(Owned(512));
        }
    }

    [Theory]
    [InlineData(true)]  // own backups without them: both stay
    [InlineData(false)]  // a public zip with both: the bought ones are refunded and do not come back
    public void TestALodgeAndAWeaponBoughtInABundle(bool own)
    {
        ChangeCatalogue(app => app["bundles"] = JsonNode.Parse("""[{"id": 23, "name": "Test Lodge Pack", "price": 60.0, "items": [780, 6101]}]"""));
        Assert.NotNull(state.WebBuy(ME, 23, true, 1, false));
        var em = (double)state.Wallet(ME)!["em"]!;
        if (own)
        {
            RestoreWith(Other);
            RestoreWith(Other);
            Assert.Equal((1, 1L), (Owned(6101).Length, LodgesOfType(780)));
            return;
        }

        File.Delete(Path.Combine(tmp, "backup.zip"));
        Restorer.Import(state, Zip(Copy(6101, 9201), ZipLodge, wallet: false), ME, tmp);
        Assert.Equal([9201L], Owned(6101));
        Assert.Empty(Owned(780));
        Assert.Equal(em + 60, (double)state.Wallet(ME)!["em"]!);
        RestoreWithLodge(null, wallet: false);

        Assert.Equal((0, 0, 0L), (Owned(6101).Length, Owned(780).Length, LodgesOfType(780)));
    }

    // ---- review round 3 of #2342

    /// <summary>A fill stores items only for an account that holds none, so it moves no time: the gift given before it is still counted.</summary>
    [Fact]
    public void TestAGiftOfABoughtItemGivenBeforeAFillIsKept()
    {
        Buy(6106);
        OldRestore();
        Buy(6106);
        Assert.True(state.GrantItems(ME, 6106));
        using (var con = state.Store.Open(ME))
            PlayerRows.AddAudit(con, "archive:1", "public by handle", "account: profile kept, only what it had no row for was added\n");
        Sql("UPDATE restore_audit SET ts = ts - 100 WHERE account_id = $a AND report LIKE '%profile kept%'");

        Restorer.Import(state, Zip(), ME, tmp);

        Assert.Equal(2, Owned(6106).Length);
    }

    [Fact]
    public void TestAGiftOfABoughtItemAnOlderClaimPutBackIsKept()
    {
        Buy(6106);
        Assert.True(state.GrantItems(ME, 6106));
        Sql("UPDATE wallet_log SET ts = ts - 1000 WHERE account_id = $a");
        using (var con = state.Store.Open(ME))
            PlayerRows.AddAudit(con, "archive:1", "public by handle", "account: profile replaced\nitems won or given here, put back: 1\n");
        Sql("UPDATE restore_audit SET ts = ts - 500 WHERE account_id = $a");

        Restorer.Import(state, Zip(), ME, tmp);

        Assert.Equal(2, Owned(6106).Length);
    }

    [Fact]
    public void TestWhatStaysUndecidedAfterAnApplyIsInTheUndoFile()
    {
        Assert.True(state.GrantItems(ME, 6106));
        Assert.True(state.GrantItems(ME, 6101));
        DroppedByAnOlderRestore(6106, 6101);
        Assert.True(state.GrantItems(ME, 6106));  // given again since: undecided
        var undo = new StringWriter();

        var (items, _, _) = Parts(state.RepairRestores(apply: true, undo: undo));

        Assert.Equal("in the undo file", (string)items.Single(l => (long)l["item"]! == 6106)["recorded"]!);
        Assert.Equal("[[6106,1]]", JsonNode.Parse(undo.ToString())!["undecided"]!.ToJsonString());
    }

    [Fact]
    public void TestASkillTheAccountHoldsAboveTheTopLevelIsNotLoweredAndABackupsValueIsCapped()
    {
        using (var con = state.Store.Open(ME))
            PlayerRows.SetSkill(con, "tracking", 5, Skills.Xp(999));
        var zip = TestZip.Own().Replace("Skill_list.json", $$"""{"weapon":{},"tracking":[{{TestZip.Zeros(59, "999")}}],"spotting":[{{TestZip.Zeros(59, "999")}}]}""").Write(tmp, "high.zip");

        Restorer.Import(state, zip, ME, tmp);

        Assert.Equal((Skills.Xp(999), Skills.Xp(Skills.MAX_LEVEL)), (Xp("tracking", 5), Xp("spotting", 5)));
    }

    // ---- #2712: a price refund and a restore's refund of the same copy

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APriceRefundAndARestoresRefundOfACopyNeverExceedItsPrice(bool priceFirst)
    {
        state.RecordPriceCuts();
        Buy(6101);  // 100 em$
        var em = (double)state.Wallet(ME)!["em"]!;
        void Cut()
        {
            state.LoadStoreItems(O("""{"items": {"6101": {"em": 80}}}"""));
            state.RecordPriceCuts();
            state.PayPriceCuts();
        }
        void Restore() => Restorer.Import(state, Zip(Copy(6101, 9201), wallet: false), ME, tmp);  // over the limit of one: the bought copy is refunded

        if (priceFirst) { Cut(); Restore(); }
        else { Restore(); Cut(); }

        Assert.Equal(em + 100, (double)state.Wallet(ME)!["em"]!);
    }
}
