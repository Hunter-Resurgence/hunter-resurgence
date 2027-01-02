using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;

namespace Resurgence.Tests.ServicesTests;

[Collection("ProcessState")]
public class ServerServersServiceTests
{
    sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Cookie, string? Body)> Seen { get; } = [];
        /// <summary><see cref="Seen"/> without the species reports, which every start sends too.</summary>
        public IEnumerable<(HttpMethod Method, string Path, string? Cookie, string? Body)> Calls => Seen.Where(s => s.Path != ServerLaunchApi.SpeciesContent);
        public Task<HttpResponseMessage>? Held;  // when set, the species report's answer comes when the test gives it

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add((request.Method, request.RequestUri!.AbsolutePath, request.Headers.TryGetValues("Cookie", out var c) ? c.Single() : null,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
            if (Held is { } later && request.RequestUri.AbsolutePath == ServerLaunchApi.SpeciesContent) return await later;
            return answer(request);
        }
    }

    sealed class Lines : ILogger<ServerServersService>
    {
        public List<string> Seen { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Seen.Add(formatter(state, exception));
    }

    sealed class Bridge : ILauncherBridge
    {
        public List<string> Started { get; } = [];
        public bool JoinsLodges { get; set; }
        public bool HasContentFolder { get; set; }
        public bool AcceptsPayload { get; set; } = true;
        public bool WaitingForSteam => false;
        public void StartWithoutSteam() { }
        public event Action? StartStateChanged { add { } remove { } }
        public string? LastStartMode => null;
        public Result OpenFolder(string kind) => Result.Success;
        public Result ShowFile(string path) => Result.Success;
        public GameInstallInfo GameInstall => new(null, null, []);
        public Result ChooseGameFolder() => Result.Success;
        public void UseAutomaticGameFolder() { }
        public Task<Result> CloseGameAsync() => Task.FromResult(Result.Success);
        public Task<IReadOnlyList<InstallCheck>> CheckInstallAsync() => Task.FromResult<IReadOnlyList<InstallCheck>>([]);
        public Result FixDisplay() => Result.Success;
        public Result ClearCache(string kind) => Result.Success;
        public void OpenExternal(string url) { }
        public Result Next = Result.Success;
        public Result? Refusal;
        public List<string> Order { get; } = [];
        public Result? RefuseStart() { Order.Add("refuse"); return Refusal; }
        public Action? OnPrepare;
        public MountedContent? Mounted;
        public List<IReadOnlyList<string>> Prepared { get; } = [];
        public MountedContent? PrepareStart(IReadOnlyList<string> addons) { Order.Add("content"); Prepared.Add(addons); OnPrepare?.Invoke(); return Mounted; }
        public List<GameLaunch> Launches { get; } = [];
        public Action<GameLaunch>? OnStart;
        public Result StartGame(GameLaunch launch) { Order.Add("start"); Started.Add(launch.Url); Launches.Add(launch); OnStart?.Invoke(launch); return StartPart is not (null or "started") && launch.PartMissing?.Invoke() == false ? Result.Fail(Result.Declined) with { Part = StartPart } : Next with { Part = StartPart }; }
        public TaskCompletionSource<GameExit?> Exits { get; } = new();  // the game runs on until a test ends it
        public Task<GameExit?> WhenGameExitsAsync() => Exits.Task;
        public string? StartPart;
        public string? ClosedOutcome;
        public ClosedDayReport? TakeClosedReport() => ClosedOutcome is null ? null : new(ClosedOutcome, "a day");
        public List<bool> ClosedAnswers { get; } = [];
        public void ClosedReportAnswered(ClosedDayReport report, bool counted) => ClosedAnswers.Add(counted);
        public Result RunGameRuntimes() => Result.Success;
        public void ToggleDevTools() { }
        public void RestartLauncher() { }
        public GameRun? LastRun => null;
        public Task<ProblemReport> BuildReportAsync(string trigger) => Task.FromResult(new ProblemReport("", [], [], 0, trigger));
        public Task<ReportSent> SendReportAsync(ProblemReport report) => Task.FromResult(new ReportSent(null, null));
        public string SaveReport(ProblemReport report) => "";
        public string ReportConsent { get; set; } = "unset";
        public bool ReportNoticeDue => false;
        public void AnswerReportNotice(string consent, bool withDump) { }
    }

    // fictional values only
    const string Reserves = """
        {"reserves": [
           {"id": 2, "name": "Test Reserve", "starts": [
              {"id": 101, "kind": "lodge", "name": "Lodge 1", "x": 10.25, "y": 79.5, "description": "A lodge.<br/><b>Common Prey</b><br/>Test Deer"}, {"id": 102, "kind": "tower", "name": "Tower 1", "x": 50, "y": 20},
              {"id": 103, "kind": "campsite", "name": "Campsite 1", "x": 60, "y": 60}, {"id": 104, "kind": "interest", "name": "Old Mill", "x": 90, "y": 20},
              {"id": 105, "kind": "stash", "name": "Not on the map", "x": 1, "y": 1}]},
           {"id": 1, "name": "First Reserve", "starts": []}],
         "tutorials": [{"id": 1, "name": "Test One", "reserve": 2}, {"id": 2, "name": "Test Two", "reserve": 1}]}
        """;

    static readonly string Session = new('a', 40);  // the join's session token: 40 hex characters
    static readonly string Launched = $$"""{"url": "game://play.test/{{Session}}/lang/en_US/access_token/a/refresh_token/b"}""";

    static HttpResponseMessage Json(HttpStatusCode code, string body) => new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    static HttpResponseMessage Answer(HttpRequestMessage r) => r.RequestUri!.AbsolutePath switch
    {
        ServerCatalogApi.Reserves => Json(HttpStatusCode.OK, Reserves),
        ServerAccountApi.Loadouts => Json(HttpStatusCode.OK, """[{"id": 4, "name": "My hunt", "color": 3, "items": []}, {"id": 9, "name": "Second", "color": 0, "items": []}]"""),
        ServerLaunchApi.Launch => Json(HttpStatusCode.OK, Launched),
        ServerLaunchApi.LodgeJoin => Json(HttpStatusCode.OK, """{"lodge_join": true}"""),
        ServerLaunchApi.SpeciesContent => Json(HttpStatusCode.OK, """{"species_content": true}"""),
        _ => Json(HttpStatusCode.NotFound, "{}"),
    };

    /// <summary>The add-on switches: each question gets the next answer, the last one again; null as from a server without add-ons.</summary>
    sealed class Switches(params Addon[]?[] answers) : IAddonsService
    {
        int asked;
        public Task<IReadOnlyList<Addon>?> GetAsync() => Task.FromResult<IReadOnlyList<Addon>?>(answers.Length == 0 ? null : answers[Math.Min(asked++, answers.Length - 1)]);
        public Task<bool> SetAsync(string id, bool on) => Task.FromResult(true);
    }

    static ServerServersService Make(Fake fake, Bridge bridge, string? session = "secret", IGameSettingsService? settings = null, ServerCookie? cookie = null, IAddonsService? addons = null, StartQuestion? question = null, StartRetry? retry = null) =>
        new(new HttpClient(fake) { BaseAddress = new Uri("http://server.test:8080") }, cookie ?? new ServerCookie { Value = session, Host = "site.test" }, new ServerCache<ServerLaunchCatalogue>(), bridge,
            settings ?? new Resurgence.Services.Mocks.MockGameSettingsService(NullLogger<Resurgence.Services.Mocks.MockGameSettingsService>.Instance), addons ?? new Switches(), NullLogger<ServerServersService>.Instance, question, retry);

    static readonly Result Blocked = Result.Fail("Launch.Unsupported") with { Exit = new(GameExit.WindowsBlocked, 1, "steam", true, "blocked", Refused: true) };

    // only a start Windows blocked is tried again, each try with a launch and a hunt of its own, five in all
    [Theory]
    [InlineData(0, 1, true)]
    [InlineData(2, 3, true)]
    [InlineData(5, 5, false)]
    public async Task AStartWindowsBlockedIsTriedAgainUpToFiveTimes(int blocked, int launches, bool starts)
    {
        var fake = new Fake(Answer);
        var tried = 0;
        var bridge = new Bridge();
        bridge.OnStart = _ => bridge.Next = ++tried <= blocked ? Blocked : Result.Success;
        List<TimeSpan> pauses = [];
        var retry = new StartRetry();
        var service = Make(fake, bridge, retry: retry);
        service.Delay = pause => { pauses.Add(pause); return Task.CompletedTask; };

        var result = await service.StartTutorialAsync(1);

        Assert.Equal(starts, result.Ok);
        Assert.Equal(starts ? null : Blocked.Exit! with { TriedAgain = true }, result.Exit);
        Assert.Equal(launches, fake.Seen.Count(s => s.Path == ServerLaunchApi.Launch));
        Assert.Equal(new[] { 3, 6, 12, 20 }.Take(launches - 1).Select(s => TimeSpan.FromSeconds(s)), pauses);
        // a blocked game's hunt is ended before the next launch
        var calls = fake.Seen.Select(s => s.Path).Where(p => p == ServerLaunchApi.Launch || p == ServerAccountApi.HuntEnd).Take(2 * Math.Min(blocked, 5));
        Assert.Equal(Enumerable.Range(0, Math.Min(blocked, 5)).SelectMany(_ => new[] { ServerLaunchApi.Launch, ServerAccountApi.HuntEnd }), calls);
        Assert.False(retry.Active);
    }

    [Fact]
    public async Task AnyOtherFailureIsNotTriedAgain()
    {
        var fake = new Fake(Answer);
        var failure = Result.Fail("Launch.Unsupported") with { Exit = new(1, 1, "steam", true, "crash", Refused: true) };
        Assert.Equal(failure, await Make(fake, new Bridge { Next = failure }, retry: new StartRetry()).StartTutorialAsync(1));
        Assert.Single(fake.Seen, s => s.Path == ServerLaunchApi.Launch);
    }

    // #2793: the minute holds also for a try that takes long to come to its start
    [Fact]
    public async Task ATryThatComesToItsStartAfterTheMinuteIsNotMade()
    {
        var fake = new Fake(Answer);
        var clock = new Clock();
        var prepared = 0;
        var bridge = new Bridge { Next = Blocked, OnPrepare = () => clock.Now += TimeSpan.FromSeconds(++prepared > 1 ? 70 : 0) };
        var service = Make(fake, bridge, retry: new StartRetry());
        (service.Delay, service.Time) = (_ => Task.CompletedTask, clock);

        var result = await service.StartTutorialAsync(1);

        Assert.Equal(Blocked.Exit, result.Exit);
        Assert.Equal(2, prepared);
        Assert.Single(fake.Seen, s => s.Path == ServerLaunchApi.Launch);
    }

    // #2793: Start again, long after an earlier block, is the player's own start and is made
    [Fact]
    public async Task StartAgainAfterTheMinuteOfAnEarlierBlockStillStarts()
    {
        var fake = new Fake(Answer);
        var clock = new Clock();
        var tried = 0;
        var bridge = new Bridge();
        bridge.OnStart = _ => (bridge.Next, bridge.StartPart) = ++tried == 1 ? (Blocked, "started") : (Result.Success, tried == 2 ? "7" : "started");
        List<bool> asked = [];
        var question = new StartQuestion();
        question.Changed += () =>
        {
            if (question.Open is not { } again) return;
            asked.Add(again);
            clock.Now += TimeSpan.FromSeconds(90);
            question.Give(StartQuestion.Answer.StartAgain);
        };
        var service = Make(fake, bridge, question: question, retry: new StartRetry());
        (service.Delay, service.Time) = (_ => Task.CompletedTask, clock);

        var result = await service.StartTutorialAsync(1);

        Assert.True(result.Ok);
        Assert.Single(asked);
        Assert.Equal(3, fake.Seen.Count(s => s.Path == ServerLaunchApi.Launch));
    }

    // #2793: Start again is no try of its own for the limit, and "Play anyway" is not asked again
    [Fact]
    public async Task BlockedTriesAfterStartAgainAreFiveAndPlayAnywayIsKept()
    {
        var fake = new Fake(Answer);
        List<bool> asked = [];
        var service = Make(fake, new Bridge { StartPart = "7", Next = Blocked }, question: Answering(asked, StartQuestion.Answer.StartAgain, StartQuestion.Answer.PlayAnyway), retry: new StartRetry());
        service.Delay = _ => Task.CompletedTask;

        var result = await service.StartTutorialAsync(1);

        Assert.Equal(GameExit.WindowsBlocked, result.Exit?.ExitCode);
        Assert.Equal(6, fake.Seen.Count(s => s.Path == ServerLaunchApi.Launch));
        Assert.Equal([false, true], asked);
    }

    [Theory]
    [InlineData("the launcher closes")]
    [InlineData("the player signs in as another")]
    [InlineData("the player signs out")]
    public async Task NoStartAfterAPauseInWhich(string what)
    {
        var fake = new Fake(Answer);
        var cookie = new ServerCookie { Value = "secret", Host = "site.test" };
        var retry = new StartRetry();
        var service = Make(fake, new Bridge { Next = Blocked }, cookie: cookie, retry: retry);
        service.Delay = _ =>
        {
            if (what == "the launcher closes") retry.Close();
            else cookie.Value = what == "the player signs out" ? null : "another";
            return Task.CompletedTask;
        };

        var result = await service.StartTutorialAsync(1).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(Result.Declined, result.Error);
        Assert.Single(fake.Seen, s => s.Path == ServerLaunchApi.Launch);
    }

    sealed class Clock : TimeProvider
    {
        public TimeSpan Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.Ticks;
    }

    [Fact]
    public async Task CancelInThePauseGivesTheStartUp()
    {
        var fake = new Fake(Answer);
        var retry = new StartRetry();
        retry.Changed += () => { if (retry.CanCancel) retry.Cancel(); };
        var service = Make(fake, new Bridge { Next = Blocked }, retry: retry);
        service.Delay = _ => new TaskCompletionSource().Task;
        var result = await service.StartTutorialAsync(1).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(Result.Declined, result.Error);
        Assert.Single(fake.Seen, s => s.Path == ServerLaunchApi.Launch);
        Assert.False(retry.Active);
    }

    [Fact]
    public async Task TheReservesAndTheirStartsAreTheServers()
    {
        var fake = new Fake(Answer);
        var service = Make(fake, new Bridge());
        Assert.Equal([(2, "Test Reserve"), (1, "First Reserve")], (await service.ReservesAsync()).Select(r => (r.Id, r.Name)));
        // a start of a kind the map does not draw is left out
        Assert.Equal(["101 Lodge Lodge 1 10.25,79.5", "102 Tower Tower 1 50,20", "103 Campsite Campsite 1 60,60", "104 Interest Old Mill 90,20"],
            (await service.MarkersAsync(2)).Select(m => FormattableString.Invariant($"{m.Id} {m.Kind} {m.Name} {m.X},{m.Y}")));
        Assert.Equal(["A lodge.<br/><b>Common Prey</b><br/>Test Deer", null, null, null], (await service.MarkersAsync(2)).Select(m => m.Description));  // only a lodge has one
        Assert.Empty(await service.MarkersAsync(1));
        Assert.Empty(await service.MarkersAsync(99));
        Assert.Equal([(1, "Test One", 2), (2, "Test Two", 1)], (await service.TutorialsAsync()).Select(t => (t.Id, t.Title, t.Reserve)));
        // one read of the catalogue for all of it, for everyone: the host of the website and no cookie (the player's placed items are asked apart, with the cookie)
        var read = Assert.Single(fake.Seen, s => s.Path == ServerCatalogApi.Reserves);
        Assert.Equal((HttpMethod.Get, ServerCatalogApi.Reserves, null), (read.Method, read.Path, read.Cookie));
    }

    const string PlacedItems = """
        {"items": [{"id": 501, "reserve": 2, "kind": "tent", "name": "Test Tent", "x": 50, "y": 60.5},
                   {"id": 502, "reserve": 2, "kind": "treestand", "name": "Test Stand", "x": 20, "y": 30},
                   {"id": 503, "reserve": 2, "kind": "caller", "name": "Caller", "x": 70, "y": 80},
                   {"id": 504, "reserve": 2, "kind": "groundblind", "name": "Test Blind", "x": 5, "y": 6},
                   {"id": 512, "reserve": 2, "kind": "waterfowlblind", "name": "Test Waterfowl Blind", "x": 7, "y": 8},
                   {"id": 507, "reserve": 2, "kind": "tripod", "name": "Test Tripod", "x": 21, "y": 31},
                   {"id": 508, "reserve": 2, "kind": "deployabletower", "name": "Test Tower", "x": 22, "y": 32},
                   {"id": 509, "reserve": 2, "kind": "climbing", "name": "Test Rope", "x": 23, "y": 33},
                   {"id": 510, "reserve": 2, "kind": "bait", "name": "Test Barrel", "x": 24, "y": 34},
                   {"id": 511, "reserve": 2, "kind": "feeder", "name": "Test Feeder", "x": 25, "y": 35},
                   {"id": 513, "reserve": 2, "kind": "decoy", "name": "Test Decoy", "x": 26, "y": 36},
                   {"id": 505, "reserve": 1, "kind": "tent", "name": "Tent of another reserve", "x": 1, "y": 2},
                   {"id": 506, "reserve": 2, "kind": "windsock", "name": "Not on the map", "x": 1, "y": 1}]}
        """;

    static HttpResponseMessage AnswerWithPlaced(HttpRequestMessage r) => r.RequestUri!.AbsolutePath == ServerAccountApi.Placed ? Json(HttpStatusCode.OK, PlacedItems) : Answer(r);

    // #2610: power lines and wind turbines are markers of their own, an archaeology site stays a point of interest with its picture; a symbol this launcher does not know is a plain point of interest
    [Fact]
    public async Task ThePlacesOfTheMapAreMarkersOfTheirKind()
    {
        var fake = new Fake(r => r.RequestUri!.AbsolutePath != ServerCatalogApi.Reserves ? Answer(r) : Json(HttpStatusCode.OK, """
            {"reserves": [{"id": 2, "name": "Test Reserve", "starts": [
               {"id": 1, "kind": "powerline", "name": "Power line 1", "x": 1, "y": 1}, {"id": 2, "kind": "windturbine", "name": "Wind turbine 1", "x": 2, "y": 2},
               {"id": 3, "kind": "interest", "name": "Old Site", "x": 3, "y": 3, "variant": "archaeology"}, {"id": 4, "kind": "interest", "name": "Old Mill", "x": 4, "y": 4, "variant": "monolith"}]}],
             "tutorials": []}
            """));

        var markers = await Make(fake, new Bridge()).MarkersAsync(2);

        Assert.Equal(["PowerLine ", "WindTurbine ", "Interest archaeology", "Interest "], markers.Where(m => m.Id > 0).Select(m => $"{m.Kind} {m.Variant}"));
    }

    // #2548, #2610: the marker keeps which one of its kind the server names; none from an older server, and one this launcher has no picture for, are a plain marker of the kind
    [Fact]
    public async Task APlacedItemKeepsWhichOneOfItsKindItIsAndIsPlainWithoutAKnownOne()
    {
        var fake = new Fake(r => r.RequestUri!.AbsolutePath != ServerAccountApi.Placed ? Answer(r) : Json(HttpStatusCode.OK, """
            {"items": [{"id": 601, "reserve": 2, "kind": "decoy", "name": "Test Motion", "x": 1, "y": 1, "variant": "motion-2"},
                       {"id": 602, "reserve": 2, "kind": "decoy", "name": "Test Decoy", "x": 2, "y": 2},
                       {"id": 603, "reserve": 2, "kind": "decoy", "name": "Test Owl", "x": 3, "y": 3, "variant": "owl"},
                       {"id": 604, "reserve": 2, "kind": "tripodrest", "name": "Test Rest", "x": 4, "y": 4},
                       {"id": 605, "reserve": 2, "kind": "target", "name": "Test Target", "x": 5, "y": 5},
                       {"id": 606, "reserve": 2, "kind": "shootingmat", "name": "Test Mat", "x": 6, "y": 6},
                       {"id": 607, "reserve": 2, "kind": "flag", "name": "Test Flag", "x": 7, "y": 7, "variant": "blue"},
                       {"id": 608, "reserve": 2, "kind": "windsock", "name": "Test Windsock", "x": 8, "y": 8},
                       {"id": 609, "reserve": 2, "kind": "deployabletower", "name": "Test Tower", "x": 9, "y": 9, "variant": "building", "left": 600}]}
            """));
        var before = DateTimeOffset.UtcNow;

        var placed = (await Make(fake, new Bridge()).MarkersAsync(2)).Where(m => m.Id < 0).ToList();

        Assert.Equal(["-601 Decoy motion-2", "-602 Decoy ", "-603 Decoy ", "-604 TripodRest ", "-605 Target ", "-606 ShootingMat ", "-607 Flag blue", "-609 DeployableTower building"], placed.Select(m => $"{m.Id} {m.Kind} {m.Variant}"));
        Assert.InRange(placed[^1].Until!.Value, before.AddSeconds(600), DateTimeOffset.UtcNow.AddSeconds(600));
        Assert.All(placed.SkipLast(1), m => Assert.Null(m.Until));
    }

    [Fact]
    public async Task ThePlayersPlacedItemsOfTheReserveAreMarkersAndTheirIdIsTheNegatedGuid()
    {
        var fake = new Fake(AnswerWithPlaced);
        Assert.Equal(["101 Lodge Lodge 1 10.25,79.5", "102 Tower Tower 1 50,20", "103 Campsite Campsite 1 60,60", "104 Interest Old Mill 90,20",
                      "-501 Tent Test Tent 50,60.5", "-502 TreeStand Test Stand 20,30", "-503 Caller Caller 70,80", "-504 GroundBlind Test Blind 5,6", "-512 WaterfowlBlind Test Waterfowl Blind 7,8",
                      "-507 Tripod Test Tripod 21,31", "-508 DeployableTower Test Tower 22,32", "-509 Climbing Test Rope 23,33", "-510 Bait Test Barrel 24,34", "-511 Feeder Test Feeder 25,35", "-513 Decoy Test Decoy 26,36"],
            (await Make(fake, new Bridge()).MarkersAsync(2)).Select(m => FormattableString.Invariant($"{m.Id} {m.Kind} {m.Name} {m.X},{m.Y}")));
        Assert.Equal("hr_session=secret", fake.Seen.Single(s => s.Path == ServerAccountApi.Placed).Cookie);
        Assert.Equal(["-505"], (await Make(new Fake(AnswerWithPlaced), new Bridge()).MarkersAsync(1)).Select(m => m.Id.ToString()));
        // signed out, or a server that does not answer: the starts only, and signed out asks nothing
        var signedOut = new Fake(AnswerWithPlaced);
        Assert.Equal(4, (await Make(signedOut, new Bridge(), session: null).MarkersAsync(2)).Count);
        Assert.DoesNotContain(signedOut.Seen, s => s.Path == ServerAccountApi.Placed);
        Assert.Equal(4, (await Make(new Fake(r => r.RequestUri!.AbsolutePath == ServerAccountApi.Placed ? Json(HttpStatusCode.InternalServerError, "{}") : Answer(r)), new Bridge()).MarkersAsync(2)).Count);
    }

    // the world view: the lodges and the player's tents of every reserve, from one read of the catalogue and one of the placed items, the other starts and items left out
    [Fact]
    public async Task TheWorldStartsAreTheLodgesAndTentsOfEveryReserveFromOneRead()
    {
        var fake = new Fake(AnswerWithPlaced);

        var all = await Make(fake, new Bridge()).WorldStartsAsync();

        Assert.Equal([1, 2], all.Keys.Order());
        Assert.Equal(["101 Lodge Lodge 1", "-501 Tent Test Tent"], all[2].Select(m => $"{m.Id} {m.Kind} {m.Name}"));
        Assert.Equal(["-505 Tent Tent of another reserve"], all[1].Select(m => $"{m.Id} {m.Kind} {m.Name}"));
        Assert.Single(fake.Seen, s => s.Path == ServerCatalogApi.Reserves);
        Assert.Single(fake.Seen, s => s.Path == ServerAccountApi.Placed);
    }

    [Fact]
    public async Task TheJoinMapIsTheStartsAndTheHostsItemsShownOnlyAndAPasswordTravelsPercentEncodedInAHeader()
    {
        const long game = 4000000001;
        string? sent = null;
        var fake = new Fake(r =>
        {
            if (r.RequestUri!.AbsolutePath != ServerCatalogApi.GamePlaced(game)) return Answer(r);
            sent = r.Headers.TryGetValues(ServerCatalogApi.GamePassword, out var v) ? v.Single() : null;
            return sent == "p%C3%A4%20ss" ? Json(HttpStatusCode.OK, PlacedItems) : Json(HttpStatusCode.Forbidden, """{"status": "refused", "why": "password"}""");
        });
        var service = Make(fake, new Bridge());
        var none = await service.JoinMarkersAsync(game, 2, null);  // refused: no map, and the reason is the password
        Assert.Equal((null, "Join.WrongPassword"), (none.Markers, none.Error));
        Assert.Null(sent);
        Assert.Equal("Join.WrongPassword", (await service.JoinMarkersAsync(game, 2, "wrong")).Error);
        var map = (await service.JoinMarkersAsync(game, 2, "pä ss")).Markers;
        Assert.Equal("p%C3%A4%20ss", sent);
        Assert.Equal(["101:False", "102:False", "103:False", "104:False", "-501:False", "-502:True", "-503:True", "-504:True", "-512:True", "-507:True", "-508:True", "-509:True", "-510:True", "-511:True", "-513:True"],
            map!.Select(m => $"{m.Id}:{m.Only}"));  // the starts can be picked, the host's tent can be picked, its other items only show; the other reserve's tent is not there
        Assert.DoesNotContain(fake.Seen, s => s.Path == ServerAccountApi.Placed);  // the player's own items are not the join map's
        Assert.All(fake.Seen.Where(s => s.Path == ServerCatalogApi.GamePlaced(game)), s => Assert.Equal("hr_session=secret", s.Cookie));
        // signed out, or a server that does not answer: no map and the generic message, and signed out asks nothing
        var signedOut = new Fake(_ => Json(HttpStatusCode.OK, PlacedItems));
        var out1 = await Make(signedOut, new Bridge(), session: null).JoinMarkersAsync(game, 2, null);
        Assert.Equal((null, "Launch.Failed"), (out1.Markers, out1.Error));
        Assert.Empty(signedOut.Seen);
        Assert.Equal("Launch.Failed", (await Make(new Fake(_ => Json(HttpStatusCode.InternalServerError, "{}")), new Bridge()).JoinMarkersAsync(game, 2, null)).Error);
        Assert.Equal("Launch.Failed", (await Make(new Fake(_ => Json(HttpStatusCode.NotFound, """{"status": "gone"}""")), new Bridge()).JoinMarkersAsync(game, 2, null)).Error);
    }

    [Fact]
    public async Task WhenTheStartedGameExitsTheLauncherEndsTheHuntOnceWithTheSessionThatStartedItAndAFailedCallChangesNothing()  // #1970
    {
        var cookie = new ServerCookie { Value = "secret", Host = "site.test" };
        var fake = new Fake(Answer);
        var bridge = new Bridge();
        var service = Make(fake, bridge, cookie: cookie);
        Assert.True((await service.JoinAsync(4000000002, 101, null, 4)).Ok);
        Assert.DoesNotContain(fake.Seen, s => s.Path == ServerAccountApi.HuntEnd);  // the game runs: nothing yet
        Assert.Same(bridge.Exits.Task, bridge.WhenGameExitsAsync());  // the watch stays the UI's too

        cookie.Value = null;  // signed out meanwhile: the call is still the starter's
        bridge.Exits.SetResult(new(0, 1800, "steam", false, null));
        await service.HuntEnd;
        var ends = fake.Seen.Where(s => s.Path == ServerAccountApi.HuntEnd).ToList();
        Assert.Equal([(HttpMethod.Post, "hr_session=secret", $"session={Session}")], ends.Select(s => (s.Method, s.Cookie, s.Body)));  // the cookie's session and the launch's token

        // a crash is an exit too (the watch ends with its code); a server that does not answer is only logged, and a game that never started makes no call
        var down = new Fake(r => r.RequestUri!.AbsolutePath == ServerAccountApi.HuntEnd ? throw new HttpRequestException("down") : Answer(r));
        var crashed = new Bridge();
        var crashService = Make(down, crashed);
        Assert.True((await crashService.JoinAsync(4000000002, 101, null, 4)).Ok);
        crashed.Exits.SetResult(new(-1073741819, 3, "steam", true, "crash"));
        await crashService.HuntEnd;
        Assert.Single(down.Seen, s => s.Path == ServerAccountApi.HuntEnd);
        // no watch (a game this launcher did not start) makes no call
        var unwatched = new Fake(Answer);
        var none = new Bridge();
        none.Exits.SetResult(null);
        var noneService = Make(unwatched, none);
        Assert.True((await noneService.JoinAsync(4000000002, 101, null, 4)).Ok);
        await noneService.HuntEnd;
        Assert.DoesNotContain(unwatched.Seen, s => s.Path == ServerAccountApi.HuntEnd);
        var refusedStart = new Fake(Answer);
        Assert.False((await Make(refusedStart, new Bridge { Next = Result.Fail("x") }).JoinAsync(4000000002, 101, null, 4)).Ok);
        Assert.DoesNotContain(refusedStart.Seen, s => s.Path == ServerAccountApi.HuntEnd);
    }

    [Fact]
    public async Task AStartTellsTheServerHowTheClosedPartDidAndOnlyAGoodAnswerCounts()
    {
        var fake = new Fake(Answer);
        var told = new Bridge { ClosedOutcome = "failed" };
        var service = Make(fake, told);
        Assert.True((await service.JoinAsync(4000000002, 101, null, 4)).Ok);
        await service.StartReport;
        Assert.Equal([(HttpMethod.Post, "hr_session=secret", $"session={Session}&ok=0&closed=failed")], fake.Seen.Where(s => s.Path == ServerLaunchApi.SpeciesContent).Select(s => (s.Method, s.Cookie, s.Body)));
        Assert.Equal([true], told.ClosedAnswers);

        // no answer, or a bad one: the start stands, the report is not done
        Func<HttpRequestMessage, HttpResponseMessage>[] bad = [_ => throw new HttpRequestException("down"), _ => Json(HttpStatusCode.ServiceUnavailable, "{}")];
        foreach (var answer in bad)
        {
            var server = new Fake(r => r.RequestUri!.AbsolutePath == ServerLaunchApi.SpeciesContent ? answer(r) : Answer(r));
            var bridge = new Bridge { ClosedOutcome = "ran" };
            var unanswered = Make(server, bridge);
            Assert.True((await unanswered.JoinAsync(4000000002, 101, null, 4)).Ok);
            await unanswered.StartReport;
            Assert.Single(server.Seen, s => s.Path == ServerLaunchApi.SpeciesContent);
            Assert.Equal([false], bridge.ClosedAnswers);
        }

        // a refused start is counted too
        var refused = new Fake(Answer);
        var refusing = Make(refused, new Bridge { ClosedOutcome = "missing", Next = Result.Fail("Launch.SpeciesFixes") });
        Assert.False((await refusing.JoinAsync(4000000002, 101, null, 4)).Ok);
        await refusing.StartReport;
        Assert.Equal("closed=missing", Assert.Single(refused.Seen, s => s.Path == ServerLaunchApi.SpeciesContent).Body);

        // no closed part to tell of: no such field
        var quiet = new Fake(Answer);
        var other = Make(quiet, new Bridge());
        await other.JoinAsync(4000000002, 101, null, 4);
        await other.StartReport;
        Assert.Equal([$"session={Session}&ok=0"], Reports(quiet));
    }

    static string?[] Reports(Fake fake) => [.. fake.Seen.Where(s => s.Path == ServerLaunchApi.SpeciesContent).Select(s => s.Body)];

    [Fact]
    public async Task EveryStartReportsOnceWhetherItsOptionalPartRanBesideTheLaunchsSpeciesAnswer()  // #2780
    {
        // no content folder: no species report, so the one that follows the start names the launch
        var fake = new Fake(Answer);
        var service = Make(fake, new Bridge { StartPart = "started" });
        Assert.True((await service.JoinAsync(4000000002, 101, null, 4)).Ok);
        await service.StartReport;
        Assert.Equal([$"session={Session}&ok=0&part=started"], Reports(fake));

        // a species report went before the game ran: the same answer again, so the server does not refuse it
        var told = new Fake(Answer);
        var content = new Bridge { StartPart = "5", Mounted = new(3, ["a"]) };
        content.OnStart = launch => launch.SpeciesReport!(true);
        var mounted = Make(told, content);
        Assert.True((await mounted.JoinAsync(4000000002, 101, null, 4)).Ok);
        await mounted.StartReport;
        var species = $"session={Session}&ok=1&content_version=3&addons=a";
        Assert.Equal([species, species + "&part=5"], Reports(told));

        // a start refused after the part's answer is known reports it too; one refused before any says nothing
        var refused = new Fake(Answer);
        var failed = Make(refused, new Bridge { StartPart = "expired", Next = Result.Fail("x") });
        await failed.JoinAsync(4000000002, 101, null, 4);
        await failed.StartReport;
        Assert.Equal([$"session={Session}&ok=0&part=expired"], Reports(refused));
        var silent = new Fake(Answer);
        var before = Make(silent, new Bridge { Next = Result.Fail("x") });
        await before.JoinAsync(4000000002, 101, null, 4);
        await before.StartReport;
        Assert.Empty(Reports(silent));
    }

    [Fact]
    public async Task AStartNeitherWaitsForItsReportNorFailsBecauseOfItAlsoAtAServerWithoutTheField()  // #2780
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var service = Make(new Fake(Answer) { Held = answer.Task }, new Bridge { StartPart = "started" });
        Assert.True((await service.JoinAsync(4000000002, 101, null, 4)).Ok);
        Assert.False(service.StartReport.IsCompleted);
        // an older server reads the fields it knows and answers as ever; any refusal only ends the report
        answer.SetResult(Json(HttpStatusCode.NotFound, "{}"));
        await service.StartReport;
    }

    /// <summary>A question that is answered as soon as it is asked; <paramref name="asked"/> gets whether it said a second time.</summary>
    static StartQuestion Answering(List<bool> asked, params StartQuestion.Answer[] answers)
    {
        var question = new StartQuestion();
        question.Changed += () =>
        {
            if (question.Open is not { } again) return;
            asked.Add(again);
            question.Give(answers[Math.Min(asked.Count, answers.Length) - 1]);
        };
        return question;
    }

    [Fact]
    public async Task AStartWhoseOptionalPartDidNotRunAsksAndFromTheSecondInARowSaysSoUnlessTheServerSwitchesThatOff()  // #2781
    {
        var bridge = new Bridge();
        List<bool> asked = [];
        var service = Make(new Fake(Answer), bridge, question: Answering(asked, StartQuestion.Answer.PlayAnyway));
        async Task Start(string? part)
        {
            bridge.StartPart = part;
            Assert.True((await service.StartTutorialAsync(1)).Ok);
        }

        // nothing handed over, or it ran: nothing asked; each reason else, also one the report has no word for
        await Start(null);
        await Start("started");
        await Start("expired");
        await Start("");
        await Start("started");
        await Start("7");
        Assert.Equal([false, true, false], asked);

        var off = Make(new Fake(r => r.RequestUri!.AbsolutePath == ServerLaunchApi.Launch ? Json(HttpStatusCode.OK, Launched.Replace("}", """, "start_part_message": false}""")) : Answer(r)), new Bridge { StartPart = "7" }, question: Answering(asked, StartQuestion.Answer.StartAgain));
        Assert.True((await off.StartTutorialAsync(1)).Ok);
        Assert.Equal(3, asked.Count);
    }

    [Fact]
    public async Task StartAgainStartsTheSameGameAnewAndClosingTheLauncherEndsItsHunt()  // #2781
    {
        var fake = new Fake(Answer);
        List<bool> asked = [];
        var service = Make(fake, new Bridge { StartPart = "7" }, question: Answering(asked, StartQuestion.Answer.StartAgain, StartQuestion.Answer.PlayAnyway));
        Assert.True((await service.JoinAsync(4000000002, 101, "letmein", 4)).Ok);
        var launches = fake.Seen.Where(s => s.Path == ServerLaunchApi.Launch).Select(s => s.Body).ToList();
        Assert.Equal(2, launches.Count);
        Assert.Equal(launches[0], launches[1]);
        Assert.Equal([false, true], asked);
        var calls = fake.Seen.Select(s => s.Path).Where(p => p == ServerLaunchApi.Launch || p == ServerAccountApi.HuntEnd);
        Assert.Equal([ServerLaunchApi.Launch, ServerAccountApi.HuntEnd, ServerLaunchApi.Launch], calls);  // the ended game's hunt is ended before the next one is asked for

        var closing = new Fake(Answer);
        var question = new StartQuestion();
        Task? cleared = null;
        question.Changed += () => { if (question.Open is not null) cleared = question.CancelAsync(); };
        var result = await Make(closing, new Bridge { StartPart = "7" }, question: question).StartTutorialAsync(1);
        Assert.Equal(Result.Declined, result.Error);
        Assert.True(cleared!.IsCompletedSuccessfully);
        Assert.Single(closing.Seen, s => s.Path == ServerLaunchApi.Launch);
        Assert.Single(closing.Seen, s => s.Path == ServerAccountApi.HuntEnd);
    }

    [Fact]
    public async Task NoOtherStartBeginsWhileOneWaitsOnItsQuestion()  // #2781
    {
        var question = new StartQuestion();
        var asked = new TaskCompletionSource();
        question.Changed += () => { if (question.Open is not null) asked.TrySetResult(); };
        var fake = new Fake(Answer);
        var service = Make(fake, new Bridge { StartPart = "7" }, question: question);
        var first = service.StartTutorialAsync(1);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Launch.AlreadyStarting", (await service.StartRangeAsync()).Error);
        question.Give(StartQuestion.Answer.PlayAnyway);
        Assert.True((await first).Ok);
        Assert.Single(fake.Seen, s => s.Path == ServerLaunchApi.Launch);
    }

    [Fact]
    public async Task TheStartGetsThisPcsClockAgainstTheAnswersDate()  // #2781: for a launcher whose own check of the server got no answer
    {
        foreach (var ahead in new[] { TimeSpan.FromDays(40), TimeSpan.FromDays(-40) })
        {
            var fake = new Fake(r =>
            {
                var answer = Answer(r);
                answer.Headers.Date = DateTimeOffset.UtcNow - ahead;
                return answer;
            });
            var bridge = new Bridge();
            Assert.True((await Make(fake, bridge).StartTutorialAsync(1)).Ok);
            Assert.InRange(bridge.Launches.Single().ClockAhead!.Value, ahead - TimeSpan.FromMinutes(1), ahead + TimeSpan.FromMinutes(1));
        }
    }

    static string[] Posted(Fake fake) => [.. fake.Seen.Where(s => s.Path == ServerLaunchApi.LodgeJoin).Select(s => s.Body!)];

    [Fact]
    public async Task AJoinReportsItsSessionAfterTheGameStartedAndNeverClaimsInTheForm()  // #1311: the report follows the start, so a refused patch never advertises lodges
    {
        var fake = new Fake(Answer);
        var bridge = new Bridge { JoinsLodges = true };
        var service = Make(fake, bridge);
        Assert.True((await service.JoinAsync(4000000002, 101, "letmein", 4)).Ok);
        Assert.Equal([ServerLaunchApi.Launch, ServerLaunchApi.LodgeJoin], fake.Calls.Select(s => s.Path));
        Assert.DoesNotContain("lodge_join", fake.Seen[0].Body);
        Assert.Equal((HttpMethod.Post, "hr_session=secret", $"session={Session}&ok=1"), (fake.Calls.ElementAt(1).Method, fake.Calls.ElementAt(1).Cookie, fake.Calls.ElementAt(1).Body));

        // a game that did not get every patch: the join goes through and nothing is reported
        var refused = new Fake(Answer);
        Assert.True((await Make(refused, new Bridge { JoinsLodges = false }).JoinAsync(4000000002, 101, null, 4)).Ok);
        Assert.Equal([ServerLaunchApi.Launch], refused.Calls.Select(s => s.Path));

        // a join the server refuses starts no game and reports nothing; a report the server does not answer does not fail the join
        var failed = new Fake(r => r.RequestUri!.AbsolutePath == ServerLaunchApi.Launch ? Json(HttpStatusCode.BadRequest, """{"error": "full"}""") : Answer(r));
        Assert.False((await Make(failed, new Bridge { JoinsLodges = true }).JoinAsync(4000000002, 101, null, 4)).Ok);
        Assert.DoesNotContain(failed.Seen, s => s.Path == ServerLaunchApi.LodgeJoin);
        var silent = new Fake(r => r.RequestUri!.AbsolutePath == ServerLaunchApi.LodgeJoin ? throw new HttpRequestException("down") : Answer(r));
        Assert.True((await Make(silent, new Bridge { JoinsLodges = true }).JoinAsync(4000000002, 101, null, 4)).Ok);
    }

    [Fact]
    public async Task EveryStartHandsTheGameTheReportOfItsSpeciesContentAndAJoinDeclaresItOnlyWithAContentFolder()
    {
        // the launch the game gets can report, with the session of the launch URL and the answer; the report holds the start until the server answered
        var fake = new Fake(Answer);
        var bridge = new Bridge();
        Assert.True((await Make(fake, bridge).StartSingleAsync(2, 101, 540, 0)).Ok);
        Assert.Equal([ServerLaunchApi.Launch], fake.Calls.Select(s => s.Path));
        fake.Seen.Clear();  // the report that follows every start
        Assert.Equal(SpeciesVerdict.Run, bridge.Launches[0].SpeciesReport!(true));
        Assert.Equal(SpeciesVerdict.Run, bridge.Launches[0].SpeciesReport!(false));  // a solo or host start without the content just runs without it
        Assert.Equal([ServerLaunchApi.SpeciesContent, ServerLaunchApi.SpeciesContent], fake.Seen.Select(s => s.Path));
        Assert.Equal([(HttpMethod.Post, "hr_session=secret", $"session={Session}&ok=1"), (HttpMethod.Post, "hr_session=secret", $"session={Session}&ok=0")],
            fake.Seen.Select(s => (s.Method, s.Cookie, s.Body)));
        // a start that does not call it (no content folder, another exe) sends no species report; a report nobody answers does not throw
        var silent = new Fake(r => r.RequestUri!.AbsolutePath == ServerLaunchApi.SpeciesContent ? throw new HttpRequestException("down") : Answer(r));
        var quiet = new Bridge();
        Assert.True((await Make(silent, quiet).StartSingleAsync(2, 101, 540, 0)).Ok);
        Assert.Equal(SpeciesVerdict.Run, quiet.Launches[0].SpeciesReport!(true));

        // a join declares species content only when this PC has a content folder with an archive: the most it knows before the start
        var join = new Fake(Answer);
        Assert.True((await Make(join, new Bridge { HasContentFolder = true }).JoinAsync(4000000002, 101, null, 4)).Ok);
        Assert.Equal("mp=join&network_id=4000000002&lodge=101&loadout=4&species_content=1&lang=en_US", join.Seen[0].Body);
        // what the report decides: a join of a host whose game got the content (or of a server that does not say) does not run without the species fixes (FixesFailed), nor when the server did not take the report (NotConfirmed:
        // no answer, 200 with false, 401, 404 of an older server, 409); a host without content, a solo start and a host's own do not care, except that a 409 never runs
        const SpeciesVerdict Run = SpeciesVerdict.Run, Fixes = SpeciesVerdict.FixesFailed, Unconfirmed = SpeciesVerdict.NotConfirmed;
        foreach (var (host, ok, answer, want) in new (string?, bool, string, SpeciesVerdict)[]
        {
            ("true", true, "taken", Run), ("true", false, "taken", Fixes), ("true", true, "down", Unconfirmed), ("true", true, "no", Unconfirmed), ("true", true, "401", Unconfirmed),
            ("true", true, "404", Unconfirmed), ("true", true, "409", Unconfirmed), ("true", false, "down", Fixes), ("true", false, "409", Fixes),
            (null, true, "taken", Run), (null, false, "taken", Fixes), (null, true, "no", Unconfirmed), (null, true, "down", Unconfirmed),
            ("false", true, "taken", Run), ("false", false, "taken", Run), ("false", true, "down", Run), ("false", true, "no", Run), ("false", false, "down", Run), ("false", true, "409", Unconfirmed), ("false", false, "409", Fixes),
        })
        {
            var b = new Bridge();
            var launched = host is null ? Launched : Launched.Replace("}", $$""", "host_content": {{host}}}""");
            var f = new Fake(r => r.RequestUri!.AbsolutePath switch
            {
                ServerLaunchApi.SpeciesContent => answer switch
                {
                    "down" => throw new HttpRequestException("down"),
                    "no" => Json(HttpStatusCode.OK, """{"species_content": false}"""),
                    "401" => Json(HttpStatusCode.Unauthorized, "{}"),
                    "404" => Json(HttpStatusCode.NotFound, "{}"),
                    "409" => Json(HttpStatusCode.Conflict, """{"error": "report_exists"}"""),
                    _ => Answer(r),
                },
                ServerLaunchApi.Launch => Json(HttpStatusCode.OK, launched),
                _ => Answer(r),
            });
            Assert.True((await Make(f, b).JoinAsync(4000000002, 101, null, 4)).Ok);
            Assert.Equal(want, b.Launches[0].SpeciesReport!(ok));
        }
        // a solo start runs without the content, whatever the answer, unless the server holds another answer for it (409)
        foreach (var (answer, ok, want) in new (HttpStatusCode?, bool, SpeciesVerdict)[] { (null, false, Run), (HttpStatusCode.OK, true, Run), (HttpStatusCode.Conflict, true, Unconfirmed), (HttpStatusCode.Conflict, false, Fixes) })
        {
            var solo = new Bridge();
            Assert.True((await Make(new Fake(r => r.RequestUri!.AbsolutePath != ServerLaunchApi.SpeciesContent ? Answer(r) : answer is { } status ? Json(status, """{"species_content": false}""") : throw new HttpRequestException("down")), solo).StartSingleAsync(2, 101, 540, 0)).Ok);
            Assert.Equal(want, solo.Launches[0].SpeciesReport!(ok));
        }
        var without = new Fake(Answer);
        Assert.True((await Make(without, new Bridge()).JoinAsync(4000000002, 101, null, 4)).Ok);
        Assert.Equal("mp=join&network_id=4000000002&lodge=101&loadout=4&lang=en_US", without.Seen[0].Body);
    }

    // what the content step mounted goes with the join and with the start's report, the same set in both even when the switches are different by then
    [Fact]
    public async Task TheJoinAndTheReportSayTheMountedVersionAndAddOns()
    {
        var fake = new Fake(Answer);
        var bridge = new Bridge { HasContentFolder = true, Mounted = new(16, ["wolverine", "mandarin_duck"]) };
        var switches = new Switches([new("wolverine", true), new("mandarin_duck", true), new("other", false)], [new("wolverine", false)]);

        Assert.True((await Make(fake, bridge, addons: switches).JoinAsync(4000000002, 101, null, 4)).Ok);
        Assert.Equal(SpeciesVerdict.Run, bridge.Launches[0].SpeciesReport!(true));

        Assert.Equal(["wolverine", "mandarin_duck"], bridge.Prepared.Single());  // the ones that are on
        Assert.Equal("mp=join&network_id=4000000002&lodge=101&loadout=4&species_content=1&content_version=16&addons=wolverine%2Cmandarin_duck&lang=en_US", fake.Seen[0].Body);
        Assert.Equal($"session={Session}&ok=1&content_version=16&addons=wolverine%2Cmandarin_duck", fake.Seen.Last(s => s.Path == ServerLaunchApi.SpeciesContent).Body);
    }

    [Fact]
    public async Task WithoutMountedContentOrAddOnsTheJoinAndTheReportSayNone()
    {
        async Task<(string? Join, string? Report)> Start(MountedContent? mounted, bool folder, bool ok)
        {
            var fake = new Fake(Answer);
            var bridge = new Bridge { HasContentFolder = folder, Mounted = mounted };
            Assert.True((await Make(fake, bridge).JoinAsync(4000000002, 101, null, 4)).Ok);
            bridge.Launches[0].SpeciesReport!(ok);
            return (fake.Seen[0].Body, fake.Seen.Last(s => s.Path == ServerLaunchApi.SpeciesContent).Body);
        }
        const string Join = "mp=join&network_id=4000000002&lodge=101&loadout=4";

        // the version is not known
        Assert.Equal(($"{Join}&species_content=1&lang=en_US", $"session={Session}&ok=1"), await Start(null, folder: true, ok: true));
        // no add-on is mounted: the version alone
        Assert.Equal(($"{Join}&species_content=1&content_version=16&lang=en_US", $"session={Session}&ok=1&content_version=16"), await Start(new(16, []), folder: true, ok: true));
        // the game finds no archive in the folder, or runs without the content
        Assert.Equal(($"{Join}&lang=en_US", $"session={Session}&ok=0"), await Start(new(16, ["wolverine"]), folder: false, ok: false));
    }

    // a server without add-ons (or older: 404) starts the game with every switch off
    [Fact]
    public async Task AServerWithoutTheAddOnsEndpointStartsWithNone()
    {
        var fake = new Fake(Answer);  // /account/addons is 404
        var bridge = new Bridge { HasContentFolder = true, Mounted = new(16, []) };
        var addons = new ServerAddonsService(new HttpClient(fake) { BaseAddress = new Uri("http://server.test:8080") }, new ServerCookie { Value = "secret", Host = "site.test" }, NullLogger<ServerAddonsService>.Instance);

        Assert.True((await Make(fake, bridge, addons: addons).JoinAsync(4000000002, 101, null, 4)).Ok);

        Assert.Empty(bridge.Prepared.Single());
        Assert.Equal("mp=join&network_id=4000000002&lodge=101&loadout=4&species_content=1&content_version=16&lang=en_US", fake.Seen.Single(s => s.Path == ServerLaunchApi.Launch).Body);
    }

    // the species_content field of a join is read after the content step: a first download that creates the folder counts
    [Fact]
    public async Task AJoinDeclaresTheContentThatTheContentStepJustDownloaded()
    {
        var fake = new Fake(Answer);
        var bridge = new Bridge();
        bridge.OnPrepare = () => bridge.HasContentFolder = true;

        Assert.True((await Make(fake, bridge).JoinAsync(4000000002, 101, null, 4)).Ok);

        Assert.Equal("mp=join&network_id=4000000002&lodge=101&loadout=4&species_content=1&lang=en_US", fake.Seen[0].Body);
        Assert.Equal(["refuse", "content", "refuse", "start"], bridge.Order);
    }

    [Theory]
    [InlineData("password", "Join.WrongPassword")]
    [InlineData("full", "Join.Full")]
    [InlineData("friends", "Join.NotAllowed")]
    [InlineData("hunterscore", "Join.NotAllowed")]
    [InlineData("starting", "Join.HostNotReady")]
    [InlineData("punch", "Join.HostNotReady")]
    [InlineData("network", "Join.HostNetwork")]
    [InlineData("banned", "Join.Banned")]
    [InlineData("own", "Launch.Failed")]
    public async Task AGameThatShowsNoMapGivesTheMessageOfItsOwnReason(string why, string key)
    {
        var service = Make(new Fake(_ => Json(HttpStatusCode.Forbidden, $$"""{"status": "refused", "why": "{{why}}"}""")), new Bridge());
        var answer = await service.JoinMarkersAsync(4000000001, 2, null);
        Assert.Equal((null, key), (answer.Markers, answer.Error));
    }

    [Fact]
    public async Task ALauncherThatIsTooOldGetsTheMessageAndTheDownloadPageAndStartsNothing()
    {
        var bridge = new Bridge();
        var service = Make(new Fake(r => r.RequestUri!.AbsolutePath == ServerLaunchApi.Launch ? Json(HttpStatusCode.BadRequest, """{"error": "launcher_too_old"}""") : Answer(r)), bridge);
        Assert.Equal(new Result(false, "Launch.TooOld", "http://server.test:8080/download"), await service.StartSingleAsync(2, 101, 540, 0));
        Assert.Empty(bridge.Started);
    }

    [Fact]
    public async Task ALockedAccountGetsTheLockedMessageAndStartsNothingWhileAnAddressBanStaysTheGenericFailure()
    {
        var bridge = new Bridge();
        var locked = Make(new Fake(r => r.RequestUri!.AbsolutePath == ServerLaunchApi.Launch ? Json(HttpStatusCode.Forbidden, """{"error": "locked"}""") : Answer(r)), bridge);
        Assert.Equal(Result.Fail("Account.Locked"), await locked.StartSingleAsync(2, 101, 540, 0));
        var banned = Make(new Fake(r => r.RequestUri!.AbsolutePath == ServerLaunchApi.Launch ? Json(HttpStatusCode.Forbidden, """{"error": "banned"}""") : Answer(r)), bridge);
        Assert.NotEqual("Account.Locked", (await banned.StartSingleAsync(2, 101, 540, 0)).Error);
        Assert.Empty(bridge.Started);
    }

    [Fact]
    public async Task AServerThatDoesNotAnswerIsAnEmptyMap()
    {
        var service = Make(new Fake(_ => Json(HttpStatusCode.NotFound, "{}")), new Bridge());
        Assert.Empty(await service.ReservesAsync());
        Assert.Empty(await service.MarkersAsync(2));
        Assert.Empty(await service.TutorialsAsync());
    }

    [Fact]
    public async Task TheLoadoutsAreThePlayersOwn()
    {
        var fake = new Fake(Answer);
        Assert.Equal([(4, "My hunt"), (9, "Second")], (await Make(fake, new Bridge()).LoadoutsAsync()).Select(l => (l.Id, l.Name)));
        Assert.Equal(("hr_session=secret", ServerAccountApi.Loadouts), (fake.Seen.Single().Cookie, fake.Seen.Single().Path));
        Assert.Empty(await Make(new Fake(Answer), new Bridge(), session: null).LoadoutsAsync());  // signed out: none, and no request
        Assert.Null(await Make(new Fake(_ => Json(HttpStatusCode.Unauthorized, "{}")), new Bridge()).LoadoutsAsync());  // no answer is not an empty list
    }

    [Fact]
    public async Task ALoadoutWithoutItemsIsListedAndItsIdGoesToTheStart()
    {
        var fake = new Fake(r => r.RequestUri!.AbsolutePath == ServerAccountApi.Loadouts ? Json(HttpStatusCode.OK, """[{"id": 4, "name": "Bare", "items": []}]""") : Answer(r));
        var service = Make(fake, new Bridge());

        var only = Assert.Single((await service.LoadoutsAsync())!);
        Assert.Equal(new Loadout(4, "Bare"), only);
        Assert.True((await service.StartSingleAsync(2, 101, 480, only.Id)).Ok);
        Assert.Contains("&loadout=4&", fake.Calls.Last().Body);
    }

    [Fact]
    public async Task AStartAsksTheServerAndHandsTheAddressToTheGame()
    {
        var fake = new Fake(Answer);
        var bridge = new Bridge();
        Assert.True((await Make(fake, bridge).StartSingleAsync(2, 101, 480, 4)).Ok);
        Assert.Equal([$"game://play.test/{Session}/lang/en_US/access_token/a/refresh_token/b"], bridge.Started);
        var post = Assert.Single(fake.Calls);
        Assert.Equal((HttpMethod.Post, ServerLaunchApi.Launch, "hr_session=secret", "reserve=2&lodge=101&time=480&loadout=4&lang=en_US"), (post.Method, post.Path, post.Cookie, post.Body));
    }

    [Fact]
    public async Task TheShootingRangeIsOfferedWhileTheCatalogueHasIt()
    {
        var offered = Make(new Fake(r => r.RequestUri!.AbsolutePath == ServerCatalogApi.Reserves ? Json(HttpStatusCode.OK, """{"reserves": [], "tutorials": [], "range": {"reserve": 2}}""") : Answer(r)), new Bridge());
        Assert.Equal(2, await offered.RangeAsync());
        Assert.Null(await Make(new Fake(Answer), new Bridge()).RangeAsync());  // switched off, or a server that does not know it
    }

    [Fact]
    public async Task ARangeStartSendsOnlyTheRangeAndTheLanguage()
    {
        var fake = new Fake(Answer);
        var bridge = new Bridge();
        Assert.True((await Make(fake, bridge).StartRangeAsync()).Ok);
        Assert.Equal("range=1&lang=en_US", Assert.Single(fake.Seen, s => s.Path == ServerLaunchApi.Launch).Body);
        Assert.Single(bridge.Started);
    }

    [Theory]
    [InlineData("hunt_running", "Launch.HuntRunning")]
    [InlineData("the shooting range is not offered", "Launch.NoRange")]
    public async Task ARefusedRangeStartSaysWhyAndTheGameIsNotStarted(string error, string key)
    {
        var bridge = new Bridge();
        var service = Make(new Fake(r => r.RequestUri!.AbsolutePath == ServerLaunchApi.Launch ? Json(HttpStatusCode.BadRequest, $$"""{"error": "{{error}}"}""") : Answer(r)), bridge);
        Assert.Equal(Result.Fail(key), await service.StartRangeAsync());
        Assert.Empty(bridge.Started);
    }

    // #1832: a Play the launcher refuses (another game runs, the start lock is held, already starting) leaves no trace on the server; the launcher is asked before the launch endpoint
    [Theory]
    [InlineData("Launch.OtherGame")]
    [InlineData("Launch.AlreadyStarting")]
    [InlineData("Launch.AlreadyRunning")]
    public async Task ARefusedPlayCallsNoLaunchEndpointAndStartsNothing(string error)
    {
        var fake = new Fake(Answer);
        var bridge = new Bridge { Refusal = Result.Fail(error) };
        var service = Make(fake, bridge);
        foreach (var result in new[] { await service.StartSingleAsync(2, 101, 480, 4), await service.StartTutorialAsync(1), await service.JoinAsync(5, 101, null, 4), await service.CreateAsync(new("Test game", "", false, null, 4, null, null), 2, 101, 480, 4) })
            Assert.Equal((false, error), (result.Ok, result.Error));
        Assert.Empty(fake.Seen);
        Assert.Empty(bridge.Started);

        bridge.Refusal = null;
        Assert.True((await service.StartSingleAsync(2, 101, 480, 4)).Ok);
        Assert.Equal([ServerLaunchApi.Launch], fake.Calls.Select(s => s.Path));
        Assert.Equal(["refuse", "refuse", "refuse", "refuse", "refuse", "content", "refuse", "start"], bridge.Order);
    }

    // a game that started (or a start lock that another launcher took) while the content was updated refuses the Play before the server opens a hunt
    [Fact]
    public async Task ARefusalThatAppearsDuringTheContentStepStopsTheStartBeforeTheLaunchEndpoint()
    {
        var fake = new Fake(Answer);
        var bridge = new Bridge();
        bridge.OnPrepare = () => bridge.Refusal = Result.Fail("Launch.AlreadyRunning");

        var result = await Make(fake, bridge).StartSingleAsync(2, 101, 480, 4);

        Assert.Equal((false, "Launch.AlreadyRunning"), (result.Ok, result.Error));
        Assert.Empty(fake.Seen);
        Assert.Empty(bridge.Started);
    }

    // a player who signs out and in again during a download is another player: the old Play never reaches the server as the new session
    [Fact]
    public async Task APlayThatOutlastsASignOutAndInNeverLaunchesForTheNewSession()
    {
        var fake = new Fake(Answer);
        var bridge = new Bridge();
        var cookie = new ServerCookie { Value = "old", Host = "site.test" };
        bridge.OnPrepare = () => cookie.Value = "new";

        var result = await Make(fake, bridge, cookie: cookie).StartSingleAsync(2, 101, 480, 4);

        Assert.False(result.Ok);
        Assert.Empty(fake.Seen);
        Assert.Empty(bridge.Started);
    }

    [Fact]
    public async Task ThePlayAsksTheServerWithTheSessionItStartedWith()
    {
        var fake = new Fake(Answer);
        var bridge = new Bridge();

        Assert.True((await Make(fake, bridge).StartSingleAsync(2, 101, 480, 4)).Ok);

        Assert.Equal("hr_session=secret", fake.Seen.Single(s => s.Path == ServerLaunchApi.Launch).Cookie);
    }

    // the content packages are brought up to date before the launch is asked for: a download must not age the launch's grace and token, and the launch sees the final folder
    [Fact]
    public async Task TheContentPackagesAreUpdatedBeforeTheLaunchEndpointIsAsked()
    {
        var fake = new Fake(Answer);
        var bridge = new Bridge();
        var seenWhenPrepared = -1;
        bridge.OnPrepare = () => seenWhenPrepared = fake.Seen.Count;

        Assert.True((await Make(fake, bridge).StartSingleAsync(2, 101, 480, 4)).Ok);

        Assert.Equal(0, seenWhenPrepared);
        Assert.Equal(["refuse", "content", "refuse", "start"], bridge.Order);
    }

    [Fact]
    public async Task APlacedTentStartsBySendingItsGuidAsTheTent()
    {
        var fake = new Fake(Answer);
        Assert.True((await Make(fake, new Bridge()).StartSingleAsync(2, -501, 480, 4)).Ok);  // the marker id of a placed item is its negated guid
        Assert.Equal("reserve=2&tent=501&time=480&loadout=4&lang=en_US", Assert.Single(fake.Calls).Body);
    }

    [Fact]
    public async Task AGameThatDoesNotStartFailsTheStartWithTheBridgesError()
    {
        var bridge = new Bridge { Next = Result.Fail("Launch.NoGame") };
        var result = await Make(new Fake(Answer), bridge).StartSingleAsync(2, 101, 480, 0);
        Assert.Equal((false, "Launch.NoGame"), (result.Ok, result.Error));
    }

    [Fact]
    public async Task ATutorialStartsBySendingItsId()
    {
        var fake = new Fake(Answer);
        var bridge = new Bridge();
        Assert.True((await Make(fake, bridge).StartTutorialAsync(3)).Ok);
        Assert.Equal("tutorial=3&lang=en_US", Assert.Single(fake.Calls).Body);
        Assert.Single(bridge.Started);
    }

    [Fact]
    public async Task TheGamesLanguageGoesWithEveryStart()
    {
        var settings = new Resurgence.Services.Mocks.MockGameSettingsService(NullLogger<Resurgence.Services.Mocks.MockGameSettingsService>.Instance);
        await settings.SetLanguageAsync("fr_FR");
        var fake = new Fake(Answer);
        var servers = Make(fake, new Bridge(), settings: settings);
        Assert.True((await servers.StartSingleAsync(2, 101, 480, 4)).Ok);
        Assert.True((await servers.StartTutorialAsync(3)).Ok);
        Assert.Equal(["reserve=2&lodge=101&time=480&loadout=4&lang=fr_FR", "tutorial=3&lang=fr_FR"], fake.Calls.Select(s => s.Body));
    }

    // #1320: with the launcher in French and no game language ever picked (a launcher.json from before #947 has none), every start sends lang=fr_FR: a hunt from a lodge and from a tent, a tutorial, hosting and joining
    [Theory]
    [InlineData("fr", "fr_FR")]
    [InlineData("pt-BR", "pt_BR")]
    [InlineData("", "fr_FR")]  // no launcher language chosen either: the Windows display language, which the test sets to French
    public async Task EveryStartSendsTheLaunchersLanguageWhenNoGameLanguageWasPicked(string launcher, string code)
    {
        var (culture, ui) = (System.Globalization.CultureInfo.DefaultThreadCurrentCulture, System.Globalization.CultureInfo.DefaultThreadCurrentUICulture);
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("fr-FR");
        try
        {
            var prefs = new Resurgence.Launcher.Prefs { Language = launcher };
            Assert.Null(prefs.GameLanguage);
            var settings = new Resurgence.Launcher.GameSettingsService(new Resurgence.Launcher.Settings("1", "no-such-client.exe", "g.cfg", "o.bin"), prefs, Path.GetTempPath(), () => { });
            var fake = new Fake(Answer);
            var servers = Make(fake, new Bridge(), settings: settings);
            Assert.True((await servers.StartSingleAsync(2, 101, 480, 4)).Ok);
            Assert.True((await servers.StartSingleAsync(2, -501, 480, 4)).Ok);
            Assert.True((await servers.StartTutorialAsync(3)).Ok);
            Assert.True((await servers.CreateAsync(new("Test game", "", false, null, 4, null, null), 2, 101, 480, 0)).Ok);
            Assert.True((await servers.JoinAsync(4000000001, 101, null, 0)).Ok);
            Assert.Equal(5, fake.Calls.Count());
            Assert.All(fake.Calls, s => Assert.EndsWith("&lang=" + code, s.Body));
        }
        finally { (System.Globalization.CultureInfo.DefaultThreadCurrentCulture, System.Globalization.CultureInfo.DefaultThreadCurrentUICulture) = (culture, ui); }
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ARefusedStartFailsAndTheGameIsNotStarted(HttpStatusCode code)
    {
        var bridge = new Bridge();
        var result = await Make(new Fake(_ => Json(code, """{"error": "no"}""")), bridge).StartSingleAsync(2, 101, 480, 0);
        Assert.False(result.Ok);
        Assert.Equal("Launch.Failed", result.Error);
        Assert.Empty(bridge.Started);
    }

    [Fact]
    public async Task SignedOutOrWithoutAnAddressNothingStarts()
    {
        var fake = new Fake(Answer);
        var bridge = new Bridge();
        Assert.False((await Make(fake, bridge, session: null).StartSingleAsync(2, 101, 480, 0)).Ok);
        Assert.False((await Make(new Fake(_ => Json(HttpStatusCode.OK, """{"url": ""}""")), bridge).StartSingleAsync(2, 101, 480, 0)).Ok);
        Assert.Empty(fake.Seen);
        Assert.Empty(bridge.Started);
    }

    // the shape of the server's games list; ids are 10 digits, the host is the game's handle, a game without a Hunter Score range has null for it, and no game of a community server has a country.
    // The third game was hosted with limits outside the game's own range: they are kept within 0 to 99999 and do not break the list
    const string Games = """
        [{"id": 4000000001, "name": "Test game", "handle": "HostOne", "host": 7, "description": "Come and hunt.", "password": false, "public": true, "singleplayer": false, "freeplayers": true,
          "hs_min": 100, "hs_max": 2000, "max_players": 4, "start_ts": 1700000000, "clients_len": 2, "language": "pt-BR",
          "clients": [{"user_id": 7, "handle": "HostOne", "guid": "1", "color": 1, "avatar": "https://site.test/images/avatars/12.png", "x": 1.5, "y": 2, "z": 3, "mapX": 25.5, "mapY": 75, "hunterscore": 1500},
                      {"user_id": 8, "handle": "Guest", "guid": "2", "color": 2, "avatar": null, "x": 4, "y": 5, "z": 6, "mapX": null, "mapY": null, "hunterscore": 300}],
          "reserve": {"id": 2, "name": "Test Reserve"}},
         {"id": 4000000002, "name": "Locked game", "handle": "HostTwo", "description": null, "password": true, "hs_min": null, "hs_max": null, "max_players": 8, "start_ts": 4102444800, "language": null,
          "clients": [{"user_id": 9, "handle": "HostTwo", "guid": "3", "avatar": "https://site.test/photos/9/avatar.jpg", "hunterscore": 900}], "reserve": {"id": 4}},
         {"id": 4000000003, "name": "Wide game", "handle": "HostThree", "password": false, "hs_min": -5, "hs_max": 99999999999, "max_players": 8, "start_ts": 1700000000, "joinable": false, "why": "hunterscore",
          "clients": [{"user_id": 10, "handle": "HostThree", "guid": "4", "hunterscore": 99999999999}], "reserve": {"id": 4}}]
        """;

    [Fact]
    public async Task TheGamesAreTheCatalogsListWithTheCookieAndAFutureStartIsAgeZero()
    {
        var fake = new Fake(r => r.RequestUri!.AbsolutePath == ServerCatalogApi.Games ? Json(HttpStatusCode.OK, Games) : Answer(r));
        var games = await Make(fake, new Bridge()).ServersAsync();  // the list is for signed-in players: the cookie is sent

        Assert.Equal([(HttpMethod.Get, ServerCatalogApi.Games, (string?)"hr_session=secret")], fake.Seen.Select(s => (s.Method, s.Path, s.Cookie)));
        Assert.Equal([(4000000001L, "Test game", "HostOne", 2, 2, 4, false, 100, 2000), (4000000002L, "Locked game", "HostTwo", 4, 1, 8, true, 0, 99999), (4000000003L, "Wide game", "HostThree", 4, 1, 8, false, 0, 99999)],
            games.Select(g => (g.Id, g.Name, g.Host, g.Reserve, g.Players, g.Max, g.Password, g.MinScore, g.MaxScore)));
        Assert.Equal(["Come and hunt.", "", ""], games.Select(g => g.Description));
        Assert.Equal([("HostOne", 1500, "avatar-12"), ("Guest", 300, Avatars.Default)], games[0].Roster.Select(p => (p.Handle, p.HunterScore, p.Avatar)));
        Assert.Equal([(25.5, 75.0), ((double?)null, (double?)null)], games[0].Roster.Select(p => (p.X, p.Y)));  // the server's percent of the map, none for a player without a position
        Assert.Equal([(double?)null], games[1].Roster.Select(p => p.X));  // a game that sends none places nobody
        Assert.Equal(["https://site.test/photos/9/avatar.jpg"], games[1].Roster.Select(p => p.Avatar));  // an imported picture is drawn from its link (#1556)
        Assert.Equal(int.MaxValue, games[2].Roster.Single().HunterScore);
        Assert.Equal([true, false, false], games.Select(g => g.Limited));
        Assert.Equal([null, null, "hunterscore"], games.Select(g => g.Why));  // the server's reason, none from a server that does not send one
        Assert.Equal([true, false, false], games.Select(g => g.Joinable));  // a game with a password is not joinable right away
        Assert.Equal([false, false, true], games.Select(g => g.Refused));  // and its Join stays on: it asks for the password
        Assert.All(games, g => Assert.Null(g.Distance));  // an older server does not say how far a host is: no field, no dot
        Assert.Equal(["pt-BR", "", ""], games.Select(g => g.Language));  // the host's language, none for a game without one (null, or a server that does not send it)
        Assert.True(games[0].Seconds > 0);
        Assert.Equal(0, games[1].Seconds);
        Assert.All(games, g => Assert.Equal(((string?)null, false), (g.Event, g.EventDiffers)));  // an older server sends neither field: no event, no difference
    }

    [Fact]
    public async Task TheGamesEventAndWhetherItDiffersFromThePlayersOwnAreRead()
    {
        const string withEvent = """
            [{"id": 4000000001, "name": "A", "handle": "HostOne", "password": false, "max_players": 4, "start_ts": 1700000000, "event": "halloween_2026", "event_differs": true, "clients": [], "reserve": {"id": 2}},
             {"id": 4000000002, "name": "B", "handle": "HostTwo", "password": false, "max_players": 4, "start_ts": 1700000000, "event": "halloween_2026", "event_differs": false, "clients": [], "reserve": {"id": 2}},
             {"id": 4000000003, "name": "C", "handle": "HostThree", "password": false, "max_players": 4, "start_ts": 1700000000, "event": null, "event_differs": true, "clients": [], "reserve": {"id": 2}}]
            """;
        var games = await Make(new Fake(r => r.RequestUri!.AbsolutePath == ServerCatalogApi.Games ? Json(HttpStatusCode.OK, withEvent) : Answer(r)), new Bridge()).ServersAsync();

        Assert.Equal([("halloween_2026", true), ("halloween_2026", false), ((string?)null, true)], games.Select(g => (g.Event, g.EventDiffers)));
    }

    [Fact]
    public async Task TheNoteOfAHostWhoseJoinsFailIsReadAndAnOlderServerHasNone()
    {
        const string list = """
            [{"id": 4000000001, "name": "A", "handle": "HostOne", "password": false, "max_players": 4, "start_ts": 1700000000, "joins_fail": true, "clients": [], "reserve": {"id": 2}},
             {"id": 4000000002, "name": "B", "handle": "HostTwo", "password": false, "max_players": 4, "start_ts": 1700000000, "joins_fail": false, "clients": [], "reserve": {"id": 2}},
             {"id": 4000000003, "name": "C", "handle": "HostThree", "password": false, "max_players": 4, "start_ts": 1700000000, "clients": [], "reserve": {"id": 2}}]
            """;
        var games = await Make(new Fake(r => r.RequestUri!.AbsolutePath == ServerCatalogApi.Games ? Json(HttpStatusCode.OK, list) : Answer(r)), new Bridge()).ServersAsync();

        Assert.Equal([true, false, false], games.Select(g => g.JoinsFail));
    }

    [Fact]
    public async Task TheDistanceIsTheServersWordForItAndNoneForAnythingElse()
    {
        const string withDistance = """
            [{"id": 4000000001, "name": "A", "handle": "H1", "password": false, "max_players": 4, "start_ts": 1700000000, "distance": "short", "clients": [], "reserve": {"id": 2}},
             {"id": 4000000002, "name": "B", "handle": "H2", "password": false, "max_players": 4, "start_ts": 1700000000, "distance": "medium", "clients": [], "reserve": {"id": 2}},
             {"id": 4000000003, "name": "C", "handle": "H3", "password": false, "max_players": 4, "start_ts": 1700000000, "distance": "long", "clients": [], "reserve": {"id": 2}},
             {"id": 4000000004, "name": "D", "handle": "H4", "password": false, "max_players": 4, "start_ts": 1700000000, "distance": null, "clients": [], "reserve": {"id": 2}},
             {"id": 4000000005, "name": "E", "handle": "H5", "password": false, "max_players": 4, "start_ts": 1700000000, "distance": "far", "clients": [], "reserve": {"id": 2}}]
            """;
        var games = await Make(new Fake(r => r.RequestUri!.AbsolutePath == ServerCatalogApi.Games ? Json(HttpStatusCode.OK, withDistance) : Answer(r)), new Bridge()).ServersAsync();

        Assert.Equal([Distance.Short, Distance.Medium, Distance.Long, null, null], games.Select(g => g.Distance));
    }

    // signed out there are no games, and the server is not asked
    [Fact]
    public async Task SignedOutHasNoGamesAndAsksNothing()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, Games));
        Assert.Empty(await Make(fake, new Bridge(), session: null).ServersAsync());
        Assert.Empty(fake.Seen);
    }

    [Fact]
    public async Task AServerThatDoesNotAnswerHasNoGames()
    {
        Assert.Empty(await Make(new Fake(_ => Json(HttpStatusCode.InternalServerError, "{}")), new Bridge()).ServersAsync());
        Assert.Empty(await Make(new Fake(_ => Json(HttpStatusCode.OK, "not json")), new Bridge()).ServersAsync());
    }

    [Fact]
    public async Task HostingAsksTheServerForAGameWithEveryFieldOfTheForm()
    {
        var fake = new Fake(Answer);
        var bridge = new Bridge();
        Assert.True((await Make(fake, bridge).CreateAsync(new("Test game", "Come & hunt", true, "letmein", 4, 100, 2000, "pt-BR"), 2, 101, 480, 4)).Ok);
        Assert.Equal([$"game://play.test/{Session}/lang/en_US/access_token/a/refresh_token/b"], bridge.Started);
        var post = Assert.Single(fake.Calls);
        Assert.Equal((HttpMethod.Post, ServerLaunchApi.Launch, "hr_session=secret",
            "mp=host&reserve=2&lodge=101&time=480&loadout=4&name=Test+game&description=Come+%26+hunt&public_game=0&free_players=1&max_players=4&language=pt-BR&hs_min=100&hs_max=2000&password=letmein&lang=en_US"),
            (post.Method, post.Path, post.Cookie, post.Body));
    }

    [Fact]
    public async Task HostingWithoutPasswordOrLimitSendsNeitherAndAtATentSendsItsGuid()
    {
        var fake = new Fake(Answer);
        Assert.True((await Make(fake, new Bridge()).CreateAsync(new("Test game", "", false, null, 8, null, null), 2, -501, 480, 0)).Ok);
        Assert.Equal("mp=host&reserve=2&tent=501&time=480&loadout=0&name=Test+game&description=&public_game=1&free_players=1&max_players=8&lang=en_US", Assert.Single(fake.Calls).Body);
    }

    [Fact]
    public async Task JoiningSendsTheNetworkIdTheStartAndThePasswordButNeitherReserveNorTime()
    {
        var fake = new Fake(Answer);
        var bridge = new Bridge();
        var service = Make(fake, bridge);
        Assert.True((await service.JoinAsync(4000000002, 101, "letmein", 4)).Ok);
        Assert.True((await service.JoinAsync(4000000001, -501, null, 0)).Ok);
        Assert.Equal(["mp=join&network_id=4000000002&lodge=101&loadout=4&password=letmein&lang=en_US", "mp=join&network_id=4000000001&tent=501&loadout=0&host_tent=1&lang=en_US"], fake.Calls.Select(s => s.Body));
        Assert.Equal(2, bridge.Started.Count);
    }

    [Theory]
    [InlineData("password", "Join.WrongPassword")]
    [InlineData("full", "Join.Full")]
    [InlineData("not_allowed", "Join.NotAllowed")]
    [InlineData("host_not_ready", "Join.HostNotReady")]
    [InlineData("host_network", "Join.HostNetwork")]
    [InlineData("content_missing", "Join.ContentMissing")]
    [InlineData("banned", "Join.Banned")]
    [InlineData("gone", "Launch.Failed")]
    [InlineData("something else", "Launch.Failed")]
    public async Task ARefusedJoinFailsWithTheMessageOfItsReasonAndTheGameIsNotStarted(string why, string key)
    {
        var bridge = new Bridge();
        var result = await Make(new Fake(_ => Json(HttpStatusCode.BadRequest, $$"""{"error": "{{why}}"}""")), bridge).JoinAsync(4000000001, 101, null, 0);
        Assert.Equal((false, key), (result.Ok, result.Error));
        Assert.Empty(bridge.Started);
    }

    // an ended sign-in: the server answers the launch and the join map with 401 (server/Server/Auth.cs); the player is told to sign in again and is not signed out
    [Fact]
    public async Task AnEndedSignInIsSaidAtTheLaunchAndAtTheJoinMap()
    {
        var bridge = new Bridge();
        var service = Make(new Fake(_ => Json(HttpStatusCode.Unauthorized, """{"error": "signed out"}""")), bridge);
        var result = await service.JoinAsync(4000000001, 101, null, 0);
        Assert.Equal((false, "Launch.SignedOut"), (result.Ok, result.Error));
        Assert.Equal("Launch.SignedOut", (await service.JoinMarkersAsync(4000000001, 2, null)).Error);
        Assert.Empty(bridge.Started);
    }

    [Fact]
    public async Task SignedOutNothingIsHostedOrJoined()
    {
        var fake = new Fake(Answer);
        var bridge = new Bridge();
        var service = Make(fake, bridge, session: null);
        Assert.False((await service.CreateAsync(new("Test game", "", false, null, 4, null, null), 2, 101, 480, 0)).Ok);
        Assert.False((await service.JoinAsync(1, 101, null, 0)).Ok);
        Assert.Empty(fake.Seen);
        Assert.Empty(bridge.Started);
    }

    static readonly byte[] Blob = [1, 2, 3, 4, 5];
    static readonly string BlobSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Blob));
    const string Seed = "00112233445566778899aabbccddeeff";

    static string LaunchedWith(string? seed = Seed, string? launchId = "launch-1", string? sha = null) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["url"] = "game://play.test/x", ["seed"] = seed, ["launchId"] = launchId, ["payload"] = sha is null ? null : new Dictionary<string, object> { ["version"] = 1, ["sha256"] = sha },
        });

    /// <summary>Answers the start with <paramref name="launch"/> and each payload request with the next of <paramref name="payloads"/> (null: a transport error).</summary>
    static Fake PayloadServer(string launch, params Func<HttpResponseMessage>?[] payloads)
    {
        var next = 0;
        return new Fake(r => r.RequestUri!.AbsolutePath switch
        {
            ServerLaunchApi.Launch => Json(HttpStatusCode.OK, launch),
            var p when p.StartsWith(ServerLaunchApi.Payload) => payloads[next++] is { } answer ? answer() : throw new HttpRequestException("unreachable"),
            _ => Json(HttpStatusCode.NotFound, "{}"),
        });
    }

    static HttpResponseMessage Bytes(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    static ServerServersService MakeQuick(Fake fake, Bridge bridge, List<TimeSpan>? waits = null)
    {
        var service = Make(fake, bridge);
        service.Delay = t => { waits?.Add(t); return Task.CompletedTask; };
        return service;
    }

    [Fact]
    public async Task AStartWithoutAPayloadHandsOnlyTheUrl()
    {
        var bridge = new Bridge();
        var fake = PayloadServer(LaunchedWith(seed: null, launchId: null));
        Assert.True((await MakeQuick(fake, bridge).StartTutorialAsync(1)).Ok);
        Assert.Equal(new GameLaunch("game://play.test/x"), Assert.Single(bridge.Launches));
        Assert.DoesNotContain(fake.Seen, s => s.Path.StartsWith(ServerLaunchApi.Payload));
    }

    // the server's `day_end: false` (an evening start of a seasonal event) turns the game's end of day off; true, or no field, leaves it
    [Theory]
    [InlineData(""", "day_end": false}""", true)]
    [InlineData(""", "day_end": true}""", false)]
    [InlineData("}", false)]
    public async Task AnEveningStartOfAnEventTurnsTheEndOfDayOff(string tail, bool off)
    {
        var bridge = new Bridge();
        var launched = """{"url": "game://play.test/x" """ + tail;
        Assert.True((await MakeQuick(PayloadServer(launched), bridge).StartSingleAsync(6, 101, 1260, 0)).Ok);
        Assert.Equal(off, Assert.Single(bridge.Launches).NoDayEnd);
    }

    [Fact]
    public async Task TheSeedAndLaunchIdGoWithAStartWithoutAPayload()
    {
        var bridge = new Bridge();
        Assert.True((await MakeQuick(PayloadServer(LaunchedWith()), bridge).StartTutorialAsync(1)).Ok);
        var launch = Assert.Single(bridge.Launches);
        Assert.Equal(Convert.FromHexString(Seed), launch.Seed);
        Assert.Equal(("launch-1", (byte[]?)null), (launch.LaunchId, launch.Payload));
    }

    [Fact]
    public async Task ThePayloadIsFetchedWithTheCookieAndHandedOn()
    {
        var bridge = new Bridge();
        var fake = PayloadServer(LaunchedWith(sha: BlobSha), () => Bytes(Blob));
        Assert.True((await MakeQuick(fake, bridge).StartTutorialAsync(1)).Ok);
        var launch = Assert.Single(bridge.Launches);
        Assert.Equal(Blob, launch.Payload);
        Assert.Equal(Convert.FromHexString(Seed), launch.Seed);
        var fetch = Assert.Single(fake.Seen, s => s.Path.StartsWith(ServerLaunchApi.Payload));
        Assert.Equal((HttpMethod.Get, ServerLaunchApi.Payload + BlobSha), (fetch.Method, fetch.Path));
        Assert.Contains("secret", fetch.Cookie);
    }

    // hr_core.dll built without a payload key: nothing is fetched, not even for a hash the server got wrong, and the start goes on with the seed and launch id
    [Theory]
    [InlineData(null)]
    [InlineData("ABCDEF")]
    public async Task WhenHrCoreAcceptsNoPayloadNoneIsFetchedAndTheStartGoesOnWithoutIt(string? malformed)
    {
        var bridge = new Bridge { AcceptsPayload = false };
        var fake = PayloadServer(LaunchedWith(sha: malformed ?? BlobSha), () => Bytes(Blob));
        var log = new Lines();
        var service = new ServerServersService(new HttpClient(fake) { BaseAddress = new Uri("http://server.test:8080") }, new ServerCookie { Value = "secret", Host = "site.test" }, new ServerCache<ServerLaunchCatalogue>(), bridge,
            new Resurgence.Services.Mocks.MockGameSettingsService(NullLogger<Resurgence.Services.Mocks.MockGameSettingsService>.Instance), new Switches(), log);
        Assert.True((await service.StartTutorialAsync(1)).Ok);
        var launch = Assert.Single(bridge.Launches);
        Assert.Equal(Convert.FromHexString(Seed), launch.Seed);
        Assert.Equal("launch-1", launch.LaunchId);
        Assert.Null(launch.Payload);
        Assert.DoesNotContain(fake.Seen, s => s.Path.StartsWith(ServerLaunchApi.Payload));
        Assert.Equal(["The server named a payload, but hr_core.dll accepts none: the game starts without it"], log.Seen);
    }

    [Fact]
    public async Task ThePayloadIsKeptForTheNextStart()
    {
        var bridge = new Bridge();
        var fake = PayloadServer(LaunchedWith(sha: BlobSha), () => Bytes(Blob));
        var service = MakeQuick(fake, bridge);
        Assert.True((await service.StartTutorialAsync(1)).Ok);
        Assert.True((await service.StartTutorialAsync(1)).Ok);
        Assert.Single(fake.Seen, s => s.Path.StartsWith(ServerLaunchApi.Payload));
        Assert.All(bridge.Launches, l => Assert.Equal(Blob, l.Payload));
        Assert.Equal(2, bridge.Launches.Count);
    }

    [Fact]
    public async Task AFailedFetchIsTriedAgainAfterAWait()
    {
        var bridge = new Bridge();
        var waits = new List<TimeSpan>();
        var fake = PayloadServer(LaunchedWith(sha: BlobSha), null, () => Bytes(Blob));
        Assert.True((await MakeQuick(fake, bridge, waits).StartTutorialAsync(1)).Ok);
        Assert.Equal(2, fake.Seen.Count(s => s.Path.StartsWith(ServerLaunchApi.Payload)));
        Assert.Equal([TimeSpan.FromSeconds(1)], waits);
        Assert.Equal(Blob, Assert.Single(bridge.Launches).Payload);
    }

    [Fact]
    public async Task ThreeFailedFetchesRefuseTheStart()
    {
        var bridge = new Bridge();
        var waits = new List<TimeSpan>();
        var fake = PayloadServer(LaunchedWith(sha: BlobSha), () => Json(HttpStatusCode.InternalServerError, "{}"), null, () => Json(HttpStatusCode.NotFound, "{}"));
        Assert.Equal(Result.Fail("Launch.StartFile"), await MakeQuick(fake, bridge, waits).StartTutorialAsync(1));
        Assert.Equal(3, fake.Seen.Count(s => s.Path.StartsWith(ServerLaunchApi.Payload)));
        Assert.Single(fake.Seen, s => s.Path == ServerLaunchApi.Launch);  // the start itself is never asked again
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], waits);
        Assert.Empty(bridge.Launches);
    }

    [Fact]
    public async Task ABodyOfAnotherHashIsAFailedFetch()
    {
        var bridge = new Bridge();
        var fake = PayloadServer(LaunchedWith(sha: BlobSha), () => Bytes([9, 9]), () => Bytes([9, 9]), () => Bytes([9, 9]));
        Assert.Equal(Result.Fail("Launch.StartFile"), await MakeQuick(fake, bridge).StartTutorialAsync(1));
        Assert.Equal(3, fake.Seen.Count(s => s.Path.StartsWith(ServerLaunchApi.Payload)));
        Assert.Empty(bridge.Launches);
    }

    [Theory]
    [InlineData("0011", "launch-1", null)]
    [InlineData("zz112233445566778899aabbccddeeff", "launch-1", null)]
    [InlineData(Seed, "", null)]
    [InlineData(Seed, "launch\u00e9", null)]
    [InlineData(Seed, "launch-1", "ABCDEF")]
    public async Task AMalformedLaunchAnswerIsNeverStarted(string seed, string launchId, string? sha)
    {
        var bridge = new Bridge();
        var fake = PayloadServer(LaunchedWith(seed, launchId, sha), () => Bytes(Blob));
        Assert.Equal(Result.Fail("Launch.Failed"), await MakeQuick(fake, bridge).StartTutorialAsync(1));
        Assert.Empty(bridge.Launches);
        Assert.DoesNotContain(fake.Seen, s => s.Path.StartsWith(ServerLaunchApi.Payload));
    }

    [Fact]
    public async Task ALaunchIdLongerThan63IsNeverStarted()
    {
        var bridge = new Bridge();
        Assert.Equal(Result.Fail("Launch.Failed"), await MakeQuick(PayloadServer(LaunchedWith(launchId: new string('a', 64))), bridge).StartTutorialAsync(1));
        Assert.Empty(bridge.Launches);
    }
}
