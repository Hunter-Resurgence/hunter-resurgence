using Resurgence.Services;
using Resurgence.Services.Mocks;

namespace Resurgence.Tests.ServicesTests;

/// <summary>The dev-mode missions: what a page changes stays changed while the service lives.</summary>
public class MockMissionsServiceTests
{
    [Fact]
    public async Task OneMissionIsActiveAndActivatingEveryAvailableOneActivatesThemAll()
    {
        var service = new MockMissionsService();
        Assert.Single(await service.ActiveAsync());

        Assert.True((await service.ActivateAsync(0)).Ok);

        Assert.Equal(20, (await service.ActiveAsync()).Count);
        Assert.Equal(20, (await service.RegularAsync()).Missions.Count(m => m.State == "active"));
    }

    [Fact]
    public async Task ActivatingOneMissionActivatesThatOneOnly()
    {
        var service = new MockMissionsService();

        await service.ActivateAsync(12);

        Assert.Equal([1, 12], (await service.ActiveAsync()).Select(m => m.Id));
    }

    [Fact]
    public async Task FavouritingAPackIsKeptAndUnfavouritingTakesItBack()
    {
        var service = new MockMissionsService();
        var pack = (await service.RegularAsync()).Packs[3].Id;

        await service.SetFavouriteAsync(pack, true);
        Assert.True((await service.RegularAsync()).Packs.Single(p => p.Id == pack).Favourite);
        await service.SetFavouriteAsync(pack, false);
        Assert.False((await service.RegularAsync()).Packs.Single(p => p.Id == pack).Favourite);
        Assert.True((await service.SetFavouriteAsync(-5, true)).Ok);
    }

    [Fact]
    public async Task TheTwoAutomaticSettingsExcludeEachOtherAndHidingCompletedIsKept()
    {
        var service = new MockMissionsService();

        await service.SetAutomaticAsync("auto", true);
        Assert.Equal((true, false), AutoSettings(await service.RegularAsync()));
        await service.SetAutomaticAsync("onlyfavourite", true);
        Assert.Equal((false, true), AutoSettings(await service.RegularAsync()));
        await service.SetAutomaticAsync("auto", false);
        Assert.Equal((false, true), AutoSettings(await service.RegularAsync()));
        await service.SetHideCompletedFavouriteAsync(true);
        Assert.True((await service.RegularAsync()).HideCompletedFavourite);
    }

    static (bool Auto, bool OnlyFavourite) AutoSettings(RegularMissions m) => (m.Auto, m.OnlyFavourite);

    [Fact]
    public async Task TheDailyCalendarHoldsSevenDaysAndOnlyTodaysMissionIsOpened()
    {
        var calendar = await new MockMissionsService().DailyAsync();

        Assert.Equal(Enumerable.Range(1, 7), calendar.Days.Select(d => d.Number));
        Assert.Equal(1, calendar.Today);
        Assert.NotEmpty(calendar.TodayMission!.Title);
        Assert.Equal(1, calendar.Missions.Count(m => m.Title.Length > 0));
        Assert.False(calendar.Broken);
        Assert.False(calendar.TodayMission.Frozen);
        Assert.InRange(calendar.EndsIn, 17000, 17407);
    }

    [Fact]
    public async Task TheStreakHookMovesTodayToTheNinthDayWithItsEighthProtected()
    {
        var calendar = await new MockMissionsService("missions:streak").DailyAsync();

        Assert.Equal((8, 9, 14), (calendar.Days[0].Number, calendar.Today, calendar.Days[^1].Number));
        Assert.Equal([true, false, false, false, false, false, false], calendar.Days.Select(d => d.Protected));
        Assert.NotNull(calendar.ProtectionFrom);
    }

    [Fact]
    public async Task TheDoneHookMarksTodaysMissionAndItsObjectiveDone()
    {
        var today = (await new MockMissionsService("missions:done").DailyAsync()).TodayMission!;

        Assert.True(today.Done);
        Assert.Equal([true, true, true], today.ObjectivesDone);
    }

    [Fact]
    public async Task TheDayEndsInSecondsWithTheSoonHook() =>
        Assert.InRange((await new MockMissionsService("missions:soon").DailyAsync()).EndsIn, 1, 8);

    [Fact]
    public async Task ABrokenStreakWaitsFrozenAndTheResumeItemContinuesItOnce()
    {
        var service = new MockMissionsService("missions:resume");
        var broken = await service.DailyAsync();
        Assert.True(broken.Broken && broken.TodayMission!.Frozen);
        Assert.Equal(1, broken.Resume!.Owned);

        Assert.True((await service.ResumeStreakAsync()).Ok);

        var resumed = await service.DailyAsync();
        Assert.False(resumed.Broken || resumed.TodayMission!.Frozen);
        Assert.Equal(0, resumed.Resume!.Owned);
        Assert.Equal(Result.Fail("Mis.Failed"), await service.ResumeStreakAsync());
    }

    [Theory]
    [InlineData("missions:noresume")]
    [InlineData("missions:owned")]
    [InlineData(null)]
    public async Task TheResumeItemIsRefusedWithoutABrokenStreakOrWithoutOneOwned(string? mock) =>
        Assert.Equal(Result.Fail("Mis.Failed"), await new MockMissionsService(mock).ResumeStreakAsync());

    [Fact]
    public async Task ActivatingTheFrozenStreakWithoutAResumeItemUnfreezesIt()
    {
        var service = new MockMissionsService("missions:noresume");
        Assert.True((await service.DailyAsync()).Broken);

        Assert.True((await service.ActivateAsync(-1)).Ok);

        var calendar = await service.DailyAsync();
        Assert.False(calendar.Broken || calendar.TodayMission!.Frozen);
    }

    [Fact]
    public async Task APackOfASpeciesHoldsMissionsOfThatSpecies()
    {
        var regular = await new MockMissionsService().RegularAsync();

        var pack = regular.Packs.First(p => p.Name.EndsWith(" Missions", StringComparison.Ordinal));

        Assert.All(pack.Missions, m => Assert.Equal(pack.Name[..^" Missions".Length], m.Species));
        Assert.Equal(pack.Missions.Count, pack.Total);
    }

    [Fact]
    public async Task TheCalendarsTodayMissionIsNullWhenNoDayHasTheTodayNumber()
    {
        var calendar = (await new MockMissionsService().DailyAsync()) with { Today = 99 };

        Assert.Null(calendar.TodayMission);
    }
}
