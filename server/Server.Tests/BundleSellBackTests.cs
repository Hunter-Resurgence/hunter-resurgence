using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>#1729: a bundle's copies are tied to their share of the price paid (the items' own prices, rounded down), so they sell back for 40 % of it like a single purchase; `admin backfill-bundle-shares` does it for the bundles bought before.
/// Fictional catalogue: bundle 31 = a rifle (100 em$), a scope (50), a cheap lamp (20 em$, no gm$ price of its own: 340 derived) and an ammunition (10); a sale takes 25 % off its gm$ price.</summary>
public class BundleSellBackTests : StateTestBase
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));

    const string Catalogue = """
        {"species": [], "reserves": [], "locations": [],
         "items": [
           {"id": 1, "name": "Test Rifle", "subcat": {"id": 0}, "price": 100, "silver_price": 1700, "hidden": 0, "ownMultiple": true, "ownLimit": 5, "inventory": {}, "fit": {}},
           {"id": 2, "name": "Test Scope", "subcat": {"id": 0}, "price": 50, "silver_price": 850, "hidden": 0, "ownMultiple": false, "inventory": {}, "fit": {}},
           {"id": 3, "name": "Test Lamp", "subcat": {"id": 0}, "price": 20, "hidden": 0, "ownMultiple": true, "ownLimit": 5, "inventory": {}, "fit": {}},
           {"id": 4, "name": "Test Bad Price", "subcat": {"id": 0}, "price": -50, "hidden": 0, "ownMultiple": true, "ownLimit": 5, "inventory": {}, "fit": {}},
           {"id": 8, "name": "Test Ammo", "cat": 3, "subcat": {"id": 0}, "price": 10, "silver_price": 170, "hidden": 0, "units": {"count": 10, "name": "rounds"}, "inventory": {}, "fit": {}}],
         "categories": [{"id": 1, "title": "Weapons", "subcategories": [{"id": 0, "title": "Rifles"}], "default": 0}],
         "bundles": [{"id": 31, "name": "Test Pack", "price": 100.0, "items": [1, 2, 3, 8]}, {"id": 32, "name": "Test Odd Pack", "price": 100.0, "items": [1, 4]}, {"id": 33, "name": "Test Small Pack", "price": 40.0, "items": [1, 2]}]}
        """;

    const string Sales = """[{"name": "Pack", "from": "2020-01-01T00:00:00Z", "until": "2100-01-01T00:00:00Z", "percent": 25, "currencies": ["gm"], "bundles": [31]}]""";

    public BundleSellBackTests() => state = Make(withSale: false);

    State Make(bool withSale)
    {
        var made = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, (JsonObject)JsonNode.Parse(Catalogue)!, LOCALE, TEXTURES, offline: false);
        if (withSale) made.LoadStoreSales((JsonArray)JsonNode.Parse(Sales)!);
        using var con = made.Store.Open(ME);
        State.AddCurrency(con, "gm", 5000, "test");
        return made;
    }

    List<(long Guid, long Item, string Currency, long Paid, long Restored)> Rows()
    {
        using var con = state.Store.Open(ME);
        return [.. con.Rows("SELECT guid, item_id, currency, paid, restored FROM purchases WHERE account_id = $a AND guid > 200 ORDER BY guid")
            .Select(r => ((long)r[0], (long)r[1], (string)r[2], (long)r[3], (long)r[4]))];
    }

    long[] BoughtBundle(bool gms)
    {
        var before = Rows().Count;
        Assert.NotNull(state.WebBuy(ME, 31, true, 1, gms));
        return [.. Rows().Skip(before).Select(r => r.Guid)];
    }

    [Fact]
    public void ABundleBoughtWithGmGivesEachCopyItsShareOfThePriceAndSellsBackFortyPercentOfIt()
    {
        BoughtBundle(true);
        // 1,700 gm$ over the items' gm$ prices 1700, 850, 340 (17 x 20, derived), 170: 944, 472, 188, 94 (rounded down; the remainder of 2 is nobody's)
        var rows = Rows();
        Assert.Equal([(1L, 944L), (2L, 472L), (3L, 188L), (8L, 94L)], rows.Select(r => (r.Item, r.Paid)));
        Assert.All(rows, r => Assert.Equal(("gm", 0L), (r.Currency, r.Restored)));
        Assert.True(rows.Sum(r => r.Paid) <= 1700);
        var (offer, _, why) = state.WebSell(ME, rows[0].Guid);
        Assert.Equal((new State.SellBackOffer(1, "gm", 377), ""), (offer, why));  // 40 % of 944
        Assert.Equal(75L, state.WebSell(ME, rows[2].Guid).Offer!.Refund);  // 40 % of 188
    }

    [Fact]
    public void ABundleBoughtWithEmSellsBackInEmAndAnAmmunitionInItIsStillRefused()
    {
        var guids = BoughtBundle(false);
        // 100 em$ over 100, 50, 20, 10: 55, 27, 11, 5
        Assert.Equal([55L, 27L, 11L, 5L], Rows().Select(r => r.Paid));
        Assert.All(Rows(), r => Assert.Equal("em", r.Currency));
        Assert.Equal(new State.SellBackOffer(1, "em", 22), state.WebSell(ME, guids[0]).Offer);
        Assert.Equal("ammunition", state.WebSell(ME, guids[3]).Why);  // its share is recorded but never paid
        Assert.Equal(4L, state.WebSell(ME, guids[2]).Offer!.Refund);  // 40 % of 11
    }

    [Fact]
    public void ABundleBoughtOnSaleRefundsFromTheSalePrice()
    {
        state = Make(withSale: true);
        BoughtBundle(true);
        // 25 % off 1,700 gm$: 1,275 over 1700, 850, 340, 170
        Assert.Equal([708L, 354L, 141L, 70L], Rows().Select(r => r.Paid));
        Assert.True(Rows().Sum(r => r.Paid) <= 1275);
        Assert.Equal(283L, state.WebSell(ME, Rows()[0].Guid).Offer!.Refund);  // 40 % of 708, not of 944
    }

    [Fact]
    public void AnItemTheAccountOwnsIsNotGivenAndTheReducedPriceIsSplitOverTheCopiesThatAre()
    {
        Assert.True(state.GrantItems(ME, 2));  // the scope is one of each
        var before = Balance();
        BoughtBundle(true);
        var rows = Rows();
        Assert.Equal([1L, 3L, 8L], rows.Select(r => r.Item));
        var paid = (long)(before - Balance());
        Assert.True(rows.Sum(r => r.Paid) <= paid && rows.Sum(r => r.Paid) > paid - 3);
    }

    double Balance()
    {
        using var con = state.Store.Open(ME);
        return Convert.ToDouble(con.Scalar("SELECT amount FROM wallet WHERE account_id = $a AND currency = 'gm'"));
    }

    /// <summary>A bundle bought before this change: no rows, and its payment older than the mark of the first start with the rule.</summary>
    void LoseTheRows()
    {
        using var con = state.Store.Open(ME);
        con.Exec("DELETE FROM purchases WHERE account_id = $a AND guid > 200");
        con.Exec("UPDATE wallet_log SET ts = ts - 1000 WHERE account_id = $a AND summary = ?", State.PAYMENT);
        con.Exec("DELETE FROM items WHERE account_id = $a AND guid = 200");  // the start kit's backpack: a copy without a row right below the bundle's first one
    }

    void Sql(string sql, params object[] args)
    {
        using var con = state.Store.Open(ME);
        con.Exec(sql, args);
    }

    /// <summary>A bundle payment in the wallet history, long before the mark.</summary>
    void Pay(long ts, string currency, long paid, params long[] ids) =>
        Sql("INSERT INTO wallet_log (account_id, ts, currency, amount, after, summary, item_ids) VALUES ($a, ?, ?, ?, 0, ?, ?)", ts, currency, -paid, State.PAYMENT, "[" + string.Join(",", ids) + "]");

    /// <summary>Copies at consecutive guids, no `purchases` row.</summary>
    void Run(long guid, params long[] ids)
    {
        for (var j = 0; j < ids.Length; j++)
            Sql("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, ?, ?, 0, '{}', NULL)", guid + j, ids[j]);
    }

    /// <summary>A copy bought alone at a known time.</summary>
    void Bought(long guid, long item, long ts)
    {
        Run(guid, item);
        Sql("INSERT INTO purchases (account_id, guid, item_id, currency, paid, ts, restored) VALUES ($a, ?, ?, 'gm', 10, ?, 0)", guid, item, ts);
    }

    JsonNode Total(List<string> lines) => JsonNode.Parse(lines[^1])!;

    [Fact]
    public void TheBackFillWritesTheSharesOfABundleBoughtBeforeOnceAndASaleNeverReopensIt()
    {
        BoughtBundle(true);
        var shares = Rows();
        LoseTheRows();
        Assert.Empty(Rows());

        var dry = state.BackfillBundleShares(apply: false);
        Assert.Empty(Rows());  // a dry run writes nothing
        Assert.Equal(dry, state.BackfillBundleShares(apply: false));  // and says the same twice
        var line = JsonNode.Parse(dry[0])!;
        Assert.Equal((1700L, 4), ((long)line["paid"]!, line["copies"]!.AsArray().Count));
        Assert.Equal((1L, 1L, 4L, 1698L, 0L, false, 0L), Counts(dry));

        var applied = state.BackfillBundleShares(apply: true);
        Assert.Equal(dry[..^1], applied[..^1]);
        Assert.Equal(shares, Rows());  // the rows a purchase would have written
        Assert.Single(state.BackfillBundleShares(apply: true));  // a second run lists no payment, only the total
        Assert.Equal(377L, state.WebSell(ME, shares[0].Guid).Offer!.Refund);

        Run(300, 1, 2, 3, 8);  // a copy is sold, and the same items turn up again (a reward): the payment is handled by its id, not by the rows present
        var again = state.BackfillBundleShares(apply: true);
        Assert.Equal((0L, 0L, 1L), (Counts(again).Accounts, Counts(again).Copies, Counts(again).Done));
        Assert.Equal(shares.Skip(1), Rows());
    }

    (long Accounts, long Payments, long Copies, long Gm, long Doubtful, bool Applied, long Done) Counts(List<string> lines)
    {
        var t = Total(lines);
        return ((long)t["accounts"]!, (long)t["payments"]!, (long)t["copies"]!, (long)t["gm"]!, (long)t["doubtful"]!, (bool)t["applied"]!, (long)t["done"]!);
    }

    string[] Why(List<string> lines) => [.. lines.Select(l => JsonNode.Parse(l)!["skipped"]?.ToString()).OfType<string>()];

    /// <summary>One payment, an extra run of the same items without a payment (a grant): two runs for one payment is not proof.</summary>
    [Fact]
    public void TheBackFillLeavesAPaymentWithTwoRuns()
    {
        BoughtBundle(true);
        LoseTheRows();
        Run(205, 1, 2, 3, 8);
        var lines = state.BackfillBundleShares(apply: true);
        Assert.Equal(["runs"], Why(lines));
        Assert.Equal((0L, 1L), (Counts(lines).Copies, Counts(lines).Doubtful));
        Assert.Empty(Rows());
    }

    /// <summary>The part of a larger bundle that survives looks like a smaller bundle whose delivery is gone: neither payment is tied.</summary>
    [Fact]
    public void ASurvivingPartOfALargerBundleIsNotTakenForTheSmallerOnesDelivery()
    {
        Pay(1000, "gm", 600, 1, 2);            // the small bundle: its copies are gone
        Pay(1100, "gm", 1700, 1, 2, 3, 8);     // the large one: its two last copies were used up
        Run(500, 1, 2);
        var lines = state.BackfillBundleShares(apply: true);
        Assert.Equal(["other delivery", "other delivery"], Why(lines));
        Assert.Equal(0L, Counts(lines).Copies);
        Assert.Empty(Rows());
    }

    [Fact]
    public void ARepeatPurchaseOfTheSameBundleWithTwoRunsIsNotTiedAtRandom()
    {
        Pay(1000, "gm", 1700, 1, 2, 3, 8);
        Pay(1100, "gm", 1275, 1, 2, 3, 8);  // on sale the second time
        Run(500, 1, 2, 3, 8);
        Run(600, 1, 2, 3, 8);
        var lines = state.BackfillBundleShares(apply: true);
        Assert.Equal(["other delivery", "other delivery"], Why(lines));
        Assert.Empty(Rows());
    }

    [Fact]
    public void AListThatIsNotAWholeBundleAndAWalletRowOfAReward()
    {
        Pay(1000, "gm", 900, 1, 2, 3);  // a bundle that skipped the items the player owned (here: the ammunition): not the bundle's list
        Run(500, 1, 2, 3);
        Pay(2000, "gm", 1700, 1, 2, 3, 8);
        Run(700, 1, 2, 3, 8);
        Sql("INSERT INTO wallet_log (account_id, ts, currency, amount, after, summary, item_ids) VALUES ($a, 2500, 'gm', 0, 0, 'Referral reward', '[3]')");
        var lines = state.BackfillBundleShares(apply: true);
        Assert.Equal(["partial", "other delivery"], Why(lines));
        Assert.Empty(Rows());
    }

    [Fact]
    public void ACopyWithoutARowNextToTheRunAndARunOutsideThePurchasesWindowAreLeft()
    {
        Pay(1000, "gm", 1700, 1, 2, 3, 8);
        Run(500, 1, 2, 3, 8);
        Run(504, 6);  // a copy of an unrelated item right after the run
        Assert.Equal(["neighbour"], Why(state.BackfillBundleShares(apply: false)));

        Sql("DELETE FROM items WHERE account_id = $a AND guid = 504");
        Bought(400, 1, 1500);  // bought alone after the payment, at a lower guid
        Assert.Equal(["window"], Why(state.BackfillBundleShares(apply: false)));
        Sql("DELETE FROM items WHERE account_id = $a AND guid = 400");
        Sql("DELETE FROM purchases WHERE account_id = $a AND guid = 400");
        Bought(600, 1, 1500);  // above the run: where it can be
        Assert.Equal(4L, Counts(state.BackfillBundleShares(apply: false)).Copies);
    }

    [Theory]
    [InlineData(2000L, 0L, "restore")]  // a restore that replaced the profile after the payment: what is left is not what it delivered
    [InlineData(500L, 4L, null)]        // a restore before the payment changes nothing
    public void APaymentFromBeforeARestoreThatReplacedTheProfileIsLeft(long restoreTs, long copies, string? why)
    {
        Pay(1000, "gm", 1700, 1, 2, 3, 8);
        Run(500, 1, 2, 3, 8);
        Sql("INSERT INTO restore_audit (account_id, ts, zip_sha256, mode, report) VALUES ($a, ?, 'abc', 'my-account', 'account: profile replaced')", restoreTs);
        var lines = state.BackfillBundleShares(apply: false);
        Assert.Equal(copies, Counts(lines).Copies);
        Assert.Equal(why is null ? [] : [why], Why(lines));
    }

    [Fact]
    public void APurchaseMadeAfterTheRuleIsNeverReadAndDoesNotBlockTheOldOne()
    {
        BoughtBundle(true);  // the old purchase: its rows go
        LoseTheRows();
        var fresh = BoughtBundle(false);  // after the rule: its rows come with it (the scope is owned: three copies)
        var proven = Rows();
        Assert.Equal(3, proven.Count);

        var applied = state.BackfillBundleShares(apply: true);
        Assert.Equal((1L, 4L, 0L), (Counts(applied).Payments, Counts(applied).Copies, Counts(applied).Doubtful));
        Assert.Equal(7, Rows().Count);
        Assert.Equal(proven, Rows().Where(r => fresh.Contains(r.Guid)));  // the new rows are the purchase's own

        var again = state.BackfillBundleShares(apply: true);
        Assert.Equal((0L, 1L), (Counts(again).Payments, Counts(again).Done));
        Assert.Equal(7, Rows().Count);
    }

    /// <summary>A purchase row on a guid of another item (a stale mark) is not "no row": the copy is no candidate, the row is never replaced, and it is no anchor.</summary>
    [Fact]
    public void ACopyWhoseGuidHasARowOfAnotherItemIsNotACandidateAndItsRowStaysUntouched()
    {
        Pay(1000, "gm", 1700, 1, 2, 3, 8);
        Run(500, 1, 2, 3, 8);
        Sql("INSERT INTO purchases (account_id, guid, item_id, currency, paid, ts, restored) VALUES ($a, 502, 99, 'em', 7, 5, 0)");
        var lines = state.BackfillBundleShares(apply: true);
        Assert.Equal(["no run"], Why(lines));
        Assert.Equal([(502L, 99L, "em", 7L, 0L)], Rows());
    }

    [Fact]
    public void TheLedgerHasNoForeignKeyAndAStartDropsTheRowsOfAnIdNoAccountHas()
    {
        using (var con = state.Store.Open(ME))
        {
            Assert.Empty(con.Rows("SELECT * FROM pragma_foreign_key_list('bundle_share_payments')"));
            con.Exec("INSERT INTO bundle_share_payments (account_id, payment, ts) VALUES (?, 1, 1)", 987654321L);  // an older server's restore moved the account
            con.Exec("INSERT INTO bundle_share_payments (account_id, payment, ts) VALUES ($a, 2, 1)");
        }
        _ = new Store(Db, null, upkeep: false);
        using var after = state.Store.Open(ME);
        Assert.Equal([(long)ME], after.Rows("SELECT account_id FROM bundle_share_payments").Select(r => (long)r[0]));
    }

    [Fact]
    public void AnExcludedAccountIsLeftOutAndForceRunDropsOnlyTheNeighbourAndWindowTestsForOneAccount()
    {
        Pay(1000, "gm", 1700, 1, 2, 3, 8);
        Run(500, 1, 2, 3, 8);
        Run(504, 6);  // a row-less copy right after the run: left
        Assert.Equal(["neighbour"], Why(state.BackfillBundleShares(apply: false)));
        Assert.Empty(state.BackfillBundleShares(apply: false, exclude: new HashSet<long> { ME })[..^1]);  // excluded: not even a line
        Assert.Equal(0L, Counts(state.BackfillBundleShares(apply: true, only: ME)).Copies);

        long First() { using var con = state.Store.Open(ME); return (long)con.Scalar("SELECT MIN(n) FROM wallet_log WHERE account_id = $a AND summary = ?", State.PAYMENT)!; }
        var first = First();
        Assert.Throws<InvalidOperationException>(() => state.BackfillBundleShares(apply: true, forced: first));  // for one account only
        var forced = state.BackfillBundleShares(apply: true, only: ME, forced: first);
        Assert.Equal((4L, 1L), (Counts(forced).Copies, Counts(forced).Payments));
        Assert.Equal([(500L, 1L, "gm", 944L, 0L), (501L, 2L, "gm", 472L, 0L), (502L, 3L, "gm", 188L, 0L), (503L, 8L, "gm", 94L, 0L)], Rows());  // the computed shares
        Assert.Equal(1L, Counts(state.BackfillBundleShares(apply: true, only: ME, forced: first)).Done);
        Assert.Contains("\"ts\":", forced[0]);

        Pay(2000, "gm", 1700, 1, 2, 3, 8);  // force never drops the other rules: another delivery of the same items
        Run(700, 1, 2, 3, 8);
        Sql("DELETE FROM bundle_share_payments WHERE account_id = $a");
        Assert.Equal(["other delivery"], Why(state.BackfillBundleShares(apply: false, only: ME, forced: first)));  // and judges that payment alone: the second one is not listed
    }

    [Fact]
    public void AForcedPaymentThatIsNotAPreRulePaymentOfTheAccountIsRefused()
    {
        BoughtBundle(true);  // after the rule: its payment is not one the back-fill reads
        long N() { using var con = state.Store.Open(ME); return (long)con.Scalar("SELECT MAX(n) FROM wallet_log WHERE account_id = $a AND summary = ?", State.PAYMENT)!; }
        Assert.Contains("not a payment of that account", Assert.Throws<InvalidOperationException>(() => state.BackfillBundleShares(apply: false, only: ME, forced: N())).Message);
        Assert.Contains("not a payment of that account", Assert.Throws<InvalidOperationException>(() => state.BackfillBundleShares(apply: false, only: ME, forced: 987654L)).Message);
        LoseTheRows();  // now its payment is from before the rule
        Assert.Equal(4L, Counts(state.BackfillBundleShares(apply: false, only: ME, forced: N())).Copies);
    }

    [Fact]
    public void TheCommandRefusesADatabaseWithoutTheMark()
    {
        Sql("DELETE FROM bundle_shares");
        Assert.Contains("bundle_shares mark", Assert.Throws<InvalidOperationException>(() => state.BackfillBundleShares(apply: false)).Message);
    }

    [Fact]
    public void TheLedgerMovesWithTheAccountWhenARestoreGivesItAnotherId()
    {
        Sql("INSERT INTO bundle_share_payments (account_id, payment, ts) VALUES ($a, 5, 1)");
        using (var con = state.Store.Open(ME))
        {
            con.Begin();
            Restorer.Adopt(con, ME, 99);
            con.Commit();
        }
        using var moved = state.Store.Open(99);
        Assert.Equal([5L], moved.Rows("SELECT payment FROM bundle_share_payments WHERE account_id = $a").Select(r => (long)r[0]));
        Assert.Equal(0L, moved.Scalar("SELECT COUNT(*) FROM bundle_share_payments WHERE account_id = ?", (long)ME));
    }

    [Fact]
    public void AnItemWithoutAPositivePriceHasNoShareAndTheSharesNeverPassThePricePaid()
    {
        Assert.NotNull(state.WebBuy(ME, 32, true, 1, gms: false));  // 100 em$: item 1 weighs 100, item 4 weighs -50
        Assert.Equal([100L, 0L], Rows().Select(r => r.Paid));
        Assert.True(Rows().Sum(r => r.Paid) <= 100);
    }
}
