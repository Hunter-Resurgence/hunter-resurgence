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
        Assert.Empty(cut.FindAll(".community"));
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
        Assert.DoesNotContain("Turn off", cut.Find(".own .note").TextContent);  // the lock is not known yet
        service.Status.SetResult(new SeasonalEvents(true, "halloween_2026", [], Locked: true));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".event-switch .locked")));
        Assert.DoesNotContain("Turn off", cut.Find(".own .note").TextContent);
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

        cut.Find(".mission .btn").Click();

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
        cut.Find(".mission .btn").Click();  // a second read while the opening's refresh is still out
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
    public async Task TheCountsAreWrittenInTheUiCulture()
    {
        using var _ = new Culture("de-DE").Set();

        var cut = Window(await Service("events:running", true));

        Assert.Contains("1.240", cut.Find(".community .line").TextContent);
        Assert.Equal("2.500", cut.FindAll(".tier .min")[4].TextContent);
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
        Services.AddSingleton<ISeasonalEventsService>(await Service("events:running", true));
        var cut = Render<EventModal>(p => p.AddCascadingValue("Zone", TimeZoneInfo.FindSystemTimeZoneById("America/New_York")));   // the end is 2026-12-15 00:00 UTC
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".content")));
        Assert.Contains("until 2026-12-14 19:00", cut.Find(".until").TextContent);
    }

    [Fact]
    public async Task TheWindowShowsTheTitleTheEndTheRuleAndTheBackground()
    {
        var cut = Window(await Service("events:running", true));

        Assert.Equal("Halloween 2026", cut.Find("#event-title").TextContent);
        Assert.Contains("until 2026-12-15 00:00", cut.Find(".until").TextContent);
        Assert.Contains("30 hogs to qualify", cut.Find(".community .rule").TextContent);
        Assert.Contains("silver ammunition", cut.Find(".note").TextContent);  // the event's rule for the kills
        Assert.Equal("event-halloween_2026-background", cut.Find(".hero .art").GetAttribute("aria-label"));  // the picture is the header only
        Assert.Single(cut.FindAll(".asset-slot.art"));
    }

    // the texts follow the event's name without its year: the Halloween ones, the reindeer ones, and the neutral ones (no species, no silver) for a name without texts of its own
    [Theory]
    [InlineData("events:christmas", "christmas", "Hunt Christmas Reindeer in Hemmeldal", "Community: 140 reindeer - 60 until next level", "Bring down as many Christmas reindeer as you can!", "Level 2 reward: 200 reindeer, +450 em$ in all, trophy", "6 reindeer", "Each kill is judged by the species' own permitted ammunition.")]
    [InlineData("events:running", "halloween", "Hunt Halloween Feral Hogs", "Community: 1,240 hogs - 260 until next level", "Bring down as many hogs as you can!", "Level 2 reward: 1,000 hogs, +450 em$ in all, lantern", "18 hogs", "Use the event's silver ammunition.")]
    [InlineData("events:running", "halloween_2026", "Hunt Halloween Feral Hogs", "Community: 1,240 hogs - 260 until next level", "Bring down as many hogs as you can!", "Level 2 reward: 1,000 hogs, +450 em$ in all, lantern", "18 hogs", "Use the event's silver ammunition.")]
    [InlineData("events:running", "easter_2027", "Hunt the event's animals", "Community: 1,240 kills - 260 until next level", "Bring down as many of the event's animals as you can!", "Level 2 reward: 1,000 kills, +450 em$ in all, trophy", "18 kills", "Each kill is judged by the species' own permitted ammunition.")]
    public async Task TheWindowsTextsFollowTheRunningEvent(string mock, string name, string rule, string community, string bring, string tip, string count, string ammo)
    {
        using var _ = new Culture("en-US").Set();
        var cut = Window(new Fake((await Data(mock)) with { Name = name }));

        Assert.StartsWith(rule, cut.Find(".community .rule").TextContent);
        Assert.Equal(community, cut.Find(".community .line").TextContent);
        Assert.Equal(bring, cut.Find(".own h2").TextContent);
        Assert.Equal(tip, cut.FindAll(".tier")[1].GetAttribute("data-tip"));
        cut.Find(".board .toggle").Click();
        Assert.Contains(count, cut.Find(".board .row.own .count").TextContent);
        Assert.Contains(ammo, cut.Find(".own .note").TextContent);
        cut.WaitForAssertion(() => Assert.Contains("Turn off \"Play seasonal events\"", cut.Find(".setting").TextContent));  // the advice to turn the event off is with the setting, not with the ammunition
        if (name == "christmas") Assert.DoesNotContain("silver", cut.Find(".own .note").TextContent);
    }

    [Fact]
    public async Task TheCommunityBarShowsTheReachedLevelsTheFillAndTheHogsToTheNextLevel()
    {
        using var _ = new Culture("en-US").Set();
        var cut = Window(await Service("events:running", true));

        Assert.Equal([true, true, false, false, false], cut.FindAll(".tier").Select(t => t.ClassList.Contains("reached")));
        Assert.Equal(["+150 em$", "+450 em$", "+800 em$", "+1,200 em$", "+1,700 em$"], cut.FindAll(".tier .em").Select(e => e.TextContent));  // each level's prize is the sum of it and the lower ones
        Assert.Equal("Level 1 reward: 500 hogs, +150 em$ in all, lantern", cut.FindAll(".tier")[0].GetAttribute("data-tip"));
        Assert.Equal("Level 3 reward: 1,500 hogs, +800 em$ in all, lantern", cut.FindAll(".tier")[2].GetAttribute("data-tip"));
        Assert.Equal("Level 5 reward: 2,500 hogs, +1,700 em$ in all, lantern", cut.FindAll(".tier")[4].GetAttribute("data-tip"));
        Assert.Equal("Level 3 reward: 1,500 hogs, +800 em$ in all, lantern", cut.FindAll(".tier .visually-hidden")[2].TextContent);
        Assert.Equal("trophy-halloween-2026-campaign-gold", cut.FindAll(".tier .asset-slot")[4].GetAttribute("aria-label"));
        Assert.Equal("width:49.6%", cut.Find(".community .bar i").GetAttribute("style"));  // two levels of five (40%) and 240 of the 500 hogs to the third
        Assert.Equal("Community: 1,240 hogs - 260 until next level", cut.Find(".community .line").TextContent);
    }

    [Fact]
    public async Task TheLevelsEmIsTheSumOfTheLevelsUpToItWhateverTheFacts()
    {
        using var _ = new Culture("en-US").Set();
        var data = await Data();
        int[] ems = [10, 20, 40, 5, 1];
        var own = data with { Campaign = data.Campaign! with { Tiers = [.. data.Campaign.Tiers.Select((t, i) => t with { Em = ems[i] })] } };

        var cut = Window(new Fake(own));

        Assert.Equal(["+10 em$", "+30 em$", "+70 em$", "+75 em$", "+76 em$"], cut.FindAll(".tier .em").Select(e => e.TextContent));
        Assert.Contains("+70 em$ in all", cut.FindAll(".tier")[2].GetAttribute("data-tip"));
    }

    [Theory]
    [InlineData(2, new[] { true, false, false, false, false })]  // the lantern of level 2 is the one given; 3 to 5 may still be
    [InlineData(5, new[] { true, true, true, true, false })]
    [InlineData(0, new[] { false, false, false, false, false })]
    public async Task OnlyTheReachedLanternsBelowTheHighestReachedAreReplaced(int reached, bool[] replaced)
    {
        var data = await Data();
        var cut = Window(new Fake(data with { Campaign = data.Campaign! with { Tiers = [.. data.Campaign.Tiers.Select((t, i) => t with { Reached = i < reached })] } }));

        Assert.Equal(replaced, cut.FindAll(".tier").Select(t => t.ClassList.Contains("replaced")));
        Assert.All(cut.FindAll(".tier"), t => Assert.Contains("hogs", t.GetAttribute("data-tip")));  // a replaced lantern keeps its tooltip
        var labels = cut.FindAll(".tier .visually-hidden").Select(l => l.TextContent).ToList();
        Assert.Equal(replaced, labels.Select(l => l.Contains("lantern not given: a higher level is reached")));  // a screen reader hears it too
    }

    [Fact]
    public async Task WhenEveryLevelIsReachedTheBarIsFullAndTheTextSaysSo()
    {
        var data = await Data();
        var all = data with { Campaign = data.Campaign! with { Community = 2600, Tiers = [.. data.Campaign.Tiers.Select(t => t with { Reached = true })] } };

        var cut = Window(new Fake(all));

        Assert.Equal(5, cut.FindAll(".tier.reached").Count);
        Assert.Equal("width:100%", cut.Find(".community .bar i").GetAttribute("style"));
        Assert.Equal("All prizes reached! They are awarded at the end of the event.", cut.Find(".community .line").TextContent);
    }

    [Fact]
    public async Task TheOwnBarShowsTheHogsToQualify()
    {
        var cut = Window(await Service("events:running", true));

        Assert.Equal("Bring down as many hogs as you can!", cut.Find(".own h2").TextContent);
        Assert.Equal("Your score: 18 hogs - 12 to qualify", cut.Find(".own .line").TextContent);
        Assert.Equal("width:60%", cut.Find(".own .bar i").GetAttribute("style"));
    }

    [Fact]
    public async Task AQualifiedPlayerSeesTheFullBarAndTheCongratulation()
    {
        var cut = Window(await Service("event:qualified", true));

        Assert.Equal("Qualified for the community prizes!", cut.Find(".own .line").TextContent);
        Assert.Equal("width:100%", cut.Find(".own .bar i").GetAttribute("style"));  // 34 of 30 is not above the bar
    }

    [Fact]
    public async Task TheOwnBarIsNeverEmpty()
    {
        var data = await Data();

        var cut = Window(new Fake(data with { Campaign = data.Campaign! with { Own = 0 } }));

        Assert.Equal("width:1%", cut.Find(".own .bar i").GetAttribute("style"));
        Assert.Equal("Your score: 0 hogs - 30 to qualify", cut.Find(".own .line").TextContent);
    }

    [Theory]
    [InlineData("events:running", 9)]
    [InlineData("event:qualified", 5)]
    public async Task TheBoardListsEveryHunterAndHighlightsTheOwnRow(string mock, int rank)
    {
        var cut = Window(await Service(mock, true));
        cut.Find(".board .toggle").Click();

        var rows = cut.FindAll(".board .row");
        Assert.Equal(12, rows.Count);
        Assert.Equal(Enumerable.Range(1, 12).Select(n => n.ToString()), rows.Select(r => r.QuerySelector(".n")!.TextContent));
        Assert.Equal("/profile/Nightfall", rows[0].QuerySelector("a")!.GetAttribute("href"));
        var own = cut.FindAll(".board .row.own");
        Assert.Equal("MockHunter", Assert.Single(own).QuerySelector("a")!.TextContent);
        Assert.Equal(rank.ToString(), own[0].QuerySelector(".n")!.TextContent);
        Assert.Empty(cut.FindAll(".board .rank"));  // inside the list: the highlighted row says it
        Assert.Equal("200 hogs", rows[0].QuerySelector(".count")!.TextContent);  // right-aligned count with its word
    }

    [Fact]
    public async Task TheBoardShowsTheHogsAndAnOwnRankOutsideTheList()
    {
        var data = await Data();

        var cut = Window(new Fake(data with { Campaign = data.Campaign! with { Leaderboard = data.Campaign.Leaderboard with { Rank = 77 } } }));
        cut.Find(".board .toggle").Click();

        Assert.Equal("Your rank: 77", cut.Find(".board .rank").TextContent);
        Assert.Equal("Your rank: 77", cut.Find(".own .standing").TextContent);  // the own block says it without opening the board
        Assert.Empty(cut.FindAll(".board .row.own"));
    }

    [Fact]
    public async Task TheBoardFoldsAndOpensAgain()
    {
        var cut = Window(await Service("events:running", true));
        Assert.Equal("false", cut.Find(".board .toggle").GetAttribute("aria-expanded"));  // folded by default
        Assert.Empty(cut.FindAll(".board .row"));

        cut.Find(".board .toggle").Click();

        Assert.Equal("true", cut.Find(".board .toggle").GetAttribute("aria-expanded"));
        Assert.Equal(12, cut.FindAll(".board .row").Count);
        cut.Find(".board .toggle").Click();
        Assert.Empty(cut.FindAll(".board .row"));
    }

    [Fact]
    public async Task APlayerWithoutARankIsToldSoAndNoRowIsHighlighted()
    {
        var data = await Data();

        var cut = Window(new Fake(data with { Campaign = data.Campaign! with { Leaderboard = data.Campaign.Leaderboard with { Rank = null } } }));
        cut.Find(".board .toggle").Click();

        Assert.Equal("You are not ranked yet.", cut.Find(".board .rank").TextContent);
        Assert.Empty(cut.FindAll(".own .standing"));
        Assert.Empty(cut.FindAll(".board .row.own"));
    }

    [Fact]
    public async Task TheMissionListsItsObjectivesWithTheirTicksAndItsRewardsWithPictures()
    {
        var cut = Window(await Service("events:running", true));

        Assert.Contains("Progressive Pursuits", cut.Find(".mission h3").TextContent);
        Assert.Contains("Finish them all to gain the trophy.", cut.Find(".mission .desc").TextContent);
        Assert.Equal(["Objectives", "Rewards"], cut.FindAll(".mission h4").Select(h => h.TextContent));
        Assert.Equal("Missions", cut.Find(".missions h2").TextContent);
        Assert.Equal(18, cut.FindAll(".objectives input[checked]").Count);  // a numbered list: one checkbox ticked for each done objective
        Assert.Equal("OL", cut.Find(".objectives").TagName);
        Assert.Equal("18 / 30", cut.Find(".mission .count").TextContent);
        Assert.Equal(30, cut.FindAll(".objectives li").Count);
        Assert.Equal(18, cut.FindAll(".objectives li.done").Count);
        Assert.All(cut.FindAll(".objectives li"), o => Assert.Contains("Harvest a Halloween Feral Hog.", o.TextContent));
        Assert.Equal(["15000 gm$", "450 em$", "6× First Aid Kit", "3× Camping Supplies", "Scent Eliminator Mini", "Wind Indicator", "2× Face Paint", "Halloween 2026 Mission"], cut.FindAll(".rewards .reward").Select(r => r.TextContent.Trim()));
        Assert.Equal(["item-122", "item-75", "item-161", "item-0", "item-366", "trophy-halloween-2026-mission"], cut.FindAll(".rewards .asset-slot").Select(s => s.GetAttribute("aria-label")));
        Assert.Single(cut.FindAll(".mission .btn"));  // an available mission is activated here
        Assert.Equal("/store/item/962", cut.Find(".items a").GetAttribute("href"));
    }

    [Fact]
    public async Task AnItemRewardIsDrawnWithTheHostsItemSlotAndATrophyWithTheServers()
    {
        Services.AddSingleton(new Resurgence.Ui.HostMode { Live = true });  // before any service is retrieved; the context is this test's own, so no other test sees it
        var data = await Data();
        MissionReward[] rewards = [new("item", null, 1227, "Hat", "item-1227"), new("trophy", null, null, "Lantern", "trophy-halloween-2026-mission")];

        var cut = Window(new Fake(data with { Missions = [data.Missions[0] with { Rewards = rewards }] }));

        Assert.Equal(["store-item-1227", "trophy-halloween-2026-mission"], cut.FindAll(".rewards .asset-slot").Select(s => s.GetAttribute("aria-label")));
    }

    [Fact]
    public async Task TheWindowHasACompetitionsBlockWithTheRunningOnesPlaceAndTopThreeAndTheUpcomingOnesStart()
    {
        var cut = Window(new Fake(await Data()));

        var items = cut.FindAll("section.comps article.comp");
        Assert.Equal(["Top Reindeer", "Moose of the Week 2", "Yule Cat"], items.Select(a => a.QuerySelector("h3 a")!.TextContent));
        Assert.Equal("/competitions/details/1000001", items[0].QuerySelector("h3 a")!.GetAttribute("href"));
        Assert.Equal("Your place: 4 (830.8)", items[0].QuerySelector(".place")!.TextContent);
        Assert.Equal(["Nightfall", "OldTom", "Ironside"], items[0].QuerySelectorAll("ol.top a").Select(a => a.TextContent));
        Assert.Equal("The podium starts at 840.1 (place 3).", items[0].QuerySelector(".note")!.TextContent);
        Assert.Equal("4 You 830.8", string.Join(" ", items[0].QuerySelectorAll("ol.top li.mine span").Select(x => x.TextContent).Where(x => x.Length > 0)));  // below the podium: the own row follows the top three
        Assert.Equal("Ongoing", items[0].QuerySelector("h3 .state")!.TextContent);
        Assert.All(items, i => Assert.Equal("Open entry", i.QuerySelectorAll("h3 .state")[1].TextContent));
        Assert.Equal("Upcoming", items[2].QuerySelector("h3 .state")!.TextContent);
        Assert.Null(items[1].QuerySelector(".place"));  // an unranked player reads the hint alone, not "Not ranked" and then the same again
        Assert.StartsWith("You are not ranked yet.", items[1].QuerySelector(".note")!.TextContent);
        Assert.StartsWith("Starts ", items[2].QuerySelector(".desc")!.TextContent);
        Assert.Empty(items[2].QuerySelectorAll(".place, ol.top"));  // an upcoming one has only its start
    }

    [Fact]
    public async Task AnEventWithoutCompetitionsHasNoBlock()
    {
        var cut = Window(new Fake((await Data()) with { Competitions = [] }));

        Assert.Empty(cut.FindAll("section.comps"));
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
    public async Task TheFactsSayWhereAndAtWhatHoursToHunt()
    {
        using var _ = new Culture("en-US").Set();

        var cut = Window(await Service("events:christmas", true));

        cut.WaitForAssertion(() => Assert.Equal("Where: Reserve 06", cut.Find(".facts .where").TextContent));
        Assert.Equal("Hunts can start between 18:00 and 00:00.", cut.Find(".facts .when").TextContent);
    }

    [Fact]
    public async Task AFinishedMissionIsMarkedAndNotRepeatedAndTheChristmasWindowLinksToTheDailyMissions()
    {
        var done = await Data("events:christmas");

        var cut = Window(new Fake(done with { Missions = [done.Missions[0] with { Mission = done.Missions[0].Mission with { State = "completed" } }] }));

        Assert.Equal("Completed", cut.Find(".mission .state").TextContent);
        Assert.Empty(cut.FindAll(".mission .objectives, .mission .rewards, .mission .btn"));
        Assert.Equal("/missions/daily", cut.Find(".dailies a").GetAttribute("href"));
    }

    [Fact]
    public async Task APlayerOnThePodiumIsMarkedInTheTopThreeAndGetsNoSecondRow()
    {
        var data = await Data();
        var comp = data.Competitions![0] with { Own = new(2, "871.9") };

        var cut = Window(new Fake(data with { Competitions = [comp] }));

        var rows = cut.FindAll(".comp ol.top li");
        Assert.Equal(3, rows.Count);
        Assert.Equal([false, true, false], rows.Select(r => r.ClassList.Contains("mine")));
        Assert.Equal("true", rows[1].GetAttribute("aria-current"));
        Assert.Equal("You are on the podium.", cut.Find(".comp .note").TextContent);
    }

    [Fact]
    public async Task ATieAtPlaceTwoLeavesNoEmptyHintParagraph()
    {
        var data = await Data();
        var comp = data.Competitions![0] with { Own = new(4, "30.5"), Top = [new(1, "A", "avatar-2", "9"), new(2, "B", "avatar-3", "8"), new(2, "C", "avatar-5", "8")] };

        var cut = Window(new Fake(data with { Competitions = [comp] }));

        Assert.Empty(cut.FindAll(".comp .note"));
        Assert.Equal("true", cut.Find(".comp ol.top li.mine").GetAttribute("aria-current"));
    }

    [Fact]
    public async Task TheSectionsFollowTheOrderOfWhatToDo()
    {
        var cut = Window(await Service("events:christmas", true));

        Assert.Equal(["facts", "animals", "campaign", "presents", "missions", "dailies", "comps", "board", "items", "note"], cut.FindAll(".content > *").Select(e => e.ClassList.First()));
    }

    [Fact]
    public async Task ThePresentColoursAreShownWithTheirTranslatedNames()
    {
        var old = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("de");
        try
        {
            var cut = Window(await Service("events:christmas", true));

            var names = cut.FindAll(".colours li > span:not(.pay):not(.dot)").Select(x => x.TextContent).ToList();
            Assert.Contains("Gold", names);
            Assert.Contains("Rot", names);
            Assert.DoesNotContain("Golden", names);
        }
        finally { System.Globalization.CultureInfo.CurrentUICulture = old; }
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

        cut.WaitForAssertion(() => Assert.Equal(expected, cut.Find(".facts .when").TextContent));
        Assert.Empty(cut.FindAll(".facts .where"));  // an event on one reserve never says "every reserve" because the names are missing
    }

    [Fact]
    public async Task AnEventWithoutDailyTextsOfItsOwnHasNoDailyMissionsBlock()
    {
        var cut = Window(new Fake(await Data()));

        Assert.Empty(cut.FindAll(".dailies"));  // the Halloween event has no daily missions of its own
    }

    [Fact]
    public async Task ThePresentsShowTheCommunityGiftsFirstAndTheOwnShareAfterThem()
    {
        var cut = Window(await Service("events:christmas:short", true));

        var parts = cut.FindAll(".presents > ol.tiers, .presents > .bar, .presents > .own").Select(e => e.ClassList.Contains("own") ? "own" : e.ClassList.Contains("bar") ? "bar" : "tiers");
        Assert.Equal(["tiers", "bar", "own"], parts);
        Assert.Contains("6 more", cut.Find(".presents .own .line").TextContent);
    }

    [Fact]
    public async Task TheAnimalsBlockSitsAfterTheFactsAndShowsEachCardsPictureNameWhereAndRarity()
    {
        using var _ = new Culture("en-US").Set();
        var data = await Data("events:christmas");

        var cut = Window(new Fake(data));

        var cards = cut.FindAll(".animals .creature");
        Assert.Equal(data.Animals!.Count, cards.Count);
        var roe = cards.Single(c => c.QuerySelector("h3")!.TextContent == "Christmas Roe Deer: Snowy Spruce");
        Assert.Equal("About 1 in 10 roe bucks", roe.QuerySelector(".rarity")!.TextContent);
        Assert.Equal("Where: Reserve 05, Reserve 06, Reserve 08", roe.QuerySelector(".where")!.TextContent);
        Assert.Equal("0", roe.GetAttribute("tabindex"));  // the details are a tip: the card takes focus (keyboard, tap) and the tip is its description
        Assert.Equal("animal-tip-roe-snowy-spruce", roe.GetAttribute("aria-describedby"));
        Assert.Equal("animal-tip-roe-snowy-spruce", roe.QuerySelector(".tip")!.Id);
        Assert.Null(cards.Single(c => c.QuerySelector("h3")!.TextContent == "Christmas Reindeer").QuerySelector(".rarity"));  // not rare: no rarity line
    }

    [Fact]
    public async Task AnAnimalWithoutReservesLivesOnEveryReserve()
    {
        using var _ = new Culture("en-US").Set();
        var data = await Data("events:christmas");

        var cut = Window(new Fake(data with { Animals = [new("fox", 14, null, null, null)] }));

        Assert.Equal("Where: every reserve", cut.Find(".animals .where").TextContent);
    }

    [Fact]
    public async Task AnEventWithoutAnimalsHasNoAnimalsBlock()
    {
        var data = await Data("events:christmas");

        var cut = Window(new Fake(data with { Animals = null }));

        Assert.Empty(cut.FindAll(".animals"));
    }
}
