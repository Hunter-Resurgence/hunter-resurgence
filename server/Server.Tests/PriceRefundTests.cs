using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>#2712: a lowered regular price gives back the difference to who bought within the 14 days before. Fictional catalogue: 1 a rifle (100 em$, 1,700 gm$) and 9102 a scope (50, 850), both sold back; 9103 and 9104 two
/// packs of one consumable (300 and 500 em$; 5,100 and 8,500 gm$), 9105 an ammunition box (40 em$), 9106 an item of 100 em$ and 1,001 gm$; bundle 9131 = rifle + scope (130 em$), 9133 = rifle + scope + the odd item. ME has 100,000
/// of each currency.</summary>
public class PriceRefundTests : StateTestBase
{
    const long Day = 86400;

    static JsonObject Item(int id, string name, int em, int gm, string more = "") => O($$"""
        {"id": {{id}}, "name": "{{name}}", "description": "", "define": "TEST_{{id}}", "type": 1, "group": 1, "cat": 7, "client_type": 99, "image": "x", "fit": {}, "units": null, "variationname": null,
         "inventory": {"slots": [0], "capacity": 0, "weight": 0}, "price": {{em}}, "silver_price": {{gm}}, "notbuyable": 0, "hidden": 0, "ownMultiple": true, "ownLimit": 50, "subcat": {"id": 0}{{more}}}
        """);

    static JsonObject TestCatalogue()
    {
        var app = O("""{"species": [], "reserves": [], "locations": [], "categories": [{"id": 1, "title": "Gear", "subcategories": [{"id": 0, "title": "Gear"}], "default": 0}]}""");
        var (small, big, ammo) = (Item(9103, "Test Camp", 300, 5100), Item(9104, "Test Camp", 500, 8500), Item(9105, "Test Ammo", 40, 680));
        (small["units"], small["variationname"]) = (O("""{"count": 50}"""), "50 Pack");
        (big["units"], big["variationname"]) = (O("""{"count": 100}"""), "100 Pack");
        (ammo["units"], ammo["type"], ammo["cat"], ammo["client_type"]) = (O("""{"count": 20}"""), 3, 3, 3);
        app["items"] = new JsonArray(Item(9101, "Test Rifle", 100, 1700), Item(9102, "Test Scope", 50, 850), small, big, ammo, Item(9106, "Test Odd", 100, 1001));
        app["bundles"] = JsonNode.Parse("""[{"id": 9131, "name": "Test Pack", "price": 130.0, "items": [9101, 9102]}, {"id": 9133, "name": "Test Big Pack", "price": 200.0, "items": [9101, 9102, 9106]}, {"id": 9134, "name": "Test Gift Pack", "price": 130.0, "items": [9101, 9102, 9107]}, {"id": 9135, "name": "Test Scope Pair", "price": 60.0, "items": [9102, 9102]}]""");
        (app["items"] as JsonArray)!.Add((JsonNode)Item((int)State.ResumeItem, "Test Card", 100, 1700));
        (app["items"] as JsonArray)!.Add((JsonNode)Item(9107, "Test Gift", 0, 0));
        return app;
    }

    State New() => new(Db, Py.DumpBytes(CONNECT), BASE, ICON, TestCatalogue(), LOCALE, TEXTURES, offline: false);

    public PriceRefundTests()
    {
        state = New();
        state.Give(ME, "em", 100000);
        state.Give(ME, "gm", 100000);
        Assert.Empty(Pass());  // the first start only notes the prices
    }

    /// <summary>The server's look after a change: what it records, then what it pays.</summary>
    List<string> Pass()
    {
        var waiting = state.RecordPriceCuts();
        return [.. waiting, .. state.PayPriceCuts()];
    }

    /// <summary>Puts `store_items` in force (em$ and gm$ per item) and takes the server's look.</summary>
    List<string> Price(params (int Item, int Em, int Gm)[] prices)
    {
        Set(prices);
        return Pass();
    }

    void Set(params (int Item, int Em, int Gm)[] prices) =>
        state.LoadStoreItems(O("{\"items\": {" + string.Join(", ", prices.Select(p => $"\"{p.Item}\": {{\"em\": {p.Em}, \"gm\": {p.Gm}}}")) + "}}"));

    void Buy(int item, bool gms = false, int count = 1, long account = ME) => Assert.NotNull(state.WebBuy(account, item, false, count, gms));

    void BuyBundle(int bundle) => Assert.NotNull(state.WebBuy(ME, bundle, true, 1));

    /// <summary>Makes every payment and copy of the account so far that much older.</summary>
    void Age(double days, long account = ME)
    {
        using var con = state.Store.Open(account);
        con.Exec("UPDATE wallet_log SET ts = ts - ? WHERE account_id = $a", (long)(days * Day));
        con.Exec("UPDATE purchases SET ts = ts - ? WHERE account_id = $a", (long)(days * Day));
    }

    double Balance(string currency, long account = ME) => (double)state.Wallet(account)![currency]!;

    List<string> Refunds(long account = ME)
    {
        using var con = state.Store.Open(account);
        return [.. con.Rows("SELECT currency, amount, summary, item_ids FROM wallet_log WHERE account_id = $a AND refund IS NOT NULL AND summary LIKE 'Price refund: %' ORDER BY n").Select(r => $"{r[0]} {r[1]} {r[2]} {r[3]}")];
    }

    List<string> Messages(long account = ME)
    {
        using var con = state.Store.Open(account);
        return [.. con.Rows("SELECT content FROM messages WHERE account_id = $a AND sender = ? ORDER BY id", State.SYSTEM_SENDER).Select(r => (string)r[0])];
    }

    long Guid(int item)
    {
        using var con = state.Store.Open(ME);
        return (long)con.Scalar("SELECT MAX(guid) FROM items WHERE account_id = $a AND item_id = ?", item)!;
    }

    long Paid(int item)
    {
        using var con = state.Store.Open(ME);
        return (long)con.Scalar("SELECT paid FROM purchases WHERE account_id = $a AND item_id = ? ORDER BY guid DESC", item)!;
    }

    [Fact]
    public void APurchaseThirteenDaysOldIsRefundedAndOneFifteenDaysOldIsNot()
    {
        Buy(9101);
        Age(2);
        Buy(9101);
        Age(13);
        var em = Balance("em");

        Assert.Contains("item 9101 \"Test Rifle\": em$ 100 -> 80: 1 account(s), 1 piece(s), 20 em$", Price((9101, 80, 1700)));

        Assert.Equal(em + 20, Balance("em"));
        Assert.Equal(["em 20 Price refund: Test Rifle []"], Refunds());
    }

    [Fact]
    public void EachCurrencyIsRefundedInItsOwnWithOneMessageForThePriceChange()
    {
        Buy(9103);
        Buy(9103, gms: true);
        Buy(9104, gms: true);
        var (em, gm) = (Balance("em"), Balance("gm"));

        Price((9103, 230, 3910), (9104, 440, 7480));

        Assert.Equal((em + 70, gm + 1190 + 1020), (Balance("em"), Balance("gm")));
        Assert.Equal(["em 70 Price refund: Test Camp (50 Pack) []", "gm 1190 Price refund: Test Camp (50 Pack) []", "gm 1020 Price refund: Test Camp (100 Pack) []"], Refunds());
        Assert.Equal(["The price of an item went down less than 14 days after you bought it, so we refunded the difference. Test Camp (50 Pack): 70 em$ and 1190 gm$; Test Camp (100 Pack): 1020 gm$."], Messages());
        var page = state.WalletPage(ME, "em", 0)[0]!;
        Assert.Equal(("Price refund: Test Camp (50 Pack)", "C", 70.0), ((string)page["summary"]!, (string)page["type"]!["id"]!, (double)page["amount"]!));
    }

    [Fact]
    public void TheMessageIsInTheLanguageOfThePlayersGame()
    {
        using (var con = state.Store.Open(ME)) con.Exec("UPDATE accounts SET launch_language = 'fr' WHERE id = $a");
        Buy(9101);

        Price((9101, 80, 1700));

        Assert.StartsWith("Le prix d'un article a baissé", Assert.Single(Messages()));
    }

    [Fact]
    public void TheSameChangeNeverPaysTwice()
    {
        Buy(9101);
        Price((9101, 80, 1700));
        var em = Balance("em");

        Assert.Empty(Pass());  // the settings read again
        state = New();         // a restart: the catalogue's price is in force until the settings are applied
        Price((9101, 80, 1700));
        Price((9101, 100, 1700));
        Price((9101, 80, 1700));
        state.PriceRefundReport(apply: true, accounts: false);
        using (var con = state.Store.Open()) con.Exec("UPDATE price_cuts SET done = 0");  // a pass a stop cut short
        Pass();

        Assert.Equal(em, Balance("em"));
        Assert.Single(Refunds());
        Assert.Single(Messages());
    }

    [Fact]
    public void TwoCutsPayEachDifferenceOnce()
    {
        Buy(9101);  // at 100
        Price((9101, 80, 1700));
        Buy(9101);  // at 80
        var em = Balance("em");

        Price((9101, 60, 1700));

        Assert.Equal(em + 40, Balance("em"));  // 20 more for the first, 20 for the second
        Assert.Equal(["em 20 Price refund: Test Rifle []", "em 40 Price refund: Test Rifle []"], Refunds());
        Assert.Equal(60, Paid(9101));
    }

    [Fact]
    public void ARefundAndALaterSaleBackNeverExceedWhatWasPaidAndASoldCopyGetsNothing()
    {
        Buy(9102);
        var scope = Guid(9102);
        Assert.NotNull(state.WebSell(ME, scope).Offer);  // sold before the price went down
        var before = Balance("em");
        Buy(9101);

        Price((9101, 60, 1700), (9102, 30, 850));

        Assert.Equal(before - 100 + 40, Balance("em"));
        Assert.Equal(24, state.WebSell(ME, Guid(9101)).Offer!.Refund);  // 40 % of 60
    }

    [Fact]
    public void ASaleRefundsNothingAndAPurchaseInASaleOnlyAboveTheNewPrice()
    {
        state.LoadStoreSales((JsonArray)JsonNode.Parse("""[{"name": "Sale", "from": "2020-01-01T00:00:00Z", "until": "2100-01-01T00:00:00Z", "percent": 25, "currencies": ["em"], "items": [9101]}]""")!);
        Assert.Empty(Pass());
        Buy(9101);  // 75
        state.LoadStoreSales(new JsonArray());
        var em = Balance("em");
        Assert.Empty(Pass());

        Price((9101, 80, 1700));
        Assert.Equal(em, Balance("em"));
        Price((9101, 70, 1700));
        Assert.Equal(em + 5, Balance("em"));
    }

    [Fact]
    public void ConsumablesAndAmmunitionAreCountedOnceByTheWalletUsedUpOrNot()
    {
        Buy(9105, count: 2);
        Buy(9103, count: 3);
        using (var con = state.Store.Open(ME))
        {
            var box = con.Rows("SELECT guid FROM items WHERE account_id = $a AND item_id = 9105 ORDER BY guid").Select(r => (long)r[0]).ToList();
            con.Exec("UPDATE items SET units = 7 WHERE account_id = $a AND guid = ?", box[0]);  // partly used
            con.Exec("UPDATE items SET units = 0 WHERE account_id = $a AND guid = ?", box[1]);  // empty: the row stays
            var pack = (long)con.Scalar("SELECT MIN(guid) FROM items WHERE account_id = $a AND item_id = 9103")!;
            con.Exec("UPDATE items SET units = 0 WHERE account_id = $a AND guid = ?", pack);
        }
        state.DeleteUsedUpStacks(apply: true);  // used up: the pack's rows are gone
        using (var con = state.Store.Open(ME))
        {
            // a restore paid one pack back, as RestoreKeep does
            var back = (long)con.Scalar("SELECT MAX(guid) FROM items WHERE account_id = $a AND item_id = 9103")!;
            con.Exec("DELETE FROM items WHERE account_id = $a AND guid = ?", back);
            con.Exec("DELETE FROM purchases WHERE account_id = $a AND guid = ?", back);
            State.AddCurrency(con, "em", 300, State.REFUNDED + "Test Camp", [9103]);
        }
        var em = Balance("em");

        Price((9103, 230, 5100), (9105, 30, 680));

        Assert.Equal(em + 2 * 70 + 2 * 10, Balance("em"));
        state.PriceRefundReport(apply: true, accounts: false);
        Assert.Equal(em + 2 * 70 + 2 * 10, Balance("em"));
        Assert.Equal(230, Paid(9103));  // what a later restore refund of the held pack pays
    }

    [Fact]
    public void ABundlesOwnCutPaysAndAnItemCutInsideItDoesNot()
    {
        BuyBundle(9131);  // 130: the rifle 86, the scope 43
        var em = Balance("em");

        Price((9101, 80, 1700));
        Assert.Equal(em, Balance("em"));
        state.LoadStoreItems(O("""{"items": {"9101": {"em": 80, "gm": 1700}}, "bundles": {"9131": {"em": 100}}}"""));
        Pass();

        Assert.Equal(em + 30, Balance("em"));
        Assert.Equal(["em 30 Price refund: Test Pack []"], Refunds());
        Assert.Equal((66, 33), (Paid(9101), Paid(9102)));
    }

    [Fact]
    public void ASoldCopyTakesItsShareOutOfABundlesRefund()
    {
        BuyBundle(9131);
        Assert.NotNull(state.WebSell(ME, Guid(9102)).Offer);
        var em = Balance("em");

        state.LoadStoreItems(O("""{"bundles": {"9131": {"em": 100}}}"""));
        Pass();

        Assert.Equal(em + 30 * 86 / 129, Balance("em"));
    }

    [Fact]
    public void AnOlderBundlePaymentCountsOnlyOnAWholeItemListAndAPartOfOneIsReported()
    {
        BuyBundle(9131);
        using (var con = state.Store.Open(ME))
        {
            State.AddCurrency(con, "em", -90, State.PAYMENT, [9101, 9106]);  // a part of bundle 33, bought before payments named their bundle
            con.Exec("UPDATE wallet_log SET bundle = NULL, shares = NULL WHERE account_id = $a");
        }
        var em = Balance("em");

        state.LoadStoreItems(O("""{"bundles": {"9131": {"em": 100}, "9133": {"em": 150}}}"""));
        var lines = Pass();

        Assert.Equal(em + 30, Balance("em"));
        Assert.Contains("bundle 9133 \"Test Big Pack\": em$ 200 -> 150: 0 account(s), 0 bundle(s), 0 em$; 1 older bundle payment(s) cannot be told, not paid", lines);
    }

    [Theory]
    [InlineData("em", 100, 50, false)]
    [InlineData("em", 100, 49, true)]
    [InlineData("gm", 1001, 501, false)]
    [InlineData("gm", 1001, 500, true)]
    public void ACutOfMoreThanHalfWaitsForTheCommandAndOneOfHalfDoesNot(string currency, int was, int now, bool waits)
    {
        Buy(9106, gms: currency == "gm");
        var balance = Balance(currency);
        var price = currency == "em" ? (9106, now, 1001) : (9106, 100, now);

        var said = Price(price);

        Assert.Equal(balance + (waits ? 0 : was - now), Balance(currency));
        if (!waits) return;
        Assert.Contains("is below half the old price, so nothing is paid by itself", Assert.Single(said));
        Assert.Empty(Pass());  // said once
        Assert.Contains(state.PriceRefundReport(apply: false, accounts: false), l => l.EndsWith($"{was - now} {currency}$, waits for --apply"));
        state.PriceRefundReport(apply: true, accounts: false);
        Assert.Equal(balance + was - now, Balance(currency));
        state.PriceRefundReport(apply: true, accounts: false);
        Assert.Equal(balance + was - now, Balance(currency));
    }

    [Fact]
    public void CorrectingAMistypedPriceDropsItsRefund()
    {
        Buy(9101);
        var em = Balance("em");

        Price((9101, 2, 1700));
        Price((9101, 100, 1700));
        state.PriceRefundReport(apply: true, accounts: false);

        Assert.Equal(em, Balance("em"));
        Assert.Empty(Messages());
    }

    [Fact]
    public void ABannedOrLockedAccountIsPaidByTheCommandAfterwardsAndAHeldOneLikeAnyOther()
    {
        const long held = 1000, banned = 1001, deleting = 1002, locked = 1003;
        foreach (var (id, steam) in ((long, string)[])[(held, "76561190000000003"), (banned, "76561190000000001"), (deleting, "76561190000000002"), (locked, "76561190000000004")])
        {
            state.CreateAccount(id, $"player{id}", steam);
            state.Give(id, "em", 1000);
            Buy(9101, account: id);
        }
        state.Store.HoldAccount("76561190000000003", "watched");
        state.Store.Ban("76561190000000001", "test", (long)Py.Now());
        using (var con = state.Store.Open()) con.Exec("UPDATE accounts SET banned = ? WHERE id = ?", AccountDeletes.Flag, deleting);
        using (var con = state.Store.Open()) con.Exec("UPDATE accounts SET banned = ? WHERE id = ?", Locks.Flag, locked);
        var (watched, theirs, gone) = (Balance("em", held), Balance("em", banned), Balance("em", deleting));
        var shut = Balance("em", locked);

        var said = Price((9101, 80, 1700));

        Assert.Equal((watched + 20, theirs, gone), (Balance("em", held), Balance("em", banned), Balance("em", deleting)));
        Assert.Equal("item 9101 \"Test Rifle\": em$ 100 -> 80: 1 account(s), 1 piece(s), 20 em$", said[0]);
        Assert.Single(Messages(held));
        Assert.Equal((shut, 0), (Balance("em", locked), Messages(locked).Count));
        state.Store.Unban("76561190000000001", (long)Py.Now());
        Assert.Contains($"item 9101 \"Test Rifle\": em$ 100 -> 80: 1 account(s), 1 piece(s), 20 em$ (account(s) {banned})", state.PriceRefundReport(apply: true, accounts: true));
        Assert.Equal((theirs + 20, gone, shut), (Balance("em", banned), Balance("em", deleting), Balance("em", locked)));
        using (var con = state.Store.Open()) con.Exec("UPDATE accounts SET banned = 0 WHERE id = ?", locked);
        state.PriceRefundReport(apply: true, accounts: false);
        Assert.Equal(shut + 20, Balance("em", locked));
    }

    object? Scalar(string sql, params object?[] args)
    {
        using var con = state.Store.Open();
        return con.Scalar(sql, args);
    }

    [Fact]
    public void TheMoneyAndTheMessageAreWrittenTogetherOrNotAtAll()
    {
        Buy(9101);
        var em = Balance("em");
        Scalar("CREATE TRIGGER stop BEFORE INSERT ON messages BEGIN SELECT RAISE(ABORT, 'stopped'); END");

        Price((9101, 80, 1700));  // the account fails, and is logged
        Assert.Equal((em, 100L), (Balance("em"), Paid(9101)));
        Assert.Empty(Refunds());

        Scalar("DROP TRIGGER stop");
        Pass();
        Assert.Equal(em + 20, Balance("em"));
        Assert.Single(Messages());
    }

    [Fact]
    public void TheDryRunOfACandidateSaysWhoWouldGetWhatAndWritesNothing()
    {
        Buy(9101);
        Buy(9101);
        Buy(9103, gms: true);
        var (em, gm) = (Balance("em"), Balance("gm"));
        Set((9101, 80, 1700), (9103, 300, 3910));  // the candidate, not yet looked at by the server

        var report = state.PriceRefundReport(apply: false, accounts: false);

        Assert.Equal(["item 9101 \"Test Rifle\": em$ 100 -> 80: 1 account(s), 2 piece(s), 40 em$",
                      "item 9103 \"Test Camp (50 Pack)\": gm$ 5100 -> 3910: 1 account(s), 1 piece(s), 1190 gm$",
                      "price refunds: 1 account(s), 40 em$, 1190 gm$; dry run, nothing written"], report);
        Assert.Equal((em, gm), (Balance("em"), Balance("gm")));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM price_cuts"));
    }

    [Fact]
    public void AnItemTakenOutAndShownAgainIsNoCutAndARefusedStoreItemsRecordsNothing()
    {
        Buy(9101);
        var em = Balance("em");
        state.LoadStoreItems(O("""{"items": {"9101": {"buyable": false}}}"""));
        Assert.Empty(Pass());
        state.LoadStoreItems(new JsonObject());
        Assert.Empty(Pass());
        Assert.Equal(em, Balance("em"));

        state = New();  // a start whose store_items the catalogue refuses: its prices are the catalogue's
        Assert.ThrowsAny<InvalidDataException>(() => Set((99999, 1, 1)));
        using (var con = state.Store.Open()) con.Exec("UPDATE price_base SET price = 120 WHERE bundle = 0 AND id = 9101 AND currency = 'em'");
        Assert.Empty(Pass());
        Assert.Equal(em, Balance("em"));
    }

    [Fact]
    public void AUsedUpResumeCardCountsAndASoldOneDoesNot()
    {
        const int card = (int)State.ResumeItem;
        Buy(card, count: 3);
        var sold = Guid(card);
        Assert.NotNull(state.WebSell(ME, sold).Offer);
        using (var con = state.Store.Open(ME))  // one card used, as DailyResume does
        {
            var used = Guid(card);
            con.Exec("DELETE FROM items WHERE account_id = $a AND guid = ?", used);
            con.Exec("DELETE FROM purchases WHERE account_id = $a AND guid = ?", used);
        }
        var em = Balance("em");

        Price((card, 80, 1700));

        Assert.Equal(em + 2 * 20, Balance("em"));
        Assert.Equal(80, Paid(card));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASmallCutAfterAWaitingOnePaysItsStepAndTheCommandTheRest(bool commandFirst)
    {
        Buy(9101);  // at 100: inside the first cut's 14 days only
        Age(10);
        Buy(9101);  // at 100
        Assert.Single(Price((9101, 40, 1700)));  // said
        Assert.Empty(Pass());  // once
        Buy(9101);  // at 40
        Age(5);
        Scalar("UPDATE price_cuts SET ts = ts - 5 * 86400");
        var em = Balance("em");
        if (commandFirst)
        {
            state.PriceRefundReport(apply: true, accounts: false);
            Assert.Equal(em + 2 * 60, Balance("em"));
            Price((9101, 35, 1700));
            Assert.Equal(em + 2 * 60 + 2 * 5, Balance("em"));
        }
        else
        {
            Price((9101, 35, 1700));
            Assert.Equal(em + 2 * 5, Balance("em"));
            state.PriceRefundReport(apply: true, accounts: false);
            Assert.Equal(em + 2 * 65 + 5, Balance("em"));  // those bought at 100 get 65 each in all, the one bought at 40 its 5
        }
        var paid = Balance("em");
        state.PriceRefundReport(apply: true, accounts: false);
        Assert.Equal(paid, Balance("em"));
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(70, false)]
    public void AnOlderPaymentWithOneItemOfABundleIsTheItemsOnlyAtItsPrice(int cost, bool itemsOwn)
    {
        Buy(9101);
        using (var con = state.Store.Open(ME)) con.Exec($"UPDATE wallet_log SET amount = -{cost}, bundle = NULL WHERE account_id = $a AND summary = '{State.PAYMENT}'");
        var em = Balance("em");

        var said = Price((9101, 60, 1700));

        Assert.Equal(em + (itemsOwn ? 40 : 0), Balance("em"));
        Assert.Equal(!itemsOwn, said[0].Contains("1 older bundle payment(s) cannot be told", StringComparison.Ordinal));
    }

    [Fact]
    public void AnOlderPaymentOfABundleOfOneItemTwiceIsTheBundlesNotTheItems()
    {
        Buy(9102, count: 2);
        using (var con = state.Store.Open(ME))
        {
            con.Exec("UPDATE wallet_log SET amount = -60, bundle = NULL WHERE account_id = $a AND summary = ?", State.PAYMENT);
            con.Exec("UPDATE purchases SET paid = 30, payment = NULL WHERE account_id = $a");
        }
        var em = Balance("em");

        Price((9102, 25, 850));
        Assert.Equal(em, Balance("em"));

        state.LoadStoreItems(O("""{"items": {"9102": {"em": 25, "gm": 850}}, "bundles": {"9135": {"em": 40}}}"""));
        Pass();
        Assert.Equal(em + 20, Balance("em"));
    }

    [Fact]
    public void ARestoresRefundTakesThePieceOfThePaymentItNames()
    {
        Buy(9103);
        Age(20);
        Buy(9103);
        using (var con = state.Store.Open(ME))
        {
            var older = (long)con.Scalar("SELECT MIN(n) FROM wallet_log WHERE account_id = $a AND summary = ?", State.PAYMENT)!;
            State.AddCurrency(con, "em", 300, State.REFUNDED + "Test Camp", [9103]);
            con.Exec("UPDATE wallet_log SET refund = ? WHERE account_id = $a AND n = last_insert_rowid()", $"[[{older}]]");
        }
        var em = Balance("em");

        Price((9103, 230, 5100));

        Assert.Equal(em + 70, Balance("em"));  // the newer piece is still held
    }

    [Fact]
    public void APieceTheOperatorRemovedGetsNothing()
    {
        Buy(9105, count: 2);
        using (var con = state.Store.Open(ME))
        {
            var box = Guid(9105);
            con.Exec("DELETE FROM items WHERE account_id = $a AND guid = ?", box);
            con.Exec("DELETE FROM purchases WHERE account_id = $a AND guid = ?", box);
            State.AddCurrency(con, "gm", 0, State.TakenBackSummary, [9105]);
        }
        var em = Balance("em");

        Price((9105, 30, 680));

        Assert.Equal(em + 10, Balance("em"));
    }

    [Fact]
    public void ADatabaseWithoutPriceRecordsIsSaidInASentence()
    {
        Scalar("ALTER TABLE wallet_log DROP COLUMN refund");

        Assert.Contains("no price records", Assert.Single(state.PriceRefundReport(apply: false, accounts: false)));
        Assert.Contains("no price records", Assert.Single(state.PastPriceCut(1, [9101], apply: false, accounts: false)));
    }

    [Fact]
    public void AFailingAccountDoesNotStopTheOthersAndIsTriedAgain()
    {
        const long other = 1000;
        state.CreateAccount(other, "other");
        state.Give(other, "em", 1000);
        Buy(9101);
        Buy(9101, account: other);
        var (mine, theirs) = (Balance("em"), Balance("em", other));
        Scalar($"CREATE TRIGGER stop BEFORE INSERT ON wallet_log WHEN new.account_id = {ME} AND new.summary LIKE 'Price refund%' BEGIN SELECT RAISE(ABORT, 'stopped'); END");
        Set((9101, 80, 1700));
        state.RecordPriceCuts();
        var failed = new List<long>();

        state.PayPriceCuts(failed);

        Assert.Equal([ME], failed);
        Assert.Equal((mine, theirs + 20), (Balance("em"), Balance("em", other)));
        Scalar("DROP TRIGGER stop");
        state.PayPriceCuts();
        Assert.Equal((mine + 20, theirs + 20), (Balance("em"), Balance("em", other)));
        Assert.Empty(state.PayPriceCuts());
    }

    [Fact]
    public void ABundleTakenOutAndShownAgainIsNoCut()
    {
        BuyBundle(9131);
        var em = Balance("em");
        state.LoadStoreItems(O("""{"bundles": {"9131": {"buyable": false}}}"""));
        Assert.Empty(Pass());
        state.LoadStoreItems(new JsonObject());
        Assert.Empty(Pass());
        Assert.Equal(em, Balance("em"));
    }

    [Fact]
    public void ABundleRefundGoesByTheSharesOfThePurchaseWhateverTheItemsCostSince()
    {
        var em = Balance("em");
        BuyBundle(9131);
        var shares = (Paid(9101), Paid(9102));
        Assert.NotNull(state.WebSell(ME, Guid(9101)).Offer);
        Set((9101, 1, 17), (9102, 5000, 85000));
        state.LoadStoreItems(O("""{"items": {"9101": {"em": 1, "gm": 17}, "9102": {"em": 5000, "gm": 85000}}, "bundles": {"9131": {"em": 70}}}"""));
        state.RecordPriceCuts();
        var before = Balance("em");

        state.PriceRefundReport(apply: true, accounts: false);

        Assert.Equal(before + 60 * shares.Item2 / (shares.Item1 + shares.Item2), Balance("em"));
        Assert.InRange(Balance("em"), 0, em);
    }

    [Fact]
    public void TwoPurchasesOfOneSecondKeepTheirOwnCopies()
    {
        Buy(9101);  // 100
        var dear = Guid(9101);
        state.LoadStoreSales((JsonArray)JsonNode.Parse("""[{"name": "Sale", "from": "2020-01-01T00:00:00Z", "until": "2100-01-01T00:00:00Z", "percent": 50, "currencies": ["em"], "items": [9101]}]""")!);
        Buy(9101);  // 50
        state.LoadStoreSales(new JsonArray());
        Assert.NotNull(state.WebSell(ME, dear).Offer);
        var em = Balance("em");

        Price((9101, 60, 1700));

        Assert.Equal((em, 50L), (Balance("em"), Paid(9101)));  // the sold one paid 100; the one held paid less than the new price
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void OverRandomPricesBuysAndSalesTheRefundsStayWithinWhatWasPaidAndTheDryRunSaysWhatIsPaid(int seed)
    {
        var random = new Random(seed);
        state.Give(ME, "em", 100_000);
        var start = Balance("em");
        int[] levels = [20, 40, 60, 80, 100, 120];
        var price = new Dictionary<int, int> { [9101] = 100, [9102] = 50, [9131] = 130 };
        // the model: per payment what a piece cost and the lowest price of what was bought since
        var bought = new List<(int What, int Pieces, double Each, int Lowest)>();
        for (var step = 0; step < 80; step++)
        {
            var move = random.Next(7);
            var what = price.Keys.ElementAt(random.Next(price.Count));
            Age(10.0 / Day);  // each step is seconds after the last
            Scalar("UPDATE price_cuts SET ts = ts - 10");
            var before = Balance("em");
            if (move is 0 or 1)
            {
                var count = what == 9131 ? 1 : 1 + random.Next(2);
                if (state.WebBuy(ME, what, what == 9131, count) is not null)
                    bought.Add((what, count, (before - Balance("em")) / count, price[what]));
            }
            else if (move == 2)
            {
                using var con = state.Store.Open(ME);
                var held = con.Rows("SELECT guid FROM purchases WHERE account_id = $a ORDER BY guid").Select(r => (long)r[0]).ToList();
                if (held.Count > 0) state.WebSell(ME, held[random.Next(held.Count)]);
            }
            else if (move == 3)
            {
                Age(3);
                Scalar("UPDATE price_cuts SET ts = ts - 3 * 86400");
            }
            else
            {
                price[what] = what == 9131 ? levels[random.Next(levels.Length)] + 30 : levels[random.Next(levels.Length)];
                Set((9101, price[9101], 1700), (9102, price[9102], 850), price[9131]);
                bought = [.. bought.Select(b => b with { Lowest = Math.Min(b.Lowest, price[b.What]) })];
                var told = Total(state.PriceRefundReport(apply: false, accounts: false));
                before = Balance("em");
                Pass();
                if (move != 4)  // else the waiting cuts stay so
                {
                    state.PriceRefundReport(apply: true, accounts: false);
                    Assert.Equal(told, Balance("em") - before);
                }
            }
            var refunded = Refunds().Where(r => r.StartsWith("em ", StringComparison.Ordinal)).Sum(r => double.Parse(r.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture));
            Assert.InRange(refunded, 0, bought.Sum(b => b.Pieces * Math.Max(0, b.Each - b.Lowest)));
            Assert.InRange(Balance("em"), 0, start);
        }
    }

    void Set((int Item, int Em, int Gm) first, (int Item, int Em, int Gm) second, int bundle) => state.LoadStoreItems(O(
        "{\"items\": {" + string.Join(", ", new[] { first, second }.Select(p => $"\"{p.Item}\": {{\"em\": {p.Em}, \"gm\": {p.Gm}}}")) + "}, \"bundles\": {\"9131\": {\"em\": " + bundle + "}}}"));

    static double Total(List<string> report) =>
        System.Text.RegularExpressions.Regex.Match(report[^1], @"(\d+) em\$") is { Success: true } m ? double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;

    [Fact]
    public void AnOlderServersPaymentMadeAfterThisVersionRanIsToldFromThisVersionsOwn()
    {
        Buy(9101);
        state = New();
        Buy(9102);  // then an older server sells it, as a part of a bundle: its row names no bundle
        using (var con = state.Store.Open(ME)) con.Exec("UPDATE wallet_log SET amount = -40, bundle = NULL WHERE account_id = $a AND n = (SELECT MAX(n) FROM wallet_log WHERE account_id = $a)");
        state = New();
        var em = Balance("em");

        var said = Price((9101, 80, 1700), (9102, 30, 850));

        Assert.Equal(em + 20, Balance("em"));
        Assert.Contains(said, l => l.StartsWith("item 9102", StringComparison.Ordinal) && l.Contains("1 older bundle payment(s) cannot be told", StringComparison.Ordinal));
    }

    [Fact]
    public void ADatabaseThatHasOnlySomeOfTheColumnsGetsTheRest()
    {
        Scalar("ALTER TABLE wallet_log DROP COLUMN shares");
        Scalar("ALTER TABLE purchases DROP COLUMN payment");
        state = New();
        BuyBundle(9131);
        var em = Balance("em");

        state.LoadStoreItems(O("""{"bundles": {"9131": {"em": 100}}}"""));
        Pass();

        Assert.Equal(em + 30, Balance("em"));
    }

    [Fact]
    public void AShareOfNothingIsAKnownShare()
    {
        BuyBundle(9134);
        var em = Balance("em");

        state.LoadStoreItems(O("""{"bundles": {"9134": {"em": 80}}}"""));
        Pass();

        Assert.Equal(em + 50, Balance("em"));
    }

    [Theory]
    [InlineData("account: profile replaced", 0)]
    [InlineData("account: profile replaced; not in the zip: wallet", 20)]
    public void APurchaseMadeBeforeARestoreReplacedTheWalletIsNotRefundedIntoTheNewOne(string report, int back)
    {
        Buy(9101);
        Age(1);
        using (var con = state.Store.Open(ME))
            con.Exec("INSERT INTO restore_audit (account_id, ts, zip_sha256, mode, report) VALUES ($a, ?, 'x', 'replace', ?)", (long)Py.Now() - 60, report);
        var em = Balance("em");

        Price((9101, 80, 1700));

        Assert.Equal(em + back, Balance("em"));
    }

    [Theory]
    [InlineData(false, 60)]
    [InlineData(true, 10)]
    public void OfTwoCardsBoughtAtDifferentPricesTheSoldOneIsToldByWhatItSoldFor(bool soldTheDear, int back)
    {
        const int card = (int)State.ResumeItem;
        Buy(card);  // 100
        var dear = Guid(card);
        state.LoadStoreSales((JsonArray)JsonNode.Parse($$"""[{"name": "Sale", "from": "2020-01-01T00:00:00Z", "until": "2100-01-01T00:00:00Z", "percent": 50, "currencies": ["em"], "items": [{{card}}]}]""")!);
        Age(1);
        Buy(card);  // 50
        state.LoadStoreSales(new JsonArray());
        var cheap = Guid(card);
        Assert.NotNull(state.WebSell(ME, soldTheDear ? dear : cheap).Offer);
        using (var con = state.Store.Open(ME))  // the other one used
        {
            var used = soldTheDear ? cheap : dear;
            con.Exec("DELETE FROM items WHERE account_id = $a AND guid = ?", used);
            con.Exec("DELETE FROM purchases WHERE account_id = $a AND guid = ?", used);
        }
        var em = Balance("em");

        Price((card, 40, 1700));
        state.PriceRefundReport(apply: true, accounts: false);

        Assert.Equal(em + back, Balance("em"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void AfterARefundOfTheOlderCardTheSaleOfTheNewerOneIsStillItsOwn(bool sameSecond, bool soldOnAnOlderServer)
    {
        const int card = (int)State.ResumeItem;
        Buy(card);  // 100
        var older = Guid(card);
        Price((card, 80, 1700));  // 20 back: it cost 80 since
        if (!sameSecond) Age(1);
        state.LoadStoreSales((JsonArray)JsonNode.Parse($$"""[{"name": "Sale", "from": "2020-01-01T00:00:00Z", "until": "2100-01-01T00:00:00Z", "percent": 50, "currencies": ["em"], "items": [{{card}}]}]""")!);
        Buy(card);  // 40
        state.LoadStoreSales(new JsonArray());
        Assert.NotNull(state.WebSell(ME, Guid(card)).Offer);
        using (var con = state.Store.Open(ME))
        {
            if (sameSecond)
            {
                con.Exec("UPDATE wallet_log SET ts = (SELECT MIN(ts) FROM wallet_log WHERE account_id = $a) WHERE account_id = $a");
                con.Exec("UPDATE purchases SET ts = (SELECT MIN(ts) FROM wallet_log WHERE account_id = $a) WHERE account_id = $a");
            }
            if (soldOnAnOlderServer)
                con.Exec($"UPDATE wallet_log SET refund = NULL WHERE account_id = $a AND summary LIKE '{State.SOLD}%'");
            con.Exec("DELETE FROM items WHERE account_id = $a AND guid = ?", older);  // used
            con.Exec("DELETE FROM purchases WHERE account_id = $a AND guid = ?", older);
        }
        var em = Balance("em");

        Price((card, 40, 1700));

        Assert.Equal(em + 40, Balance("em"));
    }

    /// <summary>The cut made before the server recorded prices: 100 -> 80 em$ on the rifle, 10 days ago.</summary>
    State AfterAnOlderCut()
    {
        Buy(9101);
        Age(10);
        Buy(9101);
        Age(12);  // bought 22 and 12 days ago: both in the 14 days before the cut, the newer one also in those before today
        using (var con = state.Store.Open()) con.Script("DELETE FROM price_base; DELETE FROM price_cuts");
        Assert.Empty(Price((9101, 80, 1700)));  // the first start of this server notes the price in force and pays nothing
        return state;
    }

    [Fact]
    public void TheCommandPaysAnOlderCutOnceAfterItsDryRun()
    {
        AfterAnOlderCut();
        var em = Balance("em");
        var at = (long)Py.Now() - 10 * Day;

        var dry = state.PastPriceCut(at, [9101], apply: false, accounts: false);
        Assert.Equal("item 9101 \"Test Rifle\": em$ 100 -> 80: 1 account(s), 2 piece(s), 40 em$", dry[0]);
        Assert.Equal(em, Balance("em"));
        state.PastPriceCut(at, [9101], apply: true, accounts: false);
        state.PastPriceCut(at, [9101], apply: true, accounts: false);

        Assert.Equal(em + 40, Balance("em"));
        Assert.Single(Messages());
        Assert.Contains("is not lower than the catalogue's", Assert.Throws<InvalidDataException>(() => state.PastPriceCut(at, [9102], apply: true, accounts: false)).Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALaterCutAndTheCommandPayEachPieceOnceInEitherOrder(bool commandFirst)
    {
        AfterAnOlderCut();
        var em = Balance("em");
        var at = (long)Py.Now() - 10 * Day;

        if (commandFirst) state.PastPriceCut(at, [9101], apply: true, accounts: false);
        Price((9101, 70, 1700));
        state.PastPriceCut(at, [9101], apply: true, accounts: false);
        state.PriceRefundReport(apply: true, accounts: false);

        // the newer piece: down to 70 either way; the older one, outside the later cut's 14 days, down to the price in force when the command ran
        Assert.Equal(em + 30 + (commandFirst ? 20 : 30), Balance("em"));
    }

    [Fact]
    public void TheCommandsPayOutOfAnOlderCutIsNeverPaidAgain()
    {
        Buy(9101);
        Buy(9101, gms: true);
        Age(12);
        using (var con = state.Store.Open()) con.Script("DELETE FROM price_base; DELETE FROM price_cuts");
        var (em, gm) = (Balance("em"), Balance("gm"));
        Assert.Empty(Price((9101, 80, 1500)));  // the first start: record only
        Assert.Equal((em, gm), (Balance("em"), Balance("gm")));
        var at = (long)Py.Now() - 10 * Day;

        state.PastPriceCut(at, [9101], apply: true, accounts: false);
        (em, gm) = (em + 20, gm + 200);
        Assert.Equal((em, gm), (Balance("em"), Balance("gm")));

        void Again()
        {
            state.PastPriceCut(at, [9101], apply: true, accounts: false);
            state.PastPriceCut(at + Day, [9101], apply: true, accounts: false);  // the cut's time typed otherwise
            state.PriceRefundReport(apply: true, accounts: false);
            Assert.Equal((em, gm), (Balance("em"), Balance("gm")));
        }
        Again();

        state = New();  // the second start
        Set((9101, 80, 1500));
        Assert.Empty(Pass());
        Again();

        // a start that found the items file without the operator's prices, then with them again: a second cut over the same prices
        state = New();
        Assert.Empty(Pass());
        Price((9101, 80, 1500));
        Again();
    }

    [Fact]
    public void TheWatchLooksAtTheStartAndAfterAChangeOfTheSettings()
    {
        Buy(9101);
        var em = Balance("em");
        var file = Path.Combine(tmp, "settings.json");
        var edits = 0;
        void Write(string json)
        {
            File.WriteAllText(file, SettingsJson(json));
            File.SetLastWriteTimeUtc(file, new DateTime(2031, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++edits));
        }
        var log = new List<string>();
        var watch = new GmBonusWatch(state, file, null) { Log = log.Add };
        Write("{}");
        watch.Check();
        watch.RefundPriceCuts();

        Write("""{"store_items": {"items": {"9101": {"em": 80, "gm": 1700}}}}""");
        watch.Check();
        watch.RefundPriceCuts();

        Assert.Equal(em + 20, Balance("em"));
        Assert.Contains("price refunds: item 9101 \"Test Rifle\": em$ 100 -> 80: 1 account(s), 1 piece(s), 20 em$", log);
    }
}
