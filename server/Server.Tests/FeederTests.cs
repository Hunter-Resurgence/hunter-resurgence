using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Bait feeders: the model of the fields (fresh fill, warm-up, top-up, last unit, penalty), the refill by event 23 and by Inventory/refillBarrel, and the backfill of feeders refilled before the rule.</summary>
public class FeederTests : StateTestBase
{
    const long Start = 1_800_000_000, Barrel = 300, Bait = 301, Pack = 302, Hour = 3600, Day = 86400;

    static JsonObject Catalogue()
    {
        var app = APP;
        app["items"]!.AsArray().Add(O("""{"id": 136, "name": "Test Barrel", "define": "TEST_BARREL", "type": 12, "bait_item": "TEST_BAIT", "units": null}"""));
        app["items"]!.AsArray().Add(O("""{"id": 137, "name": "Test Bait", "define": "TEST_BAIT", "type": 4, "units": {"count": 50, "name": "uses"}, "price": 30, "silver_price": 510, "notbuyable": 0}"""));
        app["items"]!.AsArray().Add(O("""{"id": 787, "name": "Test Refill Pack", "define": "TEST_PACK", "type": 38, "units": {"count": 25, "name": "units"}, "price": 105, "silver_price": 1785, "notbuyable": 0}"""));
        app["items"]!.AsArray().Add(O("""{"id": 791, "name": "Bait Site Refill", "define": "FEEDER_REFILL", "type": 37, "units": {"count": 1, "name": "uses"}, "price": 5, "silver_price": 85, "notbuyable": 0, "sellable": null}"""));
        foreach (var item in app["items"]!.AsArray().OfType<JsonObject>().Where(i => (long)i["id"]! is 136 or 137 or 787 or 791))  // what a built item definition reads
        {
            item["fit"] = new JsonObject();
            item["inventory"] = O("""{"slots": [0, 1], "capacity": 0, "weight": 1}""");
            item["group"] = 1;
            item["cat"] = 4;
            item["client_type"] = 4;
            item["image"] = "test_image";
            item["description"] = "Test.";
            item["variationname"] = null;
        }
        return app;
    }

    State Open(double clock, long? baitLimit = null, bool hiddenBait = false)
    {
        var catalogue = Catalogue();
        if (baitLimit is { } limit)
            catalogue["items"]!.AsArray().OfType<JsonObject>().Single(i => (long)i["id"]! == 137)["ownLimit"] = limit;
        if (hiddenBait)
            catalogue["items"]!.AsArray().OfType<JsonObject>().Single(i => (long)i["id"]! == 137)["hidden"] = 1;
        return new(Db, Py.DumpBytes(CONNECT), BASE, ICON, catalogue, LOCALE, TEXTURES) { Clock = () => clock };
    }

    public FeederTests()
    {
        state = Open(Start);
    }

    /// <summary>A feeder's metadata after a refill to `amount` at `at`.</summary>
    static JsonObject Filled(long amount, long at, JsonObject? md = null)
    {
        md ??= new JsonObject();
        foreach (var (key, value) in Feeders.Refill(md, amount, at)!)
            md[key] = value!.DeepClone();
        return md;
    }

    /// <summary>(status, amount, attractiveness, penalty_remaining) of the row at t.</summary>
    static JsonArray At(JsonObject md, long t)
    {
        var row = (JsonObject)md.DeepClone();
        Feeders.Refresh(row, t);
        return Shown(row);
    }

    static JsonArray Shown(JsonNode? md) => T(md!["feeder_status"], md["bait_amount"], md["bait_attractiveness"], md["penalty_remaining"]);

    [Fact]
    public void AFreshFillIsInactiveFor4HoursThenActiveAndLosesTenAUnitsADay()
    {
        var md = Filled(50, Start);
        Eq("""["Inactive", 50, 0, 0]""", At(md, Start));
        Eq("""["Inactive", 50, 0, 0]""", At(md, Start + 8639));
        Eq("""["Inactive", 49, 0, 0]""", At(md, Start + 4 * Hour - 1));  // one unit every 8,640 s
        Eq("""["Active", 49, 100, 0]""", At(md, Start + 4 * Hour));
        Eq("""["Active", 40, 100, 0]""", At(md, Start + Day + 1));
        Eq("""[0, "Inactive"]""", T(md["bait_attractiveness_org"], md["feeder_status"]));  // the stored fields are those of the fill: empty before, so no attractiveness
        Eq($"[{Start}, {Start}, {Start}, 50]", T(md["start_bait_ts"], md["start_attr_ts"], md["delay_start_ts"], md["bait_amount_org"]));
    }

    [Fact]
    public void ATopUpOfAnActiveFeederKeepsItActive()
    {
        var md = Filled(50, Start);
        var later = Start + Day + 1;
        Eq("""["Active", 40, 100, 0]""", At(md, later));
        Filled(50, later, md);
        Eq("""["Active", 50, 100, 0]""", At(md, later));  // no new warm-up
        Eq($"[{Start}, {later}, 100, 50]", T(md["delay_start_ts"], md["start_bait_ts"], md["bait_attractiveness_org"], md["bait_amount_org"]));
        Eq("""["Active", 49, 100, 0]""", At(md, later + 8640));
    }

    [Fact]
    public void TheLastUnitIsActiveAndTheFeederEmptiesAfterIt()
    {
        var md = Filled(50, Start);
        Eq("""["Active", 1, 100, 0]""", At(md, Start + 49 * 8640));
        Eq("""["Inactive", 0, 0, 0]""", At(md, Start + 50 * 8640));
        Eq("""["Inactive", 0, 0, 0]""", At(md, Start + 90 * 8640));
    }

    [Fact]
    public void AFillOfAnEmptyFeederRestartsTheWarmUp()
    {
        var md = Filled(50, Start);
        var empty = Start + 60 * 8640;
        Filled(30, empty, md);
        Eq($"[{empty}, 0]", T(md["delay_start_ts"], md["bait_attractiveness_org"]));
        Eq("""["Inactive", 30, 0, 0]""", At(md, empty + 8639));
        Eq("""["Inactive", 29, 0, 0]""", At(md, empty + 4 * Hour - 1));
        Eq("""["Active", 29, 100, 0]""", At(md, empty + 4 * Hour));
    }

    [Fact]
    public void AShotPutsAFeederInPenaltyFor30Minutes()
    {
        var md = Filled(50, Start);
        var shot = Start + 20000;
        md["shot_ts"] = shot;
        Eq("""["Penalty", 48, 0, 20]""", At(md, shot + 600));  // 20 minutes left
        Eq("""["Penalty", 48, 0, 1]""", At(md, shot + 1799));
        Eq("""["Active", 48, 100, 0]""", At(md, shot + 1800));
        Eq("""["Inactive", 0, 0, 0]""", At(md, Start + 60 * 8640 + 10));
        md["shot_ts"] = Start + 60 * 8640;
        Eq("""["Inactive", 0, 0, 0]""", At(md, Start + 60 * 8640 + 10));  // an empty feeder is not in penalty
    }

    [Fact]
    public void BaitThatIsNotAboveWhatIsLeftIsNoRefill()
    {
        var md = Filled(50, Start);
        Assert.Null(Feeders.Refill(md, 40, Start + Day + 1));  // 40 left: the game reports bait eaten too
        Assert.Null(Feeders.Refill(md, 10, Start + Day + 1));
        Assert.Null(Feeders.Refill(new JsonObject(), 0, Start));
        Assert.NotNull(Feeders.Refill(md, 41, Start + Day + 1));
    }

    [Fact]
    public void ARowWithoutTheModelsInputsIsLeftAsItIs()
    {
        var md = O("""{"reserve": 1, "bait_amount": 5, "feeder_status": "Active"}""");
        Feeders.Refresh(md, Start);
        Eq("""{"reserve": 1, "bait_amount": 5, "feeder_status": "Active"}""", md);
    }

    void Place(JsonObject md, long guid = Barrel)
    {
        using var con = state.Store.Open(ME);
        PlayerRows.AddItem(con, guid, 136, 23, null, md);
    }

    JsonObject Meta(long guid = Barrel) => Items()[guid.ToString()]!["metadata"]!.AsObject();

    JsonNode Listed(long guid, bool dict)
    {
        var own = dict
            ? Reply(state.InventoryDictReply(ME)).AsObject().SelectMany(kv => kv.Value!.AsArray())
            : Reply(state.InventoryListReply(ME)).AsArray().SelectMany(g => g!["own"]!.AsArray());
        return own.Single(o => (long)o!["id"]! == guid)!["metadata"]!;
    }

    // the broken state of the report: refilled to 50, the other fields still those of the old, empty, inactive feeder
    const string Broken = """
        {"reserve": 1, "bait_amount": 50, "bait_amount_org": 20, "start_bait_ts": 1000, "start_attr_ts": 1000, "delay_start_ts": 1000,
         "bait_attractiveness_org": 0, "bait_attractiveness": 0, "feeder_status": "Inactive", "penalty_remaining": 0}
        """;

    [Fact]
    public void BaitAddedInTheHuntRestartsTheFeederAndEveryReplyShowsItAtItsOwnTime()
    {
        Place(O(Broken));
        Eq("""["Inactive", 0, 0, 0]""", Shown(Meta()));  // the old fields: empty
        Hb(O("""{"event": 23, "item": "300", "metadata": {"bait_amount": 50}}"""));
        Eq("""["Inactive", 50, 0, 0]""", Shown(Meta()));
        state.Clock = () => Start + 4 * Hour;
        Eq("""["Active", 49, 100, 0]""", Shown(Meta()));
        Eq("""["Active", 49, 100, 0]""", Shown(Listed(Barrel, dict: false)));
        Eq("""["Active", 49, 100, 0]""", Shown(Listed(Barrel, dict: true)));
        Eq("""["Active", 49, 100, 0]""", Shown(state.Inventory(ME).Single(i => (string?)i!["guid"] == "300")!["metadata"]));
        Eq($"[{Start}, {Start}, 50, 0]", T(Meta()["start_bait_ts"], Meta()["delay_start_ts"], Meta()["bait_amount_org"], Meta()["bait_attractiveness_org"]));
        // bait added to a feeder that still has some: the amount restarts, the warm-up is over for good
        Hb(O("""{"event": 23, "item": "300", "metadata": {"bait_amount": 50}}"""));
        Eq("""["Active", 50, 100, 0]""", Shown(Meta()));
        Eq($"[{Start}, {Start + 4 * Hour}]", T(Meta()["delay_start_ts"], Meta()["start_bait_ts"]));
        // bait eaten (a lower amount) changes nothing
        Hb(O("""{"event": 23, "item": "300", "metadata": {"bait_amount": 10}}"""));
        Eq("""["Active", 50, 100, 0]""", Shown(Meta()));
    }

    [Fact]
    public void AHitOnABaitedAnimalStartsThePenaltyAndSavesNoBearBaited()
    {
        Place(Filled(50, Start));
        state.Clock = () => Start + 5 * Hour;
        Eq("""["Active", 48, 100, 0]""", Shown(Meta()));
        Hb(O("""{"event": 23, "item": "300", "metadata": {"bear_baited": 7, "other": 1}}"""));
        Eq("""["Penalty", 48, 0, 30]""", Shown(Meta()));
        Assert.Null(Meta()["bear_baited"]);
        Assert.Null(Meta()["other"]);
        state.Clock = () => Start + 5 * Hour + 30 * 60;
        Eq("""["Active", 48, 100, 0]""", Shown(Meta()));
        Hb(O("""{"event": 23, "item": "300", "metadata": {"bear_baited": 8}}"""));  // a later hit restarts it
        Eq("""["Penalty", 48, 0, 30]""", Shown(Meta()));
    }

    [Fact]
    public void AHitOnAnItemThatIsNotTheAccountsFeederChangesNothing()
    {
        Place(Filled(50, Start));
        state.CreateAccount(8, "second");
        using (var con = state.Store.Open(8))
            PlayerRows.AddItem(con, 400, 136, 23, null, Filled(50, Start));
        Hb(O("""{"event": 23, "item": "100", "metadata": {"bear_baited": 7, "other": 1}}"""));  // not a feeder
        foreach (var key in new[] { "bear_baited", "other", "shot_ts" })
            Assert.Null(Items()["100"]!["metadata"]![key]);
        using (var con = state.Store.Open(ME))
            PlayerRows.AddItem(con, 301, 136, 0, null, Filled(50, Start));  // the sender's feeder, still in the inventory
        Hb(O("""{"event": 23, "item": "301", "metadata": {"bear_baited": 7}}"""));
        foreach (var key in new[] { "bear_baited", "shot_ts" })
            Assert.Null(Items()["301"]!["metadata"]![key]);
        Hb(O("""{"event": 23, "item": "400", "metadata": {"bear_baited": 7}}"""));  // another account's
        using var other = state.Store.Open(8);
        Assert.Equal(1L, other.Rows("SELECT COUNT(*) FROM items WHERE account_id = $a AND guid = 400 AND json_extract(metadata, '$.shot_ts') IS NULL AND json_extract(metadata, '$.bear_baited') IS NULL").Single()[0]);
    }

    [Fact]
    public void AnEventWithoutBearBaitedStillMergesItsMetadata()
    {
        Place(Filled(50, Start));
        Hb(O("""{"event": 23, "item": "300", "metadata": {"other": 1}}"""));
        Eq("1", Meta()["other"]);
        Assert.Null(Meta()["shot_ts"]);
    }

    [Fact]
    public void ABaitAmountOnAnItemThatIsNotAFeederIsMerged()
    {
        Hb(O("""{"event": 23, "item": "100", "metadata": {"bait_amount": 7}}"""));
        Eq("""{"bait_amount": 7}""", Items()["100"]!["metadata"]);
    }

    [Fact]
    public void BaitAddedToAFeederNeverFilledSetsItsFields()
    {
        Place(O("""{"reserve": 1, "bait_attractiveness": 0}"""));
        Hb(O("""{"event": 23, "item": "300", "metadata": {"bait_amount": 10}}"""));
        Eq("""["Inactive", 10, 0, 0]""", Shown(Meta()));
        Eq($"[10, {Start}, {Start}]", T(Meta()["bait_amount_org"], Meta()["start_bait_ts"], Meta()["delay_start_ts"]));
        Eq("1", Meta()["reserve"]);
    }

    [Fact]
    public void AFeederRefilledBeforeTheRuleIsRecomputedByTheUpgradeFromItsRefillEventsAndByNoLaterStart()
    {
        Place(O(Broken));
        using (var con = state.Store.Open(ME))
            foreach (var (at, amount) in new[] { (Start, 30), (Start + 60, 40), (Start + 120, 50) })  // the game's three refills, which the server stored as `bait_amount` alone
                con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 23, ?, ?)", """{"event": 23, "item": "300", "metadata": {"bait_amount": """ + amount + "}}", (double)at + 0.5);
        var old = Items(state)["300"]!["metadata"]!.ToJsonString();
        Assert.Equal(old, Items(Open(Start + 4 * Hour))["300"]!["metadata"]!.ToJsonString());  // a database of this schema: every server that wrote it applied the rule
        using (var con = state.Store.Open())
            con.Script("PRAGMA user_version = 36");
        for (var run = 0; run < 2; run++)  // the upgrade, then a later start that changes nothing
        {
            var restarted = Open(Start + 4 * Hour);
            var md = Items(restarted)["300"]!["metadata"]!;
            Eq("""["Active", 49, 100, 0]""", Shown(md));  // warm-up from the first add, bait from the last
            Eq($"[{Start}, {Start + 120}, 50, 100]", T(md["delay_start_ts"], md["start_bait_ts"], md["bait_amount_org"], md["bait_attractiveness_org"]));
        }
    }

    [Fact]
    public void ARefillMadeAfterTheRuleIsLeftAloneByTheBackfill()
    {
        Place(O(Broken));
        Hb(O("""{"event": 23, "item": "300", "metadata": {"bait_amount": 50}}"""));
        using (var con = state.Store.Open(ME))  // bait eaten later: a lower amount, which the rule leaves alone
            con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 23, ?, ?)", """{"event": 23, "item": "300", "metadata": {"bait_amount": 10}}""", (double)Start + 600);
        using (var all = state.Store.Open())
            all.Script("PRAGMA user_version = 36");  // the upgrade looks at it
        var before = Meta().ToJsonString();
        var restarted = Open(Start);
        Assert.Equal(before, Items(restarted)["300"]!["metadata"]!.ToJsonString());
    }

    void Stock(long units = 20, long amount = 500)
    {
        using var con = state.Store.Open(ME);
        PlayerRows.AddItem(con, Bait, 137, 0, units, new JsonObject());
        con.Exec("UPDATE wallet SET amount = ? WHERE account_id = $a AND currency = 'gm'", amount);
    }

    byte[] Refill(string currency, long max = 50, long barrel = Barrel, bool buy = false, long? cost = null) =>
        state.RefillBarrelReply(ME, Encoding.UTF8.GetBytes($$"""{"oauth_access_token": "x", "barrel_id": {{barrel}}, "currency": "{{currency}}", "max_amount": {{max}}}"""), buy, cost);

    /// <summary>The gm$ wallet, every item row and the barrel's fields: what a refill that fails must leave as it was.</summary>
    string Snapshot()
    {
        using var con = state.Store.Open(ME);
        return $"{state.Wallet(ME)["gm"]} {state.Wallet(ME)["em"]} {string.Join(';', con.Rows("SELECT guid, item_id, slot, units FROM items WHERE account_id = $a ORDER BY guid").Select(r => string.Join(',', r)))} {Meta().ToJsonString()}";
    }

    long BaitOwned()
    {
        using var con = state.Store.Open(ME);
        return Convert.ToInt64(con.Scalar("SELECT COALESCE(SUM(units), 0) FROM items WHERE account_id = $a AND item_id = 137"));
    }

    /// <summary>#2510: `store_items` prices the refill service; a refill dearer than the game started with, or than the page showed, is refused.</summary>
    [Fact]
    public void TheRefillChargesThePriceInForceAndNeverMoreThanWasShown()
    {
        Place(O(Broken));
        Stock();
        var before = Snapshot();  // Snapshot connects, so before the start of the game below
        state.ConnectReply(ME, "start");
        state.LoadStoreItems(JsonNode.Parse("""{"items": {"791": {"gm": 90}}}"""));

        Assert.Equal(90, (long)state.AccountFeeders(ME)["refill_price"]!["gm"]!);
        Eq("""{"success": false}""", Reply(Refill("silver")));  // the game still shows 85
        var page = state.AccountRefill(ME, Barrel, """{"currency": "gm", "max_amount": 50, "max_price": 85}"""u8.ToArray());  // the page showed 85
        Assert.False((bool)page.Body!["success"]!);
        Assert.Equal("price_changed", (string)page.Body!["status"]!);
        Assert.Equal(before, Snapshot());

        state.LoadStoreItems(JsonNode.Parse("""{"items": {"791": {"gm": 60}}}"""));
        Eq("60.0", Reply(Refill("silver"))["price"]!);
    }

    [Fact]
    public void TheBaitSitesRefillMovesTheBaitIntoTheFeederAndCharges()
    {
        Place(O(Broken));
        Stock();
        var reply = Reply(Refill("silver"));
        Eq($$$"""{"price": 85.0, "success": true, "metadata": {"start_attr_ts": {{{Start}}}, "bait_attractiveness": 0, "feeder_status": "Inactive", "bait_amount": 20, "start_bait_ts": {{{Start}}}, "bait_amount_org": 20}}""", reply);
        Eq("""["Inactive", 20, 0, 0]""", Shown(Meta()));
        Eq($"[{Start}, 0]", T(Meta()["delay_start_ts"], Meta()["bait_attractiveness_org"]));
        Eq("415", state.Wallet(ME)["gm"]);
        using (var con = state.Store.Open(ME))
            Assert.Null(con.Scalar("SELECT units FROM items WHERE account_id = $a AND guid = 301"));  // the used-up bait stack is deleted (#1802)
        Eq("""{"success": false}""", Reply(Refill("silver")));  // no bait left
        Eq("415", state.Wallet(ME)["gm"]);
    }

    [Fact]
    public void AUsedUpBaitStackOrPackKeepsItsRowAtZeroWhileAHuntRuns()
    {
        Place(O(Broken));
        using (var con = state.Store.Open(ME))
        {
            PlayerRows.AddItem(con, Pack, 787, 0, 1, new JsonObject());
            con.Exec("INSERT INTO expeditions (account_id, location_id, start_ts, first_event) VALUES ($a, 0, ?, 0)", Start);  // a hunt, open now
        }
        Stock(units: 20);
        Assert.True((bool)Reply(Refill("pack"))["success"]!);
        using var check = state.Store.Open(ME);
        Eq("[0, 0]", T(Py.FromSql(check.Scalar("SELECT units FROM items WHERE account_id = $a AND guid = 302")), Py.FromSql(check.Scalar("SELECT units FROM items WHERE account_id = $a AND guid = 301"))));  // the next connect's quantity-0 report deletes them
    }

    [Fact]
    public void AGuidTheGameStillHoldsIsNeverFreedForADeliveryInTheHunt()
    {
        Place(O(Broken));
        using (var con = state.Store.Open(ME))
            con.Exec("INSERT INTO expeditions (account_id, location_id, start_ts, first_event) VALUES ($a, 0, ?, 0)", Start);
        Stock(units: 20);
        Assert.True((bool)Reply(Refill("silver"))["success"]!);  // the website spends the 20 the game still holds: the row stays at 0
        Hb(O("""{"event": 6, "item": "301", "parent_item": "", "quantity": 10}"""));  // the game uses 10 of the 20 the server no longer has: the row stays, at 0
        using (var con = state.Store.Open(ME))
        {
            Assert.Equal(0L, con.Scalar("SELECT units FROM items WHERE account_id = $a AND guid = 301"));
            var guid = (long)con.Scalar("SELECT MAX(guid) + 1 FROM items WHERE account_id = $a")!;  // a delivery's id (State.NextId)
            Assert.NotEqual(301, guid);
            PlayerRows.AddItem(con, guid, 137, 0, 10, new JsonObject());
            PlayerRows.MarkBought(con, guid, 137, "gm", 50, 1);
            Hb(O("""{"event": 6, "item": "301", "parent_item": "", "quantity": 10}"""));  // the game uses 10 more of the old stack
            Eq("10", Py.FromSql(con.Scalar("SELECT units FROM items WHERE account_id = $a AND guid = ?", guid)));
            Assert.NotNull(con.Scalar("SELECT 1 FROM purchases WHERE account_id = $a AND guid = ?", guid));
            Eq("0", State.Items(con, Start).Single(i => (string)i!["guid"]! == "301")!["units"]);  // what the next connect sends for the old stack (the delivery is guid 302, listed after it): exactly 0, which the game reports back
            Hb(O("""{"event": 6, "item": "301", "parent_item": "", "quantity": 0}"""));  // the next connect's report
            Assert.Null(con.Scalar("SELECT 1 FROM items WHERE account_id = $a AND guid = 301"));
        }
    }

    [Fact]
    public void ARefillPackPaysOneUseAndAFeederThatHasBaitKeepsItsWarmUp()
    {
        Place(Filled(30, Start - Day));
        using (var con = state.Store.Open(ME))
            PlayerRows.AddItem(con, Pack, 787, 0, 2, new JsonObject());
        Stock(units: 100);
        var reply = Reply(Refill("pack", max: 45));
        Eq("""[0.0, true, "Active", 45]""", T(reply["price"], reply["success"], reply["metadata"]!["feeder_status"], reply["metadata"]!["bait_amount"]));  // 20 left, 25 added
        using (var con = state.Store.Open(ME))
            Eq("[1, 75]", T(Py.FromSql(con.Scalar("SELECT units FROM items WHERE account_id = $a AND guid = 302")), Py.FromSql(con.Scalar("SELECT units FROM items WHERE account_id = $a AND guid = 301"))));
        Eq("500", state.Wallet(ME)["gm"]);
    }

    [Fact]
    public void TheLastUseOfARefillPackDeletesItsRow()
    {
        Place(O(Broken));
        using (var con = state.Store.Open(ME))
            PlayerRows.AddItem(con, Pack, 787, 0, 1, new JsonObject());
        Stock(units: 100);
        Assert.True((bool)Reply(Refill("pack"))["success"]!);
        using var check = state.Store.Open(ME);
        Assert.Null(check.Scalar("SELECT units FROM items WHERE account_id = $a AND guid = 302"));
    }

    [Fact]
    public void ARefillThatCannotBePaidOrIsNotAFeederChangesNothing()
    {
        Place(O(Broken));
        Stock(amount: 84);
        Eq("""{"success": false}""", Reply(Refill("silver")));  // 85 gm$ asked
        Eq("""{"success": false}""", Reply(Refill("pack")));  // no pack
        Eq("""{"success": false}""", Reply(Refill("bitcoin")));
        Eq("""{"success": false}""", Reply(Refill("silver", max: 0)));
        Eq("""{"success": false}""", Reply(Refill("silver", barrel: Bait)));  // not a feeder
        Eq("""{"success": false}""", Reply(state.RefillBarrelReply(ME, "not json"u8.ToArray())));
        Eq("""["Inactive", 0, 0, 0]""", Shown(Meta()));
        using var con = state.Store.Open(ME);
        Eq("[20, 84.0]", T(Py.FromSql(con.Scalar("SELECT units FROM items WHERE account_id = $a AND guid = 301")), Py.FromSql(con.Scalar("SELECT amount FROM wallet WHERE account_id = $a AND currency = 'gm'"))));
    }

    [Fact]
    public void ARefillThatBuysBaitBuysWholeStacksAndLeavesTheSurplus()
    {
        Place(O(Broken));
        Stock(units: 0, amount: 1000);  // the stack used up earlier: a row at 0 units
        var before = Snapshot();
        Eq("""{"success": false}""", Reply(Refill("silver", max: 20)));  // without buy_bait a refill with no bait is refused as before
        Assert.Equal(before, Snapshot());
        var reply = Reply(Refill("silver", max: 20, buy: true));
        Eq("[85.0, 510.0, true, 20]", T(reply["price"], reply["bait_price"], reply["success"], reply["metadata"]!["bait_amount"]));
        Eq("""["Inactive", 20, 0, 0]""", Shown(Meta()));
        Eq("405", state.Wallet(ME)["gm"]);  // the service and one stack
        Assert.Equal(30, BaitOwned());  // a 50-unit stack, 20 moved
        using var con = state.Store.Open(ME);
        Assert.Equal(1L, con.Rows("SELECT guid FROM items WHERE account_id = $a AND item_id = 137 AND units > 0").Count);
    }

    [Fact]
    public void ARefillUsesTheBaitOwnedFirstAndBuysOnlyWhatIsMissing()
    {
        Place(Filled(30, Start));
        Stock(units: 20, amount: 1000);
        var enough = Reply(Refill("silver", buy: true));  // 20 needed, 20 owned
        Eq("[85.0, 0.0, 50]", T(enough["price"], enough["bait_price"], enough["metadata"]!["bait_amount"]));
        Eq("915", state.Wallet(ME)["gm"]);
        Assert.Equal(0, BaitOwned());

        Place(Filled(25, Start), guid: 310);
        using (var con = state.Store.Open(ME))
            PlayerRows.AddItem(con, Bait, 137, 0, 5, new JsonObject());  // the first stack went with its last unit
        var missing = Reply(Refill("silver", barrel: 310, buy: true));  // 25 needed, 5 owned: one stack of 50 bought
        Eq("[85.0, 510.0, 50]", T(missing["price"], missing["bait_price"], missing["metadata"]!["bait_amount"]));
        Eq("320", state.Wallet(ME)["gm"]);
        Assert.Equal(30, BaitOwned());  // 5 + 50 - 25
    }

    [Fact]
    public void AHalfUsedFeederTakesOnlyWhatItNeedsAndBuysOnlyWhatIsMissing()
    {
        Place(Filled(25, Start));  // 25 of 50
        Stock(units: 30, amount: 1000);
        var owned = Reply(Refill("silver", buy: true));  // 25 needed, 30 owned: no purchase, 5 stay
        Eq("[85.0, 0.0, 50]", T(owned["price"], owned["bait_price"], owned["metadata"]!["bait_amount"]));
        Eq("915", state.Wallet(ME)["gm"]);
        Assert.Equal(5, BaitOwned());

        Place(Filled(25, Start), guid: 310);
        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE items SET units = 0 WHERE account_id = $a AND guid = 301");
        var bought = Reply(Refill("silver", barrel: 310, buy: true));  // owns none: one stack of 50, only the 25 needed go in
        Eq("[85.0, 510.0, 50]", T(bought["price"], bought["bait_price"], bought["metadata"]!["bait_amount"]));
        Eq("320", state.Wallet(ME)["gm"]);
        Assert.Equal(25, BaitOwned());
    }

    [Fact]
    public void ABoughtBaitStackIsAPurchaseLikeTheStoresSoARestoreKeepsIt()
    {
        Place(O(Broken));
        Stock(units: 0, amount: 1000);
        Reply(Refill("silver", max: 20, buy: true));
        using var con = state.Store.Open(ME);
        var rows = con.Rows("SELECT item_id, currency, paid FROM purchases WHERE account_id = $a AND item_id = 137");
        Eq("[[137, \"gm\", 510]]", new JsonArray(rows.Select(r => (JsonNode?)T(Convert.ToInt64(r[0]), (string)r[1], Convert.ToInt64(r[2]))).ToArray()));
    }

    [Fact]
    public void ABaitThatCostsMoreThanThePageShowedIsRefusedAndNothingIsCharged()
    {
        Place(O(Broken));
        Stock(units: 0, amount: 1000);
        var before = Snapshot();
        Eq("""{"success": false, "status": "price_changed"}""", Reply(Refill("silver", max: 20, buy: true, cost: 509)));
        Assert.Equal(before, Snapshot());
        var reply = Reply(Refill("silver", max: 20, buy: true, cost: 510));  // the cost it showed is what it is now
        Eq("[85.0, 510.0, true]", T(reply["price"], reply["bait_price"], reply["success"]));
    }

    [Fact]
    public void ABaitTheWebsiteStoreHidesIsNotBoughtButTheOwnedOneStillFills()
    {
        state = Open(Start, hiddenBait: true);
        Place(O(Broken));
        Stock(units: 5, amount: 1000);
        var before = Snapshot();
        Eq("""{"success": false}""", Reply(Refill("silver", buy: true)));  // 5 owned, 45 more would have to be bought
        Assert.Equal(before, Snapshot());
        Assert.True((bool)Reply(Refill("silver", max: 5, buy: true))["success"]!);
    }

    [Fact]
    public void APackPaysTheServiceAndTheBaitIsBoughtInGm()
    {
        Place(O(Broken));
        Stock(units: 0, amount: 1000);
        using (var con = state.Store.Open(ME))
            PlayerRows.AddItem(con, Pack, 787, 0, 2, new JsonObject());
        var reply = Reply(Refill("pack", max: 20, buy: true));
        Eq("[0.0, 510.0, true]", T(reply["price"], reply["bait_price"], reply["success"]));
        Eq("490", state.Wallet(ME)["gm"]);  // the stack only: the pack paid the service
        using var con2 = state.Store.Open(ME);
        Eq("[1, 30]", T(Py.FromSql(con2.Scalar("SELECT units FROM items WHERE account_id = $a AND guid = 302")), BaitOwned()));
    }

    [Fact]
    public void AnEmRefillBuysTheBaitForEm()
    {
        Place(O(Broken));
        Stock(units: 0, amount: 1000);
        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE wallet SET amount = 100 WHERE account_id = $a AND currency = 'em'");
        var reply = Reply(Refill("gold", max: 20, buy: true));
        Eq("[5.0, 30.0, true]", T(reply["price"], reply["bait_price"], reply["success"]));
        Eq("[65, 1000]", T(state.Wallet(ME)["em"], state.Wallet(ME)["gm"]));  // the service and one stack, em$ only
        Assert.Equal(30, BaitOwned());
    }

    [Fact]
    public void ABaitOnSaleIsBoughtAtTheSalePrice()
    {
        state.LoadStoreSales(SALES(137, 50, "[\"gm\"]"));  // the bait at half price in gm$
        Place(O(Broken));
        Stock(units: 0, amount: 1000);
        var before = Snapshot();
        Eq("""{"success": false, "status": "price_changed"}""", Reply(Refill("silver", max: 20, buy: true, cost: 254)));  // the sale is 255
        Assert.Equal(before, Snapshot());
        var reply = Reply(Refill("silver", max: 20, buy: true, cost: 255));
        Eq("[85.0, 255.0, true]", T(reply["price"], reply["bait_price"], reply["success"]));
        Eq("660", state.Wallet(ME)["gm"]);
    }

    [Fact]
    public void ARefillThatBuysBaitAndFailsChangesNothing()
    {
        Place(O(Broken));
        Stock(units: 0, amount: 594);  // the service (85) and a stack (510) cost 595
        using (var con = state.Store.Open(ME))
            PlayerRows.AddItem(con, Pack, 787, 0, 2, new JsonObject());
        var before = Snapshot();
        Eq("""{"success": false}""", Reply(Refill("silver", buy: true)));
        Assert.Equal(before, Snapshot());
        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE wallet SET amount = 509 WHERE account_id = $a AND currency = 'gm'");
        before = Snapshot();
        Eq("""{"success": false}""", Reply(Refill("pack", buy: true)));  // the pack pays the service, the stack is gm$ and 509 is short
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public void ARefillThatWouldPassTheBaitsOwnLimitChangesNothing()
    {
        state = Open(Start, baitLimit: 1);
        Place(O(Broken));
        Stock(units: 5, amount: 1000);  // one row is the limit: a bought stack is a second
        var before = Snapshot();
        Eq("""{"success": false}""", Reply(Refill("silver", buy: true)));
        Assert.Equal(before, Snapshot());
        var reply = Reply(Refill("silver", max: 5, buy: true));  // the 5 owned still fill it, nothing is bought
        Eq("[85.0, 0.0, true]", T(reply["price"], reply["bait_price"], reply["success"]));
        Eq("915", state.Wallet(ME)["gm"]);
    }
}
