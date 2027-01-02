using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;
using Resurgence.Services.Mocks;

namespace Resurgence.Tests.ServicesTests;

/// <summary>What each server-backed service gives a signed-in player when the community server does not answer (network down) or answers with something unreadable: nothing, or the failure key its page shows.</summary>
public class ServerServicesWithoutAnswerTests
{
    static ServerCookie Cookie() => new() { Value = "abc", Host = "site.test" };

    static HttpClient Garbage() => new Canned(HttpStatusCode.OK, "not json").Client();

    static HttpClient Off => new Down().Client();

    static (HttpStatusCode, string) NoRoute() => throw new HttpRequestException("no route");

    static ServerProfileService Profile(HttpClient http) =>
        new(http, http, Cookie(), new MockSessionService(), new MockProfileService(), NullLogger<ServerProfileService>.Instance);

    static ServerServersService Servers(HttpClient http) =>
        new(http, Cookie(), new ServerCache<ServerLaunchCatalogue>(), new MockLauncherBridge(NullLogger<MockLauncherBridge>.Instance), new MockGameSettingsService(NullLogger<MockGameSettingsService>.Instance), new MockAddonsService(), NullLogger<ServerServersService>.Instance);

    [Fact]
    public async Task TheProfileOfADownServerHasNoPhotoToDeleteNoTaxidermyAndNoGalleryFile()
    {
        var profile = Profile(Off);

        Assert.Equal(Result.Fail("Mis.Failed"), await profile.DeleteGalleryImageAsync(5));
        Assert.Equal(Result<TaxidermyDone>.Fail("Taxidermy.Failed"), await profile.TaxidermizeAsync(1107254527, "taxidermy", "ems"));
        Assert.Equal(Result<Stream>.Fail("Prof.GalleryFailed"), await profile.GalleryZipAsync("Hunter01"));
    }

    [Fact]
    public async Task AnUnreadablePurchaseReplyIsAFailedTaxidermy() =>
        Assert.Equal(Result<TaxidermyDone>.Fail("Taxidermy.Failed"), await Profile(Garbage()).TaxidermizeAsync(1107254527, "skull", "gms"));

    [Fact]
    public async Task TheProgressAndTheExpeditionCountOfAProfileAreTheMocksAndTheChallengesAreNone()
    {
        var profile = Profile(Off);

        var mock = new MockProfileService();

        Assert.Empty(await profile.ChallengesAsync("Hunter02"));  // never the mock's list
        Assert.Equal(await mock.ProgressAsync(), await profile.ProgressAsync());
        Assert.Equal(await mock.ExpeditionCountAsync(), await profile.ExpeditionCountAsync());
    }

    [Fact]
    public async Task ADownServerHasNoLoadoutsNoMapAndNoStart()
    {
        var servers = Servers(Off);

        Assert.Null(await servers.LoadoutsAsync());
        Assert.Empty(await servers.MarkersAsync(2));
        Assert.Equal(new JoinMap(null, "Signin.LinkFailed"), await servers.JoinMarkersAsync(7, 2, "secret"));
        Assert.Equal(Result.Fail("Signin.LinkFailed"), await servers.StartSingleAsync(2, 101, 30, 1));
        Assert.Equal(Result.Fail("Signin.LinkFailed"), await servers.StartTutorialAsync(3));
        Assert.Equal(Result.Fail("Signin.LinkFailed"), await servers.JoinAsync(7, 101, null, 1));
    }

    [Fact]
    public async Task UnreadableLoadoutsPlacedItemsAndLaunchAnswersAreNone()
    {
        var servers = Servers(Garbage());

        Assert.Null(await servers.LoadoutsAsync());
        Assert.Empty(await servers.MarkersAsync(2));
        Assert.Equal(Result.Fail("Launch.Failed"), await servers.StartSingleAsync(2, 101, 30, 1));
    }

    [Fact]
    public async Task ThePlacedItemsOfTheHostTheServerCannotReadAreNoMap() =>
        Assert.Equal(new JoinMap(null, "Launch.Failed"), await Servers(Garbage()).JoinMarkersAsync(7, 2, null));

    const string Store = """
        {"categories": [{"key": "all", "name": "All Items", "children": [{"key": "all", "name": "All Items"}]}],
         "items": [{"id": 1, "name": "Test Rifle", "variant": "Blue", "description": "A rifle.", "category": "0", "ems": 50, "was": null, "gms": 0, "buyable": true}],
         "bundles": [{"id": 9, "name": "Test Pack", "description": "Two.", "price": 90, "buyable": true, "items": [{"id": 1, "name": "Test Rifle"}]}]}
        """;

    static ServerStoreService StoreOf(Func<Seen, (HttpStatusCode, string)> answer) =>
        new(new Canned(answer).Client(), Cookie(), new ServerCache<ServerStore>(), new NoItems(), NullLogger<ServerStoreService>.Instance);

    [Fact]
    public async Task AnItemShowsWithoutItsDetailsWhenTheServerDoesNotAnswerItsPage()
    {
        var store = StoreOf(r => r.Path == "/catalog/store" ? (HttpStatusCode.OK, Store) : NoRoute());

        var item = await store.ItemAsync(1);

        Assert.Equal("Test Rifle", item!.Name);
    }

    [Fact]
    public async Task ABundleKeepsItsListPriceWhenTheServerDoesNotAnswerThePlayersPrices()
    {
        var store = StoreOf(r => r.Path == "/catalog/store" ? (HttpStatusCode.OK, Store) : NoRoute());

        var bundle = Assert.Single(await store.BundlesAsync());

        Assert.Equal((9, 90), (bundle.Id, bundle.Price));
    }

    [Fact]
    public async Task APurchaseNobodyAnswersFails() =>
        Assert.Equal(Result.Fail("Store.Oops"), await StoreOf(_ => NoRoute()).BuyAsync(1, false, false));

    [Fact]
    public async Task TheEventsOfADownServerAreNoneAndNoPanelAndTheSettingFails()
    {
        var events = new ServerSeasonalEventsService(Off, Cookie(), NullLogger<ServerSeasonalEventsService>.Instance);

        Assert.Equal(new SeasonalEvents(true, null, []), await events.GetAsync());
        Assert.Null(await events.PanelAsync());
        Assert.Equal(Result.Fail("Events.Failed"), await events.SetAsync(false));
    }

    [Fact]
    public async Task AnEventPanelCarriesItsMissionsWithTheObjectivesDoneAndItsItems()
    {
        var fake = new Canned(HttpStatusCode.OK, """
            {"name": "harvest", "title": null, "start": 1900000000, "end": 1900086400,
             "missions": [{"id": 7, "title": "Test Mission", "state": "active", "desc": null,
                           "objectives": [{"title": "First", "done": true}, {"title": "Second", "done": false}],
                           "rewards": [{"kind": "gm", "amount": 100, "item_id": null, "name": "100 gm$", "slot": null}]}],
             "items": [{"id": 5, "name": "Test Lantern"}], "banner": null, "background": "own-background"}
            """);

        var panel = await new ServerSeasonalEventsService(fake.Client(), Cookie(), NullLogger<ServerSeasonalEventsService>.Instance).PanelAsync();

        Assert.Equal(("harvest", DateTimeOffset.FromUnixTimeSeconds(1900000000), "event-harvest-banner", "own-background"), (panel!.Title, panel.Start, panel.Banner, panel.Background));
        var mission = Assert.Single(panel.Missions);
        Assert.Equal((7, "Test Mission", "", 1), (mission.Mission.Id, mission.Mission.Name, mission.Mission.Description, mission.Done));
        Assert.Equal([true, false], mission.Mission.Objectives.Select(o => o.Done));
        Assert.Equal(new MissionReward("gm", 100, null, "100 gm$", null), Assert.Single(mission.Rewards));
        Assert.Equal(new EventItem(5, "Test Lantern"), Assert.Single(panel.Items));
    }

    [Fact]
    public async Task AnUnreadableEventPanelIsNoPanel() =>
        Assert.Null(await new ServerSeasonalEventsService(Garbage(), Cookie(), NullLogger<ServerSeasonalEventsService>.Instance).PanelAsync());

    [Fact]
    public async Task OpeningAConversationOfADownServerStillTellsTheStatusBar()
    {
        var messages = new ServerMessagesService(Off, Cookie(), NullLogger<ServerMessagesService>.Instance);
        var changed = 0;
        messages.Changed += () => changed++;

        await messages.MarkReadAsync("Ranger_Test");

        Assert.Equal(1, changed);
        Assert.Empty(await messages.ConversationsAsync());
        Assert.Empty(await messages.ThreadAsync("Ranger_Test"));
    }

    [Fact]
    public async Task AMessageASenderBlockOrAReportNobodyAnswersFails()
    {
        var messages = new ServerMessagesService(Off, Cookie(), NullLogger<ServerMessagesService>.Instance);

        Assert.Equal(Result.Fail("Msg.Failed"), await messages.SendAsync("Ranger_Test", "hello"));
        Assert.Equal(Result.Fail("Msg.Failed"), await messages.BlockAsync("Ranger_Test", true));
        Assert.Equal(Result.Fail("Msg.Failed"), await messages.ReportAsync(5, null));
    }

    [Fact]
    public async Task AMissionChangeNobodyAnswersFailsAndTheMissionsAreNone()
    {
        var missions = new ServerMissionsService(Off, Cookie(), NullLogger<ServerMissionsService>.Instance);

        Assert.Equal(Result.Fail("Mis.Failed"), await missions.ActivateAsync(5));
        Assert.Empty(await missions.ActiveAsync());
    }

    [Fact]
    public async Task AFriendChangeNobodyAnswersFailsAndTheListsAreEmpty()
    {
        var friends = new ServerFriendsService(Off, Cookie(), NullLogger<ServerFriendsService>.Instance);

        Assert.Equal(Result.Fail("Store.Oops"), await friends.SendRequestAsync("Ranger_Test"));
        Assert.Empty(await friends.FriendsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReferralCodeTheServerDoesNotAnswerOrAnswersUnreadablyFails(bool unreadable) =>
        Assert.Equal(Result<ReferralEntered>.Fail("Referral.Error.failed"),
            await new ServerReferralService(unreadable ? Garbage() : Off, Cookie(), NullLogger<ServerReferralService>.Instance).EnterAsync("CODE"));

    [Fact]
    public async Task TheWalletOfADownServerIsEmptyAndItsMembershipAndPaymentsAreTheMocks()
    {
        var wallet = new ServerWalletService(Off, Cookie(), new MockWalletService(new MockWalletState()), NullLogger<ServerWalletService>.Instance);

        Assert.Null(await wallet.BalancesAsync());
        Assert.Empty(await wallet.EntriesAsync(gms: true, 0));
        Assert.NotNull(await wallet.MembershipAsync());
        Assert.NotNull(await wallet.BankAsync(0));
    }

    [Fact]
    public async Task TheInventoryOfADownOrUnreadableServerIsEmptyAndASaleFails()
    {
        Assert.Empty(await new ServerInventoryService(Off, Cookie(), NullLogger<ServerInventoryService>.Instance).ItemsAsync());
        Assert.Empty(await new ServerInventoryService(Garbage(), Cookie(), NullLogger<ServerInventoryService>.Instance).ItemsAsync());
        Assert.Equal(Result.Fail("Inv.SellFailed"), await new ServerInventoryService(Off, Cookie(), NullLogger<ServerInventoryService>.Instance).SellAsync(11, 0));
    }
}
