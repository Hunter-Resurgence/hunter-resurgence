using System.Globalization;
using System.Reflection;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Ui;
using Resurgence.Ui.Components;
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

    static HuntingChange ChangeAt(int day, int hour) =>
        new(1, new(new DateTimeOffset(2026, 12, 1, hour, 0, 0, TimeSpan.Zero).AddDays(day), null, "payout", "A change", Id: 3));

    /// <summary>100 gm$ an hour before the eighth day, 500 on it, 200 after it; the sixteenth day is not over.</summary>
    static HuntingDay[] AroundAChange() =>
        [.. Enumerable.Range(0, 15).Select(i => Day(i, i < 7 ? 100 : i == 7 ? 500 : 200, 1)), Day(15, 200, 1) with { Partial = true }];

    [Fact]
    public void TheDayOfAChangeMadeDuringItCountsOnNeitherSide()
    {
        var days = AroundAChange();

        var midnight = HuntingFigures.Measure(ChangeAt(7, 0), default, days, HuntingFigure.GmHour);
        var evening = HuntingFigures.Measure(ChangeAt(7, 20), default, days, HuntingFigure.GmHour);
        var later = HuntingFigures.Measure(ChangeAt(8, 20), default, days, HuntingFigure.GmHour);

        Assert.Equal((100d, 1700d / 7, 0), (midnight.Before, midnight.After, midnight.Left));
        Assert.Equal((100d, 200d, 0), (evening.Before, evening.After, evening.Left));
        Assert.Equal(((double?)null, 1), (later.After, later.Left));  // midnight would have had its week
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(20, 1)]
    public void TheShadedWeeksOfTheChartLeaveOutTheDayOfAChangeMadeDuringIt(int hour, int daysBetween)
    {
        var days = AroundAChange();
        var measure = HuntingFigures.Measure(ChangeAt(7, hour), default, days, HuntingFigure.GmHour);
        var cut = Render<HuntingChart>(p => p.Add(c => c.Days, days).Add(c => c.Changes, [measure.Change]).Add(c => c.Compare, measure));
        double At(string week, string name) => double.Parse(cut.Find($"rect.{week}").GetAttribute(name)!, CultureInfo.InvariantCulture);

        var day = At("after", "width") / 7;

        Assert.InRange(At("after", "x") - At("before", "x") - At("before", "width") - daysBetween * day, -.5, .5);
    }

    /// <summary>The sample, its totals counting a species' hours otherwise than its days do, as `/stats/hunting` does.</summary>
    public class OtherTotals : DispatchProxy
    {
        static readonly Resurgence.Services.Mocks.MockLeaderboardsService Sample = new("stats:");

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var answer = method!.Invoke(Sample, args);
            return answer is Task<HuntingStats> totals ? Task.FromResult(totals.Result with { Species = [.. totals.Result.Species.Select(s => s with { ComparableGmPerHour = 1 })] }) : answer;
        }
    }

    [Fact]
    public void ASpeciesSinceTheOpeningShowsTheFiguresOfItsDaysNotTheTotals()
    {
        Services.AddSingleton(DispatchProxy.Create<ILeaderboardsService, OtherTotals>());
        var cut = Open("/statistics?at=s47");

        cut.WaitForAssertion(() => Assert.Equal("620", cut.Find(".detail .facts dd").TextContent));  // the Magpie Goose's
        Click(cut, ".more .tools .seg button:nth-child(2)");
        Assert.Equal("620", cut.Find(".more table.all tbody tr td").TextContent);
    }

    [Theory]
    [InlineData(null, "5")]
    [InlineData("stats:young", "1")]  // without the older markers
    public void ALinkToAChangeOpensItWhereOlderMarkersNumberItOtherwise(string? mock, string number)
    {
        Services.AddSingleton<ILeaderboardsService>(new Resurgence.Services.Mocks.MockLeaderboardsService(mock));
        var cut = Open("/statistics?at=all&change=16");

        cut.WaitForAssertion(() => Assert.Equal((number, "More moose at Whiterime Ridge"), (cut.Find(".cmp h3 .cn").TextContent, cut.Find(".cmp h3 .cn + span").TextContent)));
    }

    [Fact]
    public void AnUnknownChangeShowsTheNormalPageAndAChosenOneGoesIntoTheAddressByItsId()
    {
        var cut = Open("/statistics?change=5");  // a number on the page, no marker's id

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".detail .changes .cbtn")));
        Assert.Empty(cut.FindAll(".cmp"));
        Assert.Equal("list", cut.Find(".stats").GetAttribute("data-view"));

        Click(cut, ".detail .changes .cbtn");  // the newest change is listed first

        Assert.EndsWith("&change=19", Services.GetRequiredService<NavigationManager>().Uri);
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
        Assert.Equal("/statistics?at=all&change=16", cut.Find(".latest a").GetAttribute("href"));  // the newest one, a day old, has no week after it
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
    [InlineData("stats:hidden", "/statistics?at=r4&change=16")]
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
