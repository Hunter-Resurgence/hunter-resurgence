using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>#2510, settings `store_items`: what the store sells and for how much, changed without the catalogue. Items 9001 to 9003 cost 100, 200 and 300 em$ (9001 and 9002 1,000 and 2,000 gm$, 9003 17 x its em$ price), 9004 is
/// hidden, 9005 not for sale and without a price, 9006 a service; bundle 9 is the first three at 400 em$, bundle 10 lists an item the catalogue lacks. ME has 100,000 of each currency.</summary>
public class StoreItemsTests : StateTestBase
{
    static readonly byte[] CatalogueFile = Py.DumpBytes(Catalogue());

    int edits;

    static JsonNode Json(string json) => JsonNode.Parse(json)!;
    string SettingsFile => Path.Combine(tmp, "settings.json");

    static JsonObject Catalogue()
    {
        static JsonObject Item(int id, int price, int? silver, int hidden = 0, int notbuyable = 0, int type = 4)
        {
            var item = new JsonObject
            {
                ["id"] = id, ["name"] = $"Item {id - 9000}", ["subcat"] = new JsonObject { ["id"] = 0 }, ["type"] = type, ["price"] = price,
                ["notbuyable"] = notbuyable, ["hidden"] = hidden, ["ownMultiple"] = id != 9002, ["inventory"] = new JsonObject(), ["fit"] = new JsonObject(),
            };
            if (silver is { } gm) item["silver_price"] = gm;
            return item;
        }
        var catalogue = new JsonObject
        {
            ["species"] = new JsonArray(), ["reserves"] = new JsonArray(), ["locations"] = new JsonArray(),
            ["items"] = new JsonArray(Item(9001, 100, 1000), Item(9002, 200, 2000), Item(9003, 300, null), Item(9004, 50, 500, hidden: 1), Item(9005, 0, 0, notbuyable: 1), Item(9006, 5, 85, type: 45), Item(9007, 0, 0)),
            ["categories"] = Json("""[{"id": "all", "title": "All Items", "subcategories": [{"id": "all", "title": "All Items"}], "default": "all"}, {"id": 1, "title": "Weapons", "subcategories": [{"id": 0, "title": "Rifles"}], "default": 0}]"""),
            ["bundles"] = Json("""[{"id": 9, "name": "Test Pack", "price": 400.0, "items": [9001, 9002, 9003]}, {"id": 10, "name": "Broken", "price": 10.0, "items": [9001, 12345]}]"""),
        };
        return (JsonObject)Json(catalogue.ToJsonString());  // as read from a file
    }

    public StoreItemsTests()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, Catalogue(), LOCALE, TEXTURES);
        using var con = state.Store.Open(ME);
        State.AddCurrency(con, "em", 100000, "test");
        State.AddCurrency(con, "gm", 100000, "test");
    }

    string[] Set(string block) => state.LoadStoreItems(Json(block));

    JsonNode? Listed(int id) => state.StoreCatalogue()["items"]!.AsArray().SingleOrDefault(i => (long)i!["id"]! == id);

    (long Ems, long Gms) Prices(int id) => ((long)Listed(id)!["ems"]!, (long)Listed(id)!["gms"]!);

    JsonNode? BundleRow(int id) => state.StoreCatalogue()["bundles"]!.AsArray().SingleOrDefault(b => (long)b!["id"]! == id);

    static JsonNode GameRow(byte[] catalogue, string list, int id) => Reply(catalogue)[list]!.AsArray().Single(x => (long)x!["id"]! == id)!;

    double Wallet(string currency) => state.Wallet(ME)[currency]!.GetValue<double>();

    /// <summary>What the game's purchase of one item charges, or null when it is refused.</summary>
    double? GameBuy(int id, string wallet = "gold") =>
        Reply(state.BuyReply(ME, Encoding.ASCII.GetBytes($"item_id={id}&wallet={wallet}&add_to_backpack=false")))["price"]?.GetValue<double>();

    bool Owns(int id) => Items().Any(i => (long)i.Value!["item_id"]! == id);

    [Fact]
    public void AnEntryChangesThePriceEverywhereAndRemovingItGivesTheCataloguesBack()
    {
        var lines = Set("""{"items": {"9001": {"em": 90, "gm": 1530}}, "bundles": {"9": {"em": 300}}}""");

        Assert.Equal(["store_items: item 9001 \"Item 1\": em$ 100 -> 90, gm$ 1000 -> 1530, for sale -> for sale",
                      "store_items: bundle 9 \"Test Pack\": em$ 400 -> 300, gm$ 6800 -> 5100, for sale -> for sale"], lines);
        Assert.Equal((90, 1530), Prices(9001));  // the website and the launcher
        Assert.Equal((300, 5100), ((long)BundleRow(9)!["price"]!, (long)BundleRow(9)!["gms"]!));
        var game = state.VisibleCatalogue(CatalogueFile);  // the game
        Assert.Equal((90, 1530, 300.0), ((long)GameRow(game, "items", 9001)["price"]!, (long)GameRow(game, "items", 9001)["silver_price"]!, (double)GameRow(game, "bundles", 9)["price"]!));
        Assert.Equal(90, (long)GameRow(state.ClientApplicationReply(), "items", 9001)["price"]!);  // its in-game pages
        Assert.Equal(90, (long)GameRow(state.StockedCatalogue(CatalogueFile), "items", 9001)["price"]!);  // and the offline game
        Assert.Equal(90, GameBuy(9001));
        var gm = Wallet("gm");
        Assert.NotNull(state.WebBuy(ME, 9001, false, 1, gms: true));
        Assert.Equal(gm - 1530, Wallet("gm"));

        Assert.Equal(["store_items: item 9001 \"Item 1\": em$ 90 -> 100, gm$ 1530 -> 1000, for sale -> for sale",
                      "store_items: bundle 9 \"Test Pack\": em$ 300 -> 400, gm$ 5100 -> 6800, for sale -> for sale"], Set("{}"));
        Assert.Equal((100, 1000), Prices(9001));
        Assert.Same(CatalogueFile, state.VisibleCatalogue(CatalogueFile));  // the game is sent the file again
        Assert.Equal(100, GameBuy(9001));
    }

    [Fact]
    public void ARequestSeesOneStoreFromStartToEnd()
    {
        state.PinStore();
        var load = new Thread(() => Set("""{"items": {"9001": {"em": 90}}}"""));  // the settings watcher's thread
        load.Start();
        load.Join();

        Assert.Equal(100, Prices(9001).Ems);
        state.PinStore();  // the next request
        Assert.Equal(90, Prices(9001).Ems);
    }

    [Fact]
    public void AnItemMadeBuyableIsSoldOnTheWebsiteAndInTheGameAndOneTakenOutIsNotWhileOwnedCopiesStay()
    {
        Assert.Null(Listed(9004));
        Assert.Null(state.WebBuy(ME, 9004, false, 1));
        Assert.Null(GameBuy(9005));
        Assert.Equal(100, GameBuy(9001));

        Set("""{"items": {"9004": {"buyable": true}, "9005": {"buyable": true, "em": 70}, "9001": {"buyable": false}}}""");

        Assert.Equal((50, 500), Prices(9004));
        Assert.Equal((70, 1190), Prices(9005));
        Assert.NotNull(state.WebBuy(ME, 9004, false, 1));
        Assert.Equal(1190, GameBuy(9005, "silver"));
        Assert.True(Owns(9004) && Owns(9005));
        var game = state.VisibleCatalogue(CatalogueFile);
        Assert.Equal((0, 0), ((long)GameRow(game, "items", 9004)["notbuyable"]!, (long)GameRow(game, "items", 9004)["hidden"]!));
        Assert.Equal((1, 1), ((long)GameRow(game, "items", 9001)["notbuyable"]!, (long)GameRow(game, "items", 9001)["hidden"]!));
        Assert.Null(Listed(9001));
        Assert.Null(state.StoreItemPage(9001));
        Assert.Null(state.WebBuy(ME, 9001, false, 1));
        Assert.Null(GameBuy(9001));
        Assert.True(Owns(9001));
    }

    [Fact]
    public void ABundleAtItsNewPriceTakesOffTheShareOfWhatIsOwnedAndOneTakenOutIsNotSold()
    {
        Set("""{"bundles": {"9": {"em": 300}}}""");
        Assert.NotNull(state.WebBuy(ME, 9002, false, 1));  // one of it is the most a player owns
        var offer = state.BundleOffers(ME)["bundles"]!.AsArray().Single(b => (long)b!["id"]! == 9)!;
        Assert.Equal((200, 3400), ((long)offer["price"]!, (long)offer["gms"]!));  // 400 of the items' 600 em$ are not owned
        var em = Wallet("em");
        Assert.NotNull(state.WebBuy(ME, 9, true, 1));
        Assert.Equal(em - 200, Wallet("em"));

        Set("""{"bundles": {"9": {"buyable": false}}}""");

        Assert.Null(BundleRow(9));
        Assert.DoesNotContain(state.BundleOffers(ME)["bundles"]!.AsArray(), b => (long)b!["id"]! == 9);
        Assert.Null(state.WebBuy(ME, 9, true, 1));
        Assert.DoesNotContain(Reply(state.VisibleCatalogue(CatalogueFile))["bundles"]!.AsArray(), b => (long)b!["id"]! == 9);
    }

    (long Em, long Gm) OfferOfBundle9()
    {
        var offer = state.BundleOffers(ME)["bundles"]!.AsArray().Single(b => (long)b!["id"]! == 9)!;
        return ((long)offer["price"]!, (long)offer["gms"]!);
    }

    [Theory]
    [InlineData("""{"items": {"9002": {"em": 5000}}}""")]  // the owned one raised
    [InlineData("""{"items": {"9001": {"em": 1}, "9003": {"em": 1}}}""")]  // the others lowered
    public void TheBundleReductionIsTheSmallerOfTheTwoByThePricesInForceAndTheCatalogues(string block)
    {
        Assert.True(state.GrantItems(ME, 9002));
        Set(block);
        Assert.Equal((267, 4534), OfferOfBundle9());  // by the catalogue's 200 of 600 em$
    }

    [Fact]
    public void TheBundleReductionHoldsAtTheHighestPrices()
    {
        Assert.True(state.GrantItems(ME, 9002));
        Set("""{"items": {"9001": {"em": 1000000}, "9002": {"em": 1000000}, "9003": {"em": 1000000}}, "bundles": {"9": {"em": 1000000}}}""");
        Assert.Equal((666667, 11333334), OfferOfBundle9());
    }

    [Fact]
    public void ABundleLineOfAnItemTakenOutStillSaysWhatItIsWorth()
    {
        Set("""{"items": {"9001": {"buyable": false}}}""");
        var line = BundleRow(9)!["items"]!.AsArray().Single(x => (long)x!["id"]! == 9001)!;
        Assert.Equal((null, 100), (Listed(9001), (long)line["ems"]!));
    }

    [Fact]
    public void ASaleBackIsPaidOnlyAtTheAmountThePageShowed()
    {
        Assert.NotNull(state.WebBuy(ME, 9001, false, 1));
        long guid;
        using (var con = state.Store.Open(ME))  // read directly: a connect (Items) starts a hunt, during which nothing is sold
            guid = (long)con.Scalar("SELECT MAX(guid) FROM items WHERE account_id = $a")!;
        var em = Wallet("em");

        Assert.Equal("price_changed", state.WebSell(ME, guid, 39).Why);
        Assert.Equal(em, Wallet("em"));
        Assert.Equal(40, state.WebSell(ME, guid, 40).Offer!.Refund);
        Assert.Equal(em + 40, Wallet("em"));
    }

    [Fact]
    public void AHuntStartedInARunningGameDoesNotCountTheNewPriceAsShown()
    {
        var launch = Store.NewLaunch();
        state.ConnectReply(ME, state.Store.CreateToken(ME, launch: launch));
        Set("""{"items": {"9001": {"em": 150}}}""");
        state.ConnectReply(ME, state.Store.CreateToken(ME, launch: launch));  // another session token of the same start of the game

        Assert.Null(GameBuy(9001));
        state.ConnectReply(ME, state.Store.CreateToken(ME, launch: Store.NewLaunch()));
        Assert.Equal(150, GameBuy(9001));
    }

    const string ShopRows = """[{"id":9001,"price":100,"silver_price":1000},{"id":9002,"price":150,"silver_price":1},{"id":12345,"price":5,"silver_price":5}]""";

    /// <summary>A server whose connect sample has the game's own shop; 9002's row shows less than the catalogue charges, 12345 is not in the catalogue.</summary>
    State WithGameShop()
    {
        var connect = CONNECT;
        connect["ingame_store"] = Json(ShopRows);
        return state = new State(Db, Py.DumpBytes(connect), BASE, ICON, Catalogue(), LOCALE, TEXTURES);
    }

    string GameShopSent(string launch) => Reply(state.ConnectReply(ME, state.Store.CreateToken(ME, launch: launch)))["ingame_store"]!.ToJsonString();

    [Fact]
    public void WithoutABlockTheGamesShopIsTheSamplesAndSellsAsBefore()
    {
        WithGameShop();
        Assert.Equal(Json(ShopRows).ToJsonString(), GameShopSent(Store.NewLaunch()));
        Assert.NotNull(GameBuy(9002));  // its row shows less than charged: not a raise
    }

    [Fact]
    public void TheGamesShopGetsChangedPricesAndNoRowForWhatIsNotSold()
    {
        WithGameShop();
        Set("""{"items": {"9001": {"em": 90, "gm": 1530}, "9002": {"buyable": false}}}""");
        Assert.Equal("""[{"id":9001,"price":90,"silver_price":1530},{"id":12345,"price":5,"silver_price":5}]""", GameShopSent(Store.NewLaunch()));
        Assert.Equal(90, GameBuy(9001));
    }

    [Fact]
    public void ASaleOnAChangedPriceIsShownAndChargedInTheGamesShopAndItsEndRefuses()
    {
        WithGameShop();
        Set("""{"items": {"9001": {"em": 80}}}""");
        state.LoadStoreSales(Json("""[{"name": "Half", "from": "2000-01-01T00:00:00Z", "until": "2100-01-01T00:00:00Z", "percent": 50, "items": [9001]}]"""));
        Assert.Contains("""{"id":9001,"price":40,""", GameShopSent(Store.NewLaunch()));
        Assert.Equal(40, GameBuy(9001));
        state.LoadStoreSales(null);
        Assert.Null(GameBuy(9001));
    }

    [Fact]
    public void ARaiseStaysRefusedAfterAServerRestartUntilAConnectSendsTheNewPrice()
    {
        var launch = Store.NewLaunch();
        WithGameShop();
        GameShopSent(launch);
        WithGameShop();  // the server started again
        Set("""{"items": {"9001": {"em": 150, "gm": 2000}}}""");
        Assert.Null(GameBuy(9001));
        Assert.Null(GameBuy(9001, "silver"));
        GameShopSent(launch);  // the same game: it keeps what it had
        Assert.Null(GameBuy(9001));
        Assert.Contains("""{"id":9001,"price":150,"silver_price":2000}""", GameShopSent(Store.NewLaunch()));
        Assert.Equal(150, GameBuy(9001));
    }

    string? SavedList()
    {
        using var con = state.Store.Open(ME);
        return con.Scalar("SELECT body FROM extras WHERE account_id = $a AND path = 'ShownStore.json'") as string;
    }

    double? GameBuyFrom(string launch, int id) =>
        Reply(state.BuyReply(ME, Encoding.ASCII.GetBytes($"item_id={id}&wallet=gold&add_to_backpack=false"), launch))["price"]?.GetValue<double>();

    [Theory]
    [InlineData("")]
    [InlineData("x")]
    [InlineData("null")]
    [InlineData("5")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"launches": [""")]
    [InlineData("""{"launches": {}}""")]
    [InlineData("""{"launches": [5]}""")]
    [InlineData("""{"launches": [{"rows": {}}]}""")]
    [InlineData("""{"launches": [{"launch": 5, "rows": {}}]}""")]
    [InlineData("""{"launches": [{"launch": "a"}]}""")]
    [InlineData("""{"launches": [{"launch": "a", "rows": []}]}""")]
    [InlineData("""{"launches": [{"launch": "a", "rows": {"x": [1, 1]}}]}""")]
    [InlineData("""{"launches": [{"launch": "a", "rows": {"9001": 1}}]}""")]
    [InlineData("""{"launches": [{"launch": "a", "rows": {"9001": [1]}}]}""")]
    [InlineData("""{"launches": [{"launch": "a", "rows": {"9001": ["1", 1]}}]}""")]
    [InlineData("""{"launches": [{"launch": "a", "rows": {"9001": [1, 1.5]}}]}""")]
    [InlineData("""{"launches": [{"launch": "a", "rows": {"9001": [1, 1], "9001": [1, 1]}}]}""")]
    public void ASavedListThatCannotBeReadCountsAsNoneAndTheNextConnectWritesItAnew(string saved)
    {
        WithGameShop();
        using (var con = state.Store.Open(ME))
            con.Exec("INSERT INTO extras (account_id, path, body) VALUES ($a, 'ShownStore.json', ?)", saved);
        Assert.Equal(100, GameBuy(9001));
        var launch = Store.NewLaunch();
        GameShopSent(launch);
        Assert.Contains($"\"launch\":\"{launch}\"", SavedList());
    }

    [Fact]
    public void EachOfTwoRunningGamesIsJudgedByWhatItWasSent()
    {
        var (first, second) = (Store.NewLaunch(), Store.NewLaunch());
        WithGameShop();
        GameShopSent(first);
        Set("""{"items": {"9001": {"em": 150}}}""");
        GameShopSent(second);
        Assert.Null(GameBuyFrom(first, 9001));
        Assert.Equal(150, GameBuyFrom(second, 9001));
        WithGameShop();  // the server started again
        Set("""{"items": {"9001": {"em": 150}}}""");
        Assert.Null(GameBuyFrom(first, 9001));
        GameShopSent(Store.NewLaunch());  // the third: the first one's list is dropped, as if it had seen none
        Assert.Equal(150, GameBuyFrom(first, 9001));
    }

    [Fact]
    public void ASessionWithoutALaunchIsSavedByItsHashOnly()
    {
        WithGameShop();
        state.ConnectReply(ME, "a-session-token");
        Assert.DoesNotContain("a-session-token", SavedList());
    }

    [Fact]
    public void TheReportSaysWhichBundlePriceStaysForAChangedItem() =>
        Assert.Contains("  in bundle 9 \"Test Pack\", whose price stays 400 em$", state.StoreItemsReport(Json("""{"items": {"9001": {"em": 90}}}""")));

    [Theory]
    [InlineData("""{"items": {"9001": {"em": 5000}}}""")]  // the item raised
    [InlineData("""{"items": {"9001": {"gm": 999}, "9002": {"em": 1}, "9003": {"em": 1}}}""")]  // the others lowered
    public void ARewardOfABundlePaysTheSmallerShareAndTheReportNamesIt(string block)
    {
        state.LoadReferral(Json("""{"recruit_reward": {"items": [{"id": 9001, "count": 1}]}, "tiers": [{"recruits": 3, "reward": {"bundles": [9]}}]}"""));
        var report = state.StoreItemsReport(Json(block));
        Assert.Contains("  reward item (referral tiers, 3 recruits): 1134 gm$ a copy when it is not given", report);  // the catalogue's 100 of 600 em$
        if (block.Contains("5000", StringComparison.Ordinal))
        {
            Assert.Contains("  reward item (referral recruit_reward): 1000 gm$ a copy when it is not given", report);
        }
        var bundle = state.StoreItemsReport(Json("""{"bundles": {"9": {"em": 500}}}"""));
        Assert.Contains("  in reward (referral tiers, 3 recruits): item 9001 pays 1417 gm$ a copy when it is not given", bundle);
    }

    [Fact]
    public void TheReportSaysThatABundlesReductionGoesByEm() =>
        Assert.Contains("  in bundle 9 \"Test Pack\": the bundle's reduction goes by em$: change em too", state.StoreItemsReport(Json("""{"items": {"9001": {"gm": 1}}}""")));

    [Fact]
    public void ARunningRandomSaleKeepsItsItemsWhenPricesChange()
    {
        state.LoadStoreSales(Json("""[{"name": "Lucky", "from": "2020-01-01T00:00:00Z", "until": "2100-01-01T00:00:00Z", "random": {"count": 2, "percent": [20, 20], "min_price_em": 100}}]"""));
        int[] OnSale() => [.. new[] { 9001, 9002, 9003, 9004, 9005 }.Where(id => Listed(id) is { } row && row["sale"] is not null)];
        var picked = OnSale();
        Assert.NotEmpty(picked);
        // every price falls below the sale's lowest: a pick made from the new prices would be empty
        Set("""{"items": {"9001": {"em": 50}, "9002": {"em": 50}, "9003": {"em": 50}, "9004": {"em": 50}, "9005": {"em": 50}}}""");
        Assert.Equal(40, Prices(picked[0]).Ems);  // the new price, less the sale's 20 %
        Assert.Equal(picked, OnSale());
    }

    [Fact]
    public void ASaleTakesItsPercentOffTheNewPrice()
    {
        Set("""{"items": {"9001": {"em": 80}}}""");
        state.LoadStoreSales(Json("""[{"name": "Quarter", "from": "2020-01-01T00:00:00Z", "until": "2100-01-01T00:00:00Z", "percent": 25, "items": [9001]}]"""));

        Assert.Equal((60, 80), (Prices(9001).Ems, (long)Listed(9001)!["was"]!));
        Assert.Equal(60, GameBuy(9001));
    }

    [Fact]
    public void APurchaseFromTheGameOfAnItemThatGotDearerSinceItStartedIsRefused()
    {
        state.ConnectReply(ME, "first start");
        Set("""{"items": {"9001": {"em": 150}, "9002": {"em": 150}}}""");
        var em = Wallet("em");

        Assert.Null(GameBuy(9001));
        state.ConnectReply(ME, "first start");  // the next hunt of the same game: it still shows the old price
        Assert.Null(GameBuy(9001));
        Assert.Equal(em, Wallet("em"));
        Assert.Equal(150, GameBuy(9002));  // a lower price than the one shown is charged at once
        state.ConnectReply(ME, "second start");
        Assert.Equal(150, GameBuy(9001));
    }

    [Fact]
    public void APurchaseFromThePageThatCostsMoreThanItShowedIsNotCharged()
    {
        Set("""{"items": {"9001": {"em": 150}}, "bundles": {"9": {"em": 500}}}""");
        var em = Wallet("em");

        Assert.Equal((null, true), state.WebBuy(ME, 9001, false, 2, false, shown: 200));
        Assert.Equal((null, true), state.WebBuy(ME, 9, true, 1, false, shown: 400));
        Assert.Equal(em, Wallet("em"));
        Assert.NotNull(state.WebBuy(ME, 9001, false, 2, false, shown: 400).Balance);  // less than shown: the lower price
        Assert.Equal(em - 300, Wallet("em"));
    }

    [Theory]
    [InlineData("""{"items": {"1": {"em": 1}}}""", "store_items.items.1: the catalogue has no item 1")]
    [InlineData("""{"bundles": {"1": {"em": 1}}}""", "store_items.bundles.1: the catalogue has no bundle 1")]
    [InlineData("""{"items": {"nine": {"em": 1}}}""", "store_items.items.nine: the key is an id")]
    [InlineData("""{"items": {"9001": {"em": -1}}}""", "store_items.items.9001.em: a whole number")]
    [InlineData("""{"items": {"9001": {"gm": 1.5}}}""", "store_items.items.9001.gm: a whole number")]
    [InlineData("""{"items": {"9001": {"buyable": 1}}}""", "store_items.items.9001.buyable: true or false")]
    [InlineData("""{"items": {"9001": {"price": 5}}}""", "store_items.items.9001.price: unknown key")]
    [InlineData("""{"prices": {}}""", "store_items.prices: unknown key")]
    [InlineData("""{"items": {"9001": {"em": 0}}}""", "store_items.items.9001.em: a price of 0")]
    [InlineData("""{"items": {"9001": {"gm": 0}}}""", "store_items.items.9001.gm: a price of 0")]
    [InlineData("""{"items": {"9005": {"buyable": true}}}""", "store_items.items.9005.em: missing")]
    [InlineData("""{"items": {"9005": {"buyable": true, "gm": 100}}}""", "store_items.items.9005.em: missing")]
    [InlineData("""{"items": {"9007": {"buyable": true, "gm": 100}}}""", "store_items.items.9007.em: missing")]
    [InlineData("""{"items": {"9001": {"em": 1000001}}}""", "store_items.items.9001.em: a whole number from 0 to 1000000")]
    [InlineData("""{"items": {"9001": {"gm": 17000001}}}""", "store_items.items.9001.gm: a whole number from 0 to 17000000")]
    [InlineData("""{"items": {"9006": {"em": 3}}}""", "store_items.items.9006: a service")]
    [InlineData("""{"bundles": {"10": {"em": 5}}}""", "store_items.bundles.10: the bundle lists item 12345, which the catalogue lacks")]
    [InlineData("""{"bundles": {"9": {"gm": 5}}}""", "store_items.bundles.9.gm: a bundle's gm$ price is 17 x its em$ price")]
    [InlineData("""{"bundles": {"9": {"em": 0}}}""", "store_items.bundles.9.em: a price of 0")]
    public void AWrongEntryIsRefusedWithItsKeyAndNothingChanges(string block, string why)
    {
        Set("""{"items": {"9002": {"em": 150}}}""");
        var wrong = JsonNode.Parse(block)!;
        if (wrong["items"] is JsonObject items) items["9001"] ??= new JsonObject { ["em"] = 1 };  // a good entry beside the wrong one is not applied either

        Assert.StartsWith(why, Assert.Throws<InvalidDataException>(() => state.LoadStoreItems(wrong)).Message);
        Assert.StartsWith(why, Assert.Throws<InvalidDataException>(() => state.StoreItemsReport(wrong)).Message);
        Assert.Equal((100, 150), (Prices(9001).Ems, Prices(9002).Ems));
    }

    [Fact]
    public void TheReportNamesEachEntryWithItsOldAndNewValuesAndChangesNothing()
    {
        var report = state.StoreItemsReport(Json("""{"items": {"9001": {"em": 90}, "9003": {"em": 100}, "9005": {"em": 10}}, "bundles": {"9": {"buyable": false}}}"""));

        Assert.Equal(["item 9001 \"Item 1\": em$ 100 -> 90, gm$ 1000 -> 1000, for sale -> for sale (no gm given: gm$ stays 1000, the catalogue's own)",
                      "item 9003 \"Item 3\": em$ 300 -> 100, gm$ 5100 -> 1700, for sale -> for sale (no gm given: gm$ is 17 x em$)",
                      "item 9005 \"Item 5\": em$ 0 -> 10, gm$ 0 -> 0, not for sale -> not for sale (not for sale; \"buyable\": true sells it)",
                      "bundle 9 \"Test Pack\": em$ 400 -> 400, gm$ 6800 -> 6800, for sale -> not for sale"], report);
        Assert.Equal(100, Prices(9001).Ems);
    }

    [Fact]
    public void AReloadAppliesTheBlockAndKeepsTheLastGoodOneWhenTheCatalogueRefuses()
    {
        var log = new List<string>();
        void Write(string json)
        {
            File.WriteAllText(SettingsFile, SettingsJson(json));
            File.SetLastWriteTimeUtc(SettingsFile, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++edits));
        }
        var watch = new GmBonusWatch(state, SettingsFile, null) { Log = log.Add };
        Write("""{"store_items": {"items": {"9001": {"em": 90}}}}""");
        watch.Check();
        Assert.Equal(90, Prices(9001).Ems);
        Assert.Contains("store_items: item 9001 \"Item 1\": em$ 100 -> 90, gm$ 1000 -> 1000, for sale -> for sale", log);

        Write("""{"store_items": {"items": {"9001": {"em": 80}, "1": {"em": 1}}}, "store_sales": [{"name": "Half", "from": "2020-01-01T00:00:00Z", "until": "2100-01-01T00:00:00Z", "percent": 50, "items": [9002]}]}""");
        watch.Check();
        Assert.Equal((90, 100), (Prices(9001).Ems, Prices(9002).Ems));  // the last good block stays; the sale beside the refused one is applied
        Assert.Contains("store_items: not applied, the store items in force stay: store_items.items.1: the catalogue has no item 1", log);

        Write("""{"store_items": {"items": {"9001": {"em": -1}}}}""");
        watch.Check();
        Assert.Equal((90, 100), (Prices(9001).Ems, Prices(9002).Ems));  // a wrong form refuses the file, the sale's removal too
        Assert.Contains(log, l => l.StartsWith("settings: not applied") && l.Contains("store_items.items.9001.em"));

        Write("{}");
        watch.Check();
        Assert.Equal(100, Prices(9001).Ems);
    }
}
