using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;
using Resurgence.Services.Mocks;

namespace Resurgence.Tests.ServicesTests;

/// <summary>The dev-mode services that are a switch or a short list: patch states, sign-in steps, inventory, lodges and feeders, restore, bank and the launch of a game.</summary>
public class MockSmallServicesTests
{
    [Theory]
    [InlineData(null, PatchState.Ready, LauncherNotice.None)]
    [InlineData("patch:unknown", PatchState.Ready, LauncherNotice.None)]
    [InlineData("patch:new-patch", PatchState.Downloading, LauncherNotice.None)]
    [InlineData("patch:verifying", PatchState.Verifying, LauncherNotice.None)]
    [InlineData("patch:extracting", PatchState.Extracting, LauncherNotice.None)]
    [InlineData("patch:checksum", PatchState.Patching, LauncherNotice.None)]
    [InlineData("patch:done", PatchState.Done, LauncherNotice.None)]
    [InlineData("patch:steam-update", PatchState.Ready, LauncherNotice.SteamUpdate)]
    [InlineData("patch:steam-only", PatchState.Ready, LauncherNotice.SteamOnly)]
    [InlineData("patch:launcher-ready", PatchState.Ready, LauncherNotice.LauncherReady)]
    public async Task ThePatchStateIsTheOneTheDevelopmentHookAsksFor(string? mock, PatchState state, LauncherNotice notice)
    {
        var status = await new MockPatchService(mock).StatusAsync();

        Assert.Equal((state, notice), (status.State, status.Notice));
    }

    [Theory]
    [InlineData("patch:full-download", DownloadKind.Full)]
    [InlineData("patch:new-patch", DownloadKind.Patch)]
    [InlineData("patch:launcher-update", DownloadKind.Launcher)]
    public async Task ADownloadHookSaysWhatIsDownloadedAndHowFarItIs(string mock, DownloadKind kind)
    {
        var status = await new MockPatchService(mock).StatusAsync();

        Assert.Equal((PatchState.Downloading, kind), (status.State, status.Kind));
        Assert.InRange(status.Progress, 0.01, 0.99);
        Assert.True(status.Bytes > 0 && status.Rate > 0);
    }

    [Theory]
    [InlineData("patch:checksum", PatchStep.Checksum)]
    [InlineData("patch:files", PatchStep.Files)]
    [InlineData("patch:finishing", PatchStep.Finishing)]
    public async Task APatchingHookSaysWhichStepRuns(string mock, PatchStep step)
    {
        var status = await new MockPatchService(mock).StatusAsync();

        Assert.Equal((PatchState.Patching, step), (status.State, status.Step));
    }

    [Fact]
    public async Task TheNotesOfTheDownloadedPatchesComeOldestFirstWithTheirVersions()
    {
        var notes = (await new MockPatchService("patch:new-patch-notes").StatusAsync()).Notes!;

        Assert.Equal(2, notes.Count);
        Assert.True(string.CompareOrdinal(notes[0].Version, notes[1].Version) < 0);
        Assert.All(notes, n => Assert.NotEmpty(n.Message));
        Assert.Null((await new MockPatchService("patch:new-patch").StatusAsync()).Notes);
    }

    [Theory]
    [InlineData("signin:none", null)]
    [InlineData("signin:confirm", "confirm")]
    [InlineData("signin:app", "app")]
    [InlineData("signin:banned", "banned")]
    [InlineData("signin:restore", "handle")]
    [InlineData("signin:taken", "handle")]
    [InlineData(null, "handle")]
    public async Task TheSignInStepIsTheOneTheHookAsksForAndTheNameStepByDefault(string? mock, string? step) =>
        Assert.Equal(step, (await new MockSignInService(mock).PendingAsync())?.Step);

    [Fact]
    public async Task TheSignInStepsCarryWhatTheirPagesShow()
    {
        var confirm = (await new MockSignInService("signin:confirm").PendingAsync())!;
        var banned = (await new MockSignInService("signin:banned").PendingAsync())!;
        var restore = (await new MockSignInService("signin:restore").PendingAsync())!;
        var plain = (await new MockSignInService().PendingAsync())!;

        Assert.NotEmpty(confirm.Code!);
        Assert.Equal("banned", banned.Step);
        var taken = (await new MockSignInService("signin:taken").PendingAsync())!;
        Assert.Equal((true, "NobodyKnown", "unknown"), (restore.Offer, restore.Old, restore.Error));
        Assert.Equal((true, "taken"), (taken.Offer, taken.Error));
        Assert.Equal((true, "Big_Hunter", null), (plain.Offer, plain.Handle, plain.Error));  // the name page suggests a name
    }

    [Theory]
    [InlineData(" OldHunter ", "found", true)]
    [InlineData("takenhunter", "found", false)]
    [InlineData("nobody", "notfound", null)]
    public async Task TheMockFindKnowsTwoOldNamesOneOfWhichIsTaken(string name, string status, bool? free)
    {
        var found = await new MockSignInService().FindAsync("mock", name);
        Assert.Equal((status, free), (found.Status, found.Profile?.NameFree));
    }

    [Fact]
    public async Task ASoldItemLeavesTheInventoryAndAnItemWithoutAnOfferOrANewSaleFails()
    {
        var inventory = new MockInventoryService();
        var before = await inventory.ItemsAsync();
        var sellable = before.Single(i => i.Sell is not null);

        Assert.True((await inventory.SellAsync(sellable.Guid, 0)).Ok);

        Assert.Equal(before.Count - 1, (await inventory.ItemsAsync()).Count);
        Assert.Equal(Result.Fail("Inv.SellFailed"), await inventory.SellAsync(sellable.Guid, 0));
        Assert.Equal(Result.Fail("Inv.SellFailed"), await inventory.SellAsync(before.First(i => i.Sell is null).Guid, 0));
        Assert.False(inventory.Hunting);
    }

    [Fact]
    public async Task WhileAHuntIsOpenNothingCanBeSold()
    {
        var inventory = new MockInventoryService("inventory:hunting");

        Assert.True(inventory.Hunting);
        Assert.All(await inventory.ItemsAsync(), i => Assert.Null(i.Sell));
    }

    [Fact]
    public async Task TheFirstAskForTheDiscordInviteIsTheOnlyFirstOne()
    {
        var invite = new MockDiscordInviteService();

        Assert.True(await invite.FirstAsync());
        Assert.False(await invite.FirstAsync());
    }

    [Fact]
    public async Task TheCleanupAndSteamOptionDoNothingOnTheWebsite()
    {
        var cleanup = new MockCleanupService();
        Assert.Null(await cleanup.FindAsync());
        Assert.True((await cleanup.CleanAsync(new([], [], []))).Ok);

        var steam = new MockSteamOptionService();
        var option = await steam.ReadAsync();
        Assert.True(option.CanSet && option.Installed);
        Assert.Equal((true, false), ((await steam.SetAsync()).Result.Ok, (await steam.SetAsync()).Restarted));
        Assert.False(await steam.DueAsync());
        steam.NotAgain();
        Assert.False(await steam.DueAsync());
    }

    [Theory]
    [InlineData(0, 0, 0, false)]
    [InlineData(1, 0, 0, true)]
    [InlineData(0, 1, 0, true)]
    [InlineData(0, 0, 1, true)]
    public void AnOldSetupIsThereWhenItLeftAnythingBehind(int programs, int folders, int logs, bool any) =>
        Assert.Equal(any, new OldSetup([.. Enumerable.Repeat("p", programs)], [.. Enumerable.Repeat("f", folders)], [.. Enumerable.Repeat("l", logs)]).Any);

    [Fact]
    public async Task TheLodgesCanBeRenamedAndLockedAndAnUnknownLodgeFails()
    {
        var lodges = new MockGameManagementService();
        var first = (await lodges.LodgesAsync())[0];

        Assert.True((await lodges.SaveLodgeAsync(first, "Renamed", true)).Ok);

        var saved = (await lodges.LodgesAsync()).Single(l => l.Id == first.Id);
        Assert.Equal(("Renamed", true, first.LodgeType), (saved.Name, saved.Locked, saved.LodgeType));
        Assert.Equal(Result.Fail("GM.SaveFailed"), await lodges.SaveLodgeAsync(new("nope", "A", false, null), "B", false));
    }

    [Fact]
    public async Task AFeederIsRefilledUpToTheLimitFromTheBaitOwnedAndAPackIsUsedUp()
    {
        var feeders = new MockGameManagementService();
        var feeder = (await feeders.FeedersAsync()).Feeders[0];
        Assert.Equal(1, (await feeders.FeedersAsync()).Packs);

        var refill = await feeders.RefillAsync(feeder.Id, "pack", feeder.BaitAmount + 5);

        Assert.Equal(new(true, 0, feeder.BaitAmount + 5), (refill.Value!.Success, refill.Value.Price, refill.Value.BaitAmount));
        var after = await feeders.FeedersAsync();
        Assert.Equal((feeder.BaitAmount + 5, feeder.BaitOwned - 5, "active", 0), (after.Feeders[0].BaitAmount, after.Feeders[0].BaitOwned, after.Feeders[0].Status, after.Packs));
        Assert.Equal(Result<RefillReply>.Fail("GM.RefillFailed"), await feeders.RefillAsync(feeder.Id, "pack", feeder.BaitAmount + 10));
    }

    [Fact]
    public async Task ARefillKeepsAPenaltyRunning()
    {
        var feeders = new MockGameManagementService();
        var shot = (await feeders.FeedersAsync()).Feeders.Single(f => f.Status == "penalty");

        await feeders.RefillAsync(shot.Id, "gm", shot.BaitMax, baitCost: shot.BaitPrice.Gm);

        var after = (await feeders.FeedersAsync()).Feeders.Single(f => f.Id == shot.Id);
        Assert.Equal((shot.BaitMax, "penalty", shot.PenaltyUntil), (after.BaitAmount, after.Status, after.PenaltyUntil));
    }

    [Fact]
    public async Task ARefillThatBuysBaitTakesWholeStacksAtTheStorePriceAndKeepsTheSurplus()
    {
        var feeders = new MockGameManagementService();
        var empty = (await feeders.FeedersAsync()).Feeders[1];  // 0 of 50, no bait owned

        Assert.False((await feeders.RefillAsync(empty.Id, "gm", 20)).Ok);
        var refill = await feeders.RefillAsync(empty.Id, "gm", 20, baitCost: 510);

        Assert.Equal((500, empty.BaitPrice.Gm, 20), (refill.Value!.Price, refill.Value.BaitPrice, refill.Value.BaitAmount));
        Assert.Equal(empty.BaitUnits - 20, (await feeders.FeedersAsync()).Feeders[1].BaitOwned);
    }

    [Theory]
    [InlineData("em", 5)]
    [InlineData("gm", 500)]
    public async Task APaidRefillCostsThePriceOfItsCurrency(string currency, int price)
    {
        var feeders = new MockGameManagementService();
        var feeder = (await feeders.FeedersAsync()).Feeders[0];

        var refill = await feeders.RefillAsync(feeder.Id, currency, feeder.BaitMax);

        Assert.Equal((price, feeder.BaitMax), (refill.Value!.Price, refill.Value.BaitAmount));
        Assert.Equal(feeder.BaitMax - feeder.BaitAmount, feeder.BaitOwned - (await feeders.FeedersAsync()).Feeders[0].BaitOwned);
    }

    [Theory]
    [InlineData("nope", "em", 50)]
    [InlineData("a2", "em", 50)]
    [InlineData("a1", "em", 25)]
    public async Task ARefillOfAnUnknownFeederOneWithNoBaitOrOneAlreadyAtTheLimitFails(string id, string currency, int max) =>
        Assert.Equal(Result<RefillReply>.Fail("GM.RefillFailed"), await new MockGameManagementService().RefillAsync(id, currency, max));

    static MockServersService Servers(BareBridge bridge) => new(NullLogger<MockServersService>.Instance, bridge) { Delay = TimeSpan.Zero };

    [Fact]
    public async Task StartingAGameHandsItsLaunchAddressToTheLauncher()
    {
        var bridge = new BareBridge();
        var servers = Servers(bridge);

        Assert.True((await servers.StartSingleAsync(2, 100, 30, 1)).Ok);
        Assert.True((await servers.CreateAsync(new("Test game", "", false, null, 4, null, null), 2, 100, 30, 1)).Ok);
        Assert.True((await servers.JoinAsync(1, 100, null, 1)).Ok);

        Assert.Equal(3, bridge.Started.Count);
        Assert.All(bridge.Started, url => Assert.StartsWith("hunt://mock/", url));
        Assert.Contains("reserve%202", bridge.Started[0]);
        Assert.Contains("Test%20game", bridge.Started[1]);
    }

    [Fact]
    public async Task AProtectedGameIsJoinedOnlyWithItsPasswordAndNothingStartsOtherwise()
    {
        var bridge = new BareBridge();
        var servers = Servers(bridge);
        var protectedGame = (await servers.ServersAsync()).First(s => s.Password);

        Assert.Equal(Result.Fail("Join.WrongPassword"), await servers.JoinAsync(protectedGame.Id, 100, "guess", 1));
        Assert.Equal(Result.Fail("Join.WrongPassword"), await servers.JoinAsync(protectedGame.Id, 100, null, 1));
        Assert.Empty(bridge.Started);
        Assert.True((await servers.JoinAsync(protectedGame.Id, 100, MockServersService.Secret, 1)).Ok);
        Assert.Single(bridge.Started);
    }

    [Fact]
    public async Task APurchaseOfTheBankAddsWhatWasBoughtAndRecordsItAsTheNewestPayment()
    {
        var state = new MockWalletState { MembershipEnds = null };
        var bank = new MockBankService(state) { Delay = TimeSpan.Zero };
        var catalog = await bank.CatalogAsync();

        var before = DateTime.UtcNow.Date;
        Assert.True((await bank.BuyAsync("ems", 0)).Ok);
        Assert.True((await bank.BuyAsync("basic", 0)).Ok);
        var after = DateTime.UtcNow.Date;

        Assert.Equal(100 + catalog.EmPacks[0].Ems, state.Ems);
        // the mock reads the date once, between the two reads here: only a midnight in between makes it the earlier or the later day
        Assert.Contains(state.MembershipEnds!.Value, new[] { before.AddMonths(catalog.Basic[0].Months), after.AddMonths(catalog.Basic[0].Months) });
        Assert.Equal(["Purchase", "Purchase"], state.Payments.Select(p => p.Type));
        Assert.Equal(catalog.Basic[0].Price, state.Payments[0].Amount);
    }

    [Theory]
    [InlineData("starter")]
    [InlineData("special")]
    public async Task ABundleOfTheBankExtendsTheMembershipFromItsEndWhenItIsStillRunning(string kind)
    {
        var state = new MockWalletState();
        var running = state.MembershipEnds!.Value;
        var bank = new MockBankService(state) { Delay = TimeSpan.Zero };
        var months = (kind == "starter" ? (await bank.CatalogAsync()).Starter : (await bank.CatalogAsync()).Special)[0].Months;

        Assert.True((await bank.BuyAsync(kind, 0)).Ok);

        Assert.Equal(running.AddMonths(months), state.MembershipEnds);
    }

    [Fact]
    public async Task AGiftChangesNeitherTheEmsNorTheMembershipButIsListedWithACode()
    {
        var state = new MockWalletState();
        var (ems, ends) = (state.Ems, state.MembershipEnds);

        Assert.True((await new MockBankService(state) { Delay = TimeSpan.Zero }.BuyAsync("ems", 1, gift: true)).Ok);

        Assert.Equal((ems, ends), (state.Ems, state.MembershipEnds));
        Assert.Equal(("Gift", 12), (state.Payments[0].Type, state.Payments[0].GiftCode!.Length));
    }

    [Fact]
    public async Task ADiscountCodeLowersThePriceAndTheSteamHooksFailThePurchase()
    {
        var state = new MockWalletState();
        var bank = new MockBankService(state) { Delay = TimeSpan.Zero };
        var price = (await bank.CatalogAsync()).EmPacks[0].Price;

        await bank.BuyAsync("ems", 0, code: "save20");

        Assert.Equal(Math.Round(price * 0.8m, 2), state.Payments[0].Amount);
        Assert.Equal(Result.Fail("Bank.SteamInternal"), await new MockBankService(state, "bank:steam206") { Delay = TimeSpan.Zero }.BuyAsync("ems", 0));
        Assert.Equal(Result.Fail("Bank.SteamError"), await new MockBankService(state, "bank:steamerror") { Delay = TimeSpan.Zero }.BuyAsync("ems", 0));
        Assert.Single(state.Payments);
    }

    [Fact]
    public async Task AGiftCodeIsRedeemedOnceAndAReferenceWithFailInItDidNotComplete()
    {
        var state = new MockWalletState();
        var bank = new MockBankService(state) { Delay = TimeSpan.Zero };

        Assert.True((await bank.RedeemAsync("gift")).Ok);
        Assert.Equal(600, state.Ems);
        Assert.Equal(Result.Fail("Bank.Invalid"), await bank.RedeemAsync("gift"));
        Assert.Null(await bank.CheckCodeAsync("gift"));
        Assert.Equal(20, (await bank.CheckCodeAsync(" Save20 "))!.Percent);
        Assert.False((await bank.VerifyTransactionAsync("payment-FAIL-1")).Completed);
        Assert.True((await bank.VerifyTransactionAsync("payment-1")).Completed);
        Assert.NotNull(await bank.OfferwallUrlAsync());
    }

    [Fact]
    public async Task ABundleBoughtInTheStoreTakesItsPriceAndAddsItsItemsAndAnUnbuyableOneFails()
    {
        var state = new MockWalletState { Gms = 100000 };
        var store = new MockStoreService(state) { Delay = TimeSpan.Zero };
        var bundle = (await store.BundlesAsync()).First(b => b.Buyable && b.Gms > 0);

        Assert.True((await store.BuyAsync(bundle.Id, true, true)).Ok);

        Assert.Equal(100000 - bundle.Gms, state.Gms);
        Assert.All(bundle.Lines, l => Assert.Equal(l.Count, state.Bought(l.ItemId)));
        Assert.Equal(Result.Fail("Store.Oops"), await store.BuyAsync(-1, true, false));
        Assert.Equal(Result.Fail("Store.Oops"), await new MockStoreService(new MockWalletState { Ems = 0 }) { Delay = TimeSpan.Zero }.BuyAsync(bundle.Id, true, false));
    }
}
