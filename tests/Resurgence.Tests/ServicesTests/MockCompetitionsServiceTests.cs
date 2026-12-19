using Resurgence.Services;
using Resurgence.Services.Mocks;

namespace Resurgence.Tests.ServicesTests;

/// <summary>The dev-mode competitions: joining and leaving move a competition between the lists, the filters narrow the upcoming ones, the pages clamp.</summary>
public class MockCompetitionsServiceTests
{
    static async Task<Competition> FirstUpcoming(ICompetitionsService service) => (await service.UpcomingAsync(null))[0];

    [Fact]
    public async Task TheThreeActivatedCompetitionsAreEnrolledWithTheirAttemptsAndNoLeagueOnes()
    {
        var enrolled = await new MockCompetitionsService().EnrolledAsync();

        Assert.Equal([179583, 179580, 179577], enrolled.Select(e => e.Competition.Id));
        Assert.All(enrolled, e => Assert.InRange(e.Used, 0, e.Max));
        Assert.All(enrolled, e => Assert.Equal("Started", e.Competition.Status));
        Assert.Empty(await new MockCompetitionsService().LeagueEnrolledAsync());
    }

    [Fact]
    public async Task JoiningAnUpcomingCompetitionEnrollsItAndFlagsItAndLeavingTakesItBack()
    {
        var service = new MockCompetitionsService();
        var id = (await FirstUpcoming(service)).Id;

        Assert.True((await service.JoinAsync(id)).Ok);
        Assert.Contains(id, (await service.EnrolledAsync()).Select(e => e.Competition.Id));
        Assert.True((await FirstUpcoming(service)).Enrolled);
        Assert.True((await service.DetailsAsync(id))!.Active);

        Assert.True((await service.LeaveAsync(id)).Ok);
        Assert.DoesNotContain(id, (await service.EnrolledAsync()).Select(e => e.Competition.Id));
        Assert.False((await FirstUpcoming(service)).Enrolled);
    }

    [Fact]
    public async Task JoiningTwiceOrAnUnknownCompetitionChangesNothing()
    {
        var service = new MockCompetitionsService();
        var id = (await FirstUpcoming(service)).Id;
        await service.JoinAsync(id);
        await service.JoinAsync(id);
        await service.JoinAsync(1);

        Assert.Equal(4, (await service.EnrolledAsync()).Count);
    }

    [Fact]
    public async Task AWeeklyHuntOfTheLeagueIsEnrolledInTheLeagueListOnly()
    {
        var service = new MockCompetitionsService();
        var weekly = (await service.LeagueAsync()).First(c => !c.Joinable);
        var joinable = (await service.LeagueAsync()).First(c => c.Joinable);

        await service.JoinAsync(joinable.Id);

        Assert.Equal([joinable.Id], (await service.LeagueEnrolledAsync()).Select(e => e.Competition.Id));
        Assert.DoesNotContain(joinable.Id, (await service.EnrolledAsync()).Select(e => e.Competition.Id));
        Assert.True((await service.LeagueAsync()).Single(c => c.Id == joinable.Id).Enrolled);
        Assert.False((await service.LeagueAsync()).Single(c => c.Id == weekly.Id).Enrolled);
    }

    [Fact]
    public async Task TheSpeciesFilterListsTheCompetitionsOfTheSpeciesAndTheCountsAddUp()
    {
        var service = new MockCompetitionsService();
        var species = await service.SpeciesAsync();
        var withMany = species.First(s => s.Competitions > 1 && s.Id != ICompetitionsService.Multispecies);

        var rows = await service.UpcomingAsync(withMany.Id);

        Assert.Equal(withMany.Competitions, rows.Count);
        Assert.All(rows, c => Assert.Contains(withMany.Name, c.Tags));
    }

    [Fact]
    public async Task TheMultispeciesFilterKeepsTheCompetitionsOfSeveralSpecies()
    {
        var service = new MockCompetitionsService();

        var rows = await service.UpcomingAsync(ICompetitionsService.Multispecies);

        Assert.NotEmpty(rows);
        Assert.All(rows, c => Assert.True(c.Tags.Count(t => t is not ("Single player" or "Multiplayer")) > 1));
        Assert.Equal(rows.Count, (await service.SpeciesAsync()).Single(s => s.Id == ICompetitionsService.Multispecies).Competitions);
    }

    [Fact]
    public async Task ThePreviousCompetitionsAreSevenPagesOfTenWithNoDatesAndThePageClamps()
    {
        var service = new MockCompetitionsService();

        var first = await service.PreviousAsync(1);
        var last = await service.PreviousAsync(99);

        Assert.Equal((10, 1, 7), (first.Rows.Count, first.Number, first.Pages));
        Assert.Equal((7, 10), (last.Number, last.Rows.Count));
        Assert.Equal(1, (await service.PreviousAsync(-3)).Number);
        Assert.All(first.Rows, c => Assert.True(c.Start is null && c.End is null && c.Status is null));
    }

    [Fact]
    public async Task TheDetailsOfAnUnknownCompetitionAreNullAndOfAnEnrolledOneShowItsPositionAndAttempts()
    {
        var service = new MockCompetitionsService();

        Assert.Null(await service.DetailsAsync(1));
        var details = (await service.DetailsAsync(179580))!;
        Assert.True(details.Active);
        Assert.Equal(179580, details.Competition.Id);
        Assert.InRange(details.Used, 0, details.Max);
        Assert.Equal("Grey Wolf", details.Species);
        var notJoined = (await service.DetailsAsync((await FirstUpcoming(service)).Id))!;
        Assert.False(notJoined.Active);
        Assert.Null(notJoined.Position);
        Assert.Equal(notJoined.Max, notJoined.Used);
    }

    [Fact]
    public async Task TheEntrantsAreRankedInTheOrderOfTheirResultsAndTheManyHookMakesThreePages()
    {
        var few = await new MockCompetitionsService().ParticipantsAsync(179580, 1);
        var many = new MockCompetitionsService("competitions:many");

        Assert.Equal((2, 1), (few.Rows.Count, few.Pages));
        var page3 = await many.ParticipantsAsync(179580, 99);
        Assert.Equal((3, 45, 5), (page3.Number, page3.Total, page3.Rows.Count));
        var all = (await many.ParticipantsAsync(179580, 1)).Rows.Concat((await many.ParticipantsAsync(179580, 2)).Rows).Concat(page3.Rows).ToList();
        Assert.Equal(Enumerable.Range(1, 45), all.Select(p => p.Position));
        Assert.Equal(all.Select(p => p.Result).OrderByDescending(r => r), all.Select(p => p.Result));
    }

    [Fact]
    public async Task TheHistoryIsOneMonthAtATimeNewestFirst()
    {
        var history = await new MockCompetitionsService().HistoryAsync(5000);

        Assert.Equal(15, history.Count);
        Assert.Equal(history.OrderByDescending(m => m.Year).Select(m => m.Year), history.Select(m => m.Year));
        Assert.All(history, m => Assert.NotEmpty(m.Runs));
        Assert.Equal("September", history[0].Month);
    }

    [Fact]
    public async Task TheLeagueBoardsRankTenHuntersDownwardsAndTheSeasonOneIsHigher()
    {
        var service = new MockCompetitionsService();

        var weekly = await service.LeagueBoardAsync(false);
        var season = await service.LeagueBoardAsync(true);

        Assert.Equal(Enumerable.Range(1, 10), weekly.Select(r => r.Rank));
        Assert.Equal(weekly.Select(r => r.Value).OrderByDescending(v => v), weekly.Select(r => r.Value));
        Assert.True(season[0].Value > weekly[0].Value);
    }

    [Fact]
    public async Task TheLeagueHasSixWeeklyHuntsAndTheTwoRunningOnesCanBeJoined()
    {
        var league = await new MockCompetitionsService().LeagueAsync();

        Assert.Equal(6, league.Count);
        Assert.Equal([true, true, false, false, false, false], league.Select(c => c.Joinable));
        Assert.Equal([true, true, false, false, false, false], league.Select(c => c.Status == "Started"));
    }

    [Fact]
    public async Task TheAutoStateIsTheServersKindOfCompetitionWithNoSignUp()
    {
        var service = new MockCompetitionsService("competitions:auto");
        Assert.True(service.Automatic);
        Assert.False(new MockCompetitionsService().Automatic);

        var current = await service.UpcomingAsync(null);
        Assert.All(current, c => Assert.NotNull(c.Rule));
        Assert.DoesNotContain(current, c => c.Status == "Finished");
        Assert.Equal(2, (await service.PreviousAsync(1)).Rows.Count);

        var d = (await service.DetailsAsync(1000001))!;
        Assert.Equal((3, 4), (d.Prizes.Count, d.Position));
        Assert.All(d.Prizes, p => Assert.NotNull(p.Image));
        var second = await service.ParticipantsAsync(1000001, 2);
        Assert.Equal((2, 5, 25), (second.Number, second.Rows.Count, second.Total));
        Assert.Equal("MockHunter", (await service.ParticipantsAsync(1000001, 1)).Rows[3].Handle);  // the player's own place
    }
}
