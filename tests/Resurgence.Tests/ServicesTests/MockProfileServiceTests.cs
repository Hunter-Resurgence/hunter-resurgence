using System.IO.Compression;
using Resurgence.Services;
using Resurgence.Services.Mocks;

namespace Resurgence.Tests.ServicesTests;

/// <summary>The dev-mode profile pages' data: the own profile is empty, any other hunter is a full one, and what a page changes (photos, taxidermy) stays changed.</summary>
public class MockProfileServiceTests
{
    const string Own = "Hunter01";
    const long FirstKill = 100000200;

    [Fact]
    public async Task TheOwnProfileIsOneselfAndAnotherHuntersFriendshipFollowsTheFriendsMock()
    {
        var friends = new MockFriendsService();
        var profile = new MockProfileService(null, friends);

        var own = (await profile.ProfileAsync(Own))!;
        var friend = (await profile.ProfileAsync("Ranger_Test"))!;
        var stranger = (await profile.ProfileAsync("Pine_Walker"))!;
        await friends.SendRequestAsync("Pine_Walker");
        var asked = (await profile.ProfileAsync("Pine_Walker"))!;

        Assert.Equal((true, false), (own.Own, own.Friend));
        Assert.Equal((false, true, false), (friend.Own, friend.Friend, friend.RequestPending));
        Assert.Equal((false, false), (stranger.Friend, stranger.RequestPending));
        Assert.True(asked.RequestPending);
    }

    [Fact]
    public async Task WithoutAFriendsMockFriendshipFollowsTheHandle()
    {
        var profile = new MockProfileService();

        Assert.True((await profile.ProfileAsync("Even"))!.Friend);
        Assert.False((await profile.ProfileAsync("Odd"))!.Friend);
    }

    [Theory]
    [InlineData("animals")]
    [InlineData("weapons")]
    [InlineData("collectables")]
    [InlineData("overview")]
    public async Task AnotherHuntersBarsAreFullAndTheOwnOnesAreEmpty(string kind)
    {
        var profile = new MockProfileService();

        var other = await profile.RanksAsync("Hunter02", kind);
        var own = await profile.RanksAsync(Own, kind);

        Assert.NotEmpty(other);
        Assert.All(other, b => Assert.Equal(b.Total, b.Done));
        Assert.Equal(other.Select(b => b.Name), own.Select(b => b.Name));
        Assert.All(own.Where(b => b.Name != "Common Mushrooms"), b => Assert.Equal(0, b.Level));
    }

    [Fact]
    public async Task TheOwnCollectableBarsHaveTheFirstLevelOfTheCommonMushroomsOnly()
    {
        var own = await new MockProfileService().RanksAsync(Own, "collectables");

        Assert.Equal(["Common Mushrooms"], own.Where(b => b.Level > 0).Select(b => b.Name));
    }

    [Theory]
    [InlineData("animals")]
    [InlineData("weapons")]
    [InlineData("exploration")]
    [InlineData("missions")]
    public async Task EveryMilestoneCountsTheStepsItsValueReaches(string kind)
    {
        var milestones = await new MockProfileService().MilestonesAsync("Hunter02", kind);

        Assert.NotEmpty(milestones);
        Assert.All(milestones, m =>
        {
            Assert.Equal(m.Steps.Count(s => m.Value >= s), m.Done);
            Assert.Equal(m.Steps.Order(), m.Steps);
        });
    }

    [Fact]
    public async Task TheExplorationMilestonesAreTheOnesWithProgress()
    {
        var milestones = await new MockProfileService().MilestonesAsync("Hunter02", "exploration");

        Assert.Equal(["Distance", "Duration"], milestones.Select(m => m.Title));
        Assert.All(milestones, m => Assert.True(m.Done > 0 && m.Done < m.Steps.Count));
    }

    [Fact]
    public async Task TheSkillsAreRingsPerSpeciesOrPerWeaponWithItsFinishes()
    {
        var profile = new MockProfileService();

        var animals = await profile.SkillsAsync("Hunter02", "animals");
        var weapons = await profile.SkillsAsync("Hunter02", "weapons");

        Assert.All(animals, s => Assert.Equal(["Spotting", "Tracking"], s.Rings.Select(r => r.Label)));
        Assert.All(weapons, s => Assert.Equal(["Shooting"], s.Rings.Select(r => r.Label)));
        Assert.Equal(30, weapons.Count);
        Assert.NotEmpty(weapons[0].Finishes!);
    }

    [Fact]
    public async Task TheAchievementSummaryCountsTheUnlockedAndListsTheRecent()
    {
        var summary = await new MockProfileService().AchievementSummaryAsync("Hunter02");

        Assert.NotEmpty(summary.Categories);
        Assert.NotEmpty(summary.Recent);
        Assert.Equal(summary.Recent.OrderByDescending(a => a.Date), summary.Recent);
    }

    [Fact]
    public async Task TheOwnGalleryStartsEmptyAndTheHookFillsItWithPhotosThatCanBeDeleted()
    {
        Assert.Empty((await new MockProfileService().GalleryAsync(Own, 1)).Rows);

        var profile = new MockProfileService("profile:photos");
        var first = await profile.GalleryAsync(Own, 1);
        Assert.Equal((24, 2, 24), (first.Rows.Count, first.Pages, (await profile.GalleryAsync("Hunter02", 1)).Rows.Count));
        Assert.Equal(6, (await profile.GalleryAsync(Own, 2)).Rows.Count);

        var gone = first.Rows[0].Id;
        Assert.True((await profile.DeleteGalleryImageAsync(gone)).Ok);
        Assert.DoesNotContain(gone, (await profile.GalleryAsync(Own, 1)).Rows.Select(p => p.Id));
        Assert.Equal(Result.Fail("Mis.Failed"), await profile.DeleteGalleryImageAsync(gone));
    }

    [Fact]
    public async Task TheGalleryZipHoldsOneLinePerPhotoOfTheGallery()
    {
        var profile = new MockProfileService("profile:photos");
        var photos = (await profile.GalleryAsync(Own, 1)).Rows.Concat((await profile.GalleryAsync(Own, 2)).Rows).ToList();

        using var zip = new ZipArchive(new MemoryStream((await profile.GalleryZipAsync(Own)).Value!));
        using var reader = new StreamReader(zip.GetEntry("gallery.txt")!.Open());
        var lines = (await reader.ReadToEndAsync(TestContext.Current.CancellationToken)).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(photos.Select(p => p.Id), lines.Select(l => long.Parse(l.Split(' ')[0])));
    }

    [Fact]
    public async Task TheOwnTrophiesAndDogsAreNoneAndAnotherHuntersArePagedAndNamed()
    {
        var profile = new MockProfileService();

        Assert.Empty((await profile.TrophiesAsync(Own, 1)).Rows);
        Assert.Empty(await profile.DogsAsync(Own));
        var trophies = await profile.TrophiesAsync("Hunter02", 1);
        Assert.Equal(2, trophies.Pages);
        Assert.Equal(26, trophies.Rows.Count + (await profile.TrophiesAsync("Hunter02", 2)).Rows.Count);
        Assert.Contains(trophies.Rows, t => t.CompetitionId is not null);
        Assert.Equal(3, (await profile.DogsAsync("Hunter02")).Count);
    }

    [Fact]
    public async Task TheOwnFriendsPageIsTheFriendsMocksAndAnotherHuntersIsPaged()
    {
        var friends = new MockFriendsService();
        var profile = new MockProfileService(null, friends);

        Assert.Equal((await friends.FriendsAsync()).Select(f => f.Handle), (await profile.FriendsAsync(Own, 1)).Rows.Select(f => f.Handle));
        var other = await profile.FriendsAsync("Hunter02", 3);
        Assert.Equal((3, 5), (other.Number, other.Rows.Count));
        Assert.Equal(["Ranger_Test", "Moss_Walker", "Hunter02"], (await new MockProfileService().FriendsAsync(Own, 1)).Rows.Select(f => f.Handle));
    }

    [Theory]
    [InlineData(100000050, "antler")]
    [InlineData(100000061, "score")]
    [InlineData(100000062, "score")]
    [InlineData(100000063, "moose")]
    [InlineData(100000064, "horn")]
    [InlineData(100000065, "skull")]
    [InlineData(100000066, "weight")]
    [InlineData(100000067, "tusks")]
    [InlineData(100000068, "sheep")]
    [InlineData(100000069, "cic")]
    [InlineData(100000070, "reindeer")]
    [InlineData(100000060, "score")]
    public async Task EachSheetKindHasItsLayoutAndAScoreThatIsItsLastSum(long id, string kind)
    {
        var sheet = (await new MockProfileService().SheetAsync("Hunter02", "score", id))!;

        Assert.Equal(kind, sheet.Kind);
        Assert.NotEmpty(sheet.Rows);
        if (sheet.Sums.Count > 0) Assert.Equal(sheet.Sums[^1].Value, sheet.Score);
    }

    [Fact]
    public async Task AnElksSheetHasCrownPointsAndAWhitetailsSheetHasAbnormalOnes()
    {
        var profile = new MockProfileService();

        var elk = (await profile.SheetAsync("Hunter02", "score", 100000061))!;
        var whitetail = (await profile.SheetAsync("Hunter02", "score", 100000062))!;

        Assert.Equal("Roosevelt Elk", elk.Species);
        Assert.NotNull(elk.Crown);
        Assert.Null(whitetail.Crown);
        Assert.True(whitetail.Abnormal.Count > elk.Abnormal.Count);
    }

    [Fact]
    public async Task ASheddedAntlersSheetIsTheOneOfItsHuntAndTheTwoSpeciesOfTheListShowTheirName()
    {
        var profile = new MockProfileService();

        var shed = (await profile.SheetAsync("Hunter02", "antler", 200000000 + 2))!;
        var expedition = (await profile.ExpeditionAsync("Hunter02", 100000100 - 2))!;

        Assert.Equal(("shed", "Mule Deer (Non-Typical)", 100000098), (shed.Kind, shed.Species, shed.ExpeditionId));
        Assert.Equal(expedition.Start.AddMinutes(25), shed.When);
        Assert.Equal("mule_deer", shed.Define);
    }

    [Fact]
    public async Task TheHistoryIsFiftyFiveHuntsInTwoPagesAndEachRowIsItsExpedition()
    {
        var profile = new MockProfileService();

        var first = await profile.HistoryAsync(Own, 1);
        var second = await profile.HistoryAsync(Own, 2);

        Assert.Equal((40, 15, 2), (first.Rows.Count, second.Rows.Count, first.Pages));
        var below = await profile.HistoryAsync(Own, -5);
        var above = await profile.HistoryAsync(Own, 99);
        Assert.Equal((1, 2), (below.Number, above.Number));
        Assert.Equal(first.Rows.Select(r => r.Id), below.Rows.Select(r => r.Id));
        Assert.Equal(second.Rows.Select(r => r.Id), above.Rows.Select(r => r.Id));
        var row = first.Rows[3];
        var expedition = (await profile.ExpeditionAsync("Hunter02", row.Id))!;
        Assert.Equal((row.Reserve, row.Lodge, row.Kills, row.Collectables), (expedition.Reserve, expedition.Lodge, expedition.Kills.Count, expedition.Collectables.Count));
    }

    [Fact]
    public async Task TheLatestHuntIsEmptyUnlessTheHookKeepsItOpen()
    {
        var empty = (await new MockProfileService().ExpeditionAsync("Hunter02", null))!;
        var open = (await new MockProfileService("profile:ongoing").ExpeditionAsync("Hunter02", null))!;

        Assert.Equal((empty.Start.AddMinutes(2), 0), (empty.End!.Value, empty.Kills.Count));
        Assert.Null(open.End);
        Assert.NotEmpty(open.Kills);
        Assert.Empty(open.Achievements);
    }

    [Fact]
    public async Task OnlyTheOwnHuntsOfferTaxidermyAndTheOlderOnesAreTooLate()
    {
        var profile = new MockProfileService();

        var own = (await profile.ExpeditionAsync(Own, 100000100 - 1))!;
        var other = (await profile.ExpeditionAsync("Hunter02", 100000100 - 1))!;
        var old = (await profile.ExpeditionAsync(Own, 100000100 - 7))!;

        Assert.NotNull(own.Kills[0].Taxidermy);
        Assert.All(other.Kills, k => Assert.Null(k.Taxidermy));
        Assert.All(old.Kills, k => Assert.Null(k.Taxidermy));
    }

    [Fact]
    public async Task ATaxidermyIsPaidFromTheWalletOnceAndTheOfferShowsItDone()
    {
        var wallet = new MockWalletState { Ems = 25 };
        var profile = new MockProfileService(null, null, wallet);

        var done = await profile.TaxidermizeAsync(FirstKill + 1, "taxidermy", "ems");

        Assert.Equal(new TaxidermyDone("taxidermy", 15, 1000), done.Value);
        Assert.Equal(Result<TaxidermyDone>.Fail("Taxidermy.Already"), await profile.TaxidermizeAsync(FirstKill + 1, "taxidermy", "ems"));
        var kill = (await profile.ExpeditionAsync(Own, 100000100 - 1))!.Kills.Single(k => k.Id == FirstKill + 1);
        Assert.Equal("taxidermy", kill.Taxidermy!.Done);
    }

    [Fact]
    public async Task ATaxidermyTheBalanceCannotPayFailsWithTheCurrencysKeyAndChargesNothing()
    {
        var wallet = new MockWalletState { Ems = 0, Gms = 0 };
        var profile = new MockProfileService(null, null, wallet);

        Assert.Equal(Result<TaxidermyDone>.Fail("Taxidermy.NotEnoughEms"), await profile.TaxidermizeAsync(FirstKill + 1, "taxidermy", "ems"));
        Assert.Equal(Result<TaxidermyDone>.Fail("Taxidermy.NotEnoughGms"), await profile.TaxidermizeAsync(FirstKill + 1, "taxidermy", "gms"));
        Assert.Equal((0, 0), (wallet.EmsSpent, wallet.GmsSpent));
    }

    [Theory]
    [InlineData(null, 3, "Taxidermy.Already")]
    [InlineData(null, 4, "Taxidermy.Already")]
    [InlineData(null, 5, "Taxidermy.TooLate")]
    [InlineData(null, 9, "Taxidermy.TooLate")]
    [InlineData(null, 0, "Taxidermy.Failed")]
    [InlineData("taxidermy:late", 1, "Taxidermy.TooLate")]
    [InlineData("taxidermy:already", 1, "Taxidermy.Already")]
    [InlineData("taxidermy:fail", 1, "Taxidermy.Failed")]
    public async Task EachRefusalHasItsOwnKey(string? mock, int back, string key) =>
        Assert.Equal(Result<TaxidermyDone>.Fail(key), await new MockProfileService(mock, null, new MockWalletState()).TaxidermizeAsync(FirstKill + back, "taxidermy", "ems"));

    [Fact]
    public async Task ASkullOfAKillThatCannotHaveOneFails() =>
        Assert.Equal(Result<TaxidermyDone>.Fail("Taxidermy.Failed"), await new MockProfileService(null, null, new MockWalletState()).TaxidermizeAsync(FirstKill + 2, "skull", "ems"));

    [Fact]
    public async Task ThePersonalBestsOfAnotherHunterBuildOverTheReadsAndTheOwnAreDisabled()
    {
        var profile = new MockProfileService();

        Assert.Equal("disabled", (await profile.BestAsync(Own, 3)).Status);
        Assert.Equal("empty", (await profile.BestAsync("Hunter02", 5)).Status);
        Assert.Equal(["queued", "building", "done"], [(await profile.BestAsync("Hunter02", 3)).Status, (await profile.BestAsync("Hunter02", 3)).Status, (await profile.BestAsync("Hunter02", 3)).Status]);
        Assert.Equal(["building", "done"], [(await profile.BestAsync("Hunter02", 4)).Status, (await profile.BestAsync("Hunter02", 4)).Status]);
        Assert.NotEmpty((await profile.BestAsync("Hunter02", 1)).Rows);
    }

    [Fact]
    public async Task TheTotalsListTheWeaponsTheSpeciesAndTheCollectables()
    {
        var totals = await new MockProfileService().TotalsAsync("Hunter02");

        Assert.Equal(["Rifle A", "Rifle B", "Rifle C", "Rifle D", "Shotgun A"], totals.Weapons.Select(w => w.Weapon));
        Assert.Equal(24, totals.Animals.Count);
        Assert.Equal(["Mule Deer (Typical)", "Mule Deer (Non-Typical)"], totals.Animals.TakeLast(2).Select(a => a.Name));
        Assert.Equal([("Common Mushroom", 1), ("Byzantine Coin", 2), ("Old Aboriginal Knife", 1), ("Old Aboriginal Knife", 1), ("Old Aboriginal Knife", 1)], totals.Collectables.Select(c => (c.Name, c.Collected)));
        Assert.Equal((2005.0, 903 * 3600), (totals.DistanceKm, totals.HuntSeconds));
    }
}
