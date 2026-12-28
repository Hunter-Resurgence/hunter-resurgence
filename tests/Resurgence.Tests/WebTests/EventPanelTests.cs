using Microsoft.AspNetCore.Components;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui;
using Resurgence.Ui.Components;
using Resurgence.Ui.Layouts;
using Resurgence.Ui.Modals;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

/// <summary>The event's banner (dashboard, feed) and its window (<see cref="EventModal"/>), docs/launcher.md#seasonal-events.</summary>
public sealed class EventPanelTests : UiContext
{
    // the numbers are written in the UI culture (N0): a test that reads one pins the culture, so it does not depend on the machine
    sealed class Culture(string name) : IDisposable
    {
        readonly System.Globalization.CultureInfo old = System.Globalization.CultureInfo.CurrentCulture;

        public Culture Set()
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(name);
            return this;
        }

        public void Dispose() => System.Globalization.CultureInfo.CurrentCulture = old;
    }

    // a launch map without reserves: the catalogue read gave nothing
    sealed class NoCatalogue : IServersService
    {
        public Task<IReadOnlyList<Reserve>> ReservesAsync() => Task.FromResult<IReadOnlyList<Reserve>>([]);
        public Task<IReadOnlyList<MapMarker>> MarkersAsync(int reserve) => throw new NotSupportedException();
        public Task<JoinMap> JoinMarkersAsync(long server, int reserve, string? password) => throw new NotSupportedException();
        public Task<IReadOnlyList<GameServer>> ServersAsync() => throw new NotSupportedException();
        public Task<IReadOnlyList<Tutorial>> TutorialsAsync() => throw new NotSupportedException();
        public Task<IReadOnlyList<Loadout>> LoadoutsAsync() => throw new NotSupportedException();
        public Task<Result> StartSingleAsync(int reserve, int marker, int minutes, int loadout) => throw new NotSupportedException();
        public Task<Result> CreateAsync(NewGame game, int reserve, int marker, int minutes, int loadout) => throw new NotSupportedException();
        public Task<Result> JoinAsync(long server, int marker, string? password, int loadout) => throw new NotSupportedException();
        public Task<Result> StartTutorialAsync(int id) => throw new NotSupportedException();
    }

    sealed class Fake(EventPanelData? panel, bool play = true, SeasonalEvents? seasonal = null) : ISeasonalEventsService
    {
        public int Panels { get; private set; }
        public TaskCompletionSource Read { get; } = new();
        public List<bool> Asked { get; } = [];
        public Task<EventPanelData?> PanelAsync(bool fresh = false)
        {
            Panels++;
            Asked.Add(fresh);
            return Task.FromResult(panel);
        }

        public Task<SeasonalEvents> GetAsync()
        {
            Read.TrySetResult();
            return Task.FromResult(seasonal ?? new SeasonalEvents(play, "halloween_2026", []));
        }

        /// <summary>When set, saving the setting answers only once it is completed.</summary>
        public TaskCompletionSource? Saving { get; init; }

        public async Task<Result> SetAsync(bool play)
        {
            if (Saving is { } saving) await saving.Task;
            return Result.Success;
        }
    }

    static async Task<MockSeasonalEventsService> Service(string? mock, bool play)
    {
        var service = new MockSeasonalEventsService(mock);
        await service.SetAsync(play);
        return service;
    }

    async Task<EventPanelData> Data(string mock = "events:running") => (await new MockSeasonalEventsService(mock).PanelAsync())!;

    IRenderedComponent<EventModal> Window(ISeasonalEventsService events)
    {
        Services.AddSingleton(events);
        var cut = Render<EventModal>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".scroll")));
        return cut;
    }

    // the banner as the shell makes it: with the event it read together with the session
    async Task<IRenderedComponent<EventPanel>> Banner()
    {
        var seasonal = await Services.GetRequiredService<ISeasonalEventsService>().GetAsync();
        return Render<EventPanel>(p => p.Add(x => x.Initial, seasonal));
    }

    IRenderedComponent<ShellLayout> Shell(bool launcher)
    {
        Services.GetRequiredService<HostMode>().Launcher = launcher;
        var shell = JSInterop.SetupModule("./_content/Resurgence.Ui/shell.js");
        shell.SetupVoid("watchScroll", _ => true).SetVoidResult();
        shell.SetupVoid("watchKeys", _ => true).SetVoidResult();
        shell.SetupVoid("watchLaunch").SetVoidResult();
        return Render<ShellLayout>();
    }

    [Theory]
    [InlineData("events:running", true, true, true)]
    [InlineData("events:running", true, true, false)]  // the website has the banner too
    [InlineData("event:qualified", true, true, true)]
    [InlineData("events:running", false, true, true)]  // the player opted out: the banner is there, so the event can be seen and turned on
    [InlineData("events:running", false, true, false)]
    [InlineData(null, true, false, true)]               // no event runs
    [InlineData(null, false, false, true)]
    public async Task TheShellShowsTheBannerWhileAnEventRunsWhetherOrNotThePlayerPlaysEvents(string? mock, bool play, bool shown, bool launcher)
    {
        Services.AddSingleton<ISeasonalEventsService>(await Service(mock, play));

        var cut = Shell(launcher);

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".page")));
        cut.WaitForAssertion(() => Assert.Equal(shown, cut.FindAll(".banner").Count == 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheShellShowsNoBannerWhileSignedOut(bool launcher)
    {
        Services.AddSingleton<ISeasonalEventsService>(await Service("events:running", true));
        await Services.GetRequiredService<ISessionService>().SignOutAsync();

        var cut = Shell(launcher);

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".page")));
        Assert.Empty(cut.FindAll(".banner"));
    }

    // the visibility rule: an event runs; opting out, or being on the website, changes nothing
    [Theory]
    [InlineData("events:running", true, true)]
    [InlineData("events:running", false, true)]  // opted out: still there (#1205)
    [InlineData(null, true, false)]              // none runs
    public async Task TheStripShowsWhileAnEventRuns(string? mock, bool play, bool shown)
    {
        Services.AddSingleton<ISeasonalEventsService>(await Service(mock, play));

        var cut = await Banner();

        Assert.Equal(shown, cut.FindAll(".banner").Count == 1);
    }

    [Fact]
    public async Task TheStripIsLabelledWithTheEventAndHasNoCloseButton()
    {
        Services.AddSingleton<ISeasonalEventsService>(await Service("events:running", true));

        var cut = await Banner();

        Assert.Equal("Open the Halloween 2026 event", cut.Find(".banner").GetAttribute("aria-label"));  // the picture carries the name
        Assert.Equal("Open", cut.Find(".banner .open").TextContent);
        Assert.Single(cut.FindAll("button"));  // the banner itself: nothing closes it
    }

    // the event is asked while the session is, not after it: the strip arrives with the page (#1610)
    sealed class Slow(ISessionService inner, TaskCompletionSource gate) : ISessionService
    {
        public async Task<Session?> CurrentAsync()
        {
            await gate.Task;
            return await inner.CurrentAsync();
        }

        public event Action? Changed { add => inner.Changed += value; remove => inner.Changed -= value; }
        public Task SignOutAsync() => inner.SignOutAsync();
        public Task<Result> SetHandleAsync(string handle) => inner.SetHandleAsync(handle);
        public Task<StartOutcome> StartAsync() => inner.StartAsync();
        public Task<bool> LicenseAcceptedAsync() => inner.LicenseAcceptedAsync();
        public Task AcceptLicenseAsync() => inner.AcceptLicenseAsync();
    }

    [Fact]
    public async Task TheEventIsAskedAtTheSameTimeAsTheSessionAndTheStripComesInTheRenderThatHasThePage()
    {
        var gate = new TaskCompletionSource();
        var events = new Fake(null);
        Services.AddSingleton<ISeasonalEventsService>(events);
        Services.AddSingleton<ISessionService>(new Slow(new MockSessionService(), gate));

        var cut = Shell(launcher: true);

        await events.Read.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(cut.FindAll("div.page"));  // the session is still out: nothing is drawn under the bar that the strip would later push down
        gate.SetResult();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".page > .strip > .banner")));
    }

    [Fact]
    public async Task ThePanelIsNotReadAheadForAPlayerWhoOptedOut()
    {
        var opted = new Fake(null, play: false);
        Services.AddSingleton<ISeasonalEventsService>(opted);

        var banner = await Banner();

        banner.WaitForAssertion(() => Assert.Single(banner.FindAll(".banner")));
        Assert.Equal(0, opted.Panels);
    }

    [Fact]
    public async Task TheBannerStartsThePanelsReadAndPreloadsTheWindowsPicture()
    {
        var events = new Fake(await Data());
        Services.AddSingleton<ISeasonalEventsService>(events);

        var banner = await Banner();

        banner.WaitForAssertion(() => Assert.Equal("event-halloween_2026-banner", banner.Find(".banner .asset-slot").GetAttribute("aria-label")));
        Assert.Equal("Open the Halloween 2026 event", banner.Find(".banner").GetAttribute("aria-label"));
        banner.WaitForAssertion(() => Assert.Equal(1, events.Panels));  // read as the banner shows, not on the click
        Assert.Equal("event-halloween_2026-background", banner.Find("[hidden] .asset-slot").GetAttribute("aria-label"));  // requested with the data
    }

    // the real service on a server whose panel answers when the test says so
    sealed class Server : HttpMessageHandler
    {
        public int Panels { get; private set; }
        public string Title { get; set; } = "Halloween 2026";
        public TaskCompletionSource Gate { get; set; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath != "/account/events/panel") return Json("""{"play":true,"event":{"name":"halloween_2026","define":"H","reserves":[]}}""");
            Panels++;
            await Gate.Task;
            return Json($$"""{"name":"halloween_2026","title":"{{Title}}","start":1,"end":1797292800,"missions":[],"items":[]}""");
        }

        static HttpResponseMessage Json(string body) => new(System.Net.HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }

    Server RealService()
    {
        var server = new Server();
        Services.AddSingleton<ISeasonalEventsService>(new ServerSeasonalEventsService(new HttpClient(server) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie { Value = "abc", Host = "site.test" }, Microsoft.Extensions.Logging.Abstractions.NullLogger<ServerSeasonalEventsService>.Instance));
        return server;
    }

    [Fact]
    public async Task TheBannerTriggersOneRequestAndTheWindowOpensAtOnceAndFillsWhenItIsAnswered()
    {
        var server = RealService();
        var banner = await Banner();
        banner.WaitForAssertion(() => Assert.Equal(1, server.Panels));
        Assert.Single(banner.FindAll(".banner"));

        banner.Find(".banner").Click();
        var window = Render<EventModal>();

        Assert.Equal(typeof(EventModal), Services.GetRequiredService<ModalService>().Type);  // open while the read is pending
        Assert.Equal("Loading…", window.Find(".event .wait").TextContent);
        Assert.Equal("Loading", window.Find(".event").GetAttribute("aria-label"));  // a name before the title is there
        Assert.Empty(window.FindAll(".scroll"));
        server.Gate.SetResult();
        window.WaitForAssertion(() => Assert.Equal("Halloween 2026", window.Find("#event-title").TextContent));
        Assert.Empty(window.FindAll(".wait"));
        Assert.Equal("event-title", window.Find(".event").GetAttribute("aria-labelledby"));
        Assert.Equal(1, server.Panels);  // the window used the banner's request
    }

    [Fact]
    public void TheLoadingWindowClosesWithItsButtonAndWithEscape()
    {
        var server = RealService();
        var modal = Services.GetRequiredService<ModalService>();
        modal.Show<EventModal>();
        var window = Render<EventModal>();
        window.Find(".event .close").Click();
        Assert.Null(modal.Type);

        modal.Show<EventModal>();
        window.Find(".event").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" });
        Assert.Null(modal.Type);
        server.Gate.SetResult();
    }

    [Fact]
    public async Task AReopenedWindowShowsTheKeptDataAtOnceAndRefreshesItWhileOpen()
    {
        var server = RealService();
        server.Gate.SetResult();
        var banner = await Banner();
        banner.WaitForAssertion(() => Assert.Equal(1, server.Panels));
        await Services.GetRequiredService<ISeasonalEventsService>().PanelAsync();  // the banner's read is done
        server.Title = "Halloween 2026 (new)";
        server.Gate = new();  // the window's read waits

        var window = Render<EventModal>();

        Assert.Equal("Halloween 2026", window.Find("#event-title").TextContent);  // the kept answer, no loading state
        server.Gate.SetResult();
        window.WaitForAssertion(() => Assert.Equal("Halloween 2026 (new)", window.Find("#event-title").TextContent));  // the read made meanwhile
        Assert.Equal(2, server.Panels);
    }

    [Fact]
    public async Task AMissionsActivationReadsThePanelAgainFresh()
    {
        var fake = new Fake(await Data());
        var cut = Window(fake);
        var before = fake.Asked.Count(f => f);
        Open(cut, "Missions");

        cut.Find(".activate").Click();

        cut.WaitForAssertion(() => Assert.Equal(before + 1, fake.Asked.Count(f => f)));
    }

    // every read is answered by the test, in the order it likes; the first (kept) read is answered at once
    sealed class Steered(EventPanelData first) : ISeasonalEventsService
    {
        public List<TaskCompletionSource<EventPanelData?>> Reads { get; } = [];

        public Task<EventPanelData?> PanelAsync(bool fresh = false)
        {
            if (!fresh) return Task.FromResult<EventPanelData?>(first);
            var read = new TaskCompletionSource<EventPanelData?>();
            Reads.Add(read);
            return read.Task;
        }

        public Task<SeasonalEvents> GetAsync() => Task.FromResult(new SeasonalEvents(true, "halloween_2026", []));
        public Task<Result> SetAsync(bool play) => Task.FromResult(Result.Success);
    }

    IRenderedComponent<EventModal> Steer(Steered events)
    {
        Services.AddSingleton<ISeasonalEventsService>(events);
        Services.GetRequiredService<ModalService>().Show<EventModal>();
        var cut = Render<EventModal>();
        cut.WaitForAssertion(() => Assert.Single(events.Reads));
        return cut;
    }

    [Fact]
    public async Task ARefreshWithNoAnswerKeepsWhatTheWindowShows()
    {
        var data = await Data();
        var events = new Steered(data);
        var cut = Steer(events);

        events.Reads[0].SetResult(null);  // the event ended, or the read failed, while the window shows data
        await Task.Delay(50, Xunit.TestContext.Current.CancellationToken);

        Assert.Equal(typeof(EventModal), Services.GetRequiredService<ModalService>().Type);
        Assert.Equal("Halloween 2026", cut.Find("#event-title").TextContent);
    }

    [Fact]
    public async Task AnOlderAnswerArrivingAfterANewerOneIsIgnored()
    {
        var data = await Data();
        var events = new Steered(data);
        var cut = Steer(events);
        Open(cut, "Missions");
        cut.Find(".activate").Click();  // a second read while the opening's refresh is still out
        cut.WaitForAssertion(() => Assert.Equal(2, events.Reads.Count));

        events.Reads[1].SetResult(data with { Title = "Newer" });
        cut.WaitForAssertion(() => Assert.Equal("Newer", cut.Find("#event-title").TextContent));
        events.Reads[0].SetResult(data with { Title = "Older" });
        await Task.Delay(50, Xunit.TestContext.Current.CancellationToken);

        Assert.Equal("Newer", cut.Find("#event-title").TextContent);
    }

    [Fact]
    public async Task TheWindowTakesTheFocusSoEscapeReachesIt()
    {
        var cut = Window(new Fake(await Data()));

        Assert.Equal("-1", cut.Find(".event").GetAttribute("tabindex"));
        Assert.Contains(JSInterop.Invocations, i => i.Identifier == "Blazor._internal.domWrapper.focus");
    }

    [Fact]
    public async Task WhenTheFirstAnswerIsNoneTheWindowCloses()
    {
        Services.AddSingleton<ISeasonalEventsService>(new Fake(null));
        var modal = Services.GetRequiredService<ModalService>();
        modal.Show<EventModal>();

        var cut = Render<EventModal>();

        cut.WaitForAssertion(() => Assert.Null(modal.Type));
    }

    [Fact]
    public async Task TheBannerSitsBetweenTheTopBarAndTheMenuAndDrawsThePanelsBannerSlot()
    {
        Services.AddSingleton<ISeasonalEventsService>(await Service("events:running", true));

        var cut = Shell(launcher: true);

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".page > .strip > .banner")));
        var children = cut.Find(".page").Children.Select(c => c.LocalName + "." + c.ClassName).ToList();
        Assert.True(children.FindIndex(c => c.StartsWith("div.strip")) < children.FindIndex(c => c.StartsWith("nav.menu")), string.Join(" ", children));
        Assert.Equal("event-halloween_2026-banner", cut.Find(".banner .asset-slot").GetAttribute("aria-label"));
    }

    [Fact]
    public async Task TheDashboardAndTheFeedDrawNoBannerOfTheirOwn()
    {
        Services.AddSingleton<ISeasonalEventsService>(await Service("events:running", true));

        var dash = Render<Dashboard>();
        var feed = Render<Feed>();

        dash.WaitForAssertion(() => Assert.NotEmpty(dash.FindAll(".dash")));
        Assert.Empty(dash.FindAll(".banner"));
        Assert.Empty(feed.FindAll(".banner"));
    }

    [Fact]
    public async Task AClickOnTheBannerOpensTheWindow()
    {
        Services.AddSingleton<ISeasonalEventsService>(await Service("events:running", true));
        var cut = await Banner();
        Assert.Single(cut.FindAll(".banner"));

        cut.Find(".banner").Click();

        Assert.Equal(typeof(EventModal), Services.GetRequiredService<ModalService>().Type);
    }

    // ---- the window itself

    // a text as it reads, without the markup's line breaks
    /// <summary>The element the last focus call went to.</summary>
    string Focused() => ((ElementReference)JSInterop.Invocations["Blazor._internal.domWrapper.focus"].Last().Arguments[0]!).Id;

    // bUnit's markup carries no reference ids here, so what an element's reference is comes from the window's own field
    static T Referenced<T>(IRenderedComponent<EventModal> cut, string field) => (T)typeof(EventModal).GetField(field, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(cut.Instance)!;

    static string Read(AngleSharp.Dom.IElement element) => string.Join(" ", element.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    static string Read(IRenderedComponent<EventModal> cut, string selector) => Read(cut.Find(selector));

    static string[] ReadAll(IRenderedComponent<EventModal> cut, string selector) => [.. cut.FindAll(selector).Select(Read)];

    static string[] Menu(IRenderedComponent<EventModal> cut) => ReadAll(cut, ".nav .name");

    // a view of the window by the name of its menu entry
    static void Open(IRenderedComponent<EventModal> cut, string name) => cut.FindAll(".nav").First(b => b.QuerySelector(".name")!.TextContent == name).Click();

    [Fact]
    public async Task TheMenuListsAViewForEachKindOfDataTheEventHas()
    {
        var full = await Data("events:christmas:full");

        Assert.Equal(["Campaign", "Presents", "Missions", "Competitions", "Animals", "Store"], Menu(Window(new Fake(full))));
    }

    [Fact]
    public async Task ASmallEventHasOnlyItsViewsInTheMenu()
    {
        var full = await Data("events:christmas:full");

        var cut = Window(new Fake(full with { Presents = null, Animals = null, Competitions = [], Items = [] }));

        Assert.Equal(["Campaign", "Missions"], Menu(cut));
    }

    [Fact]
    public async Task TheMenuSaysThePlayersStateAndMarksWhatIsDone()
    {
        using var _ = new Culture("en-US").Set();

        var data = await Data("events:christmas:full");

        var cut = Window(new Fake(data with { Campaign = data.Campaign! with { Own = 23, Qualified = true }, Presents = data.Presents! with { Own = 14, Qualified = true } }));

        var states = cut.FindAll(".nav").Select(b => (b.QuerySelector(".name")!.TextContent, State: b.QuerySelector(".own > span:last-child")?.TextContent, Done: b.QuerySelector(".own .check") is not null));
        Assert.Equal([
            ("Campaign", "23 reindeer", true), ("Presents", "14 presents", true), ("Missions", "12 of 30", false), ("Competitions", "best place 14", false),
            ("Animals", null, false), ("Store", null, false)], states);
    }

    [Fact]
    public async Task AnUnfinishedCampaignAndPresentsSayHowFarThePlayerIs()
    {
        using var _ = new Culture("en-US").Set();

        var cut = Window(await Service("events:christmas:short", true));

        Assert.Equal(["6 of 10", "4 of 10"], ReadAll(cut, ".nav .own").Take(2));
    }

    [Fact]
    public async Task AChosenViewIsMarkedAndShownAlone()
    {
        var cut = Window(new Fake(await Data("events:christmas:full")));
        Assert.Equal("Campaign", Read(cut, ".nav[aria-current=page] .name"));

        Open(cut, "Store");

        Assert.Equal("Store", Read(cut, ".nav[aria-current=page] .name"));
        Assert.Equal(4, cut.FindAll(".shop li").Count);
        Assert.Empty(cut.FindAll(".you, .community"));
    }

    // ---- the campaign: one sentence for each state of the player

    [Fact]
    public async Task APlayerOnTheWaySeesWhatIsStillMissingForWhichPrize()
    {
        using var _ = new Culture("en-US").Set();

        var cut = Window(await Service("events:christmas", true));

        Assert.Equal("4 more reindeer to win 150 em$", Read(cut, ".you h2"));
        Assert.Equal("150 em$", Read(cut, ".you h2 .gold"));
        Assert.Equal("6 of 10 reindeer", cut.Find(".you [role=progressbar]").GetAttribute("aria-valuetext"));
        Assert.Equal("60 more reindeer raise the prize to 300 em$", Read(cut, ".community h2"));  // the community's next level
        Assert.Equal("140 so far", Read(cut, ".community .chead p"));
    }

    [Fact]
    public async Task WithoutAReachedLevelThePlayerIsToldWhatQualifies()
    {
        using var _ = new Culture("en-US").Set();
        var data = await Data("events:christmas");

        var cut = Window(new Fake(data with { Campaign = data.Campaign! with { Tiers = [.. data.Campaign.Tiers.Select(t => t with { Reached = false })] } }));

        Assert.Equal("4 more reindeer to qualify", Read(cut, ".you h2"));
    }

    [Theory]
    [InlineData(23, false, "You win 300 em$", "23 reindeer, 15 were needed")]
    [InlineData(15, false, "You win 300 em$", "15 of 15 reindeer")]
    [InlineData(23, true, "You won 900 em$", "23 reindeer, 15 were needed")]
    public async Task AQualifiedPlayerSeesThePrizeOfTheHighestReachedLevel(int own, bool all, string headline, string count)
    {
        using var _ = new Culture("en-US").Set();
        var data = await Data("events:christmas:full");
        var campaign = data.Campaign! with { Own = own, Qualified = true, Tiers = all ? [.. data.Campaign.Tiers.Select(t => t with { Reached = true })] : data.Campaign.Tiers };

        var cut = Window(new Fake(data with { Campaign = campaign }));

        Assert.Equal(headline, Read(cut, ".you h2"));
        Assert.Equal(count, Read(cut, ".you .ok"));
        Assert.Contains("Paid when the event ends", Read(cut, ".you"));
        Assert.Empty(cut.FindAll(".you [role=progressbar]"));
        Assert.Equal(all ? "Every tier is reached" : "1,500 more reindeer raise the prize to 450 em$", Read(cut, ".community h2"));
        Assert.Equal(all ? 0 : 1, cut.FindAll(".community .chead p").Count);
    }

    [Fact]
    public async Task TheBoardShowsTheTopThreeAndThePlayersOwnRowBelowThem()
    {
        using var _ = new Culture("en-US").Set();

        var cut = Window(new Fake(await Data("events:christmas:full")));

        Assert.Equal(["1 Frostbite 88", "2 OldTom 71", "3 Snowshoe 60", "84 You 6"], ReadAll(cut, ".board li"));
    }

    [Fact]
    public async Task APlayerAmongTheTopThreeIsMarkedThereAndHasNoRowOfTheirOwn()
    {
        var data = await Data("events:christmas:full");

        var cut = Window(new Fake(data with { Campaign = data.Campaign! with { Leaderboard = data.Campaign.Leaderboard with { Rank = 2 } } }));

        Assert.Equal(3, cut.FindAll(".board li").Count);
        Assert.Equal("OldTom", cut.Find(".board li.me a").TextContent);
    }

    [Theory]
    [InlineData("events:running", null, "Hunt Halloween Feral Hogs", true)]
    [InlineData("events:running", "easter_2027", "Hunt the event's animals", false)]
    [InlineData("events:christmas", null, "Hunt Christmas Reindeer in Hemmeldal", false)]
    public async Task TheCampaignsTextsFollowTheRunningEvent(string mock, string? name, string headline, bool silver)
    {
        var data = await Data(mock);

        var cut = Window(name is null ? await Service(mock, true) : new Fake(data with { Name = name }));

        cut.WaitForAssertion(() => Assert.Equal(headline, Read(cut, ".phead h1")));  // the map's name comes with the catalogue
        Assert.Equal(silver, Read(cut, ".phead").Contains("silver ammunition"));
    }

    // ---- the presents

    [Theory]
    [InlineData("events:christmas:short", "6 more presents to get every community gift", null)]
    [InlineData("events:christmas", "You get every community gift", "12 presents, 10 were needed")]
    [InlineData("events:christmas:all", "You got every community gift", "15 presents, 10 were needed")]
    public async Task ThePresentsSayOneSentenceForThePlayersState(string mock, string headline, string? count)
    {
        using var _ = new Culture("en-US").Set();
        var cut = Window(await Service(mock, true));

        Open(cut, "Presents");

        Assert.Equal(headline, Read(cut, ".you h2"));
        Assert.Equal(count, cut.FindAll(".you .ok").Select(Read).SingleOrDefault());
    }

    [Fact]
    public async Task TheCommunityGiftsSayWhatComesNextAndWhatHasArrived()
    {
        using var _ = new Culture("en-US").Set();
        var cut = Window(await Service("events:christmas", true));

        Open(cut, "Presents");

        Assert.Equal("229 more presents unlock the Holiday Sweater", Read(cut, ".community h2"));
        Assert.Equal(["300", "600", "1,000", "1,500"], ReadAll(cut, ".gifts .min"));
        Assert.Equal(["Holiday Beanie", "Holiday Sweater", "Classicly Ugly Sweater, Holiday Mittens", "Happy Camper Heated Tent"], ReadAll(cut, ".gifts .name"));
        Assert.Equal(["Received", "", "", ""], cut.FindAll(".gifts li").Select(li => li.QuerySelector(".st") is { } status ? Read(status) : ""));
    }

    [Theory]
    [InlineData(new int[0], "Pick up gift boxes on any map")]
    [InlineData(new[] { 5, 8 }, "Pick up gift boxes in Hemmeldal, Bushrangers Run")]
    public async Task ThePresentsSayWhereTheyLie(int[] on, string headline)
    {
        var data = await Data("events:christmas:full");
        var cut = Window(new Fake(data with { Presents = data.Presents! with { Reserves = on } }));

        Open(cut, "Presents");

        cut.WaitForAssertion(() => Assert.Equal(headline, Read(cut, ".phead h1")));
    }

    [Fact]
    public async Task EachPresentColourShowsWhatItPaysAndItsOwnPicture()
    {
        using var _ = new Culture("en-US").Set();
        var cut = Window(new Fake(await Data("events:christmas:full")));

        Open(cut, "Presents");

        var golden = cut.FindAll(".colours li")[5];
        Assert.Contains("10 em$ +", Read(golden.QuerySelector(".gold")!));
        Assert.Contains("300 gm$", Read(golden));
        Assert.Equal("event-christmas-present-golden", golden.QuerySelector(".asset-slot")!.TextContent);  // a picture slot without a picture shows its name
    }

    // ---- the missions

    [Fact]
    public async Task ALongMissionShowsItsObjectivesInTensBehindTabsAndOnAPhoneInFives()
    {
        using var _ = new Culture("en-US").Set();
        var cut = Window(new Fake(await Data("events:christmas:full")));

        Open(cut, "Missions");

        Assert.Equal("18 more objectives to win 20,000 gm$ + 375 em$", Read(cut, ".mission h2"));
        Assert.Equal(["1–10", "11–20", "21–30"], ReadAll(cut, ".tabs.tens [role=tab] > span:first-child"));
        Assert.Equal(["1–5", "6–10", "11–15", "16–20", "21–25", "26–30"], ReadAll(cut, ".tabs.fives [role=tab] > span:first-child"));
        foreach (var groups in new[] { ".groups.tens", ".groups.fives", ".groups.all" }) Assert.Equal(30, cut.FindAll($"{groups} .goals li").Count);
        Assert.Equal(Enumerable.Range(11, 10).Select(n => n.ToString()), ReadAll(cut, ".groups.tens .group.sel .n"));  // the next one is 13
        Assert.Equal("13", Read(cut, ".groups.fives .group.sel .next .n"));
        Assert.Equal("Next", Read(cut, ".groups.tens .next b"));
        // a tab's panel is labelled by it, on a phone too; the groups side by side are no tab panels
        foreach (var tab in cut.FindAll("[role=tab]")) Assert.Equal(tab.Id, cut.Find("#" + tab.GetAttribute("aria-controls")).GetAttribute("aria-labelledby"));
        Assert.All(cut.FindAll("[role=tabpanel]"), panel => Assert.NotNull(panel.Closest(".groups.tens, .groups.fives")));
        Assert.Equal(["1–10", "11–20", "21–30"], cut.FindAll(".groups.all [role=group]").Select(g => g.GetAttribute("aria-label")));
        foreach (var tab in cut.FindAll("[role=tab]")) Assert.NotNull(cut.Find("#" + tab.GetAttribute("aria-controls")));
        Assert.Equal(["true", "false", "false"], cut.FindAll(".tabs.tens [role=tab]").Select(t => t.QuerySelector(".check") is null ? "false" : "true"));
        Assert.Equal(["true", "true", "false", "false", "false", "false"], cut.FindAll(".tabs.fives [role=tab]").Select(t => t.QuerySelector(".check") is null ? "false" : "true"));

        cut.FindAll(".tabs.tens [role=tab]")[2].Click();

        Assert.Equal("21", ReadAll(cut, ".groups.tens .group.sel .n")[0]);
        Assert.Equal("21", ReadAll(cut, ".groups.fives .group.sel .n")[0]);
    }

    [Theory]
    [InlineData("ArrowRight", 2)]
    [InlineData("ArrowLeft", 0)]
    [InlineData("Home", 0)]
    [InlineData("End", 2)]
    public async Task TheArrowKeysMoveAlongTheTabs(string key, int selected)
    {
        var cut = Window(new Fake(await Data("events:christmas:full")));
        Open(cut, "Missions");

        cut.FindAll(".tabs.tens [role=tab]")[1].KeyDown(key);

        var tabs = cut.FindAll(".tabs.tens [role=tab]");
        Assert.Equal(selected, tabs.ToList().FindIndex(t => t.GetAttribute("aria-selected") == "true"));
        Assert.Equal(["-1", "-1", "-1"], tabs.Where((_, i) => i != selected).Select(t => t.GetAttribute("tabindex")).Append("-1"));
        Assert.Equal("0", tabs[selected].GetAttribute("tabindex"));
        Assert.Equal(Referenced<Dictionary<string, ElementReference>>(cut, "tabButtons")[tabs[selected].Id!].Id, Focused());
    }

    [Theory]
    [InlineData(1, new string[0])]
    [InlineData(10, new string[0])]
    [InlineData(11, new[] { "1–10", "11" })]
    [InlineData(23, new[] { "1–10", "11–20", "21–23" })]
    public async Task OnlyMoreThanTenObjectivesHaveTabs(int count, string[] labels)
    {
        var data = await Data("events:christmas:full");
        var mission = data.Missions[0];
        var objectives = mission.Mission.Objectives.Take(count).Select(o => o with { Done = false }).ToArray();

        var cut = Window(new Fake(data with { Missions = [mission with { Mission = mission.Mission with { Objectives = objectives }, Done = 0 }] }));
        Open(cut, "Missions");

        var shown = labels.Length == 0 ? ".groups.one" : ".groups.tens";
        Assert.Equal(count, cut.FindAll($"{shown} .goals li").Count);
        Assert.Equal(labels, ReadAll(cut, ".tabs.tens [role=tab] > span:first-child"));
        Assert.Equal(labels.Length, cut.FindAll(".groups.tens [role=tabpanel]").Count);
        if (labels.Length == 0) Assert.Empty(cut.FindAll("[role=tabpanel], [role=tab]"));
        Assert.Equal("1", Read(cut, $"{shown} .group.sel .next .n"));
    }

    [Fact]
    public async Task AFinishedMissionSaysWhatWasWon()
    {
        using var _ = new Culture("en-US").Set();
        var cut = Window(await Service("events:christmas:all", true));

        Open(cut, "Missions");

        Assert.Equal("You finished the missions", Read(cut, ".phead h1"));
        Assert.Equal("You won 20,000 gm$ + 375 em$", Read(cut, ".mission h2"));
        Assert.Equal("3 of 3 objectives", Read(cut, ".mission .ok"));
        Assert.Equal(3, cut.FindAll(".groups.one .goals li.done").Count);
        Assert.Equal("You also got", Read(cut, ".mission .also h3"));
        Assert.Equal("Mission trophy", ReadAll(cut, ".rewards li > span:last-child")[^1]);
    }

    [Theory]
    [InlineData(6, 528, "4 more days to win the fox trophy")]
    [InlineData(6, 6, "The fox trophy needs 10 days")]  // the last day: not enough days are left
    [InlineData(9, 6, "1 more day to win the fox trophy")]
    [InlineData(10, 6, "You won the fox trophy")]
    public async Task TheDailyCardSaysTheDaysToTheTrophy(int days, int hoursLeft, string headline)
    {
        using var _ = new Culture("en-US").Set();
        var data = await Data("events:christmas:full");
        var cut = Window(new Fake(data with { End = DateTimeOffset.UtcNow.AddHours(hoursLeft), Daily = data.Daily! with { Days = days } }));

        Open(cut, "Missions");

        Assert.Equal(headline, Read(cut, ".daily h2"));
    }

    [Theory]
    [InlineData(new[] { "100 gm$", "Next special reward: a trophy" }, "Today: Spot a male Rusa Deer in Hirschfelden, 100 gm$")]
    [InlineData(new string[0], "Today: Spot a male Rusa Deer in Hirschfelden, ")]
    public async Task TheDailyCardShowsTodaysMissionAndTheStreakOfTheDailyPage(string[] rewards, string today)
    {
        using var _ = new Culture("en-US").Set();
        var missions = ServiceSpy<IMissionsService>.Wrap(new MockMissionsService(), out var spy);
        var calendar = await new MockMissionsService().DailyAsync();
        calendar = calendar with { Missions = [.. calendar.Missions.Select(m => m with { Rewards = rewards })] };
        spy.Replace["DailyAsync"] = _ => Task.FromResult(calendar);
        Services.AddSingleton(missions);
        var cut = Window(await Service("events:christmas", true));

        Open(cut, "Missions");

        cut.WaitForAssertion(() => Assert.StartsWith(today, Read(cut, ".daily .today")));
        Assert.Equal(7, cut.FindAll(".streak li").Count);
        Assert.Single(cut.FindAll(".streak li[aria-current=date]"));
        Assert.Equal("/missions/daily", cut.Find(".daily a").GetAttribute("href"));
    }

    // ---- the competitions

    [Fact]
    public async Task TheCompetitionsShowTheOwnPlaceThePlaceToBeatAndThePrizes()
    {
        using var _ = new Culture("en-US").Set();
        var cut = Window(new Fake(await Data("events:christmas:full")));

        Open(cut, "Competitions");

        Assert.Equal(["Top Reindeer", "Top Fox", "Yule Cat", "Moose of the Week: Heaviest"], ReadAll(cut, ".now tbody a"));  // the whole event's first
        var first = cut.Find(".now tbody tr");
        Assert.Equal("14th, 30.5", Read(first.QuerySelector(".place .v")!));
        Assert.Equal("60.1", Read(first.QuerySelector(".third .v")!));
        Assert.Equal("600 / 300 / 200 em$", Read(first.QuerySelector(".prize")!));
        Assert.StartsWith("Highest score", Read(first.QuerySelector(".sub")!));
        Assert.DoesNotContain("Heaviest animal", Read(cut.FindAll(".now tbody tr")[3]));  // the name says what counts
        var ended = cut.FindAll(".later tbody tr").Single(r => r.QuerySelector("a")!.TextContent == "Roe Deer Week");
        Assert.Equal("You came 2nd: 225 em$", Read(ended.QuerySelector(".result")!));
    }

    [Theory]
    [InlineData("en", 1, "One")]
    [InlineData("en", 2, "Two")]
    [InlineData("en", 3, "Few")]
    [InlineData("en", 11, "Other")]
    [InlineData("en", 22, "Two")]
    [InlineData("fr", 1, "One")]
    [InlineData("fr", 21, "Other")]
    [InlineData("sv", 2, "One")]
    [InlineData("sv", 12, "Other")]
    [InlineData("de", 1, "Other")]
    public void APlaceHasTheOrdinalFormOfItsLanguage(string language, int place, string form) => Assert.Equal(form, EventWindow.OrdinalForm(language, place));

    // ---- the animals

    [Fact]
    public async Task TheVariantsOfAnAnimalShareACardAndSayTheirChances()
    {
        using var _ = new Culture("en-US").Set();
        var cut = Window(new Fake(await Data("events:christmas:full")));

        Open(cut, "Animals");

        Assert.Equal("Pick a map to see its animals", Read(cut, ".phead h1"));
        Assert.Equal(["Christmas Reindeer", "Clarice", "Christmas Fox", "Yule Cat", "Christmas Moose", "Christmas Roe Deer"], ReadAll(cut, ".animals h2"));
        var cards = cut.FindAll(".animals > li");
        Assert.Equal("10 % of female reindeer", Read(cards[1].QuerySelector(".chances li")!));
        Assert.Equal(["Hearth 50 %", "Evergreen 10 %", "Solstice 5 %"], cards[2].QuerySelectorAll(".chances li").Select(Read));
        Assert.Equal("Solstice 5 %", Read(cards[2].QuerySelector(".chances .rarest")!));
        Assert.Equal(["Classic every roe deer", "Snowy Spruce 10 % of bucks"], cards[5].QuerySelectorAll(".chances li").Select(Read));
        Assert.Equal(3, cards[2].QuerySelectorAll(".asset-slot").Length);
    }

    [Fact]
    public async Task AChosenMapShowsItsAnimalsAndTheHeadlineAnswers()
    {
        using var _ = new Culture("en-US").Set();
        var cut = Window(new Fake(await Data("events:christmas:full")));
        Open(cut, "Animals");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".maps")));

        cut.FindAll(".maps button").Single(b => Read(b) == "Hirschfelden").Click();

        Assert.Equal("2 animals in Hirschfelden", Read(cut, ".phead h1"));
        Assert.Equal(["Christmas Fox", "Christmas Roe Deer"], ReadAll(cut, ".animals h2"));
        Assert.Equal("Hirschfelden", Read(cut, ".maps [aria-pressed=true]"));

        cut.FindAll(".maps button")[0].Click();

        Assert.Equal("Pick a map to see its animals", Read(cut, ".phead h1"));
    }

    [Fact]
    public async Task AnAnimalWithoutReservesLivesOnEveryReserve()
    {
        var data = await Data("events:christmas");
        var cut = Window(new Fake(data with { Animals = [new("yule-cat", 49, null, null, null)] }));

        Open(cut, "Animals");

        Assert.Equal("every reserve", Read(cut, ".animals .about p"));
    }

    // ---- the store

    [Fact]
    public async Task TheStoreSaysWhereAnItemIsAlsoWonAndLeadsThere()
    {
        var cut = Window(new Fake(await Data("events:christmas:full")));
        Open(cut, "Store");
        var items = cut.FindAll(".shop li");

        Assert.Equal(["Also a mission reward"], items[0].QuerySelectorAll(".also button").Select(Read));
        Assert.Equal(["Also a mission reward", "and community gift"], items[2].QuerySelectorAll(".also button").Select(Read));
        Assert.Equal(["Also a community gift"], items[3].QuerySelectorAll(".also button").Select(Read));
        Assert.Equal("/store/item/971", items[0].QuerySelector("a")!.GetAttribute("href"));
        Assert.Equal("Open in the store: Santa Hat", items[0].QuerySelector("a")!.GetAttribute("aria-label"));

        items[0].QuerySelector(".also button")!.Click();

        Assert.Equal("Missions", Read(cut, ".nav[aria-current=page] .name"));
    }

    // ---- the time, the hunt and the settings

    [Theory]
    [InlineData(720, false)]
    [InlineData(6, true)]
    public async Task TheTimeLeftStandsOutOnTheLastDay(int hours, bool last)
    {
        var data = await Data("events:christmas");

        var cut = Window(new Fake(data with { End = DateTimeOffset.UtcNow.AddHours(hours) }));

        Assert.EndsWith(" left", Read(cut, ".left"));
        Assert.Equal(last, cut.Find(".left").ClassList.Contains("last"));
    }

    [Fact]
    public async Task TheEndIsTheTimeInTheViewersZone()
    {
        using var culture = new Culture("en-US").Set();
        var data = await Data();
        Services.AddSingleton<ISeasonalEventsService>(new Fake(data with { End = new(2030, 1, 15, 0, 0, 0, TimeSpan.Zero) }));

        var cut = Render<EventModal>(p => p.AddCascadingValue("Zone", TimeZoneInfo.FindSystemTimeZoneById("America/New_York")));

        cut.WaitForAssertion(() => Assert.Equal("Ends 2030-01-14 19:00", cut.Find(".left").GetAttribute("title")));
    }

    [Theory]
    [InlineData("18,19,20,21,22,23,0", "Hemmeldal: start between 18:00 and 00:00")]
    [InlineData("6,18", "Hemmeldal: start at 06:00, 18:00")]
    [InlineData("18", "Hemmeldal: start at 18:00")]
    [InlineData("18", "Hemmeldal, Whiterime Ridge: start at 18:00", "5,9")]
    [InlineData("18", "All maps: start at 18:00", "")]
    [InlineData("18", "Hemmeldal : commencez à 18:00", "5", "fr")]
    [InlineData(null, null)]
    public async Task HuntNowIsUnderTheHoursTheEventStartsAt(string? hours, string? line, string reserves = "5", string language = "en")
    {
        using var _ = new Culture("en-US").Set();
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(language);  // flows back with the test's own context

        var cut = Window(new Fake(await Data("events:christmas"), seasonal: new(true, "christmas_2026", [.. reserves.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse)], hours?.Split(',').Select(int.Parse).ToArray())));

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".settings")));  // the setting is read
        Assert.Equal(line, cut.FindAll(".hunt p").Select(Read).SingleOrDefault());
    }

    [Fact]
    public async Task WithoutACatalogueThereIsNoStartHoursLine()
    {
        Services.AddSingleton<IServersService>(new NoCatalogue());

        var cut = Window(new Fake(await Data("events:christmas"), seasonal: new(true, "christmas_2026", [5], [18])));

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".settings")));
        Assert.Empty(cut.FindAll(".hunt p"));
        Assert.Single(cut.FindAll(".hunt a"));
    }

    [Theory]
    [InlineData(true, "5", "/launch-map/1?map=6", null)]
    [InlineData(true, "0,1", "/dashboard", null)]  // no single main map
    [InlineData(false, "5", "/download", "hunter-resurgence://open")]  // the website opens the launcher, as the menu does
    public async Task HuntNowStartsAHuntAsTheMenuDoesAndClosesTheWindow(bool launcher, string reserves, string href, string? launch)
    {
        Services.AddSingleton<ISeasonalEventsService>(new Fake(await Data("events:christmas"), seasonal: new(true, "christmas_2026", [.. reserves.Split(',').Select(int.Parse)])));
        Services.GetRequiredService<HostMode>().Launcher = launcher;
        var modal = Services.GetRequiredService<ModalService>();
        modal.Show<EventModal>();
        var cut = Render<EventModal>();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".settings")));

        var hunt = cut.Find(".hunt a");

        Assert.Equal(href, hunt.GetAttribute("href"));
        Assert.Equal(launch, hunt.GetAttribute("data-launch"));
        hunt.Click();
        Assert.Null(modal.Type);
    }

    [Fact]
    public async Task TheWindowOfAPlayerWhoOptedOutSaysTheEventIsOffAndOffersTheSwitch()
    {
        Services.AddSingleton<ISeasonalEventsService>(await Service("events:running", false));
        var modal = Services.GetRequiredService<ModalService>();
        modal.Show<EventModal>();

        var cut = Render<EventModal>();

        cut.WaitForAssertion(() => Assert.Equal("The event is off for you.", Read(cut, ".offcard > p")));
        Assert.Equal("Halloween 2026", cut.Find("#event-title").TextContent);
        Assert.False(cut.Find("#play-events-inline").HasAttribute("checked"));
        Assert.Empty(cut.FindAll(".scroll"));
        Assert.Equal(typeof(EventModal), modal.Type);  // it stays open

        cut.Find("#play-events-inline").Change(true);  // turning it on shows the event's panel in the same window

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".scroll")));
        Assert.Empty(cut.FindAll(".offcard"));
    }

    [Fact]
    public async Task TurningTheEventOffAndOnLeavesTheFocusInTheWindow()
    {
        var events = await Service("events:running", true);
        var cut = Window(events);
        cut.WaitForAssertion(() => cut.Find(".settings > button"));
        cut.Find(".settings > button").Click();
        var before = JSInterop.Invocations["Blazor._internal.domWrapper.focus"].Count;

        cut.Find(".setup input").Change(false);

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".offcard")));
        Assert.Equal(before + 1, JSInterop.Invocations["Blazor._internal.domWrapper.focus"].Count);
        Assert.Equal(Referenced<ElementReference>(cut, "box").Id, Focused());

        cut.Find(".offcard input").Change(true);

        cut.WaitForAssertion(() => Assert.Equal(before + 2, JSInterop.Invocations["Blazor._internal.domWrapper.focus"].Count));
        Assert.Equal(Referenced<ElementReference>(cut, "box").Id, Focused());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWindowClosedWhileTheSettingIsSavedTakesNoFocus(bool on)
    {
        var saving = new TaskCompletionSource();
        Services.AddSingleton<ISeasonalEventsService>(new Fake(on ? await Data() : null, on) { Saving = saving });
        var cut = Render<EventModal>();
        if (on) cut.WaitForElement(".settings > button").Click();
        cut.WaitForElement(on ? ".setup input" : ".offcard input").Change(!on);
        var before = JSInterop.Invocations["Blazor._internal.domWrapper.focus"].Count;

        await DisposeComponentsAsync();
        await Renderer.Dispatcher.InvokeAsync(saving.SetResult);
        await Renderer.Dispatcher.InvokeAsync(() => { });

        Assert.Equal(before, JSInterop.Invocations["Blazor._internal.domWrapper.focus"].Count);  // the element is gone: a focus call would throw
    }

    [Fact]
    public async Task AnEventWithoutLevelsPromisesNoneAndCallsNoneReached()
    {
        using var _ = new Culture("en-US").Set();
        var data = await Data("events:christmas:full");

        var cut = Window(new Fake(data with { Campaign = data.Campaign! with { Tiers = [] }, Presents = data.Presents! with { Tiers = [] } }));

        Assert.Empty(cut.FindAll(".community"));
        Open(cut, "Presents");
        Assert.Empty(cut.FindAll(".community, .you h2"));
        Assert.Equal("4 of 10", Read(cut, ".you .bar b"));
    }

    [Fact]
    public async Task ACardSharedWithAnAnimalOfEveryReserveNamesEveryReserve()
    {
        using var _ = new Culture("en-US").Set();
        var data = await Data("events:christmas:full");
        var moose = data.Animals!.First(a => a.Key == "moose");

        var cut = Window(new Fake(data with { Animals = [moose with { Reserves = null }, moose with { Key = "moose-rime", Reserves = [4] }] }));
        Open(cut, "Animals");

        Assert.Equal("every reserve", Read(cut, ".animals .about p"));
    }

    [Fact]
    public async Task TheSettingsTurnTheEventOffAndEscapeClosesThemBeforeTheWindow()
    {
        Services.AddSingleton<ISeasonalEventsService>(await Service("events:running", true));
        var modal = Services.GetRequiredService<ModalService>();
        modal.Show<EventModal>();
        var cut = Render<EventModal>();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".settings")));
        Assert.Empty(cut.FindAll(".setup"));
        var escape = new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" };

        cut.Find(".settings > button").Click();
        Assert.Contains("Play seasonal events", Read(cut, ".setup"));
        Assert.Contains("Turn it off to hunt the normal animals", Read(cut, ".setup"));
        cut.Find(".event").KeyDown(escape);
        Assert.Empty(cut.FindAll(".setup"));
        // the focus stays in the window, so the next Escape reaches it
        Assert.Equal(Referenced<ElementReference>(cut, "settingsButton").Id, Focused());
        Assert.Equal(typeof(EventModal), modal.Type);

        cut.Find(".settings > button").Click();
        cut.Find("#play-events-inline").Change(false);

        cut.WaitForAssertion(() => Assert.Equal("The event is off for you.", Read(cut, ".offcard > p")));
    }

    [Fact]
    public async Task ALockedEventCannotBeTurnedOffAndSaysSo()
    {
        var cut = Window(await Service("events:locked", true));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".settings")));

        cut.Find(".settings > button").Click();

        Assert.Equal("This event can't be turned off.", Read(cut, ".setup .locked"));
        Assert.True(cut.Find("#play-events-inline").HasAttribute("disabled"));
        Assert.DoesNotContain("Turn it off", Read(cut, ".setup"));
    }

    // ---- the frame

    [Fact]
    public async Task TheCountsAreWrittenInTheUiCulture()
    {
        using var _ = new Culture("de-DE").Set();

        var cut = Window(new Fake(await Data("events:christmas:full")));

        Assert.Equal("3.000 so far", Read(cut, ".community .chead p"));
        Assert.Equal("11.000", ReadAll(cut, ".tiers .min")[^1]);
    }

    [Fact]
    public async Task TheWindowShowsTheTitleAndTheEventsScene()
    {
        var cut = Window(await Service("events:running", true));

        Assert.Equal("Halloween 2026", cut.Find("#event-title").TextContent);
        Assert.Equal("event-halloween_2026-background", cut.Find(".asset-slot.scene").TextContent);  // a picture slot without a picture shows its name
        Assert.Contains(AssetImages.Key("event-halloween_2026-scene"), Services.GetRequiredService<AssetImages>().Missing.Keys);  // listed as wanted while the background is drawn
    }

    // the real service reads the facts' coats, and each competition's prizes and animal, from the panel
    sealed class Panel(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.AbsolutePath == "/account/events/panel" ? body : """{"play":true,"event":{"name":"christmas_2026","define":"C","reserves":[]}}""", System.Text.Encoding.UTF8, "application/json"),
        });
    }

    [Fact]
    public async Task ThePanelsCoatsPrizesAndAnimalReachTheWindowsData()
    {
        var service = new ServerSeasonalEventsService(new HttpClient(new Panel("""
            {"name":"christmas_2026","title":"Christmas 2026","start":1,"end":1797292800,"missions":[],"items":[],
             "animals":[{"key":"reindeer","species":62,"coat":null,"reserves":[5],"rarity":null,"coats":[{"key":"midnight","percent":60},{"key":"royal","percent":1}]}],
             "competitions":[{"id":7,"name":"Top Reindeer","state":"running","from":1,"until":1797292800,"metric":"weight","order":"lowest","own":null,"top":[],
               "prizes":[{"place":1,"em":600,"gm":0,"trophy":"trophy-gold"},{"place":2,"em":300,"gm":10,"trophy":null}],"animal":"reindeer"},
               {"id":8,"name":"Old","state":"ended","from":1,"until":2,"metric":"score","own":null,"top":[]}],
             "presents":{"label":"x","reserves":[5],"qualify":1,"own":0,"qualified":false,"community":0,"types":[],"tiers":[]}}
            """)) { BaseAddress = new Uri("http://server.test") }, new ServerCookie { Value = "abc", Host = "site.test" },
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ServerSeasonalEventsService>.Instance);

        var data = (await service.PanelAsync())!;

        Assert.Equal([("midnight", 60.0), ("royal", 1.0)], data.Animals![0].Coats!.Select(c => (c.Key, c.Percent)));
        var comp = data.Competitions![0];
        Assert.Equal("reindeer", comp.Animal);
        Assert.Equal(("weight", "lowest"), (comp.Metric, comp.Order));
        Assert.Equal([new EventPrize(1, 600, 0, "trophy-gold"), new EventPrize(2, 300, 10, null)], comp.Prizes);
        Assert.Equal([false, true], data.Competitions.Select(c => c.Ended));
        Assert.Equal([5], data.Presents!.Reserves!);
    }

    [Theory]
    [InlineData(60, "60")]
    [InlineData(10, "10")]
    [InlineData(100.0 / 3, "33.3")]
    [InlineData(1, "1")]
    [InlineData(0.04, "0")]
    public void AShareIsWrittenInPercentWithAtMostOneDecimal(double percent, string text)
    {
        using var _ = new Culture("en-US").Set();

        Assert.Equal(text, EventWindow.Percent(percent));
    }

    [Fact]
    public void TheCommunityBarFillsOneEqualShareForEachReachedLevelAndTheProgressToTheNext()
    {
        (int, bool)[] levels = [(500, true), (1000, true), (1500, false), (2000, false), (2500, false)];

        Assert.Equal(49.6, EventWindow.Fill(levels, 1240), 6);
        Assert.Equal(40, EventWindow.Fill(levels, 1000), 6);  // exactly on a level, none of the next share yet
        Assert.Equal(100, EventWindow.Fill([(500, true)], 9000));
        Assert.Equal(0, EventWindow.Fill([(500, false), (900, false)], 0));
    }
}
