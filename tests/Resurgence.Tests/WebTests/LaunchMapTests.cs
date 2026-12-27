using AngleSharp.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Ui;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

public sealed class LaunchMapTests : UiContext
{
    // for the #1748 tests: they wait through thread-pool hops, more than bUnit's 1 s under a loaded full run
    static readonly TimeSpan Slow = TimeSpan.FromSeconds(30);

    [Fact]
    public void EveryReserveButtonSaysTrueOrFalseNeverAnEmptyAttribute()
    {
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button[data-reserve]")));
        var states = cut.FindAll("button[data-reserve]").Select(b => b.GetAttribute("aria-pressed")).ToList();
        Assert.All(states, s => Assert.True(s is "true" or "false", s));
        Assert.Single(states, "true");
    }

    // an event reserve shows the event's fixed time instead of the list; without the event the list stays
    [Theory]
    [InlineData("events:running", true)]
    [InlineData(null, false)]
    public void AnEventReserveSaysItsTimeIsFixed(string? mock, bool fixedTime)
    {
        Services.AddSingleton<ISeasonalEventsService>(new Resurgence.Services.Mocks.MockSeasonalEventsService(mock));
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button[data-reserve]")));
        cut.WaitForAssertion(() => Assert.Equal(fixedTime, cut.Find("#start-time").TagName == "P"));
        if (fixedTime) Assert.Contains("01:15", cut.Find("#start-time").TextContent);
        if (fixedTime)
        {
            cut.Find("button[data-reserve='9']").Click();  // Bushrangers Run has its own hour
            cut.WaitForAssertion(() => Assert.Contains("04:42", cut.Find("#start-time").TextContent));
        }
    }

    sealed class Recording : IServersService
    {
        public (int Reserve, int Marker)? Started;
        /// <summary>The loadout of every start, in order.</summary>
        public List<int> Loadouts = [];
        public IReadOnlyList<Loadout> Saved = [];
        public Result Answer = Result.Success;
        /// <summary>When set, a start waits for it.</summary>
        public TaskCompletionSource? Gate;
        public int Minutes;
        /// <summary>The markers of a reserve with no entry here are <see cref="Markers"/>.</summary>
        public Dictionary<int, IReadOnlyList<MapMarker>> ByReserve = [];
        public IReadOnlyList<MapMarker> Markers = [new(300, MarkerKind.Tower, "Tower 1", 50, 20), new(101, MarkerKind.Lodge, "Lodge 1", 10, 80), new(102, MarkerKind.Lodge, "Lodge 2", 90, 20)];
        public IReadOnlyList<Reserve> Reserves = [new(2, "Test Reserve")];
        public Task<IReadOnlyList<Reserve>> ReservesAsync() => Task.FromResult(Reserves);
        public Task<IReadOnlyList<MapMarker>> MarkersAsync(int reserve) => Task.FromResult(ByReserve.GetValueOrDefault(reserve) ?? Markers);
        public Task<IReadOnlyList<GameServer>> ServersAsync() => Task.FromResult<IReadOnlyList<GameServer>>([]);
        public Task<JoinMap> JoinMarkersAsync(long server, int reserve, string? password) => Task.FromResult<JoinMap>(new(null, "Launch.Failed"));
        public Task<IReadOnlyList<Tutorial>> TutorialsAsync() => Task.FromResult<IReadOnlyList<Tutorial>>([]);
        public Task<IReadOnlyList<Loadout>> LoadoutsAsync() => Task.FromResult(Saved);
        public async Task<Result> StartSingleAsync(int reserve, int marker, int minutes, int loadout) { Started = (reserve, marker); Minutes = minutes; Loadouts.Add(loadout); if (Gate is not null) await Gate.Task; return Answer; }
        public Task<Result> CreateAsync(NewGame game, int reserve, int marker, int minutes, int loadout) { Started = (reserve, marker); Minutes = minutes; Loadouts.Add(loadout); return Task.FromResult(Answer); }
        public Task<Result> JoinAsync(long server, int marker, string? password, int loadout) => Task.FromResult(Result.Fail("Launch.Failed"));
        public Task<Result> StartTutorialAsync(int id) => Task.FromResult(Result.Success);
    }

    // the start ids are the server's: without a pick, the hunt starts at the first lodge of the reserve, not at a number of the mock
    [Fact]
    public void StartingWithoutAPickUsesTheFirstLodgeOfTheReserve()
    {
        var service = new Recording();
        Services.AddSingleton<IServersService>(service);
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));

        cut.WaitForAssertion(() => Assert.Null(cut.Find("button.go").GetAttribute("disabled")));
        cut.Find("button.go").Click();
        cut.WaitForAssertion(() => Assert.Equal((2, 101), service.Started));
    }

    // #1628: a start that succeeded puts the picker back to Last used equipment, so the next one sends 0; a refused start keeps the saved loadout for the retry
    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public void ASuccessfulStartResetsTheLoadoutPickerAndARefusedOneKeepsIt(int kind, bool succeeds)
    {
        var service = new Recording { Saved = [new(4, "My hunt")], Answer = succeeds ? Result.Success : Result.Fail("Launch.Failed") };
        Services.AddSingleton<IServersService>(service);
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, kind));
        string Shown() => cut.Find("#loadout .text").TextContent;
        string Go() => kind == 1 ? "button.go" : ".start button.btn-primary";
        cut.WaitForAssertion(() => Assert.Null(cut.Find(Go()).GetAttribute("disabled")));

        Click(cut, ".loadout .pop li:nth-child(2) button");
        Assert.Equal("My hunt", Shown());
        cut.Find(Go()).Click();
        cut.WaitForAssertion(() => Assert.Equal([4], service.Loadouts));

        cut.WaitForAssertion(() => Assert.Equal(succeeds ? "Last used equipment" : "My hunt", Shown()));
        cut.WaitForAssertion(() => Assert.Null(cut.Find(Go()).GetAttribute("disabled")));
        cut.Find(Go()).Click();
        cut.WaitForAssertion(() => Assert.Equal([4, succeeds ? 0 : 4], service.Loadouts));
    }

    // #1658: the launch map (single and multiplayer) opens on the reserve, start and time of the last hunt started
    static Recording TwoReserves() => new()
    {
        Reserves = [new(2, "Test Reserve"), new(4, "Other Reserve")],
        ByReserve = new() { [4] = [new(201, MarkerKind.Lodge, "Far lodge 1", 10, 80), new(202, MarkerKind.Lodge, "Far lodge 2", 90, 20), new(-501, MarkerKind.Tent, "Far tent", 50, 50), new(300, MarkerKind.Tower, "Far tower", 50, 20)] },
    };

    static string Go(int kind) => kind == 1 ? "button.go" : ".start button.btn-primary";

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task TheMapOpensOnTheLastStart(int kind)
    {
        Services.AddSingleton<IServersService>(TwoReserves());
        await Services.GetRequiredService<IGameSettingsService>().SetLastStartAsync(new(4, 202, 7));
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, kind));

        cut.WaitForAssertion(() => Assert.Equal("true", cut.Find("button[data-reserve='4']").GetAttribute("aria-pressed")));
        Assert.Equal("false", cut.Find("button[data-reserve='2']").GetAttribute("aria-pressed"));
        Assert.Contains("Far lodge 2", cut.Find(".start-label").TextContent);
        Assert.Equal("07:00", cut.Find("#start-time .text").TextContent);
    }

    // the event window's Hunt now opens the page on the event's main map; a reserve the server does not list leaves the last start's
    [Theory]
    [InlineData("?map=4", 4)]
    [InlineData("?map=9", 2)]
    [InlineData("", 2)]
    public async Task ALinkOpensThePageOnItsMap(string query, int shown)
    {
        Services.AddSingleton<IServersService>(TwoReserves());
        await Services.GetRequiredService<IGameSettingsService>().SetLastStartAsync(new(2, 101, 7));
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo($"/launch-map/1{query}");
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));

        cut.WaitForAssertion(() => Assert.Equal("true", cut.Find($"button[data-reserve='{shown}']").GetAttribute("aria-pressed")));
        Assert.Equal("07:00", cut.Find("#start-time .text").TextContent);
    }

    // the window can be opened over the page itself: the same page then only gets another map
    [Fact]
    public async Task TheMapOfALinkIsTakenWhileThePageIsOpen()
    {
        Services.AddSingleton<IServersService>(TwoReserves());
        await Services.GetRequiredService<IGameSettingsService>().SetLastStartAsync(new(2, 101, 7));
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));
        cut.WaitForAssertion(() => Assert.Equal("true", cut.Find("button[data-reserve='2']").GetAttribute("aria-pressed")));

        await cut.InvokeAsync(() => Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/launch-map/1?map=4"));

        cut.WaitForAssertion(() => Assert.Equal("true", cut.Find("button[data-reserve='4']").GetAttribute("aria-pressed")));
        Assert.Contains("Far lodge 1", cut.Find(".start-label").TextContent);
    }

    // "Hunt now" on the page its link already opened: the address stays, the link's reserve comes back
    [Fact]
    public async Task TheSameLinkOpenedAgainTakesItsReserveBack()
    {
        Services.AddSingleton<IServersService>(TwoReserves());
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));
        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        await cut.InvokeAsync(() => nav.NavigateTo("/launch-map/1?map=4"));
        cut.WaitForAssertion(() => Assert.Equal("true", cut.Find("button[data-reserve='4']").GetAttribute("aria-pressed")));
        cut.Find("button[data-reserve='2']").Click();
        cut.WaitForAssertion(() => Assert.Equal("true", cut.Find("button[data-reserve='2']").GetAttribute("aria-pressed")));

        await cut.InvokeAsync(() => nav.NavigateTo("/launch-map/1?map=4"));

        cut.WaitForAssertion(() => Assert.Equal("true", cut.Find("button[data-reserve='4']").GetAttribute("aria-pressed")));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("99999999999")]
    public async Task ALinkWithAMapThatIsNoNumberOpensOnTheLastStart(string map)
    {
        Services.AddSingleton<IServersService>(TwoReserves());
        await Services.GetRequiredService<IGameSettingsService>().SetLastStartAsync(new(4, -501, 18));
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo($"/launch-map/1?map={map}");

        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));

        cut.WaitForAssertion(() => Assert.Equal("true", cut.Find("button[data-reserve='4']").GetAttribute("aria-pressed")));
    }

    [Theory]
    [InlineData("christmas", new[] { 5 }, 6)]
    [InlineData("halloween_2026", new[] { 0, 1 }, null)]
    [InlineData("everywhere", new int[0], null)]
    [InlineData(null, new[] { 5 }, null)]
    public void TheMainMapIsTheOneReserveTheEventCovers(string? name, int[] reserves, int? map) => Assert.Equal(map, new SeasonalEvents(true, name, reserves).MainMap);

    // a tent is a start too
    [Fact]
    public async Task ALastStartAtATentIsKept()
    {
        Services.AddSingleton<IServersService>(TwoReserves());
        await Services.GetRequiredService<IGameSettingsService>().SetLastStartAsync(new(4, -501, 18));
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));

        cut.WaitForAssertion(() => Assert.Contains("Far tent", cut.Find(".start-label").TextContent));
        Assert.Equal("18:00", cut.Find("#start-time .text").TextContent);
    }

    // a saved value the server or the time list no longer has is ignored, the others stay: the page opens without an error
    [Theory]
    [InlineData(9, 202, 7, 2, "Lodge 1", "07:00")]      // a reserve that is not listed; its start is not one of the default reserve's
    [InlineData(4, 999, 7, 4, "Far lodge 1", "07:00")]  // a start the reserve does not list
    [InlineData(4, 300, 7, 4, "Far lodge 1", "07:00")]  // a place that is not a start
    [InlineData(4, 202, 3, 4, "Far lodge 2", "09:00")]  // an hour before the list
    [InlineData(4, 202, 20, 4, "Far lodge 2", "09:00")] // an hour after the list
    public async Task ASavedValueThatNoLongerFitsIsIgnored(int reserve, int start, int hour, int shown, string label, string time)
    {
        Services.AddSingleton<IServersService>(TwoReserves());
        await Services.GetRequiredService<IGameSettingsService>().SetLastStartAsync(new(reserve, start, hour));
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));

        cut.WaitForAssertion(() => Assert.Equal("true", cut.Find($"button[data-reserve='{shown}']").GetAttribute("aria-pressed")));
        Assert.Contains(label, cut.Find(".start-label").TextContent);
        Assert.Equal(time, cut.Find("#start-time .text").TextContent);
    }

    // saved when the start succeeds, as picked: the reserve, the start and the hour (and the time sent says the same)
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ASuccessfulStartSavesTheReserveStartAndHour(int kind)
    {
        var service = TwoReserves();
        Services.AddSingleton<IServersService>(service);
        var settings = Services.GetRequiredService<IGameSettingsService>();
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, kind));
        cut.WaitForAssertion(() => Assert.Null(cut.Find(Go(kind)).GetAttribute("disabled")));

        cut.Find("button[data-reserve='4']").Click();
        cut.WaitForAssertion(() => Assert.Contains("Far lodge 1", cut.Find(".start-label").TextContent));
        cut.FindAll("a").Single(a => a.TextContent == "Far lodge 2").Click();
        cut.Find("#start-time ~ .pop button[title='07:00']").Click();
        Assert.Null(await settings.LastStartAsync());  // not at the click
        cut.Find(Go(kind)).Click();

        cut.WaitForAssertion(() => Assert.Equal(new LastStart(4, 202, 7), settings.LastStartAsync().Result));
        Assert.Equal((4, 202, 420), (service.Started!.Value.Reserve, service.Started.Value.Marker, service.Minutes));
    }

    // a refused or failed start saves nothing
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ARefusedStartSavesNothing(int kind)
    {
        var service = TwoReserves();
        service.Answer = Result.Fail("Launch.Failed");
        Services.AddSingleton<IServersService>(service);
        var settings = Services.GetRequiredService<IGameSettingsService>();
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, kind));
        cut.WaitForAssertion(() => Assert.Null(cut.Find(Go(kind)).GetAttribute("disabled")));

        cut.Find("button[data-reserve='4']").Click();
        cut.Find(Go(kind)).Click();

        cut.WaitForAssertion(() => Assert.NotNull(service.Started));
        cut.WaitForAssertion(() => Assert.Null(cut.Find(Go(kind)).GetAttribute("disabled")));
        Assert.Null(await settings.LastStartAsync());
    }

    // the form may change while the start waits: what was sent is what is saved
    [Fact]
    public async Task TheSavedStartIsTheOneSentEvenWhenTheFormChangesWhileItWaits()
    {
        var service = TwoReserves();
        service.Gate = new();
        Services.AddSingleton<IServersService>(service);
        var settings = Services.GetRequiredService<IGameSettingsService>();
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));
        cut.WaitForAssertion(() => Assert.Null(cut.Find("button.go").GetAttribute("disabled")));
        cut.Find("#start-time ~ .pop button[title='07:00']").Click();
        cut.Find("button.go").Click();
        cut.WaitForAssertion(() => Assert.Equal((2, 101), service.Started));

        cut.Find("#start-time ~ .pop button[title='10:00']").Click();  // while the start waits
        cut.Find("button[data-reserve='4']").Click();
        service.Gate.SetResult();

        cut.WaitForAssertion(() => Assert.Equal(new LastStart(2, 101, 7), settings.LastStartAsync().Result));
    }

    // the Hunt now menu links between the two pages: the same component gets another Kind, and the last start comes back instead of the other page's unsaved choices
    [Fact]
    public async Task ChangingFromOnePageToTheOtherRestoresTheLastStart()
    {
        Services.AddSingleton<IServersService>(TwoReserves());
        await Services.GetRequiredService<IGameSettingsService>().SetLastStartAsync(new(4, 202, 7));
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));
        cut.WaitForAssertion(() => Assert.Equal("true", cut.Find("button[data-reserve='4']").GetAttribute("aria-pressed")));
        cut.Find("#start-time ~ .pop button[title='10:00']").Click();  // not started
        cut.Find("button[data-reserve='2']").Click();

        cut.Render(p => p.Add(m => m.Kind, 2));

        cut.WaitForAssertion(() => Assert.Equal("true", cut.Find("button[data-reserve='4']").GetAttribute("aria-pressed")));
        Assert.Contains("Far lodge 2", cut.Find(".start-label").TextContent);
        Assert.Equal("07:00", cut.Find("#start-time .text").TextContent);
    }

    // an event fixes the time of its reserve: the page shows the event's time, and the hour saved is the one the player picked
    [Fact]
    public async Task AnEventsFixedTimeIsShownAndTheSavedHourIsTheOneThePlayerPicked()
    {
        Services.AddSingleton<IServersService>(new Recording());
        Services.AddSingleton<ISeasonalEventsService>(new Resurgence.Services.Mocks.MockSeasonalEventsService("events:running"));
        var settings = Services.GetRequiredService<IGameSettingsService>();
        await settings.SetLastStartAsync(new(2, 102, 7));
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));

        cut.WaitForAssertion(() => Assert.Contains("01:15", cut.Find("#start-time").TextContent));
        Assert.Contains("Lodge 2", cut.Find(".start-label").TextContent);
        cut.WaitForAssertion(() => Assert.Null(cut.Find("button.go").GetAttribute("disabled")));
        cut.FindAll("a").Single(a => a.TextContent == "Lodge 1").Click();  // another start: the save has to happen, with the hour that was picked before
        cut.Find("button.go").Click();

        cut.WaitForAssertion(() => Assert.Equal(new LastStart(2, 101, 7), settings.LastStartAsync().Result));  // 07:00 comes back when the event ends
    }

    // an event with start hours: its reserve lists those hours (the first chosen) and the hunt starts at the one picked; another reserve keeps the day's list, and the day's hour is the one saved
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AnEventsStartHoursAreTheListOfItsReserveAndThePickIsSent(int kind)
    {
        var service = new Recording { Reserves = [new(2, "Test Reserve"), new(6, "Event Reserve")] };
        Services.AddSingleton<IServersService>(service);
        Services.AddSingleton<ISeasonalEventsService>(new Resurgence.Services.Mocks.MockSeasonalEventsService("events:evening"));
        var settings = Services.GetRequiredService<IGameSettingsService>();
        await settings.SetLastStartAsync(new(6, 102, 7));
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, kind));

        cut.WaitForAssertion(() => Assert.Equal("18:00", cut.Find("#start-time .text").TextContent));
        Assert.Equal(["18:00", "19:00", "20:00", "21:00", "22:00", "23:00", "00:00"], cut.FindAll("#start-time ~ .pop button").Select(b => b.GetAttribute("title")));
        cut.Find("#start-time ~ .pop button[title='00:00']").Click();
        cut.Find("button[data-reserve='2']").Click();
        cut.WaitForAssertion(() => Assert.Equal("07:00", cut.Find("#start-time .text").TextContent));
        cut.Find("button[data-reserve='6']").Click();
        cut.WaitForAssertion(() => Assert.Equal("00:00", cut.Find("#start-time .text").TextContent));
        cut.WaitForAssertion(() => Assert.Null(cut.Find(Go(kind)).GetAttribute("disabled")));
        cut.Find(Go(kind)).Click();

        cut.WaitForAssertion(() => Assert.Equal(new LastStart(6, 101, 7), settings.LastStartAsync().Result));  // the first lodge, after the reserve was chosen again; the day's hour
        Assert.Equal((6, 101, 0), (service.Started!.Value.Reserve, service.Started.Value.Marker, service.Minutes));
    }

    // the event ends while the map stays open: the start reads it again and sends the day's hour, not the evening one picked
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AnEventThatEndedWhileTheMapWasOpenStartsAtTheDaysHour(int kind)
    {
        var service = new Recording { Reserves = [new(6, "Event Reserve")] };
        var events = new Events(new(true, "christmas", [5], [18, 19, 20, 21, 22, 23, 0]));
        Services.AddSingleton<IServersService>(service);
        Services.AddSingleton<ISeasonalEventsService>(events);
        await Services.GetRequiredService<IGameSettingsService>().SetLastStartAsync(new(6, 101, 7));
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, kind));

        cut.WaitForAssertion(() => Assert.Equal("18:00", cut.Find("#start-time .text").TextContent));
        cut.Find("#start-time ~ .pop button[title='23:00']").Click();
        events.State = new(true, null, []);
        cut.WaitForAssertion(() => Assert.Null(cut.Find(Go(kind)).GetAttribute("disabled")));
        cut.Find(Go(kind)).Click();

        cut.WaitForAssertion(() => Assert.Equal(420, service.Minutes));
    }

    // start hours win over the event's fixed time
    [Fact]
    public void AnEventWithStartHoursListsThemWhereItWouldFixTheTime()
    {
        Services.AddSingleton<IServersService>(new Recording());
        Services.AddSingleton<ISeasonalEventsService>(new Events(new(true, "halloween_2026", [1], [18, 21])));
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));

        cut.WaitForAssertion(() => Assert.Equal(["18:00", "21:00"], cut.FindAll("#start-time ~ .pop button").Select(b => b.GetAttribute("title"))));
    }

    // #1342: with extra files in the game folder Play opens the dialog first; the hunt starts only after Start anyway (or Move them), and Escape starts nothing
    [Theory]
    [InlineData("mods-anyway", true)]
    [InlineData("mods-move", true)]
    [InlineData("escape", false)]
    public void PlayWithExtraFilesStartsTheHuntOnlyAfterTheAnswer(string button, bool starts)
    {
        var service = new Recording();
        Services.AddSingleton<IServersService>(service);
        Services.AddSingleton<ILauncherBridge>(new Resurgence.Services.Mocks.MockLauncherBridge(Microsoft.Extensions.Logging.Abstractions.NullLogger<Resurgence.Services.Mocks.MockLauncherBridge>.Instance, "mods:play"));
        var modal = Services.GetRequiredService<Resurgence.Ui.Modals.ModalService>();
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));
        cut.WaitForAssertion(() => Assert.Null(cut.Find("button.go").GetAttribute("disabled")));

        cut.Find("button.go").Click();
        cut.WaitForAssertion(() => Assert.Equal(typeof(Resurgence.Ui.Modals.ModsAtPlayDialog), modal.Type));
        Assert.Null(service.Started); // asked first
        Assert.NotNull(cut.Find("button.go").GetAttribute("disabled")); // a second click would open a second hunt

        var dialog = Render<Resurgence.Ui.Modals.ModsAtPlayDialog>(p => p.Add(x => x.Mods, (ModFiles)modal.Parameters!["Mods"]!).Add(x => x.Done, (TaskCompletionSource<bool>)modal.Parameters!["Done"]!));
        if (button == "escape") dialog.Find(".mods").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" }); else dialog.Find("#" + button).Click();

        if (starts) cut.WaitForAssertion(() => Assert.Equal((2, 101), service.Started));
        else { cut.WaitForAssertion(() => Assert.Null(cut.Find("button.go").GetAttribute("disabled"))); Assert.Null(service.Started); } // the start ended without a hunt
    }

    // #1748: a wrong PC clock is told before the hunt; Cancel starts nothing, Start anyway starts
    [Theory]
    [InlineData("clock:behind", "1h 1m behind", "nothing is saved", true)]
    [InlineData("clock:behind", "1h 1m behind", "nothing is saved", false)]
    [InlineData("clock:ahead", "3h ahead", "close right after it starts", true)]
    public void PlayWithAWrongClockAsksFirst(string mock, string off, string happens, bool startAnyway)
    {
        var service = new Recording();
        Services.AddSingleton<IServersService>(service);
        Services.AddSingleton<ILauncherBridge>(new Resurgence.Services.Mocks.MockLauncherBridge(Microsoft.Extensions.Logging.Abstractions.NullLogger<Resurgence.Services.Mocks.MockLauncherBridge>.Instance, mock));
        var modal = Services.GetRequiredService<Resurgence.Ui.Modals.ModalService>();
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));
        cut.WaitForAssertion(() => Assert.Null(cut.Find("button.go").GetAttribute("disabled")), Slow);

        cut.Find("button.go").Click();
        Assert.True(SpinWait.SpinUntil(() => modal.Type == typeof(Resurgence.Ui.Modals.AlertDialog), Slow));
        Assert.Null(service.Started); // asked first
        var text = (string)modal.Parameters!["Text"]!;
        Assert.Contains(off, text);
        Assert.Contains(happens, text);
        Assert.Contains("Sync now", text);
        ((TaskCompletionSource<bool>)modal.Parameters["Answer"]!).SetResult(startAnyway);

        if (startAnyway) Assert.True(SpinWait.SpinUntil(() => service.Started == (2, 101), Slow));
        else { cut.WaitForAssertion(() => Assert.Null(cut.Find("button.go").GetAttribute("disabled")), Slow); Assert.Null(service.Started); }
    }

    // two questions in a row: the first dialog closes itself after its answer, which must not take the second one with it
    [Fact]
    public void AWrongClockIsStillAskedAfterTheLowDriveDialog()
    {
        var service = new Recording();
        Services.AddSingleton<IServersService>(service);
        Services.AddSingleton<ILauncherBridge>(new ServicesTests.BareBridge
        {
            Clock = TimeSpan.FromHours(-1),
            LowDisk = new("disk", "warn", "Check.Disk.System", new Dictionary<string, string> { ["drive"] = @"C:\", ["free"] = "228 MB" }),
        });
        var modal = Services.GetRequiredService<Resurgence.Ui.Modals.ModalService>();
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));
        cut.WaitForAssertion(() => Assert.Null(cut.Find("button.go").GetAttribute("disabled")), Slow);
        cut.Find("button.go").Click();

        foreach (var question in new[] { "228 MB", "1h behind" })
        {
            Assert.True(SpinWait.SpinUntil(() => (modal.Parameters?["Text"] as string)?.Contains(question) == true, Slow));
            Assert.Null(service.Started);
            Render<Resurgence.Ui.Modals.AlertDialog>(p => p.Add(d => d.Text, (string)modal.Parameters!["Text"]!).Add(d => d.Answer, (TaskCompletionSource<bool>)modal.Parameters!["Answer"]!))
                .Find(".btn-primary").Click();
        }

        Assert.True(SpinWait.SpinUntil(() => service.Started == (2, 101), Slow));
    }

    // the tutorials page and the sign-up page's Launch button ask like the launch map
    [Theory]
    [InlineData("tutorials")]
    [InlineData("signup")]
    public void TheTutorialStartsAskAboutAWrongClockToo(string page)
    {
        var bridge = new ServicesTests.BareBridge { Clock = TimeSpan.FromHours(-1) };
        Services.AddSingleton<ILauncherBridge>(bridge);
        var modal = Services.GetRequiredService<Resurgence.Ui.Modals.ModalService>();
        IRenderedComponent<Microsoft.AspNetCore.Components.IComponent> cut = page == "signup" ? Render<Resurgence.Ui.Pages.Signup.Page4>() : Render<Tutorials>();
        var button = page == "signup" ? ".su-btn.large" : ".btn-primary";
        cut.WaitForAssertion(() => Assert.False(cut.Find(button).HasAttribute("disabled")), Slow);

        cut.Find(button).Click();
        Assert.True(SpinWait.SpinUntil(() => (modal.Parameters?["Text"] as string)?.Contains("1h behind") == true, Slow));
        Assert.Empty(bridge.Started);
        ((TaskCompletionSource<bool>)modal.Parameters!["Answer"]!).SetResult(false);

        cut.WaitForAssertion(() => Assert.False(cut.Find(button).HasAttribute("disabled")), Slow);
        Assert.Empty(bridge.Started);
    }

    // the tooltip follows the hover of the list as well as of the map, and goes when the pointer leaves; a click only chooses the start
    [Fact]
    public void HoveringALodgeInTheListShowsItsTooltipAndAClickOnlyChoosesTheStart()
    {
        Services.AddSingleton<IServersService>(new Recording { Markers = [new(7001, MarkerKind.Lodge, "Lodge 1", 10, 80, Description: "One.<br/><b>Common Prey</b><br/>Deer"), new(7002, MarkerKind.Lodge, "Lodge 2", 90, 20, Description: "Two.")] });
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button.marker")));

        // found again after each redraw, and raised on the renderer's own thread: raised from here while the page still redraws, the event is only queued and the next line comes before it
        void Second(Action<IElement> raise) => cut.InvokeAsync(() => raise(cut.FindAll("a").Single(a => a.TextContent == "Lodge 2"))).GetAwaiter().GetResult();
        Second(a => a.Click());
        Assert.Contains("Lodge 2", cut.Find(".start-label").TextContent);
        Assert.Empty(cut.FindAll(".tip"));
        Second(a => a.MouseEnter());
        Assert.Equal("Lodge 2", cut.Find(".tip .head").TextContent);
        Assert.Equal("Two.", cut.Find(".tip p").TextContent);
        Second(a => a.MouseLeave());
        Assert.Empty(cut.FindAll(".tip"));
    }

    [Fact]
    public void ASpreadOfDecoysIsOneMarkerAndOneIconInTheStrip()
    {
        Services.AddSingleton<IServersService>(new Recording { Markers = [new(101, MarkerKind.Lodge, "Lodge 1", 10, 80), new(-601, MarkerKind.Decoy, "Test Decoy", 50, 50), new(-602, MarkerKind.Decoy, "Other Decoy", 50.05, 50)] });
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));

        cut.WaitForAssertion(() => Assert.Equal(["Other Decoy x1, Test Decoy x1"], cut.FindAll(".strip button").Select(b => b.GetAttribute("aria-label"))));
        Assert.Equal(["Other Decoy x1, Test Decoy x1"], cut.FindAll("button.marker.k-decoy").Select(b => b.GetAttribute("aria-label")));
    }

    // #2610: the strip has one entry for all flags, not one a flag, and none of them is a start
    [Fact]
    public void TheStripHasOneEntryForTheFlagsOfTheReserve()
    {
        Services.AddSingleton<IServersService>(new Recording { Markers = [new(101, MarkerKind.Lodge, "Lodge 1", 10, 80), new(-601, MarkerKind.Flag, "Red flag", 40, 40, Variant: "red"), new(-602, MarkerKind.Flag, "Blue flag", 60, 60, Variant: "blue")] });
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));

        cut.WaitForAssertion(() => Assert.Equal(["Marker flags (2)"], cut.FindAll(".strip button").Select(b => b.GetAttribute("aria-label"))));
    }

    // #2610: each group's clicks go through its own markers from the first, whatever was clicked in between
    [Fact]
    public void AGroupsEntryGoesThroughItsOwnMarkersFromTheFirst()
    {
        Services.AddSingleton<IServersService>(new Recording
        {
            Markers = [new(-1, MarkerKind.Flag, "Flag A", 1, 1), new(-2, MarkerKind.Flag, "Flag B", 2, 2), new(-3, MarkerKind.Target, "Target A", 3, 3), new(-4, MarkerKind.Target, "Target B", 4, 4)],
        });
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".strip button").Count));

        foreach (var (entry, shown) in new[] { ("Marker flags (2)", "Flag A"), ("Targets (2)", "Target A"), ("Marker flags (2)", "Flag B"), ("Targets (2)", "Target B") })
        {
            cut.Find($".strip button[aria-label='{entry}']").Click();
            cut.WaitForAssertion(() => Assert.Equal(shown, cut.Find("button.marker.hover").GetAttribute("aria-label")));
        }
    }

    // #2585, #2610: a tower whose taking down ends while the page is open leaves the strip
    [Fact]
    public void ATowerThatIsGoneLeavesTheStripOfTheOpenPage()
    {
        var time = new MapPlaceholderTests.Hand();
        Services.AddSingleton<IServersService>(new Recording
        {
            Markers = [new(-1, MarkerKind.DeployableTower, "Removed", 1, 1, Variant: "removing", Until: time.Now.AddMinutes(1)), new(2, MarkerKind.Tower, "Tower 1", 2, 2)],
        });
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1).Add(m => m.Clock, time));
        IEnumerable<string?> Shown() => cut.FindAll(".strip button").Select(b => b.GetAttribute("aria-label"));
        cut.WaitForAssertion(() => Assert.Equal(["Tower 1", "Removed"], Shown()));
        cut.WaitForAssertion(() => Assert.NotNull(time.Wait));

        time.Ring();

        cut.WaitForAssertion(() => Assert.Equal(["Tower 1"], Shown()));
    }

    // #2610: an entry of the strip shows the picture its marker has on the map (a variant's own, else the kind's; a group the kind's), the active one under the pointer, and the icon without one
    [Fact]
    public void TheStripShowsTheMarkersPicturesAndTheIconOnlyWithoutOne()
    {
        Services.AddSingleton(new AssetImages(new[] { "marker-treestand", "marker-treestand-dual", "marker-treestand-dual-active", "marker-tower", "marker-flag", "marker-flag-blue" }.ToDictionary(k => k + ".png", _ => "1")));
        Services.AddSingleton<IServersService>(new Recording
        {
            Markers = [new(-1, MarkerKind.TreeStand, "Two stand", 1, 1, Variant: "dual"), new(2, MarkerKind.Tower, "Tower 1", 2, 2), new(3, MarkerKind.Interest, "Old Mill", 3, 3),
                new(-4, MarkerKind.Flag, "Blue flag", 4, 4, Variant: "blue")],
        });
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));
        IEnumerable<string> Shown() => cut.FindAll(".strip button").Select(b => $"{b.GetAttribute("aria-label")}: {b.QuerySelector("img")?.GetAttribute("src")?.Split('?')[0].Split('/')[^1] ?? "icon"}");

        cut.WaitForAssertion(() => Assert.Equal(["Tower 1: marker-tower.png", "Old Mill: icon", "Two stand: marker-treestand-dual.png", "Marker flags (1): marker-flag.png"], Shown()));
        cut.Find(".strip button[aria-label='Two stand']").MouseEnter();
        cut.WaitForAssertion(() => Assert.Contains("Two stand: marker-treestand-dual-active.png", Shown()));
    }

    // #2610: archaeology sites have their own entry, apart from the other points of interest; power lines and wind turbines one each
    [Fact]
    public void TheStripHasOneEntryForEachGroupOfMapPlaces()
    {
        Services.AddSingleton(new AssetImages(new[] { "marker-interest", "marker-interest-archaeology" }.ToDictionary(k => k + ".png", _ => "1")));
        Services.AddSingleton<IServersService>(new Recording
        {
            Markers = [new(101, MarkerKind.Lodge, "Lodge 1", 10, 80), new(1, MarkerKind.Interest, "Old Mill", 1, 1),
            new(2, MarkerKind.Interest, "Old Site", 2, 2, Variant: "archaeology"), new(3, MarkerKind.PowerLine, "Power line 1", 3, 3), new(4, MarkerKind.PowerLine, "Power line 2", 4, 4), new(5, MarkerKind.WindTurbine, "Wind turbine 1", 5, 5)]
        });
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));

        cut.WaitForAssertion(() => Assert.Equal(["Old Mill", "Archaeology sites (1)", "Power lines (2)", "Wind turbines (1)"], cut.FindAll(".strip button").Select(b => b.GetAttribute("aria-label"))));
        Assert.Contains("marker-interest-archaeology.png", cut.Find(".strip button[aria-label='Archaeology sites (1)'] img").GetAttribute("src"));
    }

    // #1660: the chosen reserve's animals, by their names in the player's language; the mock's reserve 2 (the first shown) and reserve 3 differ, reserve 5 has none
    [Fact]
    public void TheAnimalListIsThatOfTheChosenReserveInThePlayersLanguage()
    {
        var ui = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("de");
        try
        {
            var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));
            IEnumerable<string> Listed() => cut.FindAll("ul.animals li").Select(i => i.TextContent);

            cut.WaitForAssertion(() => Assert.Equal(["Grauer Wolf", "Maultierhirsch", "Rotfuchs", "Verwildertes Schwein"], Listed()));
            cut.Find("button[data-reserve=\"3\"]").Click();
            cut.WaitForAssertion(() => Assert.Equal(["Grauer Wolf", "Truthahn", "Verwildertes Schwein", "Waldkaninchen"], Listed()));
            cut.Find("button[data-reserve=\"5\"]").Click();
            cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".animals")));
        }
        finally { System.Globalization.CultureInfo.CurrentUICulture = ui; }
    }

    // the player's placed items are markers of the reserve: a tent is listed and can be picked as the start, a stand or a caller is only shown
    [Fact]
    public void APlacedTentIsPickedAsTheStartAndTheOtherPlacedItemsAreOnlyShown()
    {
        var service = new Recording { Markers = [new(101, MarkerKind.Lodge, "Lodge 1", 10, 80), new(-501, MarkerKind.Tent, "Test Tent", 50, 50), new(-502, MarkerKind.TreeStand, "Test Stand", 20, 20), new(-503, MarkerKind.Caller, "Test Caller", 70, 70), new(-504, MarkerKind.Bait, "Test Barrel", 40, 60)] };
        Services.AddSingleton<IServersService>(service);
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));

        cut.WaitForAssertion(() => Assert.Null(cut.Find("button.go").GetAttribute("disabled")));
        Assert.Equal(["Test Stand", "Test Caller", "Test Barrel"], cut.FindAll("button.marker[disabled]").Select(b => b.GetAttribute("aria-label")));  // shown, not a start
        Assert.Empty(cut.FindAll("p.no-tents"));
        cut.FindAll("a").Single(a => a.TextContent == "Test Tent").Click();
        cut.Find("button.go").Click();
        cut.WaitForAssertion(() => Assert.Equal((2, -501), service.Started));
    }

    sealed class Events(SeasonalEvents state) : ISeasonalEventsService
    {
        public bool Play = state.Play, Fail;
        public Task? Gate;
        public SeasonalEvents State = state;
        public Task<SeasonalEvents> GetAsync() => Task.FromResult(State);
        public Task<EventPanelData?> PanelAsync(bool fresh = false) => Task.FromResult<EventPanelData?>(null);
        public async Task<Result> SetAsync(bool play) { if (Gate is not null) await Gate; if (Fail) return Result.Fail("Events.Failed"); Play = play; return Result.Success; }
    }

    // the game's reserve 1 is the launch map's reserve 2
    [Theory]
    [InlineData(true, "halloween_2026", new[] { 0, 1, 2 }, true, true)]
    [InlineData(true, "halloween_2026", new int[0], true, true)]        // no reserves listed: every reserve
    [InlineData(false, "halloween_2026", new[] { 0, 1, 2 }, true, false)]  // the player opted out
    [InlineData(true, "halloween_2026", new[] { 8, 9 }, true, false)]    // not this reserve
    [InlineData(true, "halloween_2026", new[] { 0, 1, 2 }, false, false)] // the operator has no picture of the event
    [InlineData(true, null, new int[0], true, false)]                    // no event runs
    public void TheBadgeIsTheEventsPictureWhileItRunsForAPlayerWhoPlaysAndTheOperatorHasIt(bool play, string? name, int[] reserves, bool hasPicture, bool event_)
    {
        var pictures = new Dictionary<string, string> { ["reserve-02.png"] = "1" };
        if (hasPicture) pictures["reserve-02-halloween-2026.png"] = "1";
        Services.AddSingleton(new AssetImages(pictures));
        Services.AddSingleton<IServersService>(new Recording());
        Services.AddSingleton<ISeasonalEventsService>(new Events(new(play, name, reserves)));

        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));

        cut.WaitForAssertion(() => Assert.Contains(event_ ? "/images/reserve-02-halloween-2026.png?" : "/images/reserve-02.png?", cut.Find("button[data-reserve='2'] img").GetAttribute("src")));
    }

    [Fact]
    public void WithoutAPictureTheBadgeSlotKeepsTheNormalName()
    {
        Services.AddSingleton<IServersService>(new Recording());
        Services.AddSingleton<ISeasonalEventsService>(new Events(new(true, "halloween_2026", [1])));  // no pictures at all

        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));

        cut.WaitForAssertion(() => Assert.Equal("reserve-02", cut.Find("button[data-reserve='2'] [role=img]").GetAttribute("aria-label")));
    }

    // #2019: the star is on the event's reserve and on one where only an animal of it is drawn, not on any other
    [Fact]
    public void TheStarMarksCoveredAndDrawnReserves()
    {
        Services.AddSingleton<ISeasonalEventsService>(new Events(new(true, "christmas", [0], Drawn: [4])));

        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));

        cut.WaitForAssertion(() => Assert.Equal(["1", "5"], cut.FindAll("button[data-reserve]").Where(b => b.QuerySelector(".mark") is not null).Select(b => b.GetAttribute("data-reserve"))));
        Assert.Equal(["1", "5"], cut.FindAll("button[data-reserve]").Where(b => b.GetAttribute("aria-label")!.EndsWith(", Seasonal event", StringComparison.Ordinal)).Select(b => b.GetAttribute("data-reserve")));
    }

    // the switch on the start screen is the Settings menu's setting; the badge follows it at once
    [Fact]
    public void WhileAnEventRunsTheSwitchIsShownAndTogglingItChangesTheBadge()
    {
        Services.AddSingleton(new AssetImages(new Dictionary<string, string> { ["reserve-02.png"] = "1", ["reserve-02-halloween-2026.png"] = "1" }));
        Services.AddSingleton<IServersService>(new Recording());
        var events = new Events(new(true, "halloween_2026", [1]));
        Services.AddSingleton<ISeasonalEventsService>(events);

        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));

        cut.WaitForAssertion(() => Assert.Contains("halloween-2026", cut.Find("button[data-reserve='2'] img").GetAttribute("src")));
        Assert.Contains("Halloween 2026", cut.Find(".event-switch p").TextContent);
        cut.Find("#play-events-inline").Change(false);

        cut.WaitForAssertion(() => Assert.DoesNotContain("halloween-2026", cut.Find("button[data-reserve='2'] img").GetAttribute("src")));
        Assert.False(events.Play);
    }

    [Fact]
    public void WithoutAnEventNeitherTheLineNorTheSwitchIsShown()
    {
        Services.AddSingleton<IServersService>(new Recording());
        Services.AddSingleton<ISeasonalEventsService>(new Events(new(true, null, [])));

        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button[data-reserve]")));
        Assert.Empty(cut.FindAll(".event-switch"));
    }

    [Fact]
    public void ALockedEventShowsTheBoxTickedAndFixedWithItsReason()
    {
        Services.AddSingleton<IServersService>(new Recording());
        Services.AddSingleton<ISeasonalEventsService>(new Events(new(true, "halloween_2026", [1], Locked: true)));

        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#play-events-inline")));
        Assert.True(cut.Find("#play-events-inline").HasAttribute("checked"));
        Assert.True(cut.Find("#play-events-inline").HasAttribute("disabled"));
        Assert.Contains("can't be turned off", cut.Find(".event-switch .locked").TextContent);
    }

    [Fact]
    public void AFailedSaveTurnsTheSwitchBack()
    {
        Services.AddSingleton<IServersService>(new Recording());
        Services.AddSingleton<ISeasonalEventsService>(new Events(new(true, "halloween_2026", [1])) { Fail = true });

        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#play-events-inline")));
        cut.Find("#play-events-inline").Change(false);

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".event-switch .error")));
        Assert.True(cut.Find("#play-events-inline").HasAttribute("checked"));
    }

    // the launch map redraws every half second: that must not put the old value back while the save runs
    [Fact]
    public void ARedrawDuringTheSaveKeepsTheSwitch()
    {
        Services.AddSingleton<IServersService>(new Recording());
        var gate = new TaskCompletionSource();
        var events = new Events(new(true, "halloween_2026", [1])) { Gate = gate.Task };
        Services.AddSingleton<ISeasonalEventsService>(events);

        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#play-events-inline")));
        Change(cut, "#play-events-inline", false);
        cut.Render();
        Assert.False(cut.Find("#play-events-inline").HasAttribute("checked"));
        gate.SetResult();

        cut.WaitForAssertion(() => Assert.False(events.Play));
        Assert.False(cut.Find("#play-events-inline").HasAttribute("checked"));
    }

    static readonly Dictionary<string, string> WorldPictures = new() { ["map-world.png"] = "1", ["map-02.png"] = "1", ["map-05.png"] = "1" };

    // #1645, #1686: a lodge or tent of another reserve clicked on the world picture makes its reserve the current one like a badge (the title, the map picture) and is the start the hunt opens at;
    // the map then zooms into that reserve: its box fills the map (reserve 2 is 15.49 % of the world wide, reserve 5 12.46 %)
    [Theory]
    [InlineData("Lodge 2", 102)]
    [InlineData("Test Tent", -501)]
    public async Task AStartClickedOnTheWorldViewSwitchesToItsReserveAndIsTheStart(string start, int id)
    {
        var service = new Recording
        {
            Reserves = [new(2, "Test Reserve"), new(5, "Other Reserve")],
            Markers = [new(300, MarkerKind.Tower, "Tower 1", 50, 20), new(101, MarkerKind.Lodge, "Lodge 1", 10, 80), new(102, MarkerKind.Lodge, "Lodge 2", 90, 20), new(-501, MarkerKind.Tent, "Test Tent", 50, 50)],
        };
        Services.AddSingleton<IServersService>(service);
        Services.AddSingleton(new AssetImages(WorldPictures));
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));
        cut.WaitForAssertion(() => Assert.Null(cut.Find("button.go").GetAttribute("disabled")));
        Assert.Equal("true", cut.Find("button[data-reserve='2']").GetAttribute("aria-pressed"));

        Assert.Equal("6.4555", cut.Find(".map").GetAttribute("data-s"));
        Click(cut, ".zoom button:last-child");  // one step out: the other reserves' starts are shown
        Assert.Equal(["Other Reserve: Lodge 1", "Other Reserve: Lodge 2", "Other Reserve: Test Tent"], cut.FindAll("button.marker[data-world-reserve='5']").Select(b => b.GetAttribute("aria-label")));
        Click(cut, $"button.marker[data-world-reserve='5'][aria-label$='{start}']");

        cut.WaitForAssertion(() => Assert.Equal("true", cut.Find("button[data-reserve='5']").GetAttribute("aria-pressed")));
        Assert.Equal("false", cut.Find("button[data-reserve='2']").GetAttribute("aria-pressed"));
        Assert.Equal("Other Reserve", cut.Find(".pane h3").TextContent);
        Assert.Contains("/images/map-05.png", cut.Find(".frame").GetAttribute("style"));
        Assert.Equal("8.0235", cut.Find(".map").GetAttribute("data-s"));  // zoomed into the reserve's box
        Assert.Equal($"Starting at {start}", cut.Find(".start-label").TextContent);
        var settings = Services.GetRequiredService<IGameSettingsService>();
        EventHandler drawn = null!;  // the checks before a start run on the thread pool: the page draws again when it is through
        await Until(() => { Click(cut, "button.go"); return null; }, () => settings.LastStartAsync().Result is not null, h => cut.OnAfterRender += drawn = (_, _) => h(), _ => cut.OnAfterRender -= drawn);
        Assert.Equal((5, id), service.Started);
        Assert.Equal(new LastStart(5, id, 9), await settings.LastStartAsync());  // the start that was clicked is the one remembered
    }

    // the map opens on the remembered reserve's own picture filling the map, not on the whole world
    [Fact]
    public async Task TheMapOpensOnTheRememberedReserveNotOnTheWorld()
    {
        Services.AddSingleton<IServersService>(new Recording { Reserves = [new(2, "Test Reserve"), new(5, "Other Reserve")] });
        Services.AddSingleton(new AssetImages(WorldPictures));
        await Services.GetRequiredService<IGameSettingsService>().SetLastStartAsync(new(5, 102, 7));
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));

        cut.WaitForAssertion(() => Assert.Equal("Other Reserve", cut.Find(".pane h3").TextContent));
        Assert.Contains("/images/map-05.png", cut.Find(".frame").GetAttribute("style"));
        Assert.Equal("8.0235", cut.Find(".map").GetAttribute("data-s"));
        Assert.Equal("Starting at Lodge 2", cut.Find(".start-label").TextContent);
    }

    // a badge zooms into its reserve from wherever the view is, also from the whole world
    [Fact]
    public void AReserveBadgeClickedOnTheWorldViewZoomsIntoItsReserve()
    {
        Services.AddSingleton<IServersService>(new Recording { Reserves = [new(2, "Test Reserve"), new(5, "Other Reserve")] });
        Services.AddSingleton(new AssetImages(WorldPictures));
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button[data-reserve]")));
        for (var i = 0; i < 5; i++) Click(cut, ".zoom button:last-child");
        Assert.Equal("1", cut.Find(".map").GetAttribute("data-s"));  // the whole world

        Click(cut, "button[data-reserve='5']");

        cut.WaitForAssertion(() => Assert.Equal("true", cut.Find("button[data-reserve='5']").GetAttribute("aria-pressed")));
        Assert.Equal("8.0235", cut.Find(".map").GetAttribute("data-s"));
    }

    // an event's reserve is picked from the world view like from the badges: its fixed start time shows and the box that switches the events stays
    [Fact]
    public void AnEventReserveChosenOnTheWorldViewKeepsItsFixedTimeAndTheSwitch()
    {
        Services.AddSingleton<ISeasonalEventsService>(new Resurgence.Services.Mocks.MockSeasonalEventsService("events:running"));
        Services.AddSingleton(new AssetImages(WorldPictures));
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button[data-reserve]")));
        Click(cut, ".zoom button:last-child");

        Click(cut, "button.marker[data-world-reserve='9']");

        cut.WaitForAssertion(() => Assert.Contains("04:42", cut.Find("#start-time").TextContent));
        Assert.Equal("true", cut.Find("button[data-reserve='9']").GetAttribute("aria-pressed"));
        Assert.NotEmpty(cut.FindAll(".event-switch"));
    }

    // without the operator's world picture the page is as it was: "−" stays off at the reserve's picture
    [Fact]
    public void WithoutTheWorldPictureTheZoomOutStaysOff()
    {
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 1));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button.marker")));

        Assert.True(cut.Find(".zoom button:last-child").HasAttribute("disabled"));
        Assert.Null(cut.Find(".map").GetAttribute("data-w"));
        Assert.Empty(cut.FindAll(".marker.world"));
        Assert.Empty(cut.FindAll(".frame.boxed"));
        Assert.DoesNotContain("map-world", cut.Find(".plane").GetAttribute("style"));
    }
}
