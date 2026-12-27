using System.Globalization;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Ui;
using Resurgence.Ui.Components;

namespace Resurgence.Tests.WebTests;

public sealed class MapPlaceholderTests : UiContext
{
    static readonly MapMarker[] Markers =
    [
        new(1, MarkerKind.Lodge, "Lodge 1", 10.25, 79.5), new(2, MarkerKind.Tower, "Tower 1", 50, 20), new(3, MarkerKind.Interest, "Old Mill", 90, 20), new(4, MarkerKind.Lodge, "Lodge 2", 30, 30),
    ];

    // each marker kind draws the slot marker-<kind>, the selected one marker-<kind>-active when there is such a picture; a kind without a picture is its icon, listed as missing
    [Fact]
    public void EachMarkerDrawsTheSlotOfItsKindAndAKindWithoutPictureIsItsIcon()
    {
        var images = new AssetImages(new Dictionary<string, string> { ["marker-lodge.png"] = "1", ["marker-lodge-active.png"] = "1", ["marker-tower.png"] = "1" });
        Services.AddSingleton(images);
        var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers, Markers).Add(m => m.Selected, 4).Add(m => m.Reserve, 5));

        Assert.Equal(["marker-lodge", "marker-tower", "marker-lodge-active"], cut.FindAll("button.marker img").Select(i => i.GetAttribute("alt")));
        Assert.Empty(cut.Find("button.k-interest").QuerySelectorAll("img"));
        Assert.Contains("marker-interest", images.Missing.Keys);
        Assert.DoesNotContain("marker-tower", images.Missing.Keys);
    }

    // every kind of the player's placed items has a slot of its own: a tripod and a tower are not the stand's picture
    [Fact]
    public void EveryPlacedKindDrawsItsOwnSlot()
    {
        var kinds = new[] { MarkerKind.Tent, MarkerKind.TreeStand, MarkerKind.Tripod, MarkerKind.DeployableTower, MarkerKind.GroundBlind, MarkerKind.WaterfowlBlind, MarkerKind.Climbing, MarkerKind.Caller, MarkerKind.Bait, MarkerKind.Feeder, MarkerKind.Decoy };
        Services.AddSingleton(new AssetImages(kinds.ToDictionary(k => $"marker-{k.ToString().ToLowerInvariant()}.png", _ => "1")));
        var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers, kinds.Select((k, i) => new MapMarker(-i, k, k.ToString(), 10 + i, 10)).ToArray()).Add(m => m.Reserve, 5));

        Assert.Equal(["marker-tent", "marker-treestand", "marker-tripod", "marker-deployabletower", "marker-groundblind", "marker-waterfowlblind", "marker-climbing", "marker-caller", "marker-bait", "marker-feeder", "marker-decoy"],
            cut.FindAll("button.marker img").Select(i => i.GetAttribute("alt")));
    }

    [Fact]
    public void ADecoyWithoutAPictureIsItsIconAndTheSlotIsListedAsMissing()
    {
        var images = new AssetImages(new Dictionary<string, string>());
        Services.AddSingleton(images);
        var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers, [new MapMarker(-1, MarkerKind.Decoy, "Test Decoy", 10, 10)]).Add(m => m.Reserve, 5));

        Assert.Contains("#dove", cut.Find("button.k-decoy use").GetAttribute("href"));
        Assert.Contains("marker-decoy", images.Missing.Keys);
    }

    // #2548: each kind of decoy has its own picture, the selected one its red row
    [Theory]
    [InlineData("duck")]
    [InlineData("goose")]
    [InlineData("turkey")]
    [InlineData("motion-1")]
    [InlineData("motion-2")]
    public void ADecoyOfAKnownKindDrawsItsOwnSlotNormalAndActive(string kind)
    {
        Services.AddSingleton(new AssetImages(new[] { "marker-decoy", $"marker-decoy-{kind}", $"marker-decoy-{kind}-active" }.ToDictionary(k => k + ".png", _ => "1")));
        var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers, [new MapMarker(-1, MarkerKind.Decoy, "Test Decoy", 10, 10, Variant: kind), new MapMarker(-2, MarkerKind.Decoy, "Test Decoy", 20, 10, Variant: kind)])
            .Add(m => m.Selected, -2).Add(m => m.Reserve, 5));

        Assert.Equal([$"marker-decoy-{kind}", $"marker-decoy-{kind}-active"], cut.FindAll("button.marker img").Select(i => i.GetAttribute("alt")));
    }

    // a decoy of no known kind, or whose kind has no picture, is the picture of all decoys (and with none, the icon: below)
    [Theory]
    [InlineData(null)]
    [InlineData("turkey")]
    public void ADecoyWithoutAPictureOfItsKindDrawsTheDecoySlot(string? kind)
    {
        var images = new AssetImages(new Dictionary<string, string> { ["marker-decoy.png"] = "1" });
        Services.AddSingleton(images);
        var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers, [new MapMarker(-1, MarkerKind.Decoy, "Test Decoy", 10, 10, Variant: kind)]).Add(m => m.Selected, -1).Add(m => m.Reserve, 5));

        Assert.Equal("marker-decoy", cut.Find("button.k-decoy img").GetAttribute("alt"));
        Assert.Equal(kind is null ? [] : ["marker-decoy-turkey"], images.Missing.Keys.Where(k => k.StartsWith("marker-", StringComparison.Ordinal)));
    }

    [Fact]
    public void ASpreadHasThePictureOfItsMostFrequentKindAndOfTheFirstKindAmongEquals()
    {
        static string? Of(params string?[] kinds) =>
            Assert.Single(MapPlaceholder.Spreads(2, [.. kinds.Select((k, i) => Decoy(-1 - i, i) with { Variant = k })])).Variant;

        Assert.Equal("motion-1", Of("duck", "motion-1", "motion-1"));
        Assert.Equal("goose", Of("motion-2", "turkey", "goose", "goose", "turkey"));  // two geese, two turkeys
        Assert.Equal("turkey", Of(null, null, "turkey"));
        Assert.Null(Of(null, null));
    }

    // #2610: an item with a variant and no picture of it shows the picture of its kind, as before; with none either, the icon
    [Theory]
    [InlineData("marker-tent-heated", "marker-tent", "marker-tent-heated")]
    [InlineData("marker-tent", null, "marker-tent")]
    [InlineData(null, null, null)]
    public void AVariantFallsBackToThePictureOfItsKindThenToTheIcon(string? first, string? second, string? shown)
    {
        Services.AddSingleton(new AssetImages(new[] { first, second }.OfType<string>().ToDictionary(k => k + ".png", _ => "1")));
        var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers, [new MapMarker(-1, MarkerKind.Tent, "Test Tent", 10, 10, Variant: "heated")]).Add(m => m.Reserve, 5));

        Assert.Equal(shown, cut.FindAll("button.k-tent img").SingleOrDefault()?.GetAttribute("alt"));
        if (shown is null) Assert.NotEmpty(cut.FindAll("button.k-tent svg"));
    }

    // #2610: flags, targets and mats are drawn first, so that nothing is under them, and none of them is a start
    [Fact]
    public void TheSmallThingsAreDrawnUnderTheOthersAndAreNoStarts()
    {
        var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers,
            [new MapMarker(1, MarkerKind.Lodge, "Lodge", 10, 10), new(-2, MarkerKind.Tent, "Tent", 10, 10), new(-3, MarkerKind.Flag, "Flag", 10, 10, Variant: "red"),
             new(-4, MarkerKind.Target, "Target", 10, 10), new(-5, MarkerKind.ShootingMat, "Mat", 10, 10), new(-6, MarkerKind.TripodRest, "Rest", 10, 10),
             new(7, MarkerKind.PowerLine, "Line", 10, 10), new(8, MarkerKind.WindTurbine, "Turbine", 10, 10)]));

        Assert.Equal(["Flag", "Target", "Mat", "Rest", "Line", "Turbine", "Lodge", "Tent"], cut.FindAll("button.marker").Select(b => b.GetAttribute("aria-label")));
        Assert.Equal(["Lodge", "Tent"], cut.FindAll("button.marker:not([disabled])").Select(b => b.GetAttribute("aria-label")));
    }

    /// <summary>A clock the test moves, with the one timer the map waits on.</summary>
    internal sealed class Hand : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public TimeSpan? Wait;
        TimerCallback? callback;
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            (this.callback, Wait) = (callback, dueTime);
            return System.CreateTimer(_ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        public void Ring() { Now += Wait!.Value; callback!(null); }
    }

    // #2610: the time of a tower runs out while the page is open: a tower that was being built is a plain tower then, one that was being taken down is gone
    [Fact]
    public void ATowerChangesWhenItsTimeRunsOutWhileTheMapIsOpen()
    {
        Services.AddSingleton(new AssetImages(new[] { "marker-deployabletower", "marker-deployabletower-building", "marker-deployabletower-removing" }.ToDictionary(k => k + ".png", _ => "1")));
        var time = new Hand();
        var changed = 0;
        var cut = Render<MapPlaceholder>(p => p.Add(m => m.Clock, time).Add(m => m.Changed, () => changed++).Add(m => m.Reserve, 5).Add(m => m.Markers,
            [new MapMarker(-1, MarkerKind.DeployableTower, "Built", 10, 10, Variant: "building", Until: time.Now.AddMinutes(1)),
             new(-2, MarkerKind.DeployableTower, "Removed", 20, 10, Variant: "removing", Until: time.Now.AddMinutes(2))]));
        IEnumerable<string> Shown() => cut.FindAll("button.marker").Select(b => $"{b.GetAttribute("aria-label")} {b.QuerySelector("img")!.GetAttribute("alt")}");

        Assert.Equal(["Built marker-deployabletower-building", "Removed marker-deployabletower-removing"], Shown());
        Assert.Equal(TimeSpan.FromMinutes(1), time.Wait);
        time.Ring();
        cut.WaitForAssertion(() => Assert.Equal(["Built marker-deployabletower", "Removed marker-deployabletower-removing"], Shown()));
        cut.WaitForAssertion(() => Assert.Equal(1, changed));
        time.Ring();
        cut.WaitForAssertion(() => Assert.Equal(["Built marker-deployabletower"], Shown()));
    }

    // #1925: a spread of decoys is one marker. Reserve 2's picture is 5076 m a side, so a metre is 100/5076 percent of it
    static MapMarker Decoy(int id, double metresEast, string name = "Test Decoy") => new(id, MarkerKind.Decoy, name, 50 + metresEast / 5076 * 100, 50);

    static IEnumerable<string> Spread(params MapMarker[] markers) =>
        MapPlaceholder.Spreads(2, markers).Select(m => FormattableString.Invariant($"{m.Name} {(m.X - 50) * 50.76:0.#}"));  // name and metres east of the middle

    [Fact]
    public void DecoysAFewMetresApartAreOneMarkerAtTheirAveragePlaceNamedWithTheirCount() =>
        Assert.Equal(["Test Decoy x2 2.5"], Spread(Decoy(-1, 0), Decoy(-2, 5)));

    [Fact]
    public void DecoysThirtyMetresApartStayTwoMarkers() =>
        Assert.Equal(["Test Decoy 0", "Test Decoy 30"], Spread(Decoy(-1, 0), Decoy(-2, 30)));

    // each near the next, the ends 24 m apart: one spread, in whatever order the items come
    [Fact]
    public void AChainOfDecoysEachNearTheNextIsOneSpread() =>
        Assert.Equal(["Test Decoy x4 12"], Spread(Decoy(-1, 0), Decoy(-2, 24), Decoy(-3, 8), Decoy(-4, 16)));

    [Fact]
    public void DecoysOfSeveralNamesAtOneSpotAreOneMarkerListingEveryNameInNameOrderAndOtherKindsKeepTheirOwn()
    {
        var blind = new MapMarker(-9, MarkerKind.WaterfowlBlind, "Test Blind", 50, 50);
        Assert.Equal(["Test Blind 0", "Other Decoy x1, Test Decoy x2 0"], Spread(Decoy(-1, 0), blind, Decoy(-2, 0, "Other Decoy"), Decoy(-3, 0)));
    }

    // a decimal percent is written with a point in a culture that writes a comma
    [Fact]
    public void ThePositionIsAPercentWithAPointForTheDecimals()
    {
        var (culture, ui) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (CultureInfo.GetCultureInfo("fr-FR"), CultureInfo.GetCultureInfo("fr"));
        try
        {
            var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers, Markers));
            Assert.Equal("left:10.25%;top:79.5%", cut.Find("button.k-lodge").GetAttribute("style"));
        }
        finally { (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (culture, ui); }
    }

    static string Plane(IRenderedComponent<MapPlaceholder> cut) => string.Join(';', cut.Find(".plane").GetAttribute("style")!.Split(';')[..3]);

    // the buttons and the wheel/keys share one view: + and − step by half, stop at ×1 and ×2, and a zoom out pulls the pan back inside the picture
    [Fact]
    public async Task TheZoomButtonsStepAndStopAtTheLimitsAndKeepThePanInsideThePicture()
    {
        var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers, Markers));
        Assert.Equal("--s:1;--x:0%;--y:0%", Plane(cut));
        Assert.True(cut.Find(".zoom button:last-child").HasAttribute("disabled"));

        cut.Find(".zoom button:first-child").Click();
        cut.Find(".zoom button:first-child").Click();
        Assert.Equal("--s:2;--x:0%;--y:0%", Plane(cut));
        Assert.True(cut.Find(".zoom button:first-child").HasAttribute("disabled"));

        await cut.InvokeAsync(() => cut.Instance.View(2, 25, -25));
        Assert.Equal("--s:2;--x:25%;--y:-25%", Plane(cut));
        cut.Find(".zoom button:last-child").Click();
        Assert.Equal("--s:1.5;--x:16.67%;--y:-16.67%", Plane(cut));
        cut.Find(".zoom button:last-child").Click();
        Assert.Equal("--s:1;--x:0%;--y:0%", Plane(cut));
    }

    static readonly Dictionary<int, IReadOnlyList<MapMarker>> World = new()
    {
        [1] = [new(11, MarkerKind.Lodge, "Lodge 1", 0, 0), new(12, MarkerKind.Lodge, "Lodge 2", 100, 100)],
        [5] = [new(51, MarkerKind.Tent, "Tent", 50, 50)],
    };

    IRenderedComponent<MapPlaceholder> RenderWorld(bool picture, int reserve = 1)
    {
        Services.AddSingleton(new AssetImages(picture ? new Dictionary<string, string> { ["map-world.png"] = "1", ["map-01.png"] = "1" } : []));
        return Render<MapPlaceholder>(p => p.Add(m => m.Markers, Markers).Add(m => m.Reserve, reserve).Add(m => m.World, World));
    }

    // with the world picture the plane is the world: the reserve's picture sits in its box on it (reserve 1 spans 0..23 % across and 56.25..79.25 % down), its markers are percents of that box, and the
    // other reserves' starts are at their place on the world picture (reserve 5 is centred at 78.84 and 51.19). The map opens with the box filling it: scale 100 / 22.998, the box's middle in the middle
    [Fact]
    public void TheMapIsTheWorldWithTheReservesPictureInItsBoxAndOpensOnTheBox()
    {
        var cut = RenderWorld(picture: true);

        Assert.Equal("--s:4.3482;--x:38.5%;--y:-17.75%", Plane(cut));
        Assert.Equal("4.3482", cut.Find(".map").GetAttribute("data-w"));  // shell.js steps and stops by it
        Assert.Equal("8.6964", cut.Find(".map").GetAttribute("data-m"));  // twice the reserve's scale: the most zoomed in
        Assert.Equal("38.5,-17.75", cut.Find(".map").GetAttribute("data-c"));  // the pan that centres the box
        Assert.Contains("/images/map-world.png", cut.Find(".plane").GetAttribute("style"));
        Assert.Contains("--r:4.3482", cut.Find(".plane").GetAttribute("style"));
        Assert.StartsWith("left:0%;top:56.25%;width:23%;height:23%;background:url('/images/map-01.png", cut.Find(".frame").GetAttribute("style"));
        Assert.Equal(["Lodge 1 left:10.25%;top:79.5%"], cut.FindAll(".frame button.marker").Take(1).Select(b => $"{b.GetAttribute("aria-label")} {b.GetAttribute("style")}"));
        Assert.Equal(4, cut.FindAll(".frame button.marker").Count);
        Assert.Equal(["Tent left:78.84%;top:51.19%"], cut.FindAll("button.marker.world").Select(b => $"{b.GetAttribute("aria-label")} {b.GetAttribute("style")}"));  // not the current reserve's own
        Assert.Equal(["5"], cut.FindAll("button.marker.world").Select(b => b.GetAttribute("data-world-reserve")));
    }

    // "−" and "+" step the scale by 1.5 between the whole world (1) and twice the reserve's scale, and the reserve's own scale is a stop on the way back in; each step is a view
    // the plane's transition moves to, none replaces a picture
    [Fact]
    public void TheButtonsStepFromTheReserveOutToTheWholeWorldAndBackStoppingAtTheReserve()
    {
        var cut = RenderWorld(picture: true);
        string Scale() => cut.Find(".map").GetAttribute("data-s")!;
        List<string> Steps(string button, int times) { var seen = new List<string>(); for (var i = 0; i < times; i++) { cut.Find(button).Click(); seen.Add(Scale()); } return seen; }

        Assert.Equal(["2.8988", "1.9325", "1.2884", "1"], Steps(".zoom button:last-child", 4));
        Assert.True(cut.Find(".zoom button:last-child").HasAttribute("disabled"));
        Assert.Equal("--s:1;--x:0%;--y:0%", Plane(cut));  // the whole world fills the map
        Assert.Equal(["1.5", "2.25", "3.375", "4.3482"], Steps(".zoom button:first-child", 4));  // 4.3482, the reserve's view, is a stop
        Assert.Equal("--s:4.3482;--x:38.5%;--y:-17.75%", Plane(cut));  // and the way in moved the view to the reserve: the same view as at the start
        Assert.Equal(["6.5223", "8.6964"], Steps(".zoom button:first-child", 2));
        Assert.True(cut.Find(".zoom button:first-child").HasAttribute("disabled"));
        JSInterop.VerifyInvoke("Blazor._internal.domWrapper.focus", 2);  // the "−" went off at the whole world, the "+" at the end: the map keeps the keys
        Assert.Equal(["5.7976", "4.3482", "2.8988"], Steps(".zoom button:last-child", 3));  // the way out stops at the reserve too
    }

    // a view that a key or the wheel ended on the reserve's scale or the end of the range comes back from shell.js rounded to 4 decimals: it is that scale, so "+" at the end is off and "+" at the
    // reserve's scale steps from it (a step that moves nothing would be a dead click)
    [Fact]
    public async Task ARoundedScaleNearAStopIsThatStop()
    {
        var cut = RenderWorld(picture: true);
        await cut.InvokeAsync(() => cut.Instance.View(4.3478, 38.5, -17.75));
        Assert.Equal("4.3482", cut.Find(".map").GetAttribute("data-s"));
        cut.Find(".zoom button:first-child").Click();
        Assert.Equal("6.5223", cut.Find(".map").GetAttribute("data-s"));

        await cut.InvokeAsync(() => cut.Instance.View(8.6960, 0, 0));
        Assert.Equal("8.6964", cut.Find(".map").GetAttribute("data-s"));
        Assert.True(cut.Find(".zoom button:first-child").HasAttribute("disabled"));
    }

    // the other reserves' starts are out of the tab order (and in the css, scale 0) at the reserve's own view, and in it from the first step out
    [Fact]
    public void TheOtherReservesStartsAreOffAtTheReservesOwnViewAndOnOnceTheViewLeavesIt()
    {
        var cut = RenderWorld(picture: true);
        Assert.Equal("-1", cut.Find("button.marker.world").GetAttribute("tabindex"));

        cut.Find(".zoom button:last-child").Click();
        Assert.False(cut.Find("button.marker.world").HasAttribute("tabindex"));

        cut.Find(".zoom button:first-child").Click();
        Assert.Equal("-1", cut.Find("button.marker.world").GetAttribute("tabindex"));
    }

    // another reserve: its picture fills the map in its box (reserve 5 is 12.46 % wide, scale 8.0235, centred at 78.84 and 51.19), however far out the view was; the pan can't take the world past the map's edges
    [Fact]
    public async Task AnotherReserveFillsTheMapWithItsBoxAndThePanStopsAtTheWorldsEdges()
    {
        var cut = RenderWorld(picture: true);
        await cut.InvokeAsync(() => cut.Instance.View(1.5, 0, 0));

        cut.Render(p => p.Add(m => m.Markers, Markers).Add(m => m.Reserve, 5).Add(m => m.World, World));

        Assert.Equal("--s:8.0235;--x:-28.84%;--y:-1.19%", Plane(cut));
        Assert.Equal(["1", "1"], cut.FindAll("button.marker.world").Select(b => b.GetAttribute("data-world-reserve")));  // reserve 1's lodges are on the world now

        await cut.InvokeAsync(() => cut.Instance.View(1, 30, -30));
        Assert.Equal("--s:1;--x:0%;--y:0%", Plane(cut));
        await cut.InvokeAsync(() => cut.Instance.View(99, 99, -99));
        Assert.Equal("--s:16.047;--x:46.88%;--y:-46.88%", Plane(cut));
    }

    // without the world picture the map is as it was: no step past the reserve, the picture is listed as missing; a map given no world (join map, score sheet) has no world view either
    [Fact]
    public void WithoutTheWorldPictureOrTheWorldTheMapStaysOnItsReserve()
    {
        var images = new AssetImages(new Dictionary<string, string> { ["map-01.png"] = "1" });
        Services.AddSingleton(images);
        var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers, Markers).Add(m => m.Reserve, 1).Add(m => m.World, World));

        Assert.Null(cut.Find(".map").GetAttribute("data-w"));
        Assert.True(cut.Find(".zoom button:last-child").HasAttribute("disabled"));
        Assert.Contains("map-world", images.Missing.Keys);
        Assert.Empty(cut.FindAll(".marker.world"));
        Assert.Empty(cut.FindAll(".frame.boxed"));
        Assert.DoesNotContain("map-world", cut.Find(".plane").GetAttribute("style"));

        var plain = Render<MapPlaceholder>(p => p.Add(m => m.Markers, Markers).Add(m => m.Reserve, 1));
        Assert.Null(plain.Find(".map").GetAttribute("data-w"));
        Assert.True(plain.Find(".zoom button:last-child").HasAttribute("disabled"));
        Assert.Empty(plain.FindAll(".marker.world"));
        Assert.Empty(plain.FindAll(".frame.boxed"));
    }

    // a lodge or tent of another reserve on the world picture is handed over with its reserve; the page then makes it the current one, which the map zooms into (the next test)
    [Fact]
    public void ClickingAStartOnAnotherReserveReportsItsReserveAndKeepsTheKeysOnTheMap()
    {
        Services.AddSingleton(new AssetImages(new Dictionary<string, string> { ["map-world.png"] = "1", ["map-01.png"] = "1" }));
        (int Reserve, MapMarker Start)? picked = null;
        var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers, Markers).Add(m => m.Reserve, 1).Add(m => m.World, World).Add(m => m.OnWorldPick, x => picked = x));

        cut.Find("button.marker[data-world-reserve='5']").Click();

        JSInterop.VerifyFocusAsyncInvoke();  // the clicked marker is replaced: the map keeps the keys
        Assert.Equal((5, World[5][0]), picked);
    }

    // where a drag, the wheel or a key ended: the pan stops where the picture's edge meets the map's (|pan| <= 50 (scale - 1) / scale), the scale between ×1 and ×2
    [Theory]
    [InlineData(1, 30, 30, "--s:1;--x:0%;--y:0%")]
    [InlineData(1.5, -99, 5, "--s:1.5;--x:-16.67%;--y:5%")]
    [InlineData(2, 99, -99, "--s:2;--x:25%;--y:-25%")]
    [InlineData(7, 0, 0, "--s:2;--x:0%;--y:0%")]
    [InlineData(.2, 3, 3, "--s:1;--x:0%;--y:0%")]
    public async Task TheViewOfAGestureIsClampedToThePicture(double scale, double x, double y, string expected)
    {
        var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers, Markers));
        await cut.InvokeAsync(() => cut.Instance.View(scale, x, y));
        Assert.Equal(expected, Plane(cut));
        Assert.Equal(expected.StartsWith("--s:2;") ? "2" : expected.StartsWith("--s:1.5;") ? "1.5" : "1", cut.Find(".map").GetAttribute("data-s"));
    }

    // a wide map is a 16:9 box (no fixed height) over a square picture that fills its width: the picture's top and bottom reach past the box, so the vertical pan may go to
    // |pan y| <= 50 (1 - 9/16 / scale) where the horizontal one stops at |pan x| <= 50 (scale - 1) / scale
    [Theory]
    [InlineData(1, 30, 30, "--s:1;--x:0%;--y:21.88%")]
    [InlineData(1, -30, -30, "--s:1;--x:0%;--y:-21.88%")]
    [InlineData(2, 99, -99, "--s:2;--x:25%;--y:-35.94%")]
    public async Task TheViewOfAWideMapMayPanAlongTheHiddenPartOfThePictureAtOne(double scale, double x, double y, string expected)
    {
        var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers, Markers).Add(m => m.Wide, true));
        Assert.Contains("wide", cut.Find(".map").ClassList);
        Assert.Null(cut.Find(".map").GetAttribute("style"));  // the box's height comes from its 16:9 shape
        Assert.Equal("0.5625", cut.Find(".map").GetAttribute("data-r"));  // shell.js limits its drag by it as well
        await cut.InvokeAsync(() => cut.Instance.View(scale, x, y));
        Assert.Equal(expected, Plane(cut));
    }

    // Centre brings a place of the picture to the middle at the start scale, once, and again each time it changes; a map without it opens at the middle
    [Fact]
    public void ACentreOpensTheMapOnThatPlaceAndAMapWithoutOneOnTheMiddle()
    {
        var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers, Markers).Add(m => m.Wide, true).Add(m => m.StartScale, 1.5).Add(m => m.Centre, (45, 56)));
        Assert.Equal("--s:1.5;--x:5%;--y:-6%", Plane(cut));
        cut.Render(p => p.Add(m => m.Centre, (50, 10)));
        Assert.Equal("--s:1.5;--x:0%;--y:31.25%", Plane(cut));  // 40 is past what the picture's top allows at ×1.5
        Assert.Equal("--s:1;--x:0%;--y:0%", Plane(Render<MapPlaceholder>(p => p.Add(m => m.Markers, Markers).Add(m => m.Wide, true))));
        Assert.Equal("height:750px", Render<MapPlaceholder>(p => p.Add(m => m.Markers, Markers)).Find(".map").GetAttribute("style"));  // another map keeps its height
    }

    // a marker is brought to the middle (zooming in once from ×1) while the picture still reaches the edges; a later drag is not undone by a render,
    // and CentreOn (the strip buttons) centres again after a drag
    [Fact]
    public async Task CentringAMarkerZoomsInOnceAndEveryCentreOnCentresAgainAfterADragAndAClickOnlySelects()
    {
        MapMarker[] markers = [new(1, MarkerKind.Lodge, "Near", 45, 55), new(2, MarkerKind.Lodge, "Edge", 5, 5)];
        MapMarker? picked = null;
        var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers, markers).Add(m => m.OnPick, m => picked = m));
        await cut.InvokeAsync(() => cut.Instance.CentreOn(1));
        Assert.Equal("--s:1.5;--x:5%;--y:-5%", Plane(cut));

        await cut.InvokeAsync(() => cut.Instance.View(1.5, -10, 10));
        cut.Render(p => p.Add(m => m.Markers, markers).Add(m => m.OnPick, m => picked = m).Add(m => m.Hover, 2));
        Assert.Equal("--s:1.5;--x:-10%;--y:10%", Plane(cut));

        await cut.InvokeAsync(() => cut.Instance.CentreOn(1));
        Assert.Equal("--s:1.5;--x:5%;--y:-5%", Plane(cut));

        // a click on a marker only selects it: the view stays where the player put it
        await cut.InvokeAsync(() => cut.Instance.View(1.5, -10, 10));
        cut.Find("button.k-lodge").Click();
        Assert.Equal("--s:1.5;--x:-10%;--y:10%", Plane(cut));
        Assert.Equal(1, picked?.Id);

        await cut.InvokeAsync(() => cut.Instance.CentreOn(2));
        Assert.Equal("--s:1.5;--x:16.67%;--y:16.67%", Plane(cut));
    }

    // a map without the zoom buttons (join map, score sheet, server list) is no pan/zoom surface; the layer over the map moves with the picture
    [Fact]
    public void OnlyAMapWithZoomButtonsIsFocusableAndTheLayerOverTheMapSitsOnThePlane()
    {
        Assert.Null(Render<MapPlaceholder>(p => p.Add(m => m.Markers, Markers).Add(m => m.Zoom, false)).Find(".map").GetAttribute("tabindex"));

        var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers, Markers).AddChildContent("<span class=\"label\">here</span>"));
        Assert.Equal("0", cut.Find(".map").GetAttribute("tabindex"));
        Assert.False(string.IsNullOrWhiteSpace(cut.Find(".map").GetAttribute("aria-label")));
        Assert.Single(cut.FindAll(".plane .label"));
    }

    // a lodge with a text shows it above its marker while it is hovered; the text is drawn by hand: its line breaks and bold stay, any other markup is shown as text
    [Fact]
    public void APointedMarkersNameIsDrawnOverTheMapWhereTheZoomedPlaneCannotCutIt()
    {
        var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers, [new MapMarker(-1, MarkerKind.Decoy, "Test Decoy x2", 98, 2)]).Add(m => m.Reserve, 5));

        cut.Find("button.k-decoy").MouseEnter();

        Assert.Equal("Test Decoy x2", cut.Find(".namewrap [role=tooltip]").TextContent);
        Assert.Empty(cut.FindAll(".plane [role=tooltip]"));
        cut.Find("button.k-decoy").MouseLeave();
        Assert.Empty(cut.FindAll("[role=tooltip]"));
    }

    // the preview's wide map shows the middle of a picture taller than itself; a label keeps clear of its marker, which grows with the zoom, and a picked marker near the top has it below
    [Fact]
    public void ALabelIsPlacedByWhereItsMarkerIsOnTheScreen()
    {
        var wide = Render<MapPlaceholder>(p => p.Add(m => m.Markers, [new MapMarker(-1, MarkerKind.Decoy, "Test Decoy", 50, 59)]).Add(m => m.Reserve, 5).Add(m => m.Wide, true));
        wide.Find("button.k-decoy").MouseEnter();
        Assert.Equal("flex-basis:calc(66% + 20px)", wide.Find(".namewrap .gap").GetAttribute("style"));  // 50 + 9 * 16 / 9

        var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers, [new MapMarker(-1, MarkerKind.Decoy, "Test Decoy", 50, 5), new MapMarker(-2, MarkerKind.Decoy, "Other Decoy", 50, 50)])
            .Add(m => m.Reserve, 5).Add(m => m.Zoom, true).Add(m => m.Hover, -1));
        Assert.Equal("top:calc(5% + 14px)", cut.Find(".popwrap").GetAttribute("style"));
        cut.Render(p => p.Add(m => m.Hover, -2));
        Assert.Equal("height:calc(50% - 12px)", cut.Find(".popwrap").GetAttribute("style"));
        cut.Find(".zoom button").Click();  // to 1.5: the marker is half as large again
        Assert.Equal("height:calc(50% - 18px)", cut.Find(".popwrap").GetAttribute("style"));
    }

    [Fact]
    public void AHoveredLodgeShowsItsNameAndItsTextWithOnlyLineBreaksAndBold()
    {
        MapMarker[] markers =
        [
            new(7001, MarkerKind.Lodge, "Lodge 1", 10, 80, Description: "About the area.<br/><br/><b>Common Prey</b><br/>Deer<script>alert(1)</script><a href=\"x\" onclick=\"y\">link</a>"),
            new(7002, MarkerKind.Lodge, "Lodge 2", 30, 30), new(7003, MarkerKind.Tower, "Tower 1", 50, 20),
        ];
        var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers, markers).Add(m => m.Hover, 7001));

        Assert.Equal("Lodge 1", cut.Find(".tip .head").TextContent);
        Assert.Equal("About the area.<br><br><b>Common Prey</b><br>Deer&lt;script&gt;alert(1)&lt;/script&gt;&lt;a href=\"x\" onclick=\"y\"&gt;link&lt;/a&gt;", cut.Find(".tip p").InnerHtml);
        Assert.Empty(cut.FindAll(".popup"));  // the tooltip replaces the name label
        Assert.Empty(cut.FindAll("script, .tip a"));
        // no text, or not a lodge: the name label only; nothing hovered: nothing
        cut.Render(p => p.Add(m => m.Hover, 7002));
        Assert.Empty(cut.FindAll(".tip"));
        Assert.Equal("Lodge 2", cut.Find(".popup").TextContent);
        cut.Render(p => p.Add(m => m.Hover, 7003));
        Assert.Empty(cut.FindAll(".tip"));
        cut.Render(p => p.Add(m => m.Hover, null));
        Assert.Empty(cut.FindAll(".tip, .popup"));
    }

    // the pointer over a lodge marker opens its tooltip, leaving closes it; a click still picks the start and the other markers have no tooltip
    [Fact]
    public void ThePointerOverALodgeMarkerOpensItsTooltipAndAClickStillPicksIt()
    {
        MapMarker[] markers = [new(7001, MarkerKind.Lodge, "Lodge 1", 10, 80, Description: "Text."), new(7002, MarkerKind.Lodge, "Lodge 2", 30, 30), new(7003, MarkerKind.Tower, "Tower 1", 50, 20)];
        var picked = new List<int>();
        var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers, markers).Add(m => m.OnPick, (MapMarker m) => picked.Add(m.Id)));
        Assert.Empty(cut.FindAll(".tip"));

        cut.FindAll("button.k-lodge")[0].MouseEnter();
        Assert.Equal("Lodge 1", cut.Find(".tip .head").TextContent);
        cut.FindAll("button.k-lodge")[0].Click();
        Assert.Equal([7001], picked);
        Assert.Single(cut.FindAll(".tip"));
        cut.FindAll("button.k-lodge")[0].MouseLeave();
        Assert.Empty(cut.FindAll(".tip"));

        cut.FindAll("button.k-lodge")[1].MouseEnter();  // no text: the name as before
        Assert.Empty(cut.FindAll(".tip"));
        Assert.Equal("Lodge 2", cut.Find("[role=tooltip]").TextContent);
    }

    // the text of a lodge the catalogue knows is the launcher's own in its language (Term.lodge.<id>); the server's text stays for a lodge without one
    [Fact]
    public void ALodgeTextIsShownInTheLaunchersLanguageAndAnUnknownLodgeKeepsTheServersText()
    {
        var old = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr");
        try
        {
            MapMarker[] markers = [new(100, MarkerKind.Lodge, "Field Lodge", 10, 80, Description: "English text"), new(9999, MarkerKind.Lodge, "Other Lodge", 30, 30, Description: "The server's text")];
            var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers, markers).Add(m => m.Hover, 100));
            Assert.Contains("<b>Proies courantes</b>", cut.Find(".tip p").InnerHtml);
            Assert.DoesNotContain("English text", cut.Find(".tip p").InnerHtml);
            cut.Render(p => p.Add(m => m.Hover, 9999));
            Assert.Equal("The server's text", cut.Find(".tip p").InnerHtml);
        }
        finally { CultureInfo.CurrentUICulture = old; }
    }

    // the box opens toward the side with more room: above a marker in the lower half, below one in the upper half; the room it gets is that side's, so a long text is never clipped; the zoom moves it with the marker
    [Fact]
    public void TheTooltipOpensAboveALowMarkerBelowAHighOneAndFollowsTheZoom()
    {
        MapMarker[] markers = [new(7001, MarkerKind.Lodge, "Low", 10, 80, Description: "a"), new(7002, MarkerKind.Lodge, "High", 90, 20, Description: "b")];
        var cut = Render<MapPlaceholder>(p => p.Add(m => m.Markers, markers).Add(m => m.Hover, 7001));
        Assert.DoesNotContain("below", cut.Find(".tipwrap").ClassList);
        Assert.Contains("height:calc(80% - 18px)", cut.Find(".tipwrap").GetAttribute("style"));
        cut.Render(p => p.Add(m => m.Hover, 7002));
        Assert.Contains("below", cut.Find(".tipwrap").ClassList);
        Assert.Contains("--room:calc(20% + 18px)", cut.Find(".tipwrap").GetAttribute("style"));
        cut.FindAll(".zoom button")[0].Click();  // x1.5 around the middle: 50 + 1.5 * (20 - 50) = 5
        Assert.Contains("--room:calc(5% + 18px)", cut.Find(".tipwrap").GetAttribute("style"));
    }
}
