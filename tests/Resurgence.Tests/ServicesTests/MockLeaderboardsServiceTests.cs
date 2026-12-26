using Resurgence.Services;
using Resurgence.Services.Mocks;

namespace Resurgence.Tests.ServicesTests;

/// <summary>The dev-mode boards: the same names and values on every call, ranked downwards, with the player's own place where the mock ranks it.</summary>
public class MockLeaderboardsServiceTests
{
    static readonly MockLeaderboardsService Service = new();

    [Fact]
    public async Task TheCurrentSeasonIsTheSecondAndTheFirstEndsASecondBeforeItStarts()
    {
        var (current, seasons) = await Service.SeasonsAsync();

        Assert.Equal(2, current);
        Assert.Equal([1, 2], seasons.Select(s => s.No));
        Assert.Equal(seasons[1].Start.AddSeconds(-1), seasons[0].End);
        Assert.Null(seasons[1].End);
    }

    [Theory]
    [InlineData("score", 3)]
    [InlineData("range", 3)]
    [InlineData("antlers-single", 10)]
    [InlineData("antlers-double", 10)]
    public async Task EveryGroupOfABoardShowsItsBestRankedDownwards(string kind, int top)
    {
        var boards = await Service.BoardsAsync(kind, 2);

        Assert.NotEmpty(boards);
        Assert.All(boards, b =>
        {
            Assert.Equal(Enumerable.Range(1, top), b.Top.Select(r => r.Rank));
            Assert.Equal(b.Top.Select(r => r.Value).OrderByDescending(v => v), b.Top.Select(r => r.Value));
        });
    }

    [Fact]
    public async Task TheAntlerBoardsAreGroupedByAntlerAndTheOthersBySpeciesInNameOrder()
    {
        var antlers = await Service.BoardsAsync("antlers-single", 2);
        var species = await Service.BoardsAsync("score", 2);

        Assert.All(antlers, b => Assert.EndsWith("Antler", b.Name));
        Assert.Equal(species.Select(b => b.Name).Order(StringComparer.Ordinal), species.Select(b => b.Name));
    }

    [Fact]
    public async Task TheSeasonsBoardsDifferAndAllTimeIsDatedInEither()
    {
        var first = (await Service.BoardsAsync("score", 1))[0].Top;
        var second = (await Service.BoardsAsync("score", 2))[0].Top;
        var allTime = (await Service.BoardsAsync("score", 0))[0].Top;

        Assert.NotEqual(first.Select(r => r.Handle), second.Select(r => r.Handle));
        Assert.All(first, r => Assert.Equal(2025, r.When!.Value.Year));
        Assert.All(second, r => Assert.Equal(2026, r.When!.Value.Year));
        Assert.Contains(allTime, r => r.When!.Value.Year == 2025);
        Assert.Contains(allTime, r => r.When!.Value.Year == 2026);
    }

    [Theory]
    [InlineData("hunterscore", 30)]
    [InlineData("lanebandit", 30)]
    [InlineData("bustthrough", 30)]
    [InlineData("score", 25)]
    [InlineData("antlers-double", 50)]
    public async Task ATableHoldsTheTopHundredInPagesOfItsSizeAndThePageClamps(string kind, int size)
    {
        var id = kind is "score" or "antlers-double" ? 1 : 0;
        var pages = (99 + size) / size;

        var first = await Service.RowsAsync(kind, id, 1, 2);
        var last = await Service.RowsAsync(kind, id, 999, 2);
        var below = await Service.RowsAsync(kind, id, -4, 2);

        Assert.Equal((size, pages), (first.Rows.Count, first.Pages));
        Assert.Equal((pages, 100 - (pages - 1) * size, 1), (last.Number, last.Rows.Count, below.Number));
        Assert.Equal(Enumerable.Range(1, size), first.Rows.Select(r => r.Rank));
    }

    [Fact]
    public async Task ThePlayersOwnPlaceShowsAfterTheTopWithTheRowsAroundItWhereTheyAreRanked()
    {
        var ranked = await Service.RowsAsync("hunterscore", 0, 1, 2);
        var unranked = await Service.RowsAsync("score", 2, 1, 2);

        Assert.Equal(200000, ranked.Around!.Single(r => r.Handle == "Hunter01").Rank);
        Assert.Equal(Enumerable.Range(199950, 101), ranked.Around!.Select(r => r.Rank));
        Assert.Empty(unranked.Around!);
    }

    [Theory]
    [InlineData("hunterscore", 0, 200000)]
    [InlineData("lanebandit", 0, 310)]
    [InlineData("bustthrough", 0, 96)]
    public async Task TheTwoGamesAndTheScoreBoardRankThePlayer(string kind, int id, int rank)
    {
        var mine = await Service.MyRankAsync(kind, id, 2);

        Assert.Equal(("Hunter01", rank), (mine!.Handle, mine.Rank));
    }

    [Fact]
    public async Task EveryFourthSpeciesBoardRanksThePlayerAndTheOthersShowNobody()
    {
        var ranked = await Service.MyRankAsync("score", 5, 2);
        var unranked = await Service.MyRankAsync("score", 6, 2);

        Assert.Equal("Hunter01", ranked!.Handle);
        Assert.InRange(ranked.Rank, 12, 41);
        Assert.Null(unranked);
    }

    [Fact]
    public async Task OnlyAnEndedSeasonHasAHallOfTheBestOfEachSpecies()
    {
        var hall = await Service.HallAsync(1);

        Assert.Empty(await Service.HallAsync(2));
        Assert.NotEmpty(hall);
        Assert.All(hall, h => Assert.True(h.Score!.Rank == 1 && h.Range!.Rank == 1));
        Assert.Equal(hall.Select(h => h.Species).Order(StringComparer.Ordinal), hall.Select(h => h.Species));
    }

    [Fact]
    public async Task TheSampleHuntingStatsNameTheSameReservesAndSpeciesWithAndWithoutTheFiguresOverTime()
    {
        var stats = await Service.HuntingAsync();
        var now = await Service.HuntingNowAsync();

        // the page finds an entry's totals by its name
        Assert.Equal(stats.Reserves.Select(r => r.Reserve), now!.Reserves.Select(r => r.Name));
        Assert.Equal(stats.Species.Select(s => s.Species), now.Species.Select(s => s.Name));
        Assert.All(stats.Events, b => Assert.True(b.End > b.Start));
    }
}
