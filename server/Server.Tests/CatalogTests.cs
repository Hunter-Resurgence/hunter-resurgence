using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>GET /catalog/store on the website's host: the store of the application catalogue, with today's price.</summary>
public class CatalogTests : StateTestBase
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));

    // fictional values only; item 3 is hidden, and a bundle lists it; item 4 is a service, item 5 costs nothing; bundles 11 to 13 are not sold;
    // a player may own 5 of item 1 and one of item 3
    const string Store = """
        {"species": [], "reserves": [], "locations": [],
         "items": [
           {"id": 1, "name": "Test Rifle", "variationname": "Blue", "description": "A rifle.", "subcat": {"id": 0}, "price": 100, "silver_price": 4000, "notbuyable": 0, "hidden": 0, "ownMultiple": true, "ownLimit": 5, "inventory": {"weight": 500, "capacity": 3}, "fit": {}},
           {"id": 2, "name": "Test Scope", "subcat": {"id": 5}, "price": 200, "silver_price": null, "notbuyable": 1, "hidden": 0, "inventory": {}, "fit": {}},
           {"id": 3, "name": "Test Hidden", "subcat": {"id": 0}, "price": 10, "hidden": 1, "ownMultiple": false, "inventory": {}, "fit": {}},
           {"id": 4, "name": "Test Service", "subcat": {"id": 0}, "price": 50, "type": 45, "hidden": 0, "inventory": {}, "fit": {}},
           {"id": 5, "name": "Test Starter", "subcat": {"id": 0}, "price": 0, "silver_price": 0, "hidden": 0, "inventory": {}, "fit": {}},
           {"id": 6, "name": "Test Refill", "subcat": {"id": 0}, "price": 5, "hidden": 0, "ownMultiple": false, "units": {"count": 1, "name": "uses"}, "inventory": {}, "fit": {}}],
         "categories": [
           {"id": "all", "title": "All Items", "subcategories": [{"id": "all", "title": "All Items"}], "default": "all"},
           {"id": 1, "title": "Weapons", "subcategories": [{"id": 0, "title": "Rifles"}, {"id": 1, "title": "Handguns"}], "default": 0},
           {"id": 7, "title": "Bundles", "subcategories": [{"id": 50, "title": "Bundles"}], "default": 50},
           {"id": 2, "title": "Sights", "subcategories": [{"id": 5, "title": "Rifle Sights"}], "default": 5}],
         "bundles": [{"id": 9, "name": "Test Pack", "description": "Three things.", "price": 90.0, "items": [1, 2, 3]},
                     {"id": 11, "name": "Test Free Pack", "price": 0, "items": [1]},
                     {"id": 12, "name": "Test Paid Pack", "price": -5, "items": [1]},
                     {"id": 13, "name": "Test Gone Pack", "price": 20, "items": [1, 404]}]}
        """;

    async Task<Loopback> Start(string application, bool offline = false, Facts? facts = null, SeasonalEvent? seasonal = null, JsonObject? connect = null, Action<State>? setup = null)
    {
        state = new State(Db, Py.DumpBytes(connect ?? CONNECT), BASE, ICON, (JsonObject)JsonNode.Parse(application)!, LOCALE, TEXTURES, offline: offline, facts: facts ?? FactsWithLists(connect ?? CONNECT), seasonal: seasonal);
        setup?.Invoke(state);
        state.LoadStoreSales(SALES(1, 50));  // item 1 is half price
        return await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    /// <summary>A GET of the catalogue as the website's server sends it: signed in as ME, the store is for signed-in players only.</summary>
    async Task<Reply> Get(string application, bool offline = false, string path = "/catalog/store", bool signedIn = true, Facts? facts = null, SeasonalEvent? seasonal = null, JsonObject? connect = null, Action<State>? setup = null)
    {
        await using var server = await Start(application, offline, facts, seasonal, connect, setup);
        return await server.SendAsync("GET", "web.test", path, signedIn ? [("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}")] : []);
    }

    [Fact]
    public async Task TestTheStoreAndItsItemsNeedASession()
    {
        foreach (var path in new[] { "/catalog/store", "/catalog/item/1" })
        {
            var refused = await Get(Fitting, path: path, signedIn: false);
            Assert.Equal(401, refused.Status);
            Assert.Equal("signed_out", (string)JsonNode.Parse(refused.Body)!["status"]!);
        }
        Assert.Equal(200, (await Get(Fitting)).Status);
    }

    /// <summary>POST /account/buy as the website's server sends it, signed in as ME (182 em$) who already owns the owned items; its reply and
    /// the items ME got; <paramref name="gms"/> is added to ME's 33 gm$ first.</summary>
    async Task<(Reply Reply, long[] Got)> Buy(string form, bool signedIn = true, bool ownPage = true, long[]? owned = null, double gms = 0)
    {
        await using var server = await Start(Store);
        if (gms > 0)
        {
            using var con = state.Store.Open(ME);
            State.AddCurrency(con, "gm", gms, "test");
        }
        foreach (var id in owned ?? [])
            state.GrantItems(ME, id);
        var before = state.Inventory(ME).Count;
        List<(string, string)> headers = [("Content-Type", "application/x-www-form-urlencoded")];
        if (signedIn) headers.Add(("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}"));
        if (ownPage) headers.Add(("X-Requested-With", "XMLHttpRequest"));
        var reply = await server.SendAsync("POST", "web.test", "/account/buy", headers, System.Text.Encoding.ASCII.GetBytes(form));
        return (reply, [.. state.Inventory(ME).Skip(before).Select(i => (long)i!["item_id"]!)]);
    }

    [Fact]
    public async Task APurchaseThatCostsMoreThanThePageShowedIsRefusedAndNothingIsCharged()
    {
        var (reply, items) = await Buy("id=1&price=1");
        Assert.Equal(409, reply.Status);
        Assert.Equal("price_changed", (string)JsonNode.Parse(reply.Body)!["status"]!);
        Assert.Empty(items);
        Eq("182.0", state.Wallet(ME)["em"]);
    }

    [Fact]
    public async Task APurchaseFromAPageOfSomethingTakenOutSinceSaysSo()
    {
        await using var server = await Start(Store);
        state.LoadStoreItems(JsonNode.Parse("""{"items": {"1": {"buyable": false}}}"""));
        var reply = await server.SendAsync("POST", "web.test", "/account/buy",
            [("Content-Type", "application/x-www-form-urlencoded"), ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}"), ("X-Requested-With", "XMLHttpRequest")], "id=1&price=50"u8.ToArray());
        Assert.Equal((409, "not_sold"), (reply.Status, (string)JsonNode.Parse(reply.Body)!["status"]!));
        Eq("182.0", state.Wallet(ME)["em"]);
    }

    /// <summary>A form whose second half is sent only after <paramref name="between"/> ran, well after the server began the request.</summary>
    sealed class SlowForm(string form, Action between) : HttpContent
    {
        readonly byte[] bytes = System.Text.Encoding.ASCII.GetBytes(form);

        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            await stream.WriteAsync(bytes.AsMemory(0, 3));
            await stream.FlushAsync();
            await Task.Delay(500);
            between();
            await stream.WriteAsync(bytes.AsMemory(3));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;
            return true;
        }
    }

    [Fact]
    public async Task APurchaseTakesItsPriceOnceItsBodyIsRead()
    {
        await using var server = await Start(Store);
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://web.test/account/buy")
        {
            Content = new SlowForm("id=1&price=50", () => state.LoadStoreItems(JsonNode.Parse("""{"items": {"1": {"em": 150}}}"""))),
        };
        request.Content.Headers.ContentType = new("application/x-www-form-urlencoded");
        request.Headers.Add("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}");
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");

        using var response = await server.Http.SendAsync(request);

        Assert.Equal(System.Net.HttpStatusCode.Conflict, response.StatusCode);  // the price of the request's start would have been charged
        Eq("182.0", state.Wallet(ME)["em"]);
    }

    [Fact]
    public async Task ARequestKeepsItsStoreWhenTheSettingsAreReadAgainDuringIt()
    {
        await using var server = await Start(Store);
        async Task<long> BundlePrice()
        {
            var reply = await server.SendAsync("GET", "web.test", "/catalog/store", [("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}")]);
            return (long)JsonNode.Parse(reply.Body)!["bundles"]!.AsArray().Single(b => (long)b!["id"]! == 9)!["price"]!.AsValue().GetValue<double>();
        }
        var (clock, reload) = (state.Clock, true);
        state.Clock = () =>
        {
            if (reload)  // the first look at the time, while the request runs
            {
                reload = false;
                state.LoadStoreItems(JsonNode.Parse("""{"bundles": {"9": {"em": 1}}}"""));
            }
            return clock();
        };
        Assert.NotEqual(1, await BundlePrice());
        Assert.False(reload);
        Assert.Equal(1, await BundlePrice());
    }

    [Theory]
    [InlineData("id=1", 132L, new long[] { 1 })]              // today's price, half off
    [InlineData("id=1&count=3", 32L, new long[] { 1, 1, 1 })]
    [InlineData("id=1&count=3", 32L, new long[] { 1, 1, 1 }, new long[] { 1, 1 })]  // up to the own limit
    [InlineData("id=6", 177L, new long[] { 6 }, new long[] { 6 })]  // a one-use item the player holds is bought again
    [InlineData("id=9&bundle=1", 92L, new long[] { 1, 2, 3 })]  // the bundle's price, each of its items, a hidden one too
    public async Task BuyingChargesTheStorePriceAndDeliversTheItems(string form, long left, long[] got, long[]? owned = null)
    {
        var (reply, items) = await Buy(form, owned: owned);
        Assert.Equal(200, reply.Status);
        Assert.Equal(left, (long)JsonNode.Parse(reply.Body)!["ems"]!.AsValue().GetValue<double>());
        Assert.Equal(got, items);
        Eq($"{left}.0", state.Wallet(ME)["em"]);
    }

    [Theory]
    [InlineData("id=1&count=4")]           // 200 em$ for 182
    [InlineData("id=2")]                   // not buyable
    [InlineData("id=3")]                   // hidden
    [InlineData("id=77")]                  // unknown
    [InlineData("id=9&bundle=1&count=2")]  // one bundle at a time
    [InlineData("id=1&bundle=1")]          // not a bundle
    [InlineData("id=4")]                   // a service
    [InlineData("id=5")]                   // no price
    [InlineData("id=11&bundle=1")]         // a bundle at 0 would be free, again and again
    [InlineData("id=12&bundle=1")]         // one below 0 would pay the player
    [InlineData("id=13&bundle=1")]         // an item the catalogue does not have
    public async Task WhatIsNotForSaleOrTooDearChangesNothing(string form)
    {
        var (reply, items) = await Buy(form);
        Assert.Equal(409, reply.Status);
        Assert.Empty(items);
        Eq("182.0", state.Wallet(ME)["em"]);
    }

    /// <summary>gm$ pays the catalogue's silver price, the 50 % discount of the em$ price not taken off, and only gm$ is debited; the change is in the wallet history.</summary>
    [Theory]
    [InlineData("id=1&wallet=SILVER", 4000.0, 1033.0)]
    public async Task BuyingWithGmChargesTheSilverPriceAndDebitsOnlyGm(string form, double price, double left)
    {
        var (reply, items) = await Buy(form, gms: 5000);
        Assert.Equal(200, reply.Status);
        var body = JsonNode.Parse(reply.Body)!;
        Assert.Equal(left, body["gms"]!.GetValue<double>());
        Assert.Null(body["ems"]);
        Assert.Equal([1L], items);
        Eq("182.0", state.Wallet(ME)["em"]);
        Eq($"{left}", state.Wallet(ME)["gm"]);
        using var con = state.Store.Open(ME);
        var log = con.Rows("SELECT currency, amount, after, summary, item_ids FROM wallet_log WHERE account_id = $a AND currency = 'gm' ORDER BY n DESC")[0];
        Assert.Equal(("gm", -price, left, "In-game payment.", "[1]"), ((string)log[0]!, Convert.ToDouble(log[1]), Convert.ToDouble(log[2]), (string)log[3]!, (string)log[4]!));
    }

    /// <summary>An item without a catalogue gm$ price costs 17 x its em$ price (website and game); the catalogue's gm$ price stays for one that has it.</summary>
    [Fact]
    public async Task AnItemWithoutASilverPriceIsSoldForSeventeenTimesItsEmPrice()
    {
        var (reply, items) = await Buy("id=6&wallet=SILVER", gms: 5000);
        Assert.Equal(200, reply.Status);
        Assert.Equal([6L], items);
        Eq("4948.0", state.Wallet(ME)["gm"]);  // 5033 - 85
        Eq("182.0", state.Wallet(ME)["em"]);

        Eq("""{"price": 85.0, "success": true}""", Reply(state.BuyReply(ME, "item_id=6&amount=1&wallet=SILVER"u8.ToArray())));
        Eq("4863.0", state.Wallet(ME)["gm"]);
    }

    /// <summary>A bundle is bought with gm$ at 17 x its em$ price, the share of what the player owns taken off like the em$ one, and gives the same items.</summary>
    [Theory]
    [InlineData(new long[0], 1530.0, new long[] { 1, 2, 3 })]
    [InlineData(new long[] { 3 }, 1481.0, new long[] { 1, 2 })]  // 1,530 x 300 / 310 rounded up
    public async Task ABundleIsBoughtWithGmAtSeventeenTimesItsEmPrice(long[] owned, double price, long[] got)
    {
        var (reply, items) = await Buy("id=9&bundle=1&wallet=SILVER", owned: owned, gms: 5000);
        Assert.Equal(200, reply.Status);
        Assert.Equal(5033 - price, JsonNode.Parse(reply.Body)!["gms"]!.GetValue<double>());
        Assert.Equal(got, items);
        Eq("182.0", state.Wallet(ME)["em"]);
    }

    [Theory]
    [InlineData("id=1&wallet=SILVER", 0.0, 409)]              // 4000 gm$ for 33
    [InlineData("id=1&wallet=SILVER&count=2", 5000.0, 409)]   // 8000 for 5033
    [InlineData("id=2&wallet=SILVER", 5000.0, 409)]           // not buyable
    [InlineData("id=3&wallet=SILVER", 5000.0, 409)]           // hidden
    [InlineData("id=4&wallet=SILVER", 5000.0, 409)]           // a service
    [InlineData("id=5&wallet=SILVER", 5000.0, 409)]           // neither price: a gm$ price of 0 would be free
    [InlineData("id=9&bundle=1&wallet=SILVER", 0.0, 409)]     // 1,530 gm$ for 33
    [InlineData("id=13&bundle=1&wallet=SILVER", 5000.0, 409)] // an item the catalogue does not have
    [InlineData("id=1&wallet=PLATINUM", 5000.0, 400)]         // not a wallet
    public async Task WhatGmCannotPayChangesNothing(string form, double gms, int status)
    {
        var (reply, items) = await Buy(form, gms: gms);
        Assert.Equal(status, reply.Status);
        Assert.Empty(items);
        Eq("182.0", state.Wallet(ME)["em"]);
        Eq($"{33 + gms}", state.Wallet(ME)["gm"]);
        using var con = state.Store.Open(ME);
        Assert.Empty(con.Rows("SELECT n FROM wallet_log WHERE account_id = $a AND summary = 'In-game payment.'"));
    }

    [Theory]
    [InlineData("id=1&count=3", new long[] { 1, 1, 1 })]  // 6 of a rifle the player may own 5 of
    public async Task APurchaseOverTheOwnLimitChangesNothing(string form, long[] owned)
    {
        var (reply, items) = await Buy(form, owned: owned);
        Assert.Equal(409, reply.Status);
        Assert.Empty(items);
        Eq("182.0", state.Wallet(ME)["em"]);
    }

    // a bundle gives at most the limit of each item and not again one the player owns up to it, at a price cut by the owned share: 90 em$ for items worth 100, 200 and 10, the hidden one owned (limit 1) -> 88
    [Fact]
    public async Task ABundleWithAnItemOwnedUpToItsLimitIsSoldWithoutItAtAReducedPrice()
    {
        var (reply, items) = await Buy("id=9&bundle=1", owned: [3]);
        Assert.Equal(200, reply.Status);
        Assert.Equal(new long[] { 1, 2 }, items);
        Eq("94.0", state.Wallet(ME)["em"]);
    }

    // the game's call: an item with a gm$ price of 0 or none is not given away, whatever the balance
    [Theory]
    [InlineData("item_id=5&amount=1&wallet=SILVER")]
    public async Task TheGamesGmPurchaseOfAFreeItemChangesNothing(string form)
    {
        await using var server = await Start(Store);
        var count = state.Inventory(ME).Count;
        Eq("""{"success": false}""", Reply(state.BuyReply(ME, System.Text.Encoding.ASCII.GetBytes(form))));
        Assert.Equal(count, state.Inventory(ME).Count);
        Eq("33.0", state.Wallet(ME)["gm"]);
    }

    /// <summary>The game's catalogue carries 17 x the em$ price as `silver_price` for an item that has none; a catalogue price, a service, a free item and an unrelated reply stay as they are.</summary>
    [Fact]
    public void TheGamesCatalogueCarriesTheDerivedGmPrice()
    {
        var body = """{"items": [{"id": 1, "price": 5}, {"id": 2, "price": 5, "silver_price": 70}, {"id": 3, "price": 5, "type": 45}, {"id": 4, "price": 0, "silver_price": 0}], "season": 3}"""u8.ToArray();
        var items = JsonNode.Parse(State.WithGmPrices(body))!["items"]!.AsArray();
        Assert.Equal([85L, 70L, 0L, 0L], items.Select(i => i!["silver_price"] is { } p ? p.GetValue<long>() : 0L));
        var array = "[1]"u8.ToArray();
        Assert.Equal(array, State.WithGmPrices(array));
        var priced = """{"items": [{"id": 1, "price": 5, "silver_price": 2000.5}]}"""u8.ToArray();
        Assert.Same(priced, State.WithGmPrices(priced));  // a catalogue price is never rewritten (2000.5 stays, not 2001)
    }

    [Theory]
    [InlineData("item_id=1&amount=3&wallet=GOLD", new long[] { 1, 1, 1 })]
    [InlineData("item_id=3&amount=1&wallet=GOLD", new long[] { 3 })]
    [InlineData("item_id=3&amount=2&wallet=GOLD", new long[0])]
    public async Task TheGamesPurchaseOverTheOwnLimitChangesNothing(string form, long[] owned)
    {
        await using var server = await Start(Store);
        foreach (var id in owned)
            state.GrantItems(ME, id);
        var count = state.Inventory(ME).Count;
        Eq("""{"success": false}""", Reply(state.BuyReply(ME, System.Text.Encoding.ASCII.GetBytes(form))));
        Assert.Equal(count, state.Inventory(ME).Count);
        Eq("182.0", state.Wallet(ME)["em"]);
    }

    [Theory]
    [InlineData(false, true, 401)]
    [InlineData(true, false, 400)]  // a cross-site form cannot set X-Requested-With
    public async Task OnlyTheSignedInPlayerFromOurPageBuys(bool signedIn, bool ownPage, int status)
    {
        var (reply, items) = await Buy("id=1", signedIn, ownPage);
        Assert.Equal(status, reply.Status);
        Assert.Empty(items);
        Eq("182.0", state.Wallet(ME)["em"]);
    }

    [Fact]
    public async Task TheStoreIsTheCataloguesWithTodaysPricesAndWithoutHiddenItems()
    {
        var reply = await Get(Store);
        Assert.Equal(200, reply.Status);
        var items = JsonNode.Parse(reply.Body)!["items"]!.AsArray();
        Assert.Equal([1, 2, 4, 5, 6], items.Select(i => (int)i!["id"]!));
        Assert.Equal([true, false, false, false, true], items.Select(i => (bool)i!["buyable"]!));  // not buyable, a service, no price
        var rifle = items[0]!;
        Assert.Equal(("Test Rifle", "Blue", "A rifle.", "0", 50L, 100L, 4000L, true),  // the silver price takes no discount
            ((string)rifle["name"]!, (string)rifle["variant"]!, (string)rifle["description"]!, (string)rifle["category"]!, (long)rifle["ems"]!, (long)rifle["was"]!, (long)rifle["gms"]!, (bool)rifle["buyable"]!));
        var scope = items[1]!;
        Assert.Equal((200L, 0L, false), ((long)scope["ems"]!, (long)scope["gms"]!, (bool)scope["buyable"]!));
        Assert.Null(scope["was"]);
        Assert.Equal(85L, (long)items[4]!["gms"]!);  // no silver_price: 17 x 5 em$
        Assert.Equal(0L, (long)items[2]!["gms"]!);  // a service keeps no gm$ price
        Assert.Equal(1530L, (long)JsonNode.Parse(reply.Body)!["bundles"]!.AsArray().Single(b => (long)b!["id"]! == 9)["gms"]!);  // 17 x 90 em$
    }

    [Fact]
    public async Task TheListCarriesNeitherCapacityNorWeightTheItemPageDoes()
    {
        var rifle = JsonNode.Parse((await Get(Store)).Body)!["items"]![0]!.AsObject();
        Assert.DoesNotContain(rifle, p => p.Key is "capacity" or "weight");
    }

    // fictional: a rifle (5) that takes two ammunitions (14, a pack of 30, and 300) and a scope, a hidden ammunition (99) it also lists; species 17 (the connect's) is permitted 14 and 241,
    // species 117 is its non-typical variant, species 1 has no list (no rule); species 18 and 19 are the event tests' (CONNECT gives them lists there): 18 a normal species, 19 the event's creature
    const string Fitting = """
        {"species": [{"id": 17, "name": "Test Rabbit"}, {"id": 117, "name": "Test Rabbit (Non-Typical)"}, {"id": 1, "name": "Test Deer"}, {"id": 18, "name": "Test Hare"}, {"id": 19, "name": "Test Creature"}], "reserves": [], "locations": [], "bundles": [],
         "items": [
           {"id": 5, "name": "Test Rifle", "variationname": "Blue", "cat": 1, "subcat": {"id": 0}, "price": 100, "inventory": {"weight": 3250}, "fit": {"2": [{"id": 2}], "3": [{"id": 14}, {"id": 99}, {"id": 300}]}},
           {"id": 2, "name": "Test Scope", "cat": 2, "subcat": {"id": 5}, "price": 20, "inventory": {"weight": 0}, "fit": {"1": [{"id": 5}]}},
           {"id": 14, "name": "Test Shot A", "cat": 3, "subcat": {"id": 10}, "price": 4, "units": {"count": 30, "name": "shotshells"}, "inventory": {"weight": 850}, "fit": {"1": [{"id": 5}]}},
           {"id": 300, "name": "Test Slug", "cat": 3, "subcat": {"id": 10}, "price": 4, "inventory": {}, "fit": {"1": [{"id": 5}]}},
           {"id": 99, "name": "Test Hidden Shot", "cat": 3, "hidden": 1, "price": 1, "inventory": {}, "fit": {}}],
         "categories": [{"id": "all", "title": "All Items", "subcategories": [{"id": "all", "title": "All Items"}], "default": "all"},
                        {"id": 1, "title": "Weapons", "subcategories": [{"id": 0, "title": "Rifles"}], "default": 0},
                        {"id": 2, "title": "Sights", "subcategories": [{"id": 5, "title": "Rifle Sights"}], "default": 5},
                        {"id": 3, "title": "Ammo", "subcategories": [{"id": 10, "title": "Rifle Ammo"}], "default": 10}]}
        """;

    async Task<JsonNode> Page(int id)
    {
        var reply = await Get(Fitting, path: $"/catalog/item/{id}");
        Assert.Equal(200, reply.Status);
        return JsonNode.Parse(reply.Body)!;
    }

    [Fact]
    public async Task AWeaponsPageHasItsCapacityItsFitsAndTheSpeciesItsAmmunitionIsPermittedFor()
    {
        var page = await Page(5);
        Assert.Equal(3.25, (double)page["capacity"]!);
        Assert.Null(page["contents"]);
        var fits = page["fits"]!.AsArray();
        Assert.Equal([("Sights", "5"), ("Ammo", "10")], fits.Select(f => ((string)f!["title"]!, (string)f["key"]!)));  // the key is the store's, the one its category texts are by
        Assert.Equal(["Test Scope"], fits[0]!["items"]!.AsArray().Select(i => (string)i!["name"]!));
        Assert.Equal(["Test Shot A", "Test Slug"], fits[1]!["items"]!.AsArray().Select(i => (string)i!["name"]!));  // the hidden one is left out
        var ethical = page["ethics"]!;
        Assert.Equal(["Test Shot A", "Test Slug"], ethical["ammo"]!.AsArray().Select(a => (string)a!["name"]!));
        // 14 is in species 17's list, 300 is not; species 1 has none and no row
        Assert.Equal(["Test Rabbit", "Test Rabbit (Non-Typical)"], ethical["species"]!.AsArray().Select(s => (string)s!["name"]!));
        Assert.Equal([17, 117], ethical["species"]!.AsArray().Select(s => (int)s!["id"]!));
        Assert.All(ethical["species"]!.AsArray(), s => Assert.Equal([true, false], s!["permitted"]!.AsArray().Select(p => (bool)p!)));
    }

    [Fact]
    public async Task AnAmmunitionsPageHasItsContentsTheWeaponsThatFireItAndItsOwnColumn()
    {
        var page = await Page(14);
        Assert.Equal((0.85, 30L, "shotshells"), ((double)page["capacity"]!, (long)page["contents"]!["count"]!, (string)page["contents"]!["name"]!));
        var fit = page["fits"]![0]!;
        Assert.Equal(("Weapons", "0", "Test Rifle", "Blue"), ((string)fit["title"]!, (string)fit["key"]!, (string)fit["items"]![0]!["name"]!, (string)fit["items"]![0]!["variant"]!));
        Assert.Equal(["Test Shot A"], page["ethics"]!["ammo"]!.AsArray().Select(a => (string)a!["name"]!));
        Assert.All(page["ethics"]!["species"]!.AsArray(), s => Assert.Equal([true], s!["permitted"]!.AsArray().Select(p => (bool)p!)));
    }

    [Fact]
    public async Task AnItemThatFitsNothingHasNoTableAndAnUnlistedOneNoPage()
    {
        var scope = await Page(2);
        Assert.Null(scope["ethics"]);
        Assert.Null(scope["eventEthics"]);
        Assert.Equal(0.0, (double)scope["capacity"]!);
        Assert.Equal(404, (await Get(Fitting, path: "/catalog/item/99")).Status);  // hidden
        Assert.Equal(404, (await Get(Fitting, path: "/catalog/item/404")).Status);
    }

    // the event "season" names species 17 (and its non-typical 117) and the creature 19, permits the slug (300) on them and owns it (`items`); species 18 is a normal one; 14 is in the lists of 17 and 18, 300 in the one of 19
    const string SilverFacts = """
        {"format": 1, "events": {"season": {"title": "Season", "missions": [], "items": [300], "creatures": [19], "ethical": {"ammo": [300], "species": [17, 19]}}}}
        """;
    static readonly DateTimeOffset EventStart = new(2031, 3, 10, 0, 0, 0, TimeSpan.Zero);

    /// <summary>The page of item <paramref name="item"/> for a player at <paramref name="now"/> seconds after the event's start.</summary>
    Task<JsonNode> EventPage(int item, long now, bool plays = true) => EventAt($"/catalog/item/{item}", now, plays);

    async Task<JsonNode> EventAt(string path, long now, bool plays = true)
    {
        var connect = CONNECT;
        var lists = (JsonArray)connect["ethical"]!;
        lists.Add(new JsonArray(14, 241));  // species 18
        lists.Add(new JsonArray(300));  // species 19, the creature
        var reply = await Get(Fitting, path: path, facts: FactsWithLists(connect, SilverFacts), seasonal: new("season", "SEASON", [], EventStart, EventStart.AddDays(10)), connect: connect,
                              setup: s => { s.Clock = () => EventStart.ToUnixTimeSeconds() + now; s.Store.SetPlaysEvents(ME, plays); });
        return JsonNode.Parse(reply.Body)!;
    }

    /// <summary>One "id:flags" per species row of a table.</summary>
    static string[] Rows(JsonNode? table) =>
        [.. table!["species"]!.AsArray().Select(s => $"{s!["id"]}:{string.Join(",", s["permitted"]!.AsArray().Select(p => (bool)p! ? "yes" : "no"))}")];

    [Fact]
    public async Task TheItemPageHasTheNormalAnimalsTableAndTheEventAnimalsOwnWhileTheEventRuns()
    {
        var page = await EventPage(5, 3600);
        Assert.Equal(["17:yes,no", "117:yes,no", "18:yes,no"], Rows(page["ethics"]));  // the species' own lists; the creature is no normal animal
        Assert.Equal(["17:no,yes", "117:no,yes", "19:no,yes"], Rows(page["eventEthics"]));  // the event's list on the possessed species, the creature keeps its own (the werewolf's and the wendigo's `species_rules`)
        Assert.Equal(["Test Shot A", "Test Slug"], page["eventEthics"]!["ammo"]!.AsArray().Select(a => (string)a!["name"]!));
    }

    /// <summary>The page of permitted ammunition: for every species it lists and every ammunition it shows, listed exactly when <see cref="State.AmmoCheck"/> permits it, and the event's lists only while the event runs.</summary>
    [Fact]
    public async Task ThePermittedAmmunitionPageIsWhatTheAmmunitionRulePermitsForEverySpecies()
    {
        foreach (var now in new long[] { -1, 3600, 11 * 86400 })
        {
            var page = await EventAt("/catalog/permitted-ammo", now);
            var running = now == 3600;
            Assert.Equal([14, 300], page["ammo"]!.AsArray().Select(a => (int)a!["id"]!));  // the hidden one is left out
            Assert.Equal([("10", "Rifle Ammo"), ("10", "Rifle Ammo")], page["ammo"]!.AsArray().Select(a => ((string)a!["category"]!, (string)a["categoryName"]!)));  // the store's sub-category of each
            Assert.Equal(running ? "Season" : null, (string?)page["event"]?["title"]);
            void Check(JsonNode? table, string? eventName)
            {
                Assert.NotEmpty(table!.AsArray());
                foreach (var sp in table.AsArray())
                    foreach (var ammo in new[] { 14, 300 })
                    {
                        var hit = new JsonObject { ["ammunition_id"] = ammo };
                        var permitted = state.AmmoCheck(hit, JsonValue.Create((int)sp!["id"]!), null, new State.HuntRule(eventName)) is null;
                        Assert.Equal(permitted, sp["ammo"]!.AsArray().Any(a => (int)a! == ammo));
                    }
            }
            Check(page["species"], null);
            Assert.Equal([17, 117, 18], page["species"]!.AsArray().Select(s => (int)s!["id"]!));
            if (running)
            {
                Check(page["event"]!["species"], "season");
                Assert.Equal([17, 117, 19], page["event"]!["species"]!.AsArray().Select(s => (int)s!["id"]!));
            }
        }
    }

    [Fact]
    public async Task ThePermittedAmmunitionAndTheMissionItemsNeedASession()
    {
        foreach (var path in new[] { "/catalog/permitted-ammo", "/catalog/mission-items" })
            Assert.Equal(401, (await Get(Fitting, path: path, signedIn: false)).Status);
        Assert.Equal(404, (await Get(Fitting, path: "/catalog/mission-items")).Status);  // a catalogue without missions
    }

    [Fact]
    public async Task TheItemPageIsTheSameWhateverThePlayersSetting() =>
        Assert.Equal((await EventPage(5, 3600)).ToJsonString(), (await EventPage(5, 3600, plays: false)).ToJsonString());

    [Fact]
    public async Task OutsideTheEventTheItemPageHasNoEventTableUnlessTheEventOwnsTheItem()
    {
        foreach (var now in new long[] { -1, 11 * 86400 })
        {
            var rifle = await EventPage(5, now);
            Assert.Equal(["17:yes,no", "117:yes,no", "18:yes,no"], Rows(rifle["ethics"]));
            Assert.Null(rifle["eventEthics"]);
            var slug = await EventPage(300, now);  // the event's own ammunition: not permitted on a normal animal, permitted on the event's
            Assert.Equal(["17:no", "117:no", "18:no"], Rows(slug["ethics"]));
            Assert.Equal(["17:yes", "117:yes", "19:yes"], Rows(slug["eventEthics"]));
        }
    }

    [Fact]
    public async Task TheCategoriesAreTheAddressKeysAndOneWithoutItemsIsLeftOut()
    {
        var categories = JsonNode.Parse((await Get(Store)).Body)!["categories"]!.AsArray();
        Assert.Equal(["all", "0", "5"], categories.Select(c => (string)c!["key"]!));  // "Bundles" has no item
        Assert.Equal(["0", "1"], categories[1]!["children"]!.AsArray().Select(c => (string)c!["key"]!));
        Assert.Equal("Handguns", (string)categories[1]!["children"]![1]!["name"]!);
    }

    [Fact]
    public async Task TheStoreSellsTheBundlesThePurchaseTakes() =>
        Assert.Equal([true, false, false, false], JsonNode.Parse((await Get(Store)).Body)!["bundles"]!.AsArray().Select(b => (bool)b!["buyable"]!));

    [Fact]
    public async Task ABundleHasItsPriceRoundedAndItsItemsNamedAHiddenOneToo()
    {
        var bundle = JsonNode.Parse((await Get(Store)).Body)!["bundles"]![0]!;
        Assert.Equal((9, "Test Pack", 90L), ((int)bundle["id"]!, (string)bundle["name"]!, (long)bundle["price"]!));
        Assert.Equal(["Test Rifle", "Test Scope", "Test Hidden"], bundle["items"]!.AsArray().Select(i => (string)i!["name"]!));
    }

    [Fact]
    public async Task WithoutItemsThereIsNoCatalogue() =>
        Assert.Equal(404, (await Get("""{"species": [], "items": [], "reserves": [], "locations": []}""")).Status);

    [Fact]
    public async Task ALocalServerDoesNotServeIt() => Assert.Equal("miss", (await Get(Store, offline: true)).Source);

    /// <summary>The website's wallet history: after a purchase, the player's own rows and totals; a signed-out request is refused.</summary>
    [Fact]
    public async Task TheWalletRoutesAnswerTheSignedInPlayerOnly()
    {
        await using var server = await Start(Store);
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}");
        Assert.Equal(401, (await server.SendAsync("GET", "web.test", "/account/wallet/ems", [])).Status);
        Assert.Equal(401, (await server.SendAsync("GET", "web.test", "/account/wallet/spent", [])).Status);
        Assert.NotNull(state.WebBuy(ME, 1, false, 2));  // 2 x 50 em$
        var ems = JsonNode.Parse((await server.SendAsync("GET", "web.test", "/account/wallet/ems?offset=0", [cookie])).Body)!.AsArray();
        Assert.Equal("D 100 182 82 2", $"{ems[0]!["type"]!["id"]} {(double)ems[0]!["amount"]!} {(double)ems[0]!["preBalance"]!} {(double)ems[0]!["postBalance"]!} {ems[0]!["qty"]}");
        Assert.Empty(JsonNode.Parse((await server.SendAsync("GET", "web.test", "/account/wallet/gms", [cookie])).Body)!.AsArray());
        Assert.Equal(100.0, (double)JsonNode.Parse((await server.SendAsync("GET", "web.test", "/account/wallet/spent", [cookie])).Body)!["spent"]!);
    }
}
