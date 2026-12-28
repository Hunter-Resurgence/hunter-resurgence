using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>#928: an item bought here, or one a restore brought, is sold back for 40 % of its price, rounded down, in the currency paid; what the purchase records cannot prove, or is in use, is refused.
/// ME has 182 em$ and 33 gm$ and owns the start items 512 (lodge, guid 100) and 10 (backpack, guid 200).</summary>
public class SellBackTests : StateTestBase
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));

    // fictional values only. 1: a rifle (own limit 5), half price today; 7: one of each, em$ 100 or gm$ 1000; 6: a one-use item; 8: an ammunition; 9: gm$ 1001; 11: not for sale; 12 and 13: cheap; 512: a start item
    const string Catalogue = """
        {"species": [], "reserves": [], "locations": [],
         "items": [
           {"id": 1, "name": "Test Rifle", "subcat": {"id": 0}, "price": 100, "silver_price": 4000, "hidden": 0, "ownMultiple": true, "ownLimit": 5, "inventory": {}, "fit": {}},
           {"id": 6, "name": "Test Refill", "subcat": {"id": 0}, "price": 5, "hidden": 0, "ownMultiple": false, "units": {"count": 1, "name": "uses"}, "inventory": {}, "fit": {}},
           {"id": 7, "name": "Test Limited", "subcat": {"id": 0}, "price": 100, "silver_price": 1000, "hidden": 0, "ownMultiple": false, "inventory": {}, "fit": {}},
           {"id": 8, "name": "Test Ammo", "cat": 3, "subcat": {"id": 0}, "price": 10, "silver_price": 100, "hidden": 0, "units": {"count": 10, "name": "rounds"}, "inventory": {}, "fit": {}},
           {"id": 9, "name": "Test Restored", "subcat": {"id": 0}, "price": 50, "silver_price": 1001, "hidden": 0, "inventory": {}, "fit": {}},
           {"id": 11, "name": "Test Event", "subcat": {"id": 0}, "price": 50, "silver_price": 100, "notbuyable": 1, "hidden": 0, "inventory": {}, "fit": {}},
           {"id": 12, "name": "Test Cheap", "subcat": {"id": 0}, "price": 2, "hidden": 0, "inventory": {}, "fit": {}},
           {"id": 13, "name": "Test Odd", "subcat": {"id": 0}, "price": 7, "hidden": 0, "inventory": {}, "fit": {}},
           {"id": 14, "name": "Test Gm Sale", "subcat": {"id": 0}, "price": 10, "silver_price": 500, "hidden": 0, "inventory": {}, "fit": {}},
           {"id": 811, "name": "Test Loadout Slot", "subcat": {"id": 0}, "price": 20, "silver_price": 400, "hidden": 0, "inventory": {}, "fit": {}},
           {"id": 7010, "name": "Test Rustic Rack", "define": "TROPHY_LODGE_RUSTIC_GUNRACK", "subcat": {"id": 0}, "price": 10, "hidden": 1, "inventory": {}, "fit": {}},
           {"id": 7011, "name": "Test Classy Rack", "define": "TROPHY_LODGE_CLASSY_GUNRACK", "subcat": {"id": 0}, "price": 10, "hidden": 1, "inventory": {}, "fit": {}},
           {"id": 512, "name": "Test Start", "subcat": {"id": 0}, "price": 100, "silver_price": 2000, "hidden": 0, "inventory": {}, "fit": {}}],
         "categories": [{"id": 1, "title": "Weapons", "subcategories": [{"id": 0, "title": "Rifles"}], "default": 0}],
         "bundles": [{"id": 21, "name": "Test Pack", "price": 60.0, "items": [13]}]}
        """;

    // item 1 is half price in em$ (a sale of its own: the gm$ price stays), item 14 is 20 % off in gm$ (500 gm$ costs 400)
    const string Sales = """
        [{"name": "Half", "from": "2020-01-01T00:00:00Z", "until": "2100-01-01T00:00:00Z", "percent": 50, "currencies": ["em"], "items": [1]},
         {"name": "Gm", "from": "2020-01-01T00:00:00Z", "until": "2100-01-01T00:00:00Z", "percent": 20, "currencies": ["gm"], "items": [14]}]
        """;

    public SellBackTests() => state = Make(Db);

    static State Make(string file)
    {
        var made = new State(file, Py.DumpBytes(CONNECT), BASE, ICON, (JsonObject)JsonNode.Parse(Catalogue)!, LOCALE, TEXTURES, offline: false);
        made.LoadStoreSales((JsonArray)JsonNode.Parse(Sales)!);
        return made;
    }

    double Balance(string currency, long account = ME)
    {
        using var con = state.Store.Open(account);
        return Convert.ToDouble(con.Scalar("SELECT amount FROM wallet WHERE account_id = $a AND currency = ?", currency));
    }

    void AddGm(double amount)
    {
        using var con = state.Store.Open(ME);
        State.AddCurrency(con, "gm", amount, "test");
    }

    long ItemCount(long account = ME)
    {
        using var con = state.Store.Open(account);
        return (long)con.Scalar("SELECT COUNT(*) FROM items WHERE account_id = $a")!;
    }

    long LastGuid()
    {
        using var con = state.Store.Open(ME);
        return (long)con.Scalar("SELECT MAX(guid) FROM items WHERE account_id = $a")!;
    }

    long Bought(long id, bool gms = false)
    {
        Assert.NotNull(state.WebBuy(ME, id, false, 1, gms));
        return LastGuid();
    }

    void Refused(long guid, string why)
    {
        var (items, em, gm) = (ItemCount(), Balance("em"), Balance("gm"));
        var (offer, balance, got) = state.WebSell(ME, guid);
        Assert.Null(offer);
        Assert.Null(balance);
        Assert.Equal(why, got);
        Assert.Equal((items, em, gm), (ItemCount(), Balance("em"), Balance("gm")));  // nothing changes
    }

    /// <summary>Paying 100 em$, 50 em$ (half price today), 7 em$ (2.8 rounds down to 2), 4,000 gm$ or 400 gm$ (a gm$ sale off 500) and selling the copy back: the copy goes, 40 % of the price paid comes back in that currency, one wallet row says so.</summary>
    [Theory]
    [InlineData(7L, false, 100.0, 40L)]
    [InlineData(1L, false, 50.0, 20L)]   // a sale price: 40 % of what was paid, never of the list price
    [InlineData(13L, false, 7.0, 2L)]
    [InlineData(1L, true, 4000.0, 1600L)]
    [InlineData(14L, true, 400.0, 160L)]  // a gm$ sale: 40 % of the discounted gm$ price, not of the 500 list price
    public void SellingACopyBoughtHerePaysFortyPercentOfThePricePaidInTheCurrencyPaid(long item, bool gms, double price, long refund)
    {
        AddGm(5000);
        var currency = gms ? "gm" : "em";
        var (before, other, items) = (Balance(currency), Balance(gms ? "em" : "gm"), ItemCount());
        var guid = Bought(item, gms);
        Assert.Equal(before - price, Balance(currency));

        var (offer, balance, why) = state.WebSell(ME, guid);

        Assert.Equal((new State.SellBackOffer(item, currency, refund), ""), (offer, why));
        Assert.Equal(before - price + refund, balance!.GetValue<double>());
        Assert.Equal((before - price + refund, other, items), (Balance(currency), Balance(gms ? "em" : "gm"), ItemCount()));  // the other wallet is not touched, the copy is gone
        using var con = state.Store.Open(ME);
        var row = con.Rows("SELECT currency, amount, summary, item_ids FROM wallet_log WHERE account_id = $a ORDER BY n DESC")[0];
        Assert.Equal((currency, (double)refund, "Sold: " + (item switch { 7 => "Test Limited", 13 => "Test Odd", 14 => "Test Gm Sale", _ => "Test Rifle" }), $"[{item}]"), ((string)row[0], Convert.ToDouble(row[1]), (string)row[2], (string)row[3]));
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM purchases WHERE account_id = $a AND guid = ?", guid));
        Assert.Equal("unknown", state.WebSell(ME, guid).Why);  // no undo, and no second sale
    }

    [Fact]
    public void WhatIsInUseOrNotProvenBoughtHereIsRefusedWithItsReason()
    {
        AddGm(10000);
        Refused(Bought(8, true), "ammunition");
        Refused(Bought(6), "consumable");
        Refused(Bought(12), "too_cheap");  // 40 % of 2 em$ is 0

        var equipped = Bought(7, true);
        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE items SET slot = 4 WHERE account_id = $a AND guid = ?", equipped);
        Refused(equipped, "equipped");

        var placed = Bought(1, true);
        using (var con = state.Store.Open(ME))
            con.Exec("""UPDATE items SET metadata = '{"__position": {"x": 1.0, "y": 2.0, "z": 3.0}}' WHERE account_id = $a AND guid = ?""", placed);
        Refused(placed, "placed");

        Assert.True(state.GrantItems(ME, 1));  // a grant is not a purchase
        Refused(LastGuid(), "no_proof");
        Refused(100, "no_proof");  // the start kit is not a purchase
        Refused(999_999, "unknown");

        var hunted = Bought(13);
        var now = (long)Py.Now();
        using (var con = state.Store.Open(ME))
            con.Exec("INSERT INTO expeditions (account_id, start_ts, last_seen) VALUES ($a, ?, ?)", now, now);
        Refused(hunted, "hunting");  // the game holds the inventory during a hunt
        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE expeditions SET end_ts = ? WHERE account_id = $a", now);
        Assert.NotNull(state.WebSell(ME, hunted).Offer);
    }

    /// <summary>The Inventory Loadout slot (811) made a loadouts row when it was delivered: its copy, bought or restored, is not sold back.</summary>
    [Fact]
    public void TheLoadoutSlotItemIsRefusedAsAServiceBoughtOrRestored()
    {
        Refused(Bought(811), "service");
        Assert.True(state.GrantItems(ME, 811));
        var restored = LastGuid();
        using (var con = state.Store.Open(ME))
            PlayerRows.MarkRestored(con, restored, 811);
        Refused(restored, "service");
    }

    /// <summary>A weapon on a rack of one of the account's lodges is in use: refused as placed. The game's `weapon_id` is an item type id, so a copy whose guid happens to equal a racked number sells.</summary>
    [Fact]
    public void AWeaponOnALodgeRackIsRefusedAsPlaced()
    {
        var (mounted, spare) = (Bought(7), Bought(13));
        void Rack(long weaponId)
        {
            using var con = state.Store.Open(ME);
            con.Exec("DELETE FROM lodges WHERE account_id = $a");
            PlayerRows.AddLodge(con, "/game/user/lodge", "1", new JsonObject { ["id"] = 1, ["animal_slots"] = new JsonArray(), ["weapon_slots"] = new JsonArray(new JsonObject { ["slot_id"] = 0, ["weapon_id"] = weaponId, ["rotation"] = 0 }) });
        }
        Rack(7);
        Refused(mounted, "placed");
        Rack(spare);  // a type number that is the spare's guid
        Assert.True(Offered(spare));
        Assert.NotNull(state.WebSell(ME, spare).Offer);
        Assert.Equal([[spare]], Hung(1));
    }

    /// <summary>Lodge <paramref name="id"/> of layout <paramref name="engine"/> (3 rustic, rack item 7010; 1 classy, 7011; 99 unknown to the catalogue), its two stored rows, with these weapons on its rack.</summary>
    void Lodge(int id, int engine, params long[] weapons)
    {
        var slots = string.Join(", ", weapons.Select((w, i) => $$"""{"slot_id": {{500 + i}}, "weapon_id": {{w}}, "rotation": 0}"""));
        var lodge = (JsonObject)JsonNode.Parse($$"""{"id": {{id}}, "lodge_engine_id": {{engine}}, "animal_slots": [], "weapon_slots": [{{slots}}]}""")!;
        using var con = state.Store.Open(ME);
        PlayerRows.AddLodge(con, "/game/user/lodges", $"{id}", lodge);
        PlayerRows.AddLodge(con, "/game/user/lodge", $"{id}", lodge.DeepClone());
    }

    /// <summary>The weapon ids of each stored row of lodge <paramref name="id"/>.</summary>
    long[][] Hung(int id)
    {
        using var con = state.Store.Open(ME);
        return [.. con.Rows("SELECT node FROM lodges WHERE account_id = $a AND id = ?", $"{id}")
            .Select(r => JsonNode.Parse((string)r[0])!["weapon_slots"]!.AsArray().Select(w => (long)w!["weapon_id"]!).ToArray())];
    }

    void Own(long item)
    {
        using var con = state.Store.Open(ME);
        con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) SELECT $a, MAX(guid) + 1, ?, 0, '{}', NULL FROM items WHERE account_id = $a", item);
    }

    bool Offered(long guid) => state.WebInventory(ME)["items"]!.AsArray().Single(i => (long)i!["guid"]! == guid)!["sell"] is not null;

    /// <summary>#2198: the game hides the weapons of a lodge without its gun rack, so one that hangs only in such lodges sells, and the sale takes it down.</summary>
    [Fact]
    public void AWeaponThatHangsOnlyWithoutItsGunRackSellsAndComesDown()
    {
        var (mounted, other) = (Bought(7), Bought(13));
        Lodge(1, 3, 7, 13);
        Lodge(2, 3, 7);

        Assert.True(Offered(mounted));
        Assert.NotNull(state.WebSell(ME, mounted).Offer);

        Assert.Equal([[13L], [13L]], Hung(1));
        Assert.Equal([[], []], Hung(2));
        Assert.True(Offered(other));
    }

    [Theory]  // #2227: the sale reads the layout number as the reply does (3: the rustic one, its rack not owned)
    [InlineData("\"3\"", "\"3\"", true)]
    [InlineData("3", null, true)]
    [InlineData("\"x\"", "3", true)]
    [InlineData("99", "3", true)]   // the rows differ: the single lodge's wins (99: unknown to the catalogue)
    [InlineData("3", "99", false)]
    public void AWeaponSellsWhenTheLodgesLayoutHasAGunRackNotOwned(string? list, string? one, bool sells)
    {
        var mounted = Bought(7);
        using (var con = state.Store.Open(ME))
            foreach (var (path, engine) in new[] { ("/game/user/lodges", list), ("/game/user/lodge", one) })
            {
                var lodge = (JsonObject)JsonNode.Parse($$"""{"id": 1, "animal_slots": [], "weapon_slots": [{"slot_id": 500, "weapon_id": 7, "rotation": 0}]}""")!;
                if (engine is not null) lodge["lodge_engine_id"] = JsonNode.Parse(engine);
                PlayerRows.AddLodge(con, path, "1", lodge);
            }

        if (!sells)
        {
            Refused(mounted, "placed");
            return;
        }
        Assert.True(Offered(mounted));
        Assert.NotNull(state.WebSell(ME, mounted).Offer);
        Assert.Equal([[], []], Hung(1));
    }

    /// <summary>#2198: one lodge with its rack, or with one the catalogue does not know, keeps the weapon, whatever the others say; nothing is taken down.</summary>
    [Theory]
    [InlineData(3, 7010L)]   // the rack owned
    [InlineData(99, null)]   // unknown
    [InlineData(1, 7011L)]   // a second lodge with its rack, the first without
    public void AWeaponThatALodgeMayShowIsRefusedAsPlaced(int engine, long? rack)
    {
        var (mounted, free) = (Bought(7), Bought(13));
        Lodge(4, engine == 3 ? 1 : 3, 13);  // beside it, a weapon on a lodge without its rack
        if (rack is { } owned) Own(owned);
        if (engine == 1) Lodge(1, 3, 7);
        Lodge(2, engine, 7);

        Assert.Equal((true, false), (Offered(free), Offered(mounted)));
        Refused(mounted, "placed");
        Assert.Equal([[7L], [7L]], Hung(2));
    }

    /// <summary>A rack id that is no whole number the game could mean (1e20, a decimal, a text, null) names no item type: the inventory and a single sale still answer, and the copy beside it sells (#1290).</summary>
    [Fact]
    public void ARackWeaponIdThatIsNoWholeNumberKeepsNoCopyAndBreaksNoRead()
    {
        var (mounted, spare) = (Bought(7), Bought(13));
        using (var con = state.Store.Open(ME))
        {
            con.Exec("DELETE FROM lodges WHERE account_id = $a");
            PlayerRows.AddLodge(con, "/game/user/lodge", "1", (JsonObject)JsonNode.Parse($$"""{"id": 1, "animal_slots": [], "weapon_slots": [{"slot_id": 0, "weapon_id": 1e20}, {"slot_id": 1, "weapon_id": 5.5}, {"slot_id": 2, "weapon_id": "13"}, {"slot_id": 3, "weapon_id": null}, {"slot_id": 4, "weapon_id": 7.0}]}""")!);
        }
        var offers = state.WebInventory(ME)["items"]!.AsArray().ToDictionary(i => (long)i!["guid"]!, i => i!["sell"]);
        Assert.Null(offers[mounted]);  // a whole real names the type, as in SQL
        Assert.NotNull(offers[spare]);  // a text names nothing
        Refused(mounted, "placed");
        Assert.NotNull(state.WebSell(ME, spare).Offer);
    }

    [Fact]
    public void AnOfferNeedsTheWalletOfItsCurrencyAndSaysSoInsteadOfUnknown()
    {
        var guid = Bought(7);
        using (var con = state.Store.Open(ME))
            con.Exec("DELETE FROM wallet WHERE account_id = $a AND currency = 'em'");
        Refused(guid, "no_wallet");
    }

    [Fact]
    public void ASoldLimitedItemCanBeBoughtAgain()
    {
        var guid = Bought(7);
        Assert.Null(state.WebBuy(ME, 7, false, 1));  // one of each
        Assert.NotNull(state.WebSell(ME, guid).Offer);
        Assert.NotNull(state.WebBuy(ME, 7, false, 1));
    }

    /// <summary>#2510: after `store_items` changed a price a bought copy still pays its share of what was paid, and a restored one the catalogue's gm$ price or a lower one in force, never a raised one.</summary>
    [Fact]
    public void AChangedPriceLeavesABoughtCopysRefundAndOnlyEverLowersARestoredOnes()
    {
        long Refund(long guid) => state.WebSell(ME, guid).Offer!.Refund;
        long Restored()
        {
            Assert.True(state.GrantItems(ME, 9));
            var guid = LastGuid();
            using var con = state.Store.Open(ME);
            PlayerRows.MarkRestored(con, guid, 9);
            return guid;
        }
        void Items(string block) => state.LoadStoreItems(JsonNode.Parse(block));

        var bought = Bought(7);  // 100 em$
        Items("""{"items": {"7": {"em": 500}, "9": {"gm": 9000}}}""");
        Assert.Equal(40, Refund(bought));
        Assert.Equal(400, Refund(Restored()));  // 40 % of the catalogue's 1,001, not of 9,000
        Items("""{"items": {"9": {"gm": 500}}}""");
        Assert.Equal(200, Refund(Restored()));
        Items("""{"items": {"9": {"buyable": false}}}""");
        Assert.Equal(400, Refund(Restored()));  // taken out of the store: an owned copy sells as before
        Items("{}");
        state.LoadStoreSales(JsonNode.Parse("""[{"name": "Most", "from": "2020-01-01T00:00:00Z", "until": "2100-01-01T00:00:00Z", "percent": 90, "currencies": ["gm"], "items": [9]}]"""));
        Assert.Equal(400, Refund(Restored()));  // a sale changes nothing, as before
    }

    [Fact]
    public void ARestoredCopySellsForFortyPercentOfTheCatalogueGmPriceInGmAndARestoredStartItemOrOneTheStoreDoesNotSellIsRefused()
    {
        Assert.True(state.GrantItems(ME, 9));
        var guid = LastGuid();
        using (var con = state.Store.Open(ME))
            PlayerRows.MarkRestored(con, guid, 9);
        var (gm, em) = (Balance("gm"), Balance("em"));

        var (offer, _, why) = state.WebSell(ME, guid);

        Assert.Equal((new State.SellBackOffer(9, "gm", 400), ""), (offer, why));  // 40 % of 1001, rounded down
        Assert.Equal((gm + 400, em), (Balance("gm"), Balance("em")));

        using (var con = state.Store.Open(ME))
            PlayerRows.MarkRestored(con, 100, 512);
        Refused(100, "start_kit");

        Assert.True(state.GrantItems(ME, 11));
        var event11 = LastGuid();
        using (var con = state.Store.Open(ME))
            PlayerRows.MarkRestored(con, event11, 11);
        Refused(event11, "not_sold");

        // an item the catalogue sells in em$ only has a derived gm$ price (17 x 7): a restored copy of it is never sold back for gm$
        Assert.True(state.GrantItems(ME, 13));
        var derived = LastGuid();
        using (var con = state.Store.Open(ME))
            PlayerRows.MarkRestored(con, derived, 13);
        Refused(derived, "not_sold");
    }

    /// <summary>A restored copy of a start item sells when the account owns more copies than the kit gives; the last kit copy does not.</summary>
    [Fact]
    public void ARestoredStartItemSellsOnlyBeyondTheKitsCount()
    {
        using (var con = state.Store.Open(ME))
            PlayerRows.MarkRestored(con, 100, 512);
        var extra = Restored(512);

        Assert.Equal(new State.SellBackOffer(512, "gm", 800), state.WebSell(ME, extra).Offer);  // 40 % of 2000
        Refused(100, "start_kit");  // one copy left, the kit's
    }

    long Restored(long item, long slot = 0)
    {
        Assert.True(state.GrantItems(ME, item));
        var guid = LastGuid();
        using var con = state.Store.Open(ME);
        PlayerRows.MarkRestored(con, guid, item);
        con.Exec("UPDATE items SET slot = ? WHERE account_id = $a AND guid = ?", slot, guid);
        return guid;
    }

    /// <summary>#1100: an account that only restored (proofs from the restore, no purchase here) is offered Sell on every sellable copy at its very first read; the copies that must be refused are not offered; during a hunt `hunting` says why nothing is.</summary>
    [Fact]
    public void AnAccountWithRestoredProofsAndNoPurchaseIsOfferedSellOnItsSellableCopiesAtTheFirstRead()
    {
        var (sellable, equipped, notSold, derived) = (Restored(9), Restored(1, slot: 4), Restored(11), Restored(13));
        using (var con = state.Store.Open(ME))
        {
            PlayerRows.MarkRestored(con, 100, 512);
            Assert.Equal(0L, (long)con.Scalar("SELECT COUNT(*) FROM purchases WHERE account_id = $a AND restored = 0")!);  // no purchase here
        }

        Dictionary<long, JsonNode?> Offers(out bool inHunt)
        {
            var read = state.WebInventory(ME);
            inHunt = (bool)read["hunting"]!;
            return read["items"]!.AsArray().ToDictionary(i => (long)i!["guid"]!, i => i!["sell"]);
        }

        var offers = Offers(out var hunting);
        Assert.False(hunting);
        Assert.Equal(("gm", 400L), ((string)offers[sellable]!["currency"]!, (long)offers[sellable]!["refund"]!));
        Assert.All(new[] { equipped, notSold, derived, 100L, 200L }, guid => Assert.Null(offers[guid]));  // equipped, not sold for gm$, derived gm$ price, start kit, no proof

        var now = (long)Py.Now();
        using (var con = state.Store.Open(ME))
            con.Exec("INSERT INTO expeditions (account_id, start_ts, last_seen) VALUES ($a, ?, ?)", now, now);
        offers = Offers(out hunting);
        Assert.True(hunting);
        Assert.All(offers.Values, sell => Assert.Null(sell));  // the game holds the inventory during a hunt
        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE expeditions SET end_ts = ? WHERE account_id = $a", now);
        Assert.NotNull(Offers(out hunting)[sellable]);
        Assert.False(hunting);
    }

    [Fact]
    public void ARestoreMarksTheCopiesItBringsAndNotTheStartItemsItAdds()
    {
        const string Item = """{"1": [{"id": 9001, "slot": 0, "units": 0, "metadata": {}, "location": null}]}""";
        var uploads = new Uploads(state, tmp) { MinFreeBytes = 0 };
        var player = state.Store.NextServerId();
        state.CreateAccount(player, "playerone", "76561190000000001");
        var zip = TestZip.Own(uid: "1001", handle: "h1001").Replace("Inventory_dict.json", Item);
        var id = uploads.Start(player)!;
        uploads.Part(player, id, 0, new MemoryStream(File.ReadAllBytes(zip.Write(tmp, "z1001.zip")))).GetAwaiter().GetResult();
        Assert.Equal("review", uploads.Finish(player, id).GetAwaiter().GetResult().Kind);
        long row;
        using (var con = state.Store.Open(player)) row = (long)con.Scalar("SELECT MAX(id) FROM uploads WHERE account_id = $a")!;
        Assert.Equal("restored", uploads.Approve(row).Kind);

        var offers = state.WebInventory(1001)["items"]!.AsArray().Where(i => i!["sell"] is not null).Select(i => ((long)i!["guid"]!, (string)i["sell"]!["currency"]!, (long)i["sell"]!["refund"]!));
        Assert.Equal([(9001L, "gm", 1600L)], offers);  // 40 % of 4000 gm$; the start items the restore added have no proof
        var gm = Balance("gm", 1001);
        var sold = state.WebSell(1001, 9001);
        Assert.Equal(("gm", 1600L), (sold.Offer!.Currency, sold.Offer.Refund));
        Assert.Equal(gm + 1600, Balance("gm", 1001));
    }

    /// <summary>#1970: the launcher's call closes the caller's open hunt at its last heartbeat, as the stale timer does, at once, while its launch is the latest; another account's hunt stays open, a call of an older launch and a second call change nothing.</summary>
    [Fact]
    public async Task TheLaunchersHuntEndClosesOnlyTheCallersOpenHuntOfItsLatestLaunchAsTheTimerDoes()
    {
        await using var server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
        var (now, other) = ((long)Py.Now(), state.Store.NextServerId());
        state.CreateAccount(other, "playertwo", "76561190000000002");
        foreach (var id in new[] { ME, other })
            using (var con = state.Store.Open(id))
                con.Exec("INSERT INTO expeditions (account_id, start_ts, last_seen) VALUES ($a, ?, ?)", now - 100, now - 10);
        var (old, latest) = (state.Store.CreateToken(ME, launch: "L1"), state.Store.CreateToken(ME, launch: "L2"));
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}");
        Task<Reply> End(string? session, bool signedIn = true, bool ownPage = true)
        {
            List<(string, string)> headers = [("Content-Type", "application/x-www-form-urlencoded")];
            if (signedIn) headers.Add(cookie);
            if (ownPage) headers.Add(("X-Requested-With", "XMLHttpRequest"));
            return server.SendAsync("POST", "web.test", "/account/hunt/end", headers, System.Text.Encoding.ASCII.GetBytes(session is null ? "" : $"session={session}"));
        }
        double? EndOf(long id)
        {
            using var con = state.Store.Open(id);
            return con.Scalar("SELECT end_ts FROM expeditions WHERE account_id = $a") is { } v and not DBNull ? Convert.ToDouble(v) : null;
        }
        async Task<string> Status(Task<Reply> reply) => (string)JsonNode.Parse((await reply).Body)!["status"]!;

        Assert.Equal(401, (await End(latest, signedIn: false)).Status);
        Assert.Equal(400, (await End(latest, ownPage: false)).Status);
        Assert.Equal("none", await Status(End(null)));  // no launch named
        Assert.Equal("none", await Status(End("nonsense")));
        Assert.Equal("none", await Status(End(old)));  // the game of an older launch: a newer start has begun since
        state.Store.CreateToken(ME, launch: "L1");  // a renewal of the older launch's token (a new row, a later time) does not make it the latest again
        Assert.Equal("none", await Status(End(old)));
        Assert.Null(EndOf(ME));
        Assert.Equal("ended", await Status(End(latest)));
        Assert.Equal(now - 10, EndOf(ME));  // at the last heartbeat, as the stale close
        Assert.Null(EndOf(other));
        Assert.False((bool)state.WebInventory(ME)["hunting"]!);
        Assert.Equal("none", await Status(End(latest)));
        Assert.Equal(now - 10, EndOf(ME));
    }

    /// <summary>#1970: a hunt that never had a heartbeat ends at its start with distance 0, as the timer's no-heartbeat close does.</summary>
    [Fact]
    public void AHuntWithNoHeartbeatYetEndsAtItsStartWithNoDistance()
    {
        var now = (long)Py.Now();
        using (var con = state.Store.Open(ME))
            con.Exec("INSERT INTO expeditions (account_id, start_ts) VALUES ($a, ?)", now - 5);
        Assert.True(state.EndHunt(ME, state.Store.CreateToken(ME, launch: "L1")));
        using var read = state.Store.Open(ME);
        Assert.Equal((now - 5d, 0d), (Convert.ToDouble(read.Scalar("SELECT end_ts FROM expeditions WHERE account_id = $a")), Convert.ToDouble(read.Scalar("SELECT distance FROM expeditions WHERE account_id = $a"))));
    }

    [Fact]
    public async Task TheEndpointSellsForTheSignedInPlayerAndTheInventoryOffersOnlyWhatSells()
    {
        await using var server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
        var (sellable, equipped) = (Bought(1), Bought(1));
        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE items SET slot = 3 WHERE account_id = $a AND guid = ?", equipped);
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}");
        Task<Reply> Post(string form, bool signedIn = true, bool ownPage = true)
        {
            List<(string, string)> headers = [("Content-Type", "application/x-www-form-urlencoded")];
            if (signedIn) headers.Add(cookie);
            if (ownPage) headers.Add(("X-Requested-With", "XMLHttpRequest"));
            return server.SendAsync("POST", "web.test", "/account/sell", headers, System.Text.Encoding.ASCII.GetBytes(form));
        }

        var inventory = JsonNode.Parse((await server.SendAsync("GET", "web.test", "/account/inventory", [cookie])).Body)!["items"]!.AsArray();
        Assert.Equal(("em", 20L), ((string)inventory.Single(i => (long)i!["guid"]! == sellable)!["sell"]!["currency"]!, (long)inventory.Single(i => (long)i!["guid"]! == sellable)!["sell"]!["refund"]!));
        Assert.Null(inventory.Single(i => (long)i!["guid"]! == equipped)!["sell"]);
        Assert.DoesNotContain(inventory, i => (long)i!["guid"]! != sellable && i!["sell"] is not null);

        Assert.Equal(401, (await Post($"guid={sellable}", signedIn: false)).Status);
        Assert.Equal(400, (await Post($"guid={sellable}", ownPage: false)).Status);
        Assert.Equal(400, (await Post("guid=abc")).Status);
        var refused = await Post($"guid={equipped}");
        Assert.Equal((409, "equipped"), (refused.Status, (string)JsonNode.Parse(refused.Body)!["status"]!));

        var stale = await Post($"guid={sellable}&refund=19");  // the page offered another amount
        Assert.Equal((409, "price_changed"), (stale.Status, (string)JsonNode.Parse(stale.Body)!["status"]!));
        var sold = await Post($"guid={sellable}&refund=20");
        var body = JsonNode.Parse(sold.Body)!;
        Assert.Equal((200, "sold", "em", 20L), (sold.Status, (string)body["status"]!, (string)body["currency"]!, (long)body["refund"]!));
        Assert.Equal(Balance("em"), body["balance"]!.GetValue<double>());
        Assert.Equal(409, (await Post($"guid={sellable}")).Status);
    }

    [Fact]
    public void ADatabaseAtTheCurrentVersionWithoutThePurchasesTableGetsItAndMarksWhatARestoreBroughtExceptWhatWasBoughtBefore()
    {
        var file = Path.Combine(tmp, "current.db");
        var first = Make(file);
        using (var con = first.Store.Open(ME))
        {
            con.Exec("INSERT INTO restore_audit (account_id, ts, zip_sha256, mode, report) VALUES ($a, 1, 'x', 'm', 'r')");
            con.Exec("INSERT INTO wallet_log (account_id, ts, currency, amount, after, summary, item_ids) VALUES ($a, 1, 'em', -5, 1, 'In-game payment.', '[512]')");
            con.Exec("DROP TABLE purchases");  // user_version stays at Store.Version
        }

        using var check = new Store(file).Open(ME);

        Assert.Equal((long)Store.Version, check.Scalar("PRAGMA user_version"));
        // item 512 was also bought here before the table existed: which copy is which cannot be told, so only the other one is marked
        Assert.Equal([(200L, 10L, 1L)], check.Rows("SELECT guid, item_id, restored FROM purchases WHERE account_id = $a").Select(r => ((long)r[0], (long)r[1], (long)r[2])));
        using var again = new Store(file).Open(ME);  // a later start leaves the table as it is
        again.Exec("DELETE FROM purchases WHERE account_id = $a");
        using var third = new Store(file).Open(ME);
        Assert.Equal(0L, third.Scalar("SELECT COUNT(*) FROM purchases WHERE account_id = $a"));
    }

    long Granted(long item, long account = ME)
    {
        Assert.True(state.GrantItems(account, item));
        using var con = state.Store.Open(account);
        return (long)con.Scalar("SELECT MAX(guid) FROM items WHERE account_id = $a")!;
    }

    List<(long Guid, long Restored, long Paid, string Currency)> Proofs(long account = ME)
    {
        using var con = state.Store.Open(account);
        return [.. con.Rows("SELECT guid, restored, paid, currency FROM purchases WHERE account_id = $a ORDER BY guid").Select(r => ((long)r[0], (long)r[1], (long)r[2], (string)r[3]))];
    }

    /// <summary>#1450: items put into an account by hand have no `purchases` row (no_proof). `admin mark-restored` marks the copies of one account in a guid range that have none, and only those: a copy bought here keeps its price, a second run
    /// changes nothing, another account and the copies outside the range are untouched; afterwards the sale rules decide each copy as they do for a restored one.</summary>
    [Fact]
    public void MarkRestoredGivesTheHandCopiedCopiesInTheRangeTheProofOfARestoredOneAndNothingElse()
    {
        AddGm(5000);
        var bought = Bought(14, true);  // 400 gm$ paid here: its row stays
        var (sellable, ammo, consumable, equipped) = (Granted(9), Granted(8), Granted(6), Granted(1));
        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE items SET slot = 4 WHERE account_id = $a AND guid = ?", equipped);
        var outside = Granted(12);
        var other = state.Store.NextServerId();
        state.CreateAccount(other, "playertwo", "76561190000000002");
        var othersCopy = Granted(9, other);
        var before = Proofs();
        Assert.Equal([(bought, 0L, 400L, "gm")], before);

        var dry = state.MarkRestoredRange(ME, 100, equipped, apply: false);

        Assert.Equal(before, Proofs());  // the dry run writes nothing
        Assert.Equal(7, dry.Count);  // the two start copies, sellable, ammo, consumable and equipped, then the total
        Assert.Contains(dry, l => l.EndsWith($"guid {sellable} item 9 (Test Restored): would mark restored"));
        Assert.EndsWith("6 copy(ies) to mark restored, 1 of the 7 in guids 100 to " + equipped + " already have a purchase row: dry run, nothing written; add --apply to write", dry[^1]);

        var applied = state.MarkRestoredRange(ME, 100, equipped, apply: true);

        Assert.Equal($"6 copy(ies) marked restored, 1 of the 7 in guids 100 to {equipped} already have a purchase row", applied[^1]);
        Assert.Equal([(100L, 1L, 0L, "gm"), (200L, 1L, 0L, "gm"), (bought, 0L, 400L, "gm"), (sellable, 1L, 0L, "gm"), (ammo, 1L, 0L, "gm"), (consumable, 1L, 0L, "gm"), (equipped, 1L, 0L, "gm")], Proofs());
        Assert.Empty(Proofs(other));  // another account
        Assert.StartsWith("0 copy(ies) marked restored", state.MarkRestoredRange(ME, 100, equipped, apply: true)[^1]);  // a second run
        Assert.Equal(7, Proofs().Count);

        var offers = state.WebInventory(ME)["items"]!.AsArray().Where(i => i!["sell"] is not null).Select(i => (long)i!["guid"]!).Order();
        Assert.Equal(new[] { bought, sellable }.Order(), offers);  // the purchase and the marked copy sell; the rest does not
        Assert.Equal(new State.SellBackOffer(14, "gm", 160), state.WebSell(ME, bought).Offer);  // 40 % of the 400 paid, not of the catalogue price
        Refused(100, "start_kit");
        Refused(200, "equipped");  // a backpack copy
        Refused(ammo, "ammunition");
        Refused(consumable, "consumable");
        Refused(equipped, "equipped");
        Refused(outside, "no_proof");  // outside the range
        Assert.Equal(new State.SellBackOffer(9, "gm", 400), state.WebSell(ME, sellable).Offer);
        Assert.Equal("no_proof", state.WebSell(other, othersCopy).Why);
    }
}
