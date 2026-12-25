using System.Globalization;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Ui;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

/// <summary>The hunting statistics page: the figures of a comparison, the floor's gaps, and what the page shows of the sample figures.</summary>
public sealed class StatisticsPageTests : UiContext
{
    static HuntingDay Day(int i, double gm, double hours) => new(new DateOnly(2026, 12, 1).AddDays(i), false, false, hours, 9, Base: gm, BasePerHour: gm / hours);

    static HuntingDay[] Week() => [Day(0, 1000, 1), .. Enumerable.Range(1, 6).Select(i => Day(i, 600, 6))];

    [Fact]
    public void AWeeksAverageIsWeightedByTheHoursOfItsDays() =>
        Assert.Equal(4600d / 37, HuntingFigures.Average(Week(), HuntingFigure.GmHour)!.Value, 6);  // not the mean of the seven rates, 228.6

    [Fact]
    public void AWeekWithAHiddenOrAnUnfinishedDayHasNoAverage()
    {
        var hidden = Week();
        hidden[3] = new(hidden[3].Day, true, false);
        var partial = Week();
        partial[6] = partial[6] with { Partial = true };

        Assert.Null(HuntingFigures.Average(hidden, HuntingFigure.GmHour));
        Assert.Null(HuntingFigures.Average(partial, HuntingFigure.GmHour));
    }

    [Fact]
    public void TheLineIsCutAtAGapAndALoneDayIsADot()
    {
        double?[] values = [1, 2, null, 3, null, 4, 5];

        Assert.Equal("M0 1L1 2M3 3h0M5 4L6 5", HuntingFigures.Path(values.Length, i => values[i], i => i, v => v));
    }

    IRenderedComponent<Statistics> Open(string address)
    {
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo("en-US", useUserOverride: false);
        Services.GetRequiredService<NavigationManager>().NavigateTo(address);
        return Render<Statistics>();
    }

    [Fact]
    public void TheLineUnderTheHeadingNamesTheNewestChangeWithBothWeeksAndOpensIt()
    {
        var cut = Open("/statistics");

        cut.WaitForAssertion(() => Assert.StartsWith("Latest result: More moose at Whiterime Ridge. ", cut.Find(".latest").TextContent));
        Assert.Equal("/statistics?at=all&change=5", cut.Find(".latest a").GetAttribute("href"));  // the newest one, a day old, has no week after it
    }

    [Fact]
    public void ASearchWithoutAResultOffersAllSpecies()
    {
        var cut = Open("/statistics?at=s8");  // a species entry lists the species

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".list .find")));
        Input(cut, ".list .find", "no such animal");

        Assert.Empty(cut.FindAll(".list .rows li"));
        Click(cut, ".list .none button");
        Assert.NotEmpty(cut.FindAll(".list .rows li"));
    }

    [Fact]
    public void AnOlderMockServerShowsTheTotalsSinceItOpened()
    {
        Services.AddSingleton<ILeaderboardsService>(new Resurgence.Services.Mocks.MockLeaderboardsService("stats:old"));
        var cut = Open("/statistics");

        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".hunting table").Count));
        Assert.Empty(cut.FindAll(".detail"));
    }

    [Theory]
    [InlineData("stats:young", "/statistics")]
    [InlineData("stats:hidden", "/statistics?at=r4&change=5")]
    [InlineData(null, "/statistics?at=s47&with=2")]
    public void EveryStateOfTheSampleRenders(string? mock, string address)
    {
        Services.AddSingleton<ILeaderboardsService>(new Resurgence.Services.Mocks.MockLeaderboardsService(mock));
        var cut = Open(address);

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".detail")));
        cut.InvokeAsync(() => cut.Find(".detail details").TriggerEvent("ontoggle", EventArgs.Empty)).GetAwaiter().GetResult();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".detail table.cards tbody tr")));
    }
}
