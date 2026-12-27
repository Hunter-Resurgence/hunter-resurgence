using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Ui;
using Resurgence.Ui.Modals;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

public sealed class GameManagementPageTests : UiContext
{
    sealed class Fake(FeederList feeders, bool refuse = false, string firstName = "Made-up Lodge") : IGameManagementService
    {
        public readonly List<(string Name, bool Locked)> Saved = [];
        public readonly List<(string Id, string Currency, int Max, int? Cost)> Refills = [];
        public Task<IReadOnlyList<LodgeRow>>? SlowLodges;  // set: the lodges answer when the test says
        public Task<IReadOnlyList<LodgeRow>> LodgesAsync() => SlowLodges ?? Task.FromResult<IReadOnlyList<LodgeRow>>([new("1", firstName, false, "Cabin"), new("2", "Made-up Hideaway", true, null)]);
        public Task<Result> SaveLodgeAsync(LodgeRow lodge, string name, bool locked) { Saved.Add((name, locked)); return Task.FromResult(Result.Success); }
        public FeederList Sent = feeders;  // what the next read answers
        public int Reads;
        public Task<FeederList> FeedersAsync() { Reads++; return Task.FromResult(Sent); }
        public Task<Result<RefillReply>> RefillAsync(string id, string currency, int maxAmount, int? baitCost = null, int? price = null) { Refills.Add((id, currency, maxAmount, baitCost)); return Task.FromResult(refuse ? Result<RefillReply>.Fail("GM.RefillFailed") : Result<RefillReply>.Success(new(true, 0, 0, maxAmount, null))); }
    }

    static FeederRow Feeder(string id, int amount, int owned) => new(id, 1, "Made-up Feeder " + id, 1, "Made-up Reserve", 1.5, 2, amount, 50, "active", null, null, owned, "Made-up Bait", 50, new(30, 510));

    [Fact]
    public void LodgesAreListedAndRenameAndLockCallTheService()
    {
        var fake = new Fake(new([], 0, new(1, 2)));
        Services.AddSingleton<IGameManagementService>(fake);
        var cut = Render<GameManagement>();

        Assert.Equal(["Made-up Lodge", "Made-up Hideaway"], cut.FindAll("li.lodge span.name").Select(n => n.TextContent));
        cut.FindAll("button.lock")[0].Click();
        Assert.Equal([("Made-up Lodge", true)], fake.Saved);

        cut.FindAll("button.rename")[0].Click();
        cut.Find("input.name").Input("New name");
        cut.Find("input.name").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Enter" });
        Assert.Equal(("New name", false), fake.Saved[^1]);
    }

    [Fact]
    public void OnlyAFullFeederCannotBeRefilledAndAMissingBaitIsBoughtWithTheRefill()
    {
        var fake = new Fake(new([Feeder("a", 50, 10), Feeder("b", 10, 0), Feeder("c", 10, 5), Feeder("d", 10, 40)], 2, new(1, 2)));
        Services.AddSingleton<IGameManagementService>(fake);
        var cut = Render<GameManagement>(p => p.Add(g => g.Tab, "bait-sites"));

        var buttons = cut.FindAll("button.refill");
        Assert.Equal([true, false, false, false], buttons.Select(b => b.HasAttribute("disabled")));
        // 40 are missing for b (none owned) and 35 for c (5 owned): one whole stack of 50 either way; d has enough
        Assert.Equal(["Refill", "Refill +40 (buy 50 Made-up Bait for 510 gm$)", "Refill +40 (buy 50 Made-up Bait for 510 gm$)", "Refill"], buttons.Select(b => b.TextContent));
        buttons[1].Click();
        cut.FindAll("button.refill")[3].Click();
        Assert.Equal([("b", "pack", 50, 510), ("d", "pack", 50, null)], fake.Refills);
    }

    [Fact]
    public void AHalfUsedFeederCanBeRefilledAndTheButtonNamesOnlyTheBaitThatGoesIn()
    {
        var fake = new Fake(new([Feeder("a", 25, 30), Feeder("b", 25, 0), Feeder("c", 25, 10)], 1, new(1, 2)));
        Services.AddSingleton<IGameManagementService>(fake);
        var cut = Render<GameManagement>(p => p.Add(g => g.Tab, "bait-sites"));

        var buttons = cut.FindAll("button.refill");
        Assert.Equal([false, false, false], buttons.Select(b => b.HasAttribute("disabled")));
        // a owns enough (25 needed, 30 owned): nothing is bought; b and c lack bait: one 50-unit stack, but only the 25 that are needed go in
        Assert.Equal(["Refill", "Refill +25 (buy 50 Made-up Bait for 510 gm$)", "Refill +25 (buy 50 Made-up Bait for 510 gm$)"], buttons.Select(b => b.TextContent));
        buttons[1].Click();
        Assert.Equal([("b", "pack", 50, 510)], fake.Refills);
    }

    [Fact]
    public async Task EveryRefillButtonIsOffWhileARefillRunsAndASecondClickSendsNothing()
    {
        var gate = new TaskCompletionSource<Result<RefillReply>>();
        var seen = new List<string>();
        Services.AddSingleton<IGameManagementService>(new Slow(new([Feeder("a", 10, 5), Feeder("b", 10, 5)], 1, new(1, 2)), gate.Task, seen));
        var cut = Render<GameManagement>(p => p.Add(g => g.Tab, "bait-sites"));

        var click = cut.InvokeAsync(() => cut.FindAll("button.refill")[0].Click());
        Assert.Equal([true, true], cut.FindAll("button.refill").Select(b => b.HasAttribute("disabled")));
        Assert.Empty(cut.FindAll("p.reason"));  // running is not "at the limit"
        cut.FindAll("button.refill")[0].Click();
        Assert.Equal(["a"], seen);
        gate.SetResult(Result<RefillReply>.Success(new(true, 0, 0, 50, null)));
        await click;
        cut.WaitForAssertion(() => Assert.Equal([false, false], cut.FindAll("button.refill").Select(b => b.HasAttribute("disabled"))));
    }

    sealed class Slow(FeederList feeders, Task<Result<RefillReply>> reply, List<string> seen) : IGameManagementService
    {
        public Task<IReadOnlyList<LodgeRow>> LodgesAsync() => Task.FromResult<IReadOnlyList<LodgeRow>>([]);
        public Task<Result> SaveLodgeAsync(LodgeRow lodge, string name, bool locked) => Task.FromResult(Result.Success);
        public Task<FeederList> FeedersAsync() => Task.FromResult(feeders);
        public Task<Result<RefillReply>> RefillAsync(string id, string currency, int maxAmount, int? baitCost = null, int? price = null) { seen.Add(id); return reply; }
    }

    [Fact]
    public void AFeederAtTheLimitSaysWhyItsButtonIsOffAndOneWithRoomSaysNothing()
    {
        Services.AddSingleton<IGameManagementService>(new Fake(new([Feeder("a", 30, 10), Feeder("b", 10, 5), Feeder("c", 50, 0)], 1, new(1, 2))));
        var cut = Render<GameManagement>(p => p.Add(g => g.Tab, "bait-sites"));
        cut.Find("h4.bar input[type=number]").Change("30");

        var cards = cut.FindAll("article.feeder");
        Assert.Equal("Already holds 30; raise \"Fill feeder up to\".", cards[0].QuerySelector("p.reason")!.TextContent);
        Assert.Null(cards[1].QuerySelector("p.reason"));
        Assert.Null(cards[2].QuerySelector("p.reason"));  // a full feeder cannot be raised
    }

    [Fact]
    public void AnInactiveFeederWithBaitSaysWhenItTurnsActive()
    {
        var at = new DateTimeOffset(2030, 5, 1, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        Services.AddSingleton<IGameManagementService>(new Fake(new([Feeder("a", 20, 0) with { Status = "inactive", ActiveAt = at }, Feeder("b", 0, 0) with { Status = "inactive" }, Feeder("c", 20, 0)], 0, new(1, 2))));
        var cut = Render<GameManagement>(p => p.Add(g => g.Tab, "bait-sites"));

        var bars = cut.FindAll("article.feeder").Select(a => a.QuerySelector(".status")!.TextContent).ToArray();
        Assert.StartsWith("Active from ", bars[0]);
        Assert.Contains("2030", bars[0]);
        Assert.Equal(["Inactive", "Active"], bars[1..]);
    }

    [Fact]
    public void AFeederInPenaltySaysWhenThePenaltyEnds()
    {
        var until = new DateTimeOffset(2030, 5, 1, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        Services.AddSingleton<IGameManagementService>(new Fake(new([Feeder("a", 20, 0) with { Status = "penalty", PenaltyUntil = until }, Feeder("b", 20, 0) with { Status = "penalty" }, Feeder("c", 20, 0) with { PenaltyUntil = until }], 0, new(1, 2))));
        var cut = Render<GameManagement>(p => p.Add(g => g.Tab, "bait-sites"));

        var bars = cut.FindAll("article.feeder").Select(a => a.QuerySelector(".status")!.TextContent).ToArray();
        Assert.StartsWith("Penalty until ", bars[0]);
        Assert.Contains("2030", bars[0]);
        Assert.Equal(["Penalty", "Active"], bars[1..]);  // an older server sends no time
    }

    static readonly DateTimeOffset Noon = new(2030, 5, 1, 12, 0, 0, TimeSpan.Zero);

    static FeederRow InPenalty(long until) => Feeder("a", 20, 0) with { Status = "penalty", PenaltyUntil = until };

    (IRenderedComponent<GameManagement> Cut, Fake Service, Moving Clock) At(FeederRow feeder)
    {
        var (fake, clock) = (new Fake(new([feeder], 0, new(1, 2))), new Moving(Noon));
        Services.AddSingleton<IGameManagementService>(fake);
        return (Render<GameManagement>(p => p.Add(g => g.Tab, "bait-sites").Add(g => g.Clock, clock)), fake, clock);
    }

    static string Bar(IRenderedComponent<GameManagement> cut) => cut.Find("article.feeder .status").TextContent;

    static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    static readonly FeederList Over = new([Feeder("a", 20, 0)], 0, new(1, 2));  // what the server says once the penalty is over

    [Fact]
    public void WhenTheShownEndHasPassedTheNextTickReadsTheList()
    {
        var (cut, fake, clock) = At(InPenalty(Noon.ToUnixTimeSeconds() + 1));
        Assert.Contains("12:01", Bar(cut));  // rounded up: never before the real end
        fake.Sent = Over;

        clock.Advance(Minute);

        cut.WaitForAssertion(() => Assert.Equal("Active", Bar(cut)));
        Assert.Equal(2, fake.Reads);
    }

    [Theory]
    [InlineData(false)]  // the server's clock is behind: it still says penalty
    [InlineData(true)]  // the read failed: an empty list
    public void AReadThatBringsNoNewStatusIsRepeatedAtTheNextTick(bool failed)
    {
        var (cut, fake, clock) = At(InPenalty(Noon.ToUnixTimeSeconds() - 60));
        if (failed) fake.Sent = new([], 0, new(0, 0));

        clock.Advance(Minute);
        cut.WaitForAssertion(() => Assert.Equal(2, fake.Reads));
        Assert.Equal("Penalty", Bar(cut));
        fake.Sent = Over;
        clock.Advance(Minute);

        cut.WaitForAssertion(() => Assert.Equal("Active", Bar(cut)));
        Assert.Equal(3, fake.Reads);
    }

    [Fact]
    public async Task NothingIsReadWhileNoEndHasPassed()
    {
        var (_, fake, clock) = At(InPenalty(Noon.ToUnixTimeSeconds() + 1800));

        clock.Advance(Minute);
        await Task.Delay(300, Xunit.TestContext.Current.CancellationToken);  // the page's tick runs after Advance returns

        Assert.Equal(1, fake.Reads);
    }

    [Fact]
    public async Task APageThatWasLeftReadsNothingMore()
    {
        var (_, fake, clock) = At(InPenalty(Noon.ToUnixTimeSeconds() - 60));

        await DisposeComponentsAsync();
        clock.Advance(Minute);
        await Task.Delay(300, Xunit.TestContext.Current.CancellationToken);  // the page's tick would run after Advance returns

        Assert.Equal(1, fake.Reads);
    }

    [Fact]
    public async Task BaitSitesClickedWhileTheLodgesLoadIsReadOnceATick()
    {
        var lodges = new TaskCompletionSource<IReadOnlyList<LodgeRow>>();
        var (fake, clock) = (new Fake(new([InPenalty(Noon.ToUnixTimeSeconds() - 60)], 0, new(1, 2))) { SlowLodges = lodges.Task }, new Moving(Noon));
        Services.AddSingleton<IGameManagementService>(fake);
        var cut = Render<GameManagement>(p => p.Add(g => g.Clock, clock));
        cut.Render(p => p.Add(g => g.Tab, "bait-sites"));
        await cut.InvokeAsync(() => lodges.SetResult([]));

        clock.Advance(Minute);
        await Task.Delay(300, Xunit.TestContext.Current.CancellationToken);
        Assert.Equal(2, fake.Reads);
        await DisposeComponentsAsync();
        clock.Advance(Minute);
        await Task.Delay(300, Xunit.TestContext.Current.CancellationToken);

        Assert.Equal(2, fake.Reads);
    }

    /// <summary>A clock that moves, and fires its timers, when the test says.</summary>
    sealed class Moving(DateTimeOffset now) : TimeProvider
    {
        readonly List<Due> timers = [];
        public override DateTimeOffset GetUtcNow() => now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Due(this, () => callback(state)) { At = now + dueTime, Period = period };
            timers.Add(timer);
            return timer;
        }
        public void Advance(TimeSpan by)
        {
            now += by;
            foreach (var timer in timers.Where(t => t.At <= now).ToList())
            {
                if (timer.Period > TimeSpan.Zero) timer.At = now + timer.Period; else timers.Remove(timer);
                timer.Fire();
            }
        }
        sealed class Due(Moving clock, Action fire) : ITimer
        {
            public DateTimeOffset At;
            public TimeSpan Period;
            public Action Fire => fire;
            public bool Change(TimeSpan dueTime, TimeSpan period) { At = clock.GetUtcNow() + dueTime; return true; }
            public void Dispose() => clock.timers.Remove(this);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    [Fact]
    public void ABaitThatIsNotSoldInTheCurrencyKeepsItsButtonOff()
    {
        Services.AddSingleton<IGameManagementService>(new Fake(new([Feeder("b", 10, 0) with { BaitPrice = new(30, 0) }], 0, new(1, 2))));
        var cut = Render<GameManagement>(p => p.Add(g => g.Tab, "bait-sites"));

        Assert.False(cut.Find("button.em").HasAttribute("disabled"));
        Assert.True(cut.Find("button.gm").HasAttribute("disabled"));
        Assert.Equal("Refill for 1 em$ +40 (buy 50 Made-up Bait for 30 em$)", cut.Find("button.em").TextContent);
    }

    [Fact]
    public void WithoutAPackTheRefillIsPaidInEmOrGm()
    {
        var fake = new Fake(new([Feeder("c", 10, 5)], 0, new(1, 2)));
        Services.AddSingleton<IGameManagementService>(fake);
        var cut = Render<GameManagement>(p => p.Add(g => g.Tab, "bait-sites"));

        Assert.Contains("1 em$", cut.Find("button.em").TextContent);
        cut.Find("button.gm").Click();
        Assert.Equal([("c", "gm", 50, 510)], fake.Refills);
    }

    [Fact]
    public void ARefusedRefillShowsTheErrorInline()
    {
        Services.AddSingleton<IGameManagementService>(new Fake(new([Feeder("c", 10, 5)], 1, new(1, 2)), refuse: true));
        var cut = Render<GameManagement>(p => p.Add(g => g.Tab, "bait-sites"));
        Assert.Empty(cut.FindAll("p.error"));

        cut.Find("button.refill").Click();

        Assert.Equal("The feeder could not be refilled. Try again.", cut.Find("p.error").TextContent);
    }

    [Fact]
    public void ThePriceButtonsAreDisabledWhileThePriceIsZero()
    {
        Services.AddSingleton<IGameManagementService>(new Fake(new([Feeder("c", 10, 5)], 0, new(0, 2))));
        var cut = Render<GameManagement>(p => p.Add(g => g.Tab, "bait-sites"));

        Assert.True(cut.Find("button.em").HasAttribute("disabled"));
        Assert.False(cut.Find("button.gm").HasAttribute("disabled"));
    }

    [Fact]
    public void LockingWorksWhateverTheName()
    {
        var fake = new Fake(new([], 0, new(1, 2)), firstName: "");
        Services.AddSingleton<IGameManagementService>(fake);
        var cut = Render<GameManagement>();
        cut.FindAll("button.lock")[0].Click();
        Assert.Equal([("", true)], fake.Saved);  // the blank name is sent back as it is
    }

    [Fact]
    public void FeedersAreGroupedByTypeWithTheirPictureReserveCoordinatesBaitAndStatus()
    {
        var fake = new Fake(new([Feeder("a", 16, 10), Feeder("b", 10, 5) with { ItemId = 2, Name = "Made-up Other", Status = "penalty" }], 0, new(1, 2)));
        Services.AddSingleton<IGameManagementService>(fake);
        var cut = Render<GameManagement>(p => p.Add(g => g.Tab, "bait-sites"));

        Assert.Equal(["Made-up Feeder a", "Made-up Other"], cut.FindAll(".kind h5").Select(h => h.TextContent));
        var card = cut.FindAll("article.feeder")[0];
        Assert.Contains("item-1", card.InnerHtml);
        Assert.Equal(["Made-up Reserve", "x: 1.5", "y: 2"], card.QuerySelectorAll(".where > *").Select(e => e.TextContent));
        Assert.Equal(["Bait", "Status"], card.QuerySelectorAll("dt").Select(e => e.TextContent));
        Assert.Equal("16/50", card.QuerySelector(".num")!.TextContent);
        Assert.Equal("Active", card.QuerySelector(".status.active")!.TextContent);
        Assert.Equal("Penalty", cut.FindAll("article.feeder")[1].QuerySelector(".status.penalty")!.TextContent);
        Assert.Single(cut.FindAll("h4.bar input[type=number]"));
    }

    [Fact]
    public void EachFeederHasItsReservesMapWithItselfMarkedAndTheMapOpensBig()
    {
        var fake = new Fake(new([Feeder("a", 16, 10) with { X = -14500, Y = 3932 }, Feeder("b", 16, 10) with { X = -10732, Y = 7700 },
                                 Feeder("c", 16, 10) with { Reserve = 99 },
                                 Feeder("d", 16, 10) with { X = 0, Y = 0 }], 0, new(1, 2)));
        Services.AddSingleton<IGameManagementService>(fake);
        var cut = Render<GameManagement>(p => p.Add(g => g.Tab, "bait-sites"));

        // the reserve without a box and the feeder without a position (0, 0) have no map and no dot; both maps of reserve 1 show both feeders, each card marks its own
        var maps = cut.FindAll(".spot");
        Assert.Equal(2, maps.Count);
        Assert.Equal(["left:25%;top:25%", "left:75%;top:75%"], maps.Select(m => m.QuerySelector(".dot.selected")!.GetAttribute("style")));
        Assert.All(maps, m => Assert.Equal(2, m.QuerySelectorAll(".dot").Length));

        cut.InvokeAsync(() => cut.FindAll(".spot button")[1].Click()).GetAwaiter().GetResult();
        var modal = Services.GetRequiredService<ModalService>();
        Assert.Equal(typeof(FeederMapModal), modal.Type);
        var big = Render<FeederMapModal>(p =>
        {
            foreach (var (name, value) in modal.Parameters!) p.TryAdd(name, value);
        });
        Assert.Equal("left:75%;top:75%", big.Find(".dot.selected").GetAttribute("style"));
        Assert.Equal(2, big.FindAll(".dot").Count);
        Assert.Equal("2", big.Find(".map").GetAttribute("data-s"));  // the other one is half a reserve away
    }

    // on reserve 1 (7536 m wide) a neighbour 30 m away is 20 px off on a 660 px map at 7.61 times, one 100 m away at 2.28; it opens no nearer than 8 times; one at the same place does not count
    [Theory]
    [InlineData(30, 7.61)]
    [InlineData(100, 2.28)]
    [InlineData(1, 8)]
    public void TheBigMapOpensZoomedUntilTheNearestFeederStandsApart(double metres, double scale)
    {
        var (x, y) = WorldMap.OnReserve(1, -14500, 3932)!.Value;
        var (x2, _) = WorldMap.OnReserve(1, -14500 + metres, 3932)!.Value;
        var big = Render<FeederMapModal>(p => p.Add(m => m.Title, "Made-up Reserve").Add(m => m.Reserve, 1).Add(m => m.Selected, 0)
            .Add(m => m.Markers, [new(0, MarkerKind.Feeder, "a", x, y), new(1, MarkerKind.Feeder, "b", x, y), new(2, MarkerKind.Feeder, "c", x2, y)]));
        Assert.Equal(scale, double.Parse(big.Find(".map").GetAttribute("data-s")!, System.Globalization.CultureInfo.InvariantCulture), 2);
    }

    [Fact]
    public void TheMockShowsBothTabsWithTheirEmptyTextsAbsent()
    {
        Assert.Equal(2, Render<GameManagement>().FindAll("li.lodge").Count);
        Assert.Equal(4, Render<GameManagement>(p => p.Add(g => g.Tab, "bait-sites")).FindAll("article.feeder").Count);
    }
}
