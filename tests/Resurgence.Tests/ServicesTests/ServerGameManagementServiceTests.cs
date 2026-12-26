using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;

namespace Resurgence.Tests.ServicesTests;

public class ServerGameManagementServiceTests
{
    const string Lodges = """{"lodges": [{"id": "l1", "name": "Test Lodge", "locked": false, "lodge_type": "Test Cabin"}, {"id": "l 2", "name": "Test Hideaway", "locked": true, "lodge_type": null}]}""";
    const string Feeders = """
        {"feeders": [{"id": "f1", "item_id": 101, "name": "Test Feeder", "reserve": 1, "reserve_name": "Test Reserve", "x": 41.5, "y": 62.25, "bait_amount": 25, "bait_max": 50, "status": "active", "empty_at": 1900000000, "bait_owned": 30, "bait_name": "Test Bait", "bait_units": 50, "bait_price": {"em": 30, "gm": 510}},
                     {"id": "f2", "item_id": 101, "name": "Test Feeder", "reserve": 1, "reserve_name": "Test Reserve", "x": 1, "y": 2, "bait_amount": 5, "bait_max": 50, "status": "penalty", "empty_at": 1900000000, "penalty_until": 1800000000, "bait_owned": 0, "bait_name": "Test Bait", "bait_units": 50, "bait_price": {"em": 30, "gm": 510}}],
         "packs": 2, "refill_price": {"em": 5, "gm": 500}}
        """;

    static ServerGameManagementService Make(HttpClient http, string? session = "abc", ServerCookie? cookie = null) =>
        new(http, cookie ?? new ServerCookie { Value = session, Host = "site.test" }, NullLogger<ServerGameManagementService>.Instance);

    [Fact]
    public async Task TheLodgesAreReadWithTheSession()
    {
        var fake = new Canned(HttpStatusCode.OK, Lodges);

        var lodges = await Make(fake.Client()).LodgesAsync();

        Assert.Equal([("l1", "Test Lodge", false, "Test Cabin"), ("l 2", "Test Hideaway", true, (string?)null)], lodges.Select(l => (l.Id, l.Name, l.Locked, l.LodgeType)));
        Assert.Equal((HttpMethod.Get, "/account/lodges", "hr_session=abc"), (fake.Requests[0].Method, fake.Requests[0].Path, fake.Requests[0].Cookie));
    }

    [Fact]
    public async Task SignedOutNothingIsAskedAndEveryChangeFails()
    {
        var fake = new Canned(HttpStatusCode.OK, Lodges);
        var service = Make(fake.Client(), session: null);

        Assert.Empty(await service.LodgesAsync());
        Assert.Empty((await service.FeedersAsync()).Feeders);
        Assert.Equal(Result.Fail("GM.SaveFailed"), await service.SaveLodgeAsync(new("l1", "A", false, null), "B", true));
        Assert.Equal(Result<RefillReply>.Fail("GM.RefillFailed"), await service.RefillAsync("f1", "pack", 50));
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task ARefusedSessionIsDroppedAndTheLodgesAreNone()
    {
        var cookie = new ServerCookie { Value = "old" };
        var fake = new Canned(HttpStatusCode.Unauthorized, """{"status":"signed_out"}""");

        Assert.Empty(await Make(fake.Client(), cookie: cookie).LodgesAsync());

        Assert.Null(cookie.Value);
    }

    [Fact]
    public async Task AnUnreadableOrMissingAnswerIsNoLodgesAndNoFeeders()
    {
        var service = Make(new Canned(HttpStatusCode.OK, "not json").Client());
        Assert.Empty(await service.LodgesAsync());
        Assert.Equal(new FeederList([], 0, new(0, 0)), await service.FeedersAsync());
        Assert.Empty(await Make(new Down().Client()).LodgesAsync());
        Assert.Empty((await Make(new Down().Client()).FeedersAsync()).Feeders);
    }

    [Fact]
    public async Task TheFeedersCarryTheRefillPriceAndThePacksOwned()
    {
        var feeders = await Make(new Canned(HttpStatusCode.OK, Feeders).Client()).FeedersAsync();

        Assert.Equal(("f1", 25, 50, 30, 1900000000L), (feeders.Feeders[0].Id, feeders.Feeders[0].BaitAmount, feeders.Feeders[0].BaitMax, feeders.Feeders[0].BaitOwned, feeders.Feeders[0].EmptyAt));
        Assert.Equal(("Test Bait", 50, new RefillPrice(30, 510)), (feeders.Feeders[0].BaitName, feeders.Feeders[0].BaitUnits, feeders.Feeders[0].BaitPrice));
        Assert.Equal((2, 5, 500), (feeders.Packs, feeders.RefillPrice.Em, feeders.RefillPrice.Gm));
        Assert.Null(feeders.Feeders[0].PenaltyUntil);  // an older server sends none
        Assert.Equal(1800000000L, feeders.Feeders[1].PenaltyUntil);
    }

    [Fact]
    public async Task SavingALodgePutsItsNameAndLockToTheServerWithTheHeader()
    {
        var fake = new Canned(HttpStatusCode.OK, """{"ok":true}""");

        var result = await Make(fake.Client()).SaveLodgeAsync(new("l 2", "Old", false, null), "New Name", true);

        Assert.True(result.Ok);
        var seen = Assert.Single(fake.Requests);
        Assert.Equal((HttpMethod.Put, "/account/lodges/l%202/settings", true), (seen.Method, seen.PathAndQuery, seen.Marked));
        Assert.Equal("""{"name":"New Name","locked":true}""", seen.Body);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task ARefusedSaveIsAFailureThePageCanShow(HttpStatusCode status)
    {
        Assert.Equal(Result.Fail("GM.SaveFailed"), await Make(new Canned(status, "{}").Client()).SaveLodgeAsync(new("l1", "A", false, null), "B", false));
        Assert.Equal(Result.Fail("GM.SaveFailed"), await Make(new Down().Client()).SaveLodgeAsync(new("l1", "A", false, null), "B", false));
    }

    [Fact]
    public async Task ARefillSendsTheCurrencyAndTheLimitAndReturnsThePriceAndTheNewAmount()
    {
        var fake = new Canned(HttpStatusCode.OK, """{"success": true, "price": 5, "bait_price": 30, "bait_amount": 50, "empty_at": 1900000500}""");

        var result = await Make(fake.Client()).RefillAsync("f1", "em", 50, baitCost: 30, price: 5);

        Assert.True(result.Ok);
        Assert.Equal(new RefillReply(true, 5, 30, 50, 1900000500), result.Value);
        var seen = Assert.Single(fake.Requests);
        Assert.Equal((HttpMethod.Post, "/account/feeders/f1/refill", true, """{"currency":"em","max_amount":50,"buy_bait":true,"max_bait_price":30,"max_price":5}"""), (seen.Method, seen.Path, seen.Marked, seen.Body));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"success": false, "price": 0, "bait_amount": 0}""")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.BadRequest, """{"success": true, "price": 5, "bait_amount": 50}""")]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    public async Task ARefillTheServerDoesNotConfirmFails(HttpStatusCode status, string body) =>
        Assert.Equal(Result<RefillReply>.Fail("GM.RefillFailed"), await Make(new Canned(status, body).Client()).RefillAsync("f1", "gm", 50));

    [Fact]
    public async Task ARefillRefusedForAChangedPriceSaysSo() =>
        Assert.Equal(Result<RefillReply>.Fail("GM.PriceChanged"), await Make(new Canned(HttpStatusCode.OK, """{"success": false, "status": "price_changed"}""").Client()).RefillAsync("f1", "gm", 50));

    [Fact]
    public async Task ARefillWithNoAnswerFails() =>
        Assert.Equal(Result<RefillReply>.Fail("GM.RefillFailed"), await Make(new Down().Client()).RefillAsync("f1", "pack", 50));

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LodgesAndFeedersGoThroughARealServerAndEveryChangeIsAMarkedRequest()
    {
        using var server = new Loopback(r => (r.Method.Method, r.Path) switch
        {
            ("GET", "/account/lodges") => (200, Lodges),
            ("PUT", "/account/lodges/l1/settings") => (200, """{"ok":true}"""),
            ("GET", "/account/feeders") => (200, Feeders),
            ("POST", "/account/feeders/f1/refill") => (200, """{"success": true, "price": 0, "bait_amount": 50, "empty_at": null}"""),
            _ => (404, "{}"),
        });
        var service = Make(server.Client());

        Assert.Equal(["l1", "l 2"], (await service.LodgesAsync()).Select(l => l.Id));
        Assert.True((await service.SaveLodgeAsync(new("l1", "Test Lodge", false, null), "Renamed", true)).Ok);
        Assert.Equal(25, (await service.FeedersAsync()).Feeders[0].BaitAmount);
        var refill = await service.RefillAsync("f1", "pack", 50);
        Assert.Equal(new RefillReply(true, 0, 0, 50, null), refill.Value);
        Assert.Equal(Result.Fail("GM.SaveFailed"), await service.SaveLodgeAsync(new("nope", "A", false, null), "B", false));

        Assert.Equal([false, true, false, true, true], server.Requests.Select(r => r.Marked));
        Assert.All(server.Requests, r => Assert.Equal("hr_session=abc", r.Cookie));
        Assert.Equal("""{"name":"Renamed","locked":true}""", server.Requests[1].Body);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASessionTheRealServerRefusesEndsTheServicesAsking()
    {
        var cookie = new ServerCookie { Value = "expired" };
        using var server = new Loopback(_ => (401, """{"status":"signed_out"}"""));
        var service = Make(server.Client(), cookie: cookie);

        Assert.Empty(await service.LodgesAsync());
        Assert.Empty(await service.LodgesAsync());

        Assert.Null(cookie.Value);
        Assert.Single(server.Requests);
    }
}
