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

        public Task<Result> SetAsync(bool play) => Task.FromResult(Result.Success);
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
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".content")));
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
    public async Task TheWindowOfAPlayerWhoOptedOutSaysTheEventIsOffAndOffersTheSwitch()
    {
        Services.AddSingleton<ISeasonalEventsService>(await Service("events:running", false));
        var modal = Services.GetRequiredService<ModalService>();
        modal.Show<EventModal>();

        var cut = Render<EventModal>();

        cut.WaitForAssertion(() => Assert.Contains("event is off for you", cut.Find(".off p").TextContent));
        Assert.Equal("Halloween 2026", cut.Find("#event-title").TextContent);
        Assert.Contains("Play seasonal events", cut.Find(".off").TextContent);
        Assert.False(cut.Find("#play-events-inline").HasAttribute("checked"));
        Assert.Empty(cut.FindAll(".content"));
        Assert.Equal(typeof(EventModal), modal.Type);  // it stays open

        cut.Find("#play-events-inline").Change(true);  // turning it on shows the event's panel in the same window

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".content")));
        Assert.Empty(cut.FindAll(".off"));
    }

    [Theory]
    [InlineData("events:running", true)]
    [InlineData("events:locked", false)]
    public async Task TheWindowAdvisesTurningTheEventOffOnlyWhileItCanBeTurnedOff(string mock, bool advises)
    {
        Services.AddSingleton<ISeasonalEventsService>(await Service(mock, true));

        var cut = Render<EventModal>();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".content")));
        cut.WaitForAssertion(() => Assert.Equal(advises, cut.FindAll(".setting").Count == 1 && cut.Find(".setting").TextContent.Contains("Turn off")));  // at the foot of the window, with the setting
        Assert.Equal(!advises, cut.FindAll(".event-switch .locked").Count == 1);
        if (!advises) Assert.True(cut.Find("#play-events-inline").HasAttribute("disabled"));
    }

    // an event without a campaign (the Christmas one) shows the locked box too
    [Fact]
    public async Task ALockedEventWithoutACampaignShowsTheLockedBox()
    {
        var data = (await Data()) with { Campaign = null };
        Services.AddSingleton<ISeasonalEventsService>(new Kept(data, new SeasonalEvents(true, "christmas", [5], Locked: true)));

        var cut = Render<EventModal>();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".event-switch .locked")));
        Assert.True(cut.Find("#play-events-inline").HasAttribute("disabled"));
        Assert.Empty(cut.FindAll(".hero"));
    }

    // the window opens at once with the panel the banner kept; until the lock is known it advises nothing, and a refresh that fails does not bring the advice back
    sealed class Kept(EventPanelData panel, SeasonalEvents? known = null) : ISeasonalEventsService
    {
        public TaskCompletionSource<SeasonalEvents> Status { get; } = new();
        int panels;
        public Task<EventPanelData?> PanelAsync(bool fresh = false) => ++panels == 1 ? Task.FromResult<EventPanelData?>(panel) : Task.FromResult<EventPanelData?>(null);
        public Task<SeasonalEvents> GetAsync() => known is { } k ? Task.FromResult(k) : Status.Task;
        public Task<Result> SetAsync(bool play) => Task.FromResult(Result.Success);
    }

    [Fact]
    public async Task AKeptPanelShowsNoAdviceUntilTheLockIsKnownAndAFailedRefreshKeepsItSo()
    {
        var service = new Kept((await Service("events:locked", true).ContinueWith(t => t.Result.PanelAsync().Result))!);
        Services.AddSingleton<ISeasonalEventsService>(service);

        var cut = Render<EventModal>();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".content")));
        Assert.Empty(cut.FindAll(".setting"));  // the lock is not known yet
        service.Status.SetResult(new SeasonalEvents(true, "halloween_2026", [], Locked: true));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".event-switch .locked")));
        Assert.Empty(cut.FindAll(".setting"));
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
        Assert.Equal("Loading", window.Find(".event .loading").TextContent);
        Assert.Equal("Loading", window.Find(".event").GetAttribute("aria-label"));  // a name before the title is there
        Assert.Empty(window.FindAll(".content"));
        server.Gate.SetResult();
        window.WaitForAssertion(() => Assert.Equal("Halloween 2026", window.Find("#event-title").TextContent));
        Assert.Empty(window.FindAll(".loading"));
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
        window.Find(".pending .close").Click();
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

        cut.Find(".upnext .btn-primary").Click();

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
        cut.Find(".upnext .btn-primary").Click();  // a second read while the opening's refresh is still out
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

    [Fact]
    public async Task TheEndIsTheTimeInTheViewersZone()
    {
        using var culture = new Culture("en-US").Set();
        Services.AddSingleton<ISeasonalEventsService>(await Service("events:running", true));
        var cut = Render<EventModal>(p => p.AddCascadingValue("Zone", TimeZoneInfo.FindSystemTimeZoneById("America/New_York")));   // the end is 2026-12-15 00:00 UTC
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".content")));
        Assert.Contains("until 2026-12-14 19:00", cut.Find(".until").TextContent);
    }

    // a tab of the window by its name
    static void Open(IRenderedComponent<EventModal> cut, string name) => cut.FindAll(".nav button").First(b => b.TextContent.Trim() == name).Click();

    // the top three of each competition is behind its button
    static void OpenTops(IRenderedComponent<EventModal> cut) { for (var i = cut.FindAll(".cc .toggle").Count - 1; i >= 0; i--) cut.FindAll(".cc .toggle")[i].Click(); }

    static string[] Tabs(IRenderedComponent<EventModal> cut) => [.. cut.FindAll(".nav button").Select(b => b.TextContent.Trim())];

    [Fact]
    public async Task TheCountsAreWrittenInTheUiCulture()
    {
        using var _ = new Culture("de-DE").Set();

        var cut = Window(await Service("events:running", true));

        Assert.Equal("1.240", cut.Find(".hero .big-n").TextContent);
        Assert.Equal("2.500", cut.FindAll(".hero .tier .min")[4].TextContent);
    }

    [Fact]
    public async Task TheWindowShowsTheTitleTheEndAndThePictureOfTheEvent()
    {
        using var culture = new Culture("en-US").Set();
        var cut = Window(await Service("events:running", true));

        Assert.Equal("Halloween 2026", cut.Find("#event-title").TextContent);
        Assert.Contains("until 2026-12-15 00:00", cut.Find(".until").TextContent);
        Assert.Equal("event-halloween_2026-background", cut.Find(".asset-slot.scene").TextContent);  // a picture slot without a picture shows its name
    }

    [Theory]
    [InlineData("events:running", new[] { "Overview", "Campaign & presents", "Missions", "Competitions", "Store" })]
    [InlineData("events:christmas:full", new[] { "Overview", "Campaign & presents", "Animals", "Missions", "Competitions", "Store" })]
    public async Task TheWindowHasATabForEachKindOfDataTheEventHas(string mock, string[] tabs)
    {
        Assert.Equal(tabs, Tabs(Window(await Service(mock, true))));
    }

    [Fact]
    public async Task AnEventWithoutAnimalsOrCompetitionsHasNeitherTheirTabsNorTheirBlocks()
    {
        var data = await Data("events:christmas:full");

        var cut = Window(new Fake(data with { Animals = null, Competitions = [] }));

        Assert.Equal(["Overview", "Campaign & presents", "Missions", "Store"], Tabs(cut));
        Assert.Empty(cut.FindAll(".strip, .comps"));
    }

    // the texts follow the event's name without its year: the Halloween ones, the reindeer ones, and the neutral ones (no species, no silver) for a name without texts of its own
    [Theory]
    [InlineData("events:christmas", "christmas", "Hunt Christmas Reindeer in Hemmeldal", "Level 2 reward: 200 reindeer, 300 em$, trophy")]
    [InlineData("events:running", "halloween_2026", "Hunt Halloween Feral Hogs", "Level 2 reward: 1,000 hogs, 300 em$, lantern")]
    [InlineData("events:running", "easter_2027", "Hunt the event's animals", "Level 2 reward: 1,000 kills, 300 em$, trophy")]
    public async Task TheWindowsTextsFollowTheRunningEvent(string mock, string name, string rule, string tip)
    {
        using var _ = new Culture("en-US").Set();
        var cut = Window(new Fake((await Data(mock)) with { Name = name }));
        Open(cut, "Campaign & presents");

        Assert.StartsWith(rule, cut.Find(".phead .mut").TextContent);
        Assert.Equal(tip, cut.FindAll(".hero .tier")[1].GetAttribute("title"));
        cut.WaitForAssertion(() => Assert.Contains("Turn off \"Play seasonal events\"", cut.Find(".setting").TextContent));  // the advice to turn the event off is with the setting, not with the ammunition
    }

    [Fact]
    public async Task TheCommunityBarShowsTheReachedLevelsTheFillAndTheHogsToTheNextLevel()
    {
        using var _ = new Culture("en-US").Set();
        var cut = Window(await Service("events:running", true));

        Assert.Equal([true, true, false, false, false], cut.FindAll(".hero .tier").Select(t => t.ClassList.Contains("reached")));
        Assert.Equal(["150 em$", "300 em$", "350 em$", "400 em$", "500 em$"], cut.FindAll(".hero .tier .em").Select(e => e.TextContent));  // each level pays its own em$, not a running total
        Assert.StartsWith("Level 1 reward: 500 hogs, 150 em$, lantern", cut.FindAll(".hero .tier")[0].GetAttribute("title"));  // replaced by level 2: it says so
        Assert.Equal("Level 3 reward: 1,500 hogs, 350 em$, lantern", cut.FindAll(".hero .tier")[2].GetAttribute("title"));
        Assert.Equal("Level 5 reward: 2,500 hogs, 500 em$, lantern", cut.FindAll(".hero .tier")[4].GetAttribute("title"));
        Assert.Equal("trophy-halloween-2026-campaign-gold", cut.FindAll(".hero .tier .asset-slot")[4].TextContent);
        Assert.Equal("width:49.6%", cut.Find(".hero .bar.seg i").GetAttribute("style"));  // two levels of five (40%) and 240 of the 500 hogs to the third
        Assert.Equal("--n:5", cut.Find(".hero .bar.seg").GetAttribute("style"));  // one segment for each level
        Assert.Equal("1,240", cut.Find(".hero .big-n").TextContent);
        Assert.Contains("260 to the next tier", cut.Find(".hero .heads").TextContent);
        Assert.Contains("next", cut.FindAll(".hero .tier")[2].ClassList);
    }

    [Fact]
    public async Task TheLevelsEmIsItsOwnWhateverTheFacts()
    {
        using var _ = new Culture("en-US").Set();
        var data = await Data();
        int[] ems = [10, 20, 40, 5, 1];
        var own = data with { Campaign = data.Campaign! with { Tiers = [.. data.Campaign.Tiers.Select((t, i) => t with { Em = ems[i] })] } };

        var cut = Window(new Fake(own));

        Assert.Equal(["10 em$", "20 em$", "40 em$", "5 em$", "1 em$"], cut.FindAll(".hero .tier .em").Select(e => e.TextContent));
        Assert.Contains("40 em$", cut.FindAll(".hero .tier")[2].GetAttribute("title"));
    }

    [Theory]
    [InlineData(2, new[] { true, false, false, false, false })]  // the lantern of level 2 is the one given; 3 to 5 may still be
    [InlineData(5, new[] { true, true, true, true, false })]
    [InlineData(0, new[] { false, false, false, false, false })]
    public async Task OnlyTheReachedLanternsBelowTheHighestReachedAreReplaced(int reached, bool[] replaced)
    {
        var data = await Data();
        var cut = Window(new Fake(data with { Campaign = data.Campaign! with { Tiers = [.. data.Campaign.Tiers.Select((t, i) => t with { Reached = i < reached })] } }));

        Assert.Equal(replaced, cut.FindAll(".hero .tier").Select(t => t.ClassList.Contains("replaced")));
        Assert.All(cut.FindAll(".hero .tier"), t => Assert.Contains("hogs", t.GetAttribute("title")));  // a replaced lantern keeps its tooltip
        Assert.Equal(replaced, cut.FindAll(".hero .tier").Select(t => t.GetAttribute("title")!.Contains("prize not given: a higher level is reached")));
    }

    [Fact]
    public async Task WhenEveryLevelIsReachedTheBarIsFullAndTheTextSaysSo()
    {
        var data = await Data();
        var all = data with { Campaign = data.Campaign! with { Community = 2600, Tiers = [.. data.Campaign.Tiers.Select(t => t with { Reached = true })] } };

        var cut = Window(new Fake(all));

        Assert.Equal(5, cut.FindAll(".hero .tier.reached").Count);
        Assert.Equal("width:100%", cut.Find(".hero .bar.seg i").GetAttribute("style"));
        Assert.Contains("All prizes reached!", cut.Find(".hero .heads").TextContent);
        Assert.Empty(cut.FindAll(".hero .tier.next"));
    }

    [Fact]
    public async Task TheOwnBarShowsTheHogsToQualifyAndNoRewardYet()
    {
        var cut = Window(await Service("events:running", true));

        Assert.Equal("Your score: 18 hogs · 12 to qualify", cut.Find(".ownrow .line").TextContent);
        Assert.Equal("width:60%", cut.Find(".ownrow .bar i").GetAttribute("style"));
        Assert.Empty(cut.FindAll(".ownrow .chip"));  // not qualified: nothing is paid
        Assert.Equal("none yet", cut.FindAll(".mine .r b")[1].TextContent);
    }

    [Fact]
    public async Task AQualifiedPlayerSeesTheFullBarTheCongratulationAndTheRewardOfTheHighestLevelOnly()
    {
        using var _ = new Culture("en-US").Set();
        var cut = Window(await Service("event:qualified", true));

        Assert.Equal("Qualified for the community prizes!", cut.Find(".ownrow .line").TextContent);
        Assert.Equal("width:100%", cut.Find(".ownrow .bar i").GetAttribute("style"));  // 34 of 30 is not above the bar
        Assert.Equal("Reward now: 300 em$ · highest tier only", cut.Find(".ownrow .chip").TextContent);  // levels 1 and 2 are reached: 300, not 450
        Assert.Equal("300 em$", cut.FindAll(".mine .r b")[1].TextContent);
        Assert.Equal("qualified ✓ 34", cut.FindAll(".mine .r b")[0].TextContent);
    }

    [Fact]
    public async Task TheOwnBarIsNeverEmpty()
    {
        var data = await Data();

        var cut = Window(new Fake(data with { Campaign = data.Campaign! with { Own = 0 } }));

        Assert.Equal("width:1%", cut.Find(".ownrow .bar i").GetAttribute("style"));
        Assert.Equal("Your score: 0 hogs · 30 to qualify", cut.Find(".ownrow .line").TextContent);
    }

    [Theory]
    [InlineData("events:running", 9)]
    [InlineData("event:qualified", 5)]
    public async Task TheBoardListsTheTopThreeAndSaysAnOwnRankBelowThem(string mock, int rank)
    {
        var cut = Window(await Service(mock, true));
        Open(cut, "Campaign & presents");

        var rows = cut.FindAll(".board .row");
        Assert.Equal(["1", "2", "3"], rows.Select(r => r.QuerySelector(".n")!.TextContent));
        Assert.Equal("/profile/Nightfall", rows[0].QuerySelector("a")!.GetAttribute("href"));
        Assert.Empty(cut.FindAll(".board .row.own"));
        Assert.Equal($"Your rank: {rank}", cut.Find(".board .rank").TextContent);  // below the top 3: the line says it
        Assert.Equal("200 hogs", rows[0].QuerySelector(".count")!.TextContent);  // right-aligned count with its word
    }

    [Theory]
    [InlineData(77, "Your rank: 77")]  // outside the list
    [InlineData(null, "You are not ranked yet.")]
    public async Task TheBoardSaysAnOwnRankOutsideTheListAndToldAPlayerWithoutOneSo(int? rank, string says)
    {
        var data = await Data();

        var cut = Window(new Fake(data with { Campaign = data.Campaign! with { Leaderboard = data.Campaign.Leaderboard with { Rank = rank } } }));
        Open(cut, "Campaign & presents");

        Assert.Equal(says, cut.Find(".board .rank").TextContent);
        Assert.Empty(cut.FindAll(".board .row.own"));
    }

    [Fact]
    public async Task TheCampaignTabListsTheLevelsWithTheirStateAndSaysOnlyTheHighestIsPaid()
    {
        var cut = Window(await Service("events:running", true));
        Open(cut, "Campaign & presents");

        Assert.Equal(["reached", "reached", "Next", "Locked", "Locked"], cut.FindAll(".hero.big .tier .st .tx").Select(s => s.TextContent));
        Assert.Contains("Only the highest tier reached is paid", cut.Find(".hero.big > .note").TextContent);
    }

    [Fact]
    public async Task TheMissionsTabListsItsObjectivesFoldedAndItsRewardsWithPictures()
    {
        using var _ = new Culture("en-US").Set();
        var cut = Window(await Service("events:running", true));
        Open(cut, "Missions");

        Assert.Contains("Progressive Pursuits", cut.Find(".mission h3").TextContent);
        Assert.Contains("Finish them all to gain the trophy.", cut.Find(".mission .desc").TextContent);
        Assert.Equal("Mission 1201", cut.Find(".mission .kicker").TextContent);
        Assert.Equal("18 / 30", cut.Find(".mission .count").TextContent);
        Assert.Equal(30, cut.FindAll(".pips i").Count);
        Assert.Equal(18, cut.FindAll(".pips i.on").Count);
        var tiles = cut.FindAll(".rw4 .reward").Select(r => r.TextContent.Trim()).ToList();
        Assert.Equal(["15,000gm$", "450em$", "13items"], tiles[..3]);
        Assert.EndsWith("Halloween 2026 Mission", tiles[3]);  // the item rewards are counted from their "6×" names
        Assert.Equal("trophy-halloween-2026-mission", cut.FindAll(".rw4 .asset-slot")[0].TextContent);
        Assert.Single(cut.FindAll(".mission .btn-primary"));  // an available mission is activated here
        Assert.Equal("OL", cut.Find(".objectives").TagName);
        Assert.Equal(12, cut.FindAll(".objectives li:not(.fold)").Count);  // the 18 done ones are folded
        Assert.Equal("✓ 18 objectives done · show", cut.Find(".objectives .fold button").TextContent);
        Assert.Single(cut.FindAll(".objectives li.soon"));

        cut.Find(".objectives .fold button").Click();

        Assert.Equal(30, cut.FindAll(".objectives li:not(.fold)").Count);
        Assert.Equal(18, cut.FindAll(".objectives li.done").Count);
        Assert.Equal(18, cut.FindAll(".objectives input[checked]").Count);
        Assert.All(cut.FindAll(".objectives li:not(.fold)"), o => Assert.Contains("Harvest a Halloween Feral Hog.", o.TextContent));
        Assert.Equal("true", cut.Find(".objectives .fold button").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task AFinishedMissionIsMarkedAndNotRepeatedAndTheChristmasWindowLinksToTheDailyMissions()
    {
        var done = await Data("events:christmas");
        var cut = Window(new Fake(done with { Missions = [done.Missions[0] with { Mission = done.Missions[0].Mission with { State = "completed" } }] }));
        Assert.Equal("/missions/daily", cut.Find(".dailies a").GetAttribute("href"));
        Assert.Empty(cut.FindAll(".upnext .objs, .upnext .btn-primary"));
        Assert.EndsWith(" Completed", cut.Find("#event-next + h3").TextContent);  // a space before the badge

        Open(cut, "Missions");

        Assert.Equal("Completed", cut.Find(".mission .state").TextContent);
        Assert.Empty(cut.FindAll(".mission .objectives, .mission .rw4, .mission .btn"));
        Assert.Equal("/missions/daily", cut.Find(".dailies a").GetAttribute("href"));
    }

    [Fact]
    public async Task AnActiveEventMissionsTitleStandsApartFromItsBadge()
    {
        using var _ = new Culture("en-US").Set();
        var data = await Data("events:running");
        var cut = Window(new Fake(data with { Missions = [data.Missions[0] with { Mission = data.Missions[0].Mission with { State = "active" } }] }));
        Open(cut, "Missions");

        Assert.EndsWith(" Active", cut.Find(".mission h3").TextContent);
    }

    [Fact]
    public async Task AnEventWithoutDailyTextsOfItsOwnHasNoDailyMissionsBlock()
    {
        var cut = Window(new Fake(await Data()));

        Assert.Empty(cut.FindAll(".dailies"));  // the Halloween event has no daily missions of its own
    }

    [Fact]
    public async Task TheCompetitionsTabGroupsThemByTheirWeekAndShowsPrizesPortraitsAndStanding()
    {
        var cut = Window(await Service("events:christmas:full", true));
        Open(cut, "Competitions");

        var lanes = cut.FindAll(".lane");
        Assert.Equal(6, lanes.Count);
        Assert.Equal(["Top Reindeer", "Top Fox", "Yule Cat"], lanes[0].QuerySelectorAll("h3 a").Select(a => a.TextContent));  // the whole event first
        Assert.Equal("Whole event", lanes[0].QuerySelector("h3")!.TextContent);
        Assert.Contains("whole", lanes[0].ClassList);
        Assert.Equal(["Roe Deer Week"], lanes[1].QuerySelectorAll("h3 a").Select(a => a.TextContent));  // the ended week, by its start
        Assert.Equal(["Moose of the Week: Heaviest"], lanes[2].QuerySelectorAll("h3 a").Select(a => a.TextContent));
        Assert.Equal(1, cut.FindAll(".lane.whole").Count);
        Assert.Equal(5, cut.FindAll(".wkbar > span").Count);  // the weeks of the other lanes, as the timeline
        var reindeer = cut.FindAll(".cc")[0];
        Assert.Equal("event-christmas-animal-reindeer", reindeer.QuerySelector(".cph .asset-slot")!.TextContent);  // the competition's animal
        Assert.Equal(["1 600 em$", "2 300 em$", "3 200 em$"], reindeer.QuerySelectorAll(".medal").Select(m => m.TextContent));
        Assert.Equal("Highest score", reindeer.QuerySelector(".ct .mut")!.TextContent);
        Assert.Equal("Your place: 14 (30.5)", reindeer.QuerySelector(".place")!.TextContent);
        Assert.Equal(["trophy-christmas-2026-competition-gold", "trophy-christmas-2026-competition-silver", "trophy-christmas-2026-competition-bronze"], cut.FindAll(".trophies .asset-slot").Select(s => s.TextContent));
        var whitetail = cut.FindAll(".cc").Single(c => c.QuerySelector("h3 a")!.TextContent == "Whitetail Week");
        Assert.Equal("trophy-christmas-2026-competition-gold", whitetail.QuerySelector(".cph .asset-slot")!.TextContent);  // no animal: the first prize's trophy
        Assert.Equal("Upcoming", whitetail.QuerySelector(".stp")!.TextContent);
    }

    [Fact]
    public async Task TheOverviewListsTheRunningCompetitionsAndLeadsToTheTab()
    {
        var cut = Window(await Service("events:christmas:full", true));

        Assert.Equal(["Top Reindeer", "Top Fox", "Moose of the Week: Heaviest", "Yule Cat"], cut.FindAll(".comps .live b").Select(b => b.TextContent));  // the running ones, not the upcoming
        Assert.Equal("All 8 competitions", cut.Find(".comps .btn").TextContent);

        cut.Find(".comps .btn").Click();

        Assert.Equal("Competitions", cut.Find(".nav button.on").TextContent.Trim());
    }

    [Fact]
    public async Task TheWindowHasACompetitionsBlockWithTheRunningOnesPlaceAndTopThreeAndTheUpcomingOnesStart()
    {
        var cut = Window(new Fake(await Data()));
        Open(cut, "Competitions");
        OpenTops(cut);

        var items = cut.FindAll(".cc");
        Assert.Equal(["Moose of the Week 2", "Top Reindeer", "Yule Cat"], items.Select(a => a.QuerySelector("h3 a")!.TextContent));  // by their window: the moose week (5 days) ends first
        var (moose, reindeer, yule) = (items[0], items[1], items[2]);
        Assert.Equal("/competitions/details/1000001", reindeer.QuerySelector("h3 a")!.GetAttribute("href"));
        Assert.Equal("Your place: 4 (830.8)", reindeer.QuerySelector(".place")!.TextContent);
        Assert.Equal(["Nightfall", "OldTom", "Ironside"], reindeer.QuerySelectorAll("ol.top a").Select(a => a.TextContent));
        Assert.Equal("The podium starts at 840.1 (place 3).", reindeer.QuerySelector(".note")!.TextContent);
        Assert.Equal("4 You 830.8", string.Join(" ", reindeer.QuerySelectorAll("ol.top li.mine span").Select(x => x.TextContent).Where(x => x.Length > 0)));  // below the podium: the own row follows the top three
        Assert.Equal("Ongoing", reindeer.QuerySelector(".stp")!.TextContent);
        Assert.Equal("Upcoming", yule.QuerySelector(".stp")!.TextContent);
        Assert.Null(moose.QuerySelector(".place"));  // an unranked player reads the hint alone, not "Not ranked" and then the same again
        Assert.StartsWith("You are not ranked yet.", moose.QuerySelector(".note")!.TextContent);
        Assert.StartsWith("Starts ", yule.QuerySelector(".me")!.TextContent);
        Assert.Empty(yule.QuerySelectorAll(".place, ol.top"));  // an upcoming one has only its start
        Assert.Empty(cut.FindAll(".medal"));  // no prizes in the panel: no chips
    }

    [Fact]
    public async Task AnEventWithoutCompetitionsHasNoBlock()
    {
        var cut = Window(new Fake((await Data()) with { Competitions = [] }));

        Assert.Empty(cut.FindAll("section.comps"));
    }

    [Fact]
    public async Task APlayerOnThePodiumIsMarkedInTheTopThreeAndGetsNoSecondRow()
    {
        var data = await Data();
        var comp = data.Competitions![0] with { Own = new(2, "871.9") };

        var cut = Window(new Fake(data with { Competitions = [comp] }));
        Open(cut, "Competitions");
        OpenTops(cut);

        var rows = cut.FindAll(".cc ol.top li");
        Assert.Equal(3, rows.Count);
        Assert.Equal([false, true, false], rows.Select(r => r.ClassList.Contains("mine")));
        Assert.Equal("true", rows[1].GetAttribute("aria-current"));
        Assert.Equal("You are on the podium.", cut.Find(".cc .note").TextContent);
    }

    [Fact]
    public async Task ATieAtPlaceTwoLeavesNoEmptyHintParagraph()
    {
        var data = await Data();
        var comp = data.Competitions![0] with { Own = new(4, "30.5"), Top = [new(1, "A", "avatar-2", "9"), new(2, "B", "avatar-3", "8"), new(2, "C", "avatar-5", "8")] };

        var cut = Window(new Fake(data with { Competitions = [comp] }));
        Open(cut, "Competitions");
        OpenTops(cut);

        Assert.Empty(cut.FindAll(".cc .note"));
        Assert.Equal("true", cut.Find(".cc ol.top li.mine").GetAttribute("aria-current"));
    }

    [Theory]
    [InlineData(74, "until ", "3d 1h left", false)]  // 3 days 2 hours less a moment
    [InlineData(5, "Last day: ends ", "left", true)]
    public async Task TheFactsShowTheEndTheTimeLeftAndTheLastDay(int hours, string until, string left, bool last)
    {
        using var _ = new Culture("en-US").Set();
        var data = await Data("events:christmas");

        var cut = Window(new Fake(data with { End = DateTimeOffset.UtcNow.AddHours(hours) }));

        Assert.StartsWith(until, cut.Find(".facts .until").TextContent);
        Assert.Equal(last, cut.Find(".facts .until").ClassList.Contains("last"));
        Assert.Contains(left, cut.Find(".facts .left").TextContent.Replace('\u00A0', ' '));
    }

    [Fact]
    public async Task TheWindowSaysWhereAndAtWhatHoursToHuntAndWhereEachAnimalLives()
    {
        using var _ = new Culture("en-US").Set();

        var cut = Window(await Service("events:christmas", true));

        cut.WaitForAssertion(() => Assert.Equal("Where: Hirschfelden, Hemmeldal, Val-des-Bois, Bushrangers Run, Whiterime Ridge", cut.Find(".where .map").TextContent));
        Assert.Equal("Hunts can start between 18:00 and 00:00.", cut.Find(".where .when").TextContent);
        var rows = cut.FindAll(".where .wh dt").Zip(cut.FindAll(".where .wh dd"), (a, b) => a.TextContent + " | " + b.TextContent).ToList();
        Assert.Contains("Christmas Reindeer, Clarice, Yule Cat | Hemmeldal", rows);  // the animals of one set of reserves, from the facts' list
        Assert.Contains("Christmas Roe Deer, Christmas Roe Deer: Snowy Spruce | Hirschfelden, Hemmeldal, Val-des-Bois", rows);
    }

    [Fact]
    public async Task TheWindowsWhereListsTheReservesWhereOnlyAnAnimalOfTheEventIsDrawn()
    {
        using var _ = new Culture("en-US").Set();
        var panel = await Data("events:christmas");

        var cut = Window(new Fake(panel, seasonal: new(true, "christmas_2026", [5], Drawn: [4, 9])));

        cut.WaitForAssertion(() => Assert.Equal("Where: Hirschfelden, Hemmeldal, Whiterime Ridge", cut.Find(".where .map").TextContent));
    }

    [Theory]
    [InlineData("18", "Hunts start at 18:00.")]
    [InlineData("6,18", "Hunts start at 06:00, 18:00.")]
    public async Task WithoutTheCatalogueTheWhereLineIsLeftOutAndASingleHourOrHoursWithGapsAreListed(string hours, string expected)
    {
        using var _ = new Culture("en-US").Set();
        Services.AddSingleton<IServersService>(new NoCatalogue());
        var panel = await Data("events:christmas");

        var cut = Window(new Fake(panel, seasonal: new(true, "christmas_2026", [5], [.. hours.Split(',').Select(int.Parse)])));

        cut.WaitForAssertion(() => Assert.Equal(expected, cut.Find(".where .when").TextContent));
        Assert.Empty(cut.FindAll(".where .map"));  // an event on one reserve never says "every reserve" because the names are missing
    }

    [Fact]
    public async Task TheOverviewFollowsTheOrderOfWhatToDo()
    {
        var cut = Window(await Service("events:christmas", true));

        Assert.Equal(["hero", "strip", "two"], cut.FindAll(".page > *").Select(e => e.ClassList.First()));
        Assert.Equal(["event-where", "event-dailies", "event-next"], cut.FindAll(".rrail > section h2").Select(h => h.Id));
        Assert.Equal(["Find the presents!", "Live competitions"], cut.FindAll(".two h2").Select(h => h.TextContent));
    }

    [Fact]
    public async Task ThePresentColoursAreShownWithTheirTranslatedNames()
    {
        var old = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("de");
        try
        {
            var cut = Window(await Service("events:christmas:full", true));

            var names = cut.FindAll(".colours li b").Select(x => x.TextContent).ToList();
            Assert.Contains("Gold", names);
            Assert.Contains("Rot", names);
            Assert.DoesNotContain("Golden", names);
        }
        finally { System.Globalization.CultureInfo.CurrentUICulture = old; }
    }

    [Fact]
    public async Task EachPresentColourShowsWhatItPaysAndItsOwnPicture()
    {
        var cut = Window(await Service("events:christmas:full", true));

        Assert.Equal(["40 gm$", "50 gm$", "60 gm$", "100 gm$", "150 gm$", "10 em$ + 300 gm$"], cut.FindAll(".presents .colours li > span:last-child").Select(s => s.TextContent));
        Assert.Equal("event-christmas-present-golden", cut.FindAll(".presents .colours .asset-slot")[5].TextContent);
    }

    [Theory]
    [InlineData("events:running", true)]
    [InlineData("events:christmas", false)]
    public async Task TheOverviewSaysSilverOnlyAtHalloween(string mock, bool note)
    {
        var cut = Window(await Service(mock, true));

        var notes = cut.FindAll(".page .ammo");
        if (note) Assert.Contains("silver ammunition disqualifies the kill", Assert.Single(notes).TextContent);
        else Assert.Empty(notes);
    }

    [Fact]
    public async Task ThePresentsShowTheCommunityBarAndGiftsFirstAndTheOwnShareAfterThem()
    {
        var cut = Window(await Service("events:christmas:short", true));

        var parts = cut.FindAll(".presents > .bar, .presents > ol.tiers, .presents > .own").Select(e => e.ClassList.Contains("own") ? "own" : e.ClassList.Contains("bar") ? "bar" : "tiers");
        Assert.Equal(["bar", "tiers", "own"], parts);
        Assert.Contains("6 more", cut.Find(".presents .own .line").TextContent);
    }

    [Fact]
    public async Task TheAnimalsTabShowsEachCardsPictureNameWhereAndRarity()
    {
        using var _ = new Culture("en-US").Set();
        var data = await Data("events:christmas");

        var cut = Window(new Fake(data));
        Open(cut, "Animals");

        var cards = cut.FindAll(".acard");
        Assert.Equal(data.Animals!.Count, cards.Count);
        var roe = cards.Single(c => c.QuerySelector("h3")!.TextContent == "Christmas Roe Deer: Snowy Spruce");
        Assert.Equal("About 10 % of roe bucks", roe.QuerySelector(".callout")!.TextContent);
        Assert.Equal("Hirschfelden, Hemmeldal, Val-des-Bois", roe.QuerySelector(".amaps")!.TextContent);
        Assert.Equal("event-christmas-animal-roe-snowy-spruce", roe.QuerySelector(".asset-slot")!.TextContent);
        var moose = cards.Single(c => c.QuerySelector("h3")!.TextContent == "Christmas Moose");
        Assert.Equal("Replaces every moose on its maps", moose.QuerySelector(".callout")!.TextContent);
    }

    [Fact]
    public async Task ACoatShowsItsShareInPercent()
    {
        using var _ = new Culture("en-US").Set();
        var cut = Window(await Service("events:christmas:full", true));
        Open(cut, "Animals");

        var reindeer = cut.FindAll(".acard")[0];
        Assert.Equal(["Midnight", "Nordic", "Frost", "Royal"], reindeer.QuerySelectorAll(".coats li span").Select(s => s.TextContent));
        Assert.Equal(["60 %", "35 %", "4 %", "1 %"], reindeer.QuerySelectorAll(".coats li b").Select(b => b.TextContent));
        Assert.Equal("60 %", reindeer.QuerySelector(".coats li")!.GetAttribute("title"));
        Assert.Equal("--w:60%", reindeer.QuerySelector(".coats li i")!.GetAttribute("style"));
        Assert.Equal("Clarice coat", cut.FindAll(".acard")[1].QuerySelectorAll(".coats li span")[3].TextContent);
    }

    [Fact]
    public async Task TheMapChipsShowTheAnimalsOfThatReserveAndTheOnesOnEveryReserve()
    {
        var data = await Data("events:christmas:full");
        var cut = Window(new Fake(data with { Animals = [.. data.Animals!, new("fox", 14, null, null, null)] }));
        Open(cut, "Animals");
        Assert.Equal(["All maps", "Hirschfelden", "Hemmeldal", "Val-des-Bois", "Bushrangers Run", "Whiterime Ridge"], cut.FindAll(".chips .chip").Select(c => c.TextContent));
        Assert.Equal(11, cut.FindAll(".acard").Count);

        cut.FindAll(".chips .chip").First(c => c.TextContent == "Bushrangers Run").Click();

        Assert.Equal(["Christmas Fox: Hearth", "Christmas Fox: Evergreen", "Christmas Fox: Solstice", "fox"], cut.FindAll(".acard h3").Select(h => h.TextContent).Select(x => x == "Events.Animal.fox" ? "fox" : x));  // the three foxes live there, so does an animal without reserves
        Assert.Equal("true", cut.Find(".chips .chip.on").GetAttribute("aria-pressed"));
        Assert.Equal("every reserve", cut.FindAll(".acard .amaps").Last().TextContent);
    }

    [Fact]
    public async Task TheStoreTabShowsTheItemsTheirGiftsAndTheCommunityGifts()
    {
        var cut = Window(await Service("events:christmas:full", true));
        Open(cut, "Store");

        Assert.Equal(["Santa Hat", "Holiday Beanie", "Holiday Sweater", "Happy Camper Heated Tent"], cut.FindAll(".scard h3").Select(h => h.TextContent));
        Assert.Equal("/store/item/383", cut.FindAll(".scard a")[2].GetAttribute("href"));
        Assert.Equal("Also a community gift at 600 presents", cut.FindAll(".scard")[2].QuerySelector("p")!.TextContent);
        Assert.Null(cut.FindAll(".scard")[0].QuerySelector("p"));  // not a gift
        Assert.Equal(["Received", "Received", "Next", "Locked"], cut.FindAll(".gifts-card .gifts .status").Select(s => s.TextContent));
        Assert.Equal("item-383", cut.FindAll(".scard .asset-slot")[2].TextContent);  // the launcher's item slot
    }

    [Fact]
    public async Task AnAnimalWithoutReservesLivesOnEveryReserve()
    {
        using var _ = new Culture("en-US").Set();
        var data = await Data("events:christmas");

        var cut = Window(new Fake(data with { Animals = [new("fox", 14, null, null, null)] }));
        Open(cut, "Animals");

        Assert.Equal("every reserve", cut.Find(".acard .amaps").TextContent);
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
        Assert.Equal([5], data.Presents!.Reserves);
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

    [Theory]
    [InlineData(0, 30, 1)]  // never empty
    [InlineData(18, 30, 60)]
    [InlineData(34, 30, 100)]  // never above the bar
    public void TheOwnBarIsBetweenOneAndOneHundredPercent(int own, int qualify, int percent)
    {
        Assert.Equal(percent, EventWindow.Own(own, qualify));
    }

    [Fact]
    public void TheRewardNowIsTheHighestReachedLevelsOnlyAndOnlyForAQualifiedPlayer()
    {
        CampaignTier[] tiers = [new(1, 100, 150, "t1", true), new(2, 200, 300, "t2", true), new(3, 300, 450, "t3", false)];
        var campaign = new EventCampaign(10, 12, true, 250, tiers, new(null, []), DateTimeOffset.UnixEpoch);

        Assert.Equal(300, EventWindow.RewardNow(campaign));
        Assert.Equal(0, EventWindow.RewardNow(campaign with { Qualified = false }));
        Assert.Equal(0, EventWindow.RewardNow(campaign with { Tiers = [.. tiers.Select(t => t with { Reached = false })] }));
    }

    [Fact]
    public void ItemRewardsAreCountedFromTheirNames()
    {
        MissionReward[] rewards = [new("gm", 5, null, "5 gm$", null), new("item", null, 1, "6× First Aid Kit", null), new("item", null, 2, "Wind Indicator", null), new("item", null, 3, "2× Face Paint", null), new("trophy", null, null, "3× not an item", null)];

        Assert.Equal(9, EventWindow.Items(rewards));
    }

    [Fact]
    public void CompetitionsShareALaneWhenTheyShareTheirWindowAndTheEventsOwnIsTheWholeLane()
    {
        var start = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var end = start.AddDays(30);
        EventCompetition C(long id, int from, int until, bool running = true) => new(id, "c" + id, running, start.AddDays(from), start.AddDays(until), null, []);

        var lanes = EventWindow.Lanes([C(1, 10, 17), C(2, 0, 30), C(3, 10, 17, false), C(4, 5, 30), C(5, 0, 7)], start, end);

        Assert.Equal([(true, new long[] { 2 }), (false, new long[] { 5 }), (false, new long[] { 4 }), (false, new long[] { 1, 3 })], lanes.Select(l => (l.Whole, l.Items.Select(c => c.Id).ToArray())));
        Assert.Equal(start.AddDays(10), lanes[3].From);
    }

    [Fact]
    public async Task AnEndedCompetitionShowsItsFinalTopThreeAndTheOwnPlaceButNoHint()
    {
        using var _ = new Culture("en-US").Set();
        var cut = Window(await Service("events:christmas:full", true));
        Open(cut, "Competitions");
        OpenTops(cut);

        var ended = cut.FindAll(".cc").Single(c => c.QuerySelector("h3 a")!.TextContent == "Roe Deer Week");

        Assert.Contains("end", ended.ClassList);
        Assert.Equal("Ended", ended.QuerySelector(".stp")!.TextContent);
        Assert.Equal("Your place: 2 (54.2)", ended.QuerySelector(".place")!.TextContent);
        Assert.Equal(["Frostbite", "OldTom", "Snowshoe"], ended.QuerySelectorAll("ol.top a").Select(a => a.TextContent));
        Assert.Null(ended.QuerySelector(".note"));  // nothing left to win
    }

    [Theory]
    [InlineData(new int[0], "every reserve")]
    [InlineData(new[] { 5, 8 }, "Hemmeldal, Bushrangers Run")]
    public async Task ThePresentsRowSaysWhereTheyLie(int[] on, string where)
    {
        using var _ = new Culture("en-US").Set();
        var data = await Data("events:christmas:full");

        var cut = Window(new Fake(data with { Presents = data.Presents! with { Reserves = on } }));

        Assert.Equal("Presents", cut.Find(".where .wh dt").TextContent);
        Assert.Equal(where, cut.Find(".where .wh dd").TextContent);
    }

    [Fact]
    public async Task TheMissionsTabShowsTheDailyStreakOfTheDailyPage()
    {
        using var _ = new Culture("en-US").Set();
        var cut = Window(await Service("events:christmas", true));
        Open(cut, "Missions");

        cut.WaitForAssertion(() => Assert.Equal(7, cut.FindAll(".streak li").Count));
        var today = cut.FindAll(".streak li.today");
        Assert.Single(today);
        Assert.Equal("date", today[0].GetAttribute("aria-current"));
        Assert.Matches(@"^Day \d+$", today[0].QuerySelector("span")!.TextContent);
        Assert.All(cut.FindAll(".streak li"), li => Assert.Matches(@"^(Protected|[\d,]+ gm\$)$", li.QuerySelector("b")!.TextContent));
    }


    [Theory]
    [InlineData(new[] { "100 gm$", "Next special reward: a trophy" }, "100 gm$")]
    [InlineData(new string[0], "")]
    public async Task TheDailyCardShowsOnlyTodaysFirstRewardLine(string[] rewards, string shown)
    {
        using var _ = new Culture("en-US").Set();
        var missions = ServiceSpy<IMissionsService>.Wrap(new MockMissionsService(), out var spy);
        var calendar = await new MockMissionsService().DailyAsync();
        calendar = calendar with { Missions = [.. calendar.Missions.Select(m => m with { Rewards = rewards })] };
        spy.Replace["DailyAsync"] = _ => Task.FromResult(calendar);
        Services.AddSingleton(missions);
        var cut = Window(await Service("events:christmas", true));
        Open(cut, "Missions");

        cut.WaitForAssertion(() => Assert.Equal(shown, cut.Find(".today-r b").TextContent));
    }

    [Fact]
    public async Task TheTopThreeOfACompetitionIsBehindAButtonThatToggles()
    {
        var cut = Window(new Fake(await Data()));
        Open(cut, "Competitions");
        var button = cut.FindAll(".cc .toggle")[0];
        var region = cut.Find("#" + button.GetAttribute("aria-controls"));  // the button names an element that is there

        Assert.True(region.HasAttribute("hidden"));
        Assert.Equal("false", button.GetAttribute("aria-expanded"));

        button.Click();

        Assert.False(cut.Find("#" + region.Id).HasAttribute("hidden"));
        Assert.Equal("true", cut.FindAll(".cc .toggle")[0].GetAttribute("aria-expanded"));
        cut.FindAll(".cc .toggle")[0].Click();
        Assert.True(cut.Find("#" + region.Id).HasAttribute("hidden"));
    }

    [Fact]
    public async Task ASceneWithoutAFileIsListedAsWantedWhileTheBackgroundIsDrawn()
    {
        var cut = Window(await Service("events:running", true));

        Assert.Contains(AssetImages.Key("event-halloween_2026-scene"), Services.GetRequiredService<AssetImages>().Missing.Keys);
        Assert.Equal("event-halloween_2026-background", cut.Find(".asset-slot.scene").TextContent);
    }

    [Fact]
    public async Task TheDailyCardShowsTheDaysOfTheEventsDailyTrophy()
    {
        var cut = Window(await Service("events:christmas:full", true));

        Assert.Contains("6 of 10 days", cut.Find(".dailies .dtr").TextContent);
        Assert.Equal("6", cut.Find(".dailies [role=progressbar]").GetAttribute("aria-valuenow"));
    }
}
