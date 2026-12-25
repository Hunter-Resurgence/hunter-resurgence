using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui.Modals;

namespace Resurgence.Tests.WebTests;

/// <summary>The window after the started game closed: "Done hunting for now?" only for a real hunt, "The game closed right away" with one action per cause for an early exit (docs/website.md, "The game closed right away").</summary>
public sealed class GameExitTests : UiContext
{
    sealed class Lines : ILogger<MockLauncherBridge>
    {
        public List<string> Seen { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Seen.Add(formatter(state, exception));
    }

    readonly Lines log = new();

    MockLauncherBridge Use(string? mock)
    {
        var bridge = new MockLauncherBridge(log, mock);
        Services.AddSingleton<ILauncherBridge>(bridge);
        return bridge;
    }

    static GameExit Early(string? cause) => new(1, 4, "steam", true, cause);

    /// <summary>What <paramref name="root"/> set the running class to, in order. Read on the renderer's own thread: the page makes the call there, from the thread the game's end came on, and bUnit adds it to a plain list that must not be read meanwhile.</summary>
    static bool[] RunningCalls(IRenderedComponent<Resurgence.Launcher.Routes> root, BunitJSModuleInterop shell) =>
        root.InvokeAsync(() => shell.Invocations["gameRunning"].Select(i => (bool)i.Arguments.Single()!).ToArray()).GetAwaiter().GetResult();

    /// <summary>The game ends and its watch has heard it: the page, which heard it first, has made its call or asked its renderer for it.</summary>
    static Task End(RunningGame game, TaskCompletionSource<GameExit?> exit, GameExit? how) =>
        Until(() => { exit.SetResult(how); return null; }, () => !game.Running, h => game.Changed += h, h => game.Changed -= h);

    // #1466: access denied: the refused file and its one action, by where the file is; without one the four checks. The report is offered in each
    [Theory]
    [InlineData(null, RefusedFileKind.Game, "#exit-security", "CodeIntegrity")]
    [InlineData(@"C:\Games\Hunter\own.dll", RefusedFileKind.Game, "#exit-verify", "never a file of the same name in a Windows folder")]
    [InlineData(@"C:\Games\Hunter\d3d9.dll", RefusedFileKind.Mod, null, "Remove the mod")]
    [InlineData(@"C:\Windows\SysWOW64\msvcr100.dll", RefusedFileKind.Outside, "#exit-runtimes", "Do not delete it")]
    public void ADeniedStartSaysWhatToDoWithTheFile(string? file, RefusedFileKind kind, string? action, string how)
    {
        Use(null);
        var cut = Render<GameExitDialog>(p => p.Add(x => x.Exit, Early("denied") with { File = file, FileKind = kind }));
        if (file is not null) Assert.Contains(file, cut.Find(".message").TextContent);
        Assert.Contains(how, cut.Find(".how").TextContent);
        Assert.Equal(new[] { action, "#exit-report", "#exit-ok" }.OfType<string>(), cut.FindAll(".actions .btn").Select(b => "#" + b.Id));
    }

    // a DLL of the wrong bitness keeps the report offer it had as a crash; a changed game DLL under app control gets the verify first
    [Fact]
    public void AnAbsentGameDllIsNamedWithVerifyAlone()
    {
        Use(null);
        var cut = Render<GameExitDialog>(p => p.Add(x => x.Exit, Early("dll") with { File = "fmodex.dll", FileKind = RefusedFileKind.Missing, ExitCode = unchecked((int)3221225781u) }));
        Assert.Contains("Game files are missing: fmodex.dll.", cut.Markup);
        Assert.Equal(["exit-verify", "exit-ok"], cut.FindAll(".actions .btn").Select(b => b.Id));
    }

    [Fact]
    public void WrongBitnessOffersAReportAndABlockedChangedDllItsVerifyFirst()
    {
        Use(null);
        var bad = Render<GameExitDialog>(p => p.Add(x => x.Exit, Early("runtime") with { ExitCode = unchecked((int)3221225595u) }));
        Assert.NotEmpty(bad.FindAll("#exit-report"));
        var blocked = Render<GameExitDialog>(p => p.Add(x => x.Exit, Early("blocked") with { File = "steam_api.dll" }));
        Assert.Contains("steam_api.dll", blocked.Find(".how").TextContent);
        Assert.Equal(["exit-verify", "exit-security", "exit-ok"], blocked.FindAll(".actions .btn").Select(b => b.Id));
    }

    // #1930: a refused start whose game ended with a code that names its cause opens that cause's dialog, not the refusal's text; its report went out with the refusal, else it is offered
    [Theory]
    [InlineData("auto", 0)]
    [InlineData("ask", 1)]
    public void ARefusalWithACauseOpensTheCausesDialog(string consent, int offered)
    {
        Use(null).ReportConsent = consent;
        var modal = Services.GetRequiredService<ModalService>();
        modal.StartFailed(Result.Fail("Launch.Unsupported") with { Exit = Early("dll") with { File = "steam_api.dll", Refused = true } });
        Assert.Equal(typeof(GameExitDialog), modal.Type);
        var cut = Render<GameExitDialog>(p => p.Add(x => x.Exit, (GameExit)modal.Parameters![nameof(GameExitDialog.Exit)]!));
        Assert.Contains("steam_api.dll", cut.Find(".message").TextContent);
        Assert.NotEmpty(cut.FindAll("#exit-verify"));
        Assert.Equal(offered, cut.FindAll("#exit-report").Count);
    }

    // #1171: from the start until the game has closed the page's animations stop (html.game-running, theme.css), also when the game never appeared; the launcher's root keeps the class
    // in step, so a layout without a dialog host (the sign-in pages) between the start and the exit leaves no stale class behind
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePageStopsItsAnimationsWhileTheStartedGameRunsWhateverTheLayout(bool appeared)
    {
        var shell = JSInterop.SetupModule("./_content/Resurgence.Ui/shell.js");
        var modal = Services.GetRequiredService<ModalService>();
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("/help");
        var root = Render<Resurgence.Launcher.Routes>();
        bool[] Calls() => RunningCalls(root, shell);
        // the root renders nothing when it sets the class: wait for the call itself, not for a render
        void Await(bool[] calls) => Assert.True(SpinWait.SpinUntil(() => Calls().SequenceEqual(calls), TimeSpan.FromSeconds(5)), string.Join(",", Calls()));
        var exit = new TaskCompletionSource<GameExit?>();
        modal.GameStarted(exit.Task, tutorial: true);
        EventHandler? drawn = null;
        // the page is drawn when its last render says so, however late the renderer gets to it
        Task Open(string page, bool signIn) => Until(() => { nav.NavigateTo(page); return null; }, () => root.FindAll(".si").Count > 0 == signIn, h => root.OnAfterRender += drawn = (_, _) => h(), _ => root.OnAfterRender -= drawn);
        Await([true]);
        await Open("/signin/done", signIn: true);
        await End(Services.GetRequiredService<RunningGame>(), exit, appeared ? new GameExit(0, 1800, "steam", false, null) : null);
        Await([true, false]);
        Assert.False(modal.GameRunning);
        await Open("/help", signIn: false);
        Assert.Equal([true, false], Calls());
    }

    // #1171: a page loaded again during a hunt (a language switch, a recovered renderer, GPU or browser process) is a new scope with a new ModalService: it still sets the class,
    // and the old page's watch clears it when the game closes
    [Fact]
    public async Task APageLoadedAgainWhileTheGameRunsStopsItsAnimationsToo()
    {
        var shell = JSInterop.SetupModule("./_content/Resurgence.Ui/shell.js");
        var game = Services.GetRequiredService<RunningGame>();
        var before = new ModalService(game); // the page that started the game
        var exit = new TaskCompletionSource<GameExit?>();
        before.GameStarted(exit.Task, tutorial: true);
        Services.GetRequiredService<NavigationManager>().NavigateTo("/help");
        var root = Render<Resurgence.Launcher.Routes>(); // the page loaded anew
        bool[] Calls() => RunningCalls(root, shell);
        void Await(bool[] calls) => Assert.True(SpinWait.SpinUntil(() => Calls().SequenceEqual(calls), TimeSpan.FromSeconds(5)), string.Join(",", Calls()));
        Assert.NotSame(before, Services.GetRequiredService<ModalService>());
        Assert.True(Services.GetRequiredService<ModalService>().GameRunning);
        Await([true]);
        await End(game, exit, new GameExit(0, 1800, "steam", false, null));
        Await([true, false]);
    }

    [Fact]
    public void ARealHuntOpensTheDoneWindowAndAGameThatNeverAppearedNone()
    {
        var modal = Services.GetRequiredService<ModalService>();
        modal.GameEnded(null);
        Assert.Null(modal.Type);
        modal.GameEnded(new GameExit(0, 1800, "steam", false, null));
        Assert.Equal(typeof(GameStartedModal), modal.Type);
    }

    // #654: a direct start that could not connect after the early window (the game's time-outs are 30 and 60 s) still opens the dialog: titled "The game stopped.", with what comes next
    [Fact]
    public void ASlowDirectFailureOpensTheExitDialogWithItsLine()
    {
        Use(null);
        var modal = Services.GetRequiredService<ModalService>();
        var exit = Late("online");
        modal.GameEnded(exit);
        Assert.Equal(typeof(GameExitDialog), modal.Type);
        var cut = Render<GameExitDialog>(p => p.Add(x => x.Exit, exit));
        Assert.Equal("The game stopped.", cut.Find("h2").TextContent);
        Assert.Equal(["The game could not connect to the community server, although the server answers the launcher."], cut.FindAll("section p").Select(p => p.TextContent));
        Assert.Equal(["exit-report", "exit-ok"], cut.FindAll(".actions .btn").Select(b => b.Id));
    }

    static GameExit Late(string direct) => new(16002, 45, "steam", false, null, Direct: direct);

    // the server does not answer the launcher either: nothing this PC can do but wait, and no setup is offered any more
    [Fact]
    public void WhenTheServerDoesNotAnswerTheDialogSaysSoWithOnlyOk()
    {
        Use(null);
        var offline = Render<GameExitDialog>(p => p.Add(x => x.Exit, Late("offline")));
        Assert.Equal(["The server could not be reached. Please try again."], offline.FindAll("section p").Select(p => p.TextContent));
        Assert.Equal(["exit-ok"], offline.FindAll(".actions .btn").Select(b => b.Id));
        Assert.Single(offline.FindAll(".btn-primary"));
    }

    // the late failure used to open "Done hunting for now?", which sent the report by itself when the player agreed to that: this dialog keeps doing it
    [Fact]
    public void ALateFailureSendsTheReportByItselfWhenThePlayerAgreed()
    {
        var bridge = Use("exit:crash");
        var modal = Services.GetRequiredService<ModalService>();
        modal.GameStarted(bridge);
        SpinWait.SpinUntil(() => modal.Type is not null, TimeSpan.FromSeconds(10));
        bridge.ReportConsent = "auto";
        var cut = Render<GameExitDialog>(p => p.Add(x => x.Exit, Late("kit")));
        cut.WaitForAssertion(() => Assert.Equal("Problem report sent: p1-0a1b2c3d", cut.Find("#exit-sent").TextContent));
        Assert.Contains("send report exitcode", log.Seen);
        // an early exit offers it with its button, as before
        log.Seen.Clear();
        Assert.Empty(Render<GameExitDialog>(p => p.Add(x => x.Exit, Early("crash"))).FindAll("#exit-sent"));
        Assert.DoesNotContain("send report exitcode", log.Seen);
    }

    // #1325: the page is built again with the dialog open and shows it again: the report that went out by itself is not sent a second time
    [Fact]
    public void AnExitDialogShownAgainDoesNotSendTheReportAgain()
    {
        var bridge = Use("exit:crash");
        var modal = Services.GetRequiredService<ModalService>();
        modal.GameStarted(bridge);
        SpinWait.SpinUntil(() => modal.Type is not null, TimeSpan.FromSeconds(10));
        bridge.ReportConsent = "auto";
        Render<GameExitDialog>(p => p.Add(x => x.Exit, Late("kit"))).WaitForAssertion(() => Assert.Contains("send report exitcode", log.Seen));
        log.Seen.Clear();
        modal.Reshow();
        var again = Render<GameExitDialog>(p => p.Add(x => x.Exit, Late("kit")));
        Assert.Empty(again.FindAll("#exit-sent"));
        Assert.DoesNotContain("send report exitcode", log.Seen);
    }

    /// <summary>A page whose shell.js loads when <see cref="Loaded"/> is set (bUnit hands out modules at once); records the calls into it.</summary>
    sealed class SlowShell : Microsoft.JSInterop.IJSRuntime, Microsoft.JSInterop.IJSObjectReference
    {
        public TaskCompletionSource Loaded { get; } = new();
        public int Imports;
        public volatile bool Released;
        public System.Collections.Concurrent.ConcurrentQueue<string> Calls { get; } = new(); // the renderer may add while the test reads
        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            if (identifier != "import") { Calls.Enqueue(identifier); return default!; }
            Imports++;
            await Loaded.Task;
            return (TValue)(object)this;
        }
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => InvokeAsync<TValue>(identifier, args);
        public ValueTask DisposeAsync() { Released = true; return ValueTask.CompletedTask; }
    }

    // #1482: a page built again opens at the splash with the exit dialog shown again, and the splash goes on to News (another layout) while the dialog host still loads shell.js:
    // the host that went away must not hand its <dialog>, gone from the page, to shell.js (which threw on it, and the launcher's page then stopped for good) and releases the module; a host that stays opens it
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADialogHostThatWentAwayWhileShellJsLoadedLeavesTheDialogAlone(bool gone)
    {
        var shell = new SlowShell();
        Services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(shell);
        var modal = Services.GetRequiredService<ModalService>();
        var host = Render<ModalHost>();
        _ = host.InvokeAsync(() => modal.Confirm("leave?"));
        Assert.True(SpinWait.SpinUntil(() => shell.Imports == 1, TimeSpan.FromSeconds(5)));
        if (gone) await DisposeComponentsAsync();
        shell.Loaded.SetResult();
        // the host's continuation ends in one of the two: the release after the check, or the call
        Assert.True(SpinWait.SpinUntil(() => shell.Released || shell.Calls.Count > 0, TimeSpan.FromSeconds(5)));
        Assert.Equal(gone, shell.Released);
        Assert.Equal(gone ? [] : ["dialog"], shell.Calls.Distinct());
    }

    // a tutorial is watched like a hunt for its failures: its exit dialogs open and a direct start's failure mark is set and cleared (a normal exit stays silent: below)
    [Theory]
    [InlineData("tutorials")]
    [InlineData("signup")]
    public void ATutorialStartIsWatchedLikeEveryStart(string page)
    {
        Use("exit:closed");
        var modal = Services.GetRequiredService<ModalService>();
        if (page == "tutorials") Render<Ui.Pages.Tutorials>().WaitForElement(".cards .btn").Click();
        else
        {
            var signup = Render<Ui.Pages.Signup.Page4>();
            signup.WaitForAssertion(() => Assert.False(signup.Find(".su-btn.large").HasAttribute("disabled")));
            signup.Find(".su-btn.large").Click();
        }
        SpinWait.SpinUntil(() => modal.Type is not null, TimeSpan.FromSeconds(10));
        Assert.Equal(typeof(GameExitDialog), modal.Type);
    }

    // as before, a tutorial that ends normally opens nothing (no "Done hunting for now?"); a direct start that could not connect opens its dialog
    [Theory]
    [InlineData("tutorials")]
    [InlineData("signup")]
    public async Task ATutorialThatEndsNormallyStaysSilent(string page)
    {
        var bridge = Use(null); // the mock's normal hunt: it ends after five seconds
        var modal = Services.GetRequiredService<ModalService>();
        var game = Services.GetRequiredService<RunningGame>();
        // the watch says that the game is gone, then decides on a dialog, both under one lock
        await Until(() =>
        {
            if (page == "tutorials") Render<Ui.Pages.Tutorials>().WaitForElement(".cards .btn").Click();
            else
            {
                var signup = Render<Ui.Pages.Signup.Page4>();
                signup.WaitForAssertion(() => Assert.False(signup.Find(".su-btn.large").HasAttribute("disabled")));
                signup.Find(".su-btn.large").Click();
            }
            return null;
        }, () => bridge.LastRun is not null && !game.Running, h => modal.Changed += h, h => modal.Changed -= h);
        modal.HearExit(); // takes that lock: the watch has decided when it returns
        Assert.Null(modal.Type);
    }

    [Fact]
    public async Task ATutorialsDirectFailureOpensItsDialog()
    {
        Use(null);
        var modal = Services.GetRequiredService<ModalService>();
        await Ran(() => modal.GameStarted(Task.FromResult<GameExit?>(new(0, 1800, "steam", false, null)), tutorial: true));
        Assert.Null(modal.Type);
        modal.GameStarted(Task.FromResult<GameExit?>(Late("online")), tutorial: true);
        Assert.True(SpinWait.SpinUntil(() => modal.Type is not null, TimeSpan.FromSeconds(5)));
        Assert.Equal(typeof(GameExitDialog), modal.Type);
        Assert.Equal("online", ((GameExit)modal.Parameters![nameof(GameExitDialog.Exit)]!).Direct);
    }

    // a start the direct connection refused: the report of a refused host patch or of an unknown copy of the game goes out by itself when the player agreed to that, else it is offered as after any failed start;
    // a server that announces no name sends nothing by itself, so the report is always offered
    [Theory]
    [InlineData("Launch.Unsupported", "unset", "patch")]
    [InlineData("Launch.Unsupported", "ask", "patch")]
    [InlineData("Launch.Unsupported", "auto", null)]
    [InlineData("Launch.UnknownGame", "ask", "patch")]
    [InlineData("Launch.UnknownGame", "auto", null)]
    [InlineData("Launch.NoDirect", "auto", "manual")]
    public void ARefusedStartOffersTheReportUnlessItWentOutByItself(string error, string consent, string? trigger)
    {
        Use(null).ReportConsent = consent;
        var modal = Services.GetRequiredService<ModalService>();
        var cut = Render<StartFailedDialog>(p => p.Add(a => a.Error, error));
        Assert.Equal(trigger is not null, cut.FindAll("#failed-report-link").Count == 1);
        if (trigger is null) return;
        cut.Find("#failed-report-link").Click();
        Assert.Equal(typeof(ReportModal), modal.Type);
        Assert.Empty(modal.Parameters ?? new Dictionary<string, object?>());  // the dialog always sends as manual
    }

    [Theory]
    [InlineData("steam", "#exit-report")]
    [InlineData("crash", "#exit-report")]
    [InlineData(null, "#exit-report")]  // a cause this launcher does not know reads as a crash
    [InlineData("blocked", "#exit-security")]
    [InlineData("runtime", "#exit-runtimes")]
    [InlineData("dll", "#exit-verify")]
    [InlineData("closed", "#exit-report")]  // the clock in step: the neutral text with the report button
    [InlineData("session", "#exit-report")]
    [InlineData("connect", "#exit-report")]
    [InlineData("launch", "#exit-report")]
    [InlineData("running", "#exit-report")]
    [InlineData("graphics", "#exit-report")]
    public void AnEarlyExitOpensItsOwnDialogWithOneAction(string? cause, string? action)
    {
        Use(null);
        var modal = Services.GetRequiredService<ModalService>();
        modal.GameEnded(Early(cause));
        Assert.Equal(typeof(GameExitDialog), modal.Type);
        Assert.Equal("alert", modal.Backdrop);

        var cut = Render<GameExitDialog>(p => p.Add(x => x.Exit, Early(cause)));
        Assert.Equal("The game closed right away", cut.Find("h2").TextContent);
        Assert.Equal(action is null ? ["exit-ok"] : [action.TrimStart('#'), "exit-ok"], cut.FindAll(".actions .btn").Select(b => b.Id));
        Assert.Equal("exit-ok", cut.Find("[autofocus]").Id);
        Assert.Single(cut.FindAll(".btn-primary"));  // one primary action: the cause's, or OK when there is none
    }

    // #1217: the game closed while it looked for the router
    [Theory]
    [InlineData(true, "The game closed right away")]
    [InlineData(false, "The game stopped.")]
    public void AGameClosedWhileItLookedForTheRouterSaysSoAndOffersTheReport(bool early, string title)
    {
        Use(null);
        var exit = new GameExit(0, early ? 12 : 25, "steam", early, early ? "closed" : null, Router: true);
        var modal = Services.GetRequiredService<ModalService>();
        modal.GameEnded(exit);
        Assert.Equal(typeof(GameExitDialog), modal.Type); // after the early window too

        var cut = Render<GameExitDialog>(p => p.Add(x => x.Exit, exit));
        Assert.Equal(title, cut.Find("h2").TextContent);
        Assert.Contains("up to 30 seconds while the game looks for your router", cut.Find(".message").TextContent);
        Assert.Equal(["exit-report", "exit-ok"], cut.FindAll(".actions .btn").Select(b => b.Id));
        Assert.Single(cut.FindAll("section p")); // not the generic "Send a problem report so we can look."
        // the same icon early and late
        var other = Render<GameExitDialog>(p => p.Add(x => x.Exit, new GameExit(0, early ? 25 : 12, "steam", !early, early ? null : "closed", Router: true)));
        Assert.Equal(other.Find(".mark").InnerHtml, cut.Find(".mark").InnerHtml);
    }

    [Fact]
    public void BlockedPointsToWindowsSecurity()
    {
        Use(null);
        var blocked = Render<GameExitDialog>(p => p.Add(x => x.Exit, Early("blocked")));
        Assert.Contains("Smart App Control", blocked.Markup);
        blocked.Find("#exit-security").Click();
        Assert.Contains("open windowsdefender://appbrowser", log.Seen);

    }

    [Fact]
    public void ADllCauseSaysAGameFileWasReplacedAndItsButtonOpensSteamsVerifyPage()
    {
        Use(null);
        var cut = Render<GameExitDialog>(p => p.Add(x => x.Exit, Early("dll")));
        Assert.Contains("A game file was replaced", cut.Find(".message").TextContent);
        Assert.Contains("steam_api.dll", cut.Find(".message").TextContent);
        cut.Find("#exit-verify").Click();
        Assert.Contains("open steam://validate/{steam_app_id}", log.Seen);
    }

    // #1637: the launcher turned the Vulkan renderer off after this exit: the dialog says so, once (the cause's own text and actions stay)
    [Fact]
    public void AFallbackFromTheVulkanRendererIsToldInTheExitDialog()
    {
        Use(null);
        var off = Render<GameExitDialog>(p => p.Add(x => x.Exit, Early("crash") with { DxvkOff = true }));
        Assert.Equal("The game closed while starting with the Performance renderer, so it was turned off for this PC. You can turn it on again in Game settings.", off.Find("#exit-dxvk").TextContent);
        Assert.NotEmpty(off.FindAll(".message"));
        Assert.Empty(Render<GameExitDialog>(p => p.Add(x => x.Exit, Early("crash"))).FindAll("#exit-dxvk"));
    }

    // #1253: an abort with a mod's files in the game folder names them (d3d9.dll first, at most 5), offers to move them aside and to put them back, and Steam's verify
    static GameExit Mods(bool early, string[] extra, params string[] changed) => new(unchecked((int)3221226505), early ? 11 : 35, "steam", early, "mods", Mods: new(extra, changed));
    static readonly string[] ModPack = ["d3d9.dll", "winmm.dll", "thlocal.asi", "thnetlog.asi", "thpatch.asi"];

    [Fact]
    public void AnAbortWithAModsFilesNamesThemAndMovesThemAsideAndBack()
    {
        Use(null);
        var cut = Render<GameExitDialog>(p => p.Add(x => x.Exit, Mods(true, ModPack, "steam_api.dll")));
        Assert.Equal("The game crashed because of mod files in its folder: d3d9.dll, winmm.dll, thlocal.asi, thnetlog.asi, thpatch.asi, ….", cut.Find(".message").TextContent);
        Assert.Empty(cut.FindAll(".how")); // one sentence, nothing more
        Assert.Equal(["Move them", "Verify in Steam", "OK"], cut.FindAll(".actions .btn").Select(b => b.TextContent));
        Assert.Equal(["exit-move", "exit-verify", "exit-ok"], cut.FindAll(".actions .btn").Select(b => b.Id));
        Assert.Equal("exit-move", cut.Find(".btn-primary").Id);

        cut.Find("#exit-move").Click();
        Assert.Contains("move mod files", log.Seen);
        Assert.Equal("Moved. You can put them back in Settings.", cut.Find("#exit-moved").TextContent);
        Assert.Equal(["exit-restore", "exit-verify", "exit-ok"], cut.FindAll(".actions .btn").Select(b => b.Id));

        cut.Find("#exit-restore").Click();
        Assert.Equal("The files are back.", cut.Find("#exit-moved").TextContent);
        Assert.Equal(["exit-move", "exit-verify", "exit-ok"], cut.FindAll(".actions .btn").Select(b => b.Id));

        cut.Find("#exit-verify").Click();
        Assert.Contains("open steam://validate/{steam_app_id}", log.Seen);
    }

    // d3d9.dll alone: the same one sentence with its name, and the same line after the move
    [Fact]
    public void D3d9AloneIsNamedAndMovedWithTheSameShortTexts()
    {
        Use("exit:modsone");
        var cut = Render<GameExitDialog>(p => p.Add(x => x.Exit, Mods(true, ["d3d9.dll"])));
        Assert.Equal("The game crashed because of mod files in its folder: d3d9.dll.", cut.Find(".message").TextContent);
        Assert.Empty(cut.FindAll(".how"));
        cut.Find("#exit-move").Click();
        Assert.Equal("Moved. You can put them back in Settings.", cut.Find("#exit-moved").TextContent);
    }

    [Fact]
    public void AFileInUseRefusesTheMoveWithItsName()
    {
        Use("exit:modslocked");
        var cut = Render<GameExitDialog>(p => p.Add(x => x.Exit, Mods(true, ModPack)));
        cut.Find("#exit-move").Click();
        Assert.Equal("d3d9.dll is in use. Close the program using it and try again.", cut.Find("#exit-error").TextContent);
        Assert.Empty(cut.FindAll("#exit-moved"));
        Assert.Single(cut.FindAll("#exit-move"));
    }

    [Fact]
    public void ALateAbortOpensTheDialogAndAChangedGameDllAloneIsOnlyVerified()
    {
        Use(null);
        var modal = Services.GetRequiredService<ModalService>();
        var late = Mods(false, [], "steam_api.dll");
        modal.GameEnded(late);
        Assert.Equal(typeof(GameExitDialog), modal.Type); // after the early window too

        var cut = Render<GameExitDialog>(p => p.Add(x => x.Exit, late));
        Assert.Equal("The game stopped.", cut.Find("h2").TextContent);
        Assert.Equal("The game crashed because of mod files in its folder: steam_api.dll.", cut.Find(".message").TextContent);
        Assert.Equal(["exit-verify", "exit-ok"], cut.FindAll(".actions .btn").Select(b => b.Id)); // a changed game DLL is never moved
        Assert.Equal("exit-verify", cut.Find(".btn-primary").Id);
    }

    [Fact]
    public void ClosedBlamesTheClockOnlyWhenItIsOffAndSaysByHowMuch()
    {
        Use(null);
        var neutral = Render<GameExitDialog>(p => p.Add(x => x.Exit, Early("closed")));
        Assert.Equal("The game closed by itself before the hunt started.", neutral.Find(".message").TextContent);
        Assert.Equal("Send a problem report so we can look.", neutral.Find(".how").TextContent);
        Assert.DoesNotContain("clock", neutral.Markup);

        string How(TimeSpan off) => Render<GameExitDialog>(p => p.Add(x => x.Exit, Early("closed") with { ClockAhead = off })).Find(".how").TextContent;
        Assert.Equal("Your PC's clock is 3h ahead: set it to update automatically.", How(TimeSpan.FromHours(3)));
        Assert.Equal("Your PC's clock is 12m behind: set it to update automatically.", How(TimeSpan.FromMinutes(-12)));
        var clock = Render<GameExitDialog>(p => p.Add(x => x.Exit, Early("closed") with { ClockAhead = TimeSpan.FromHours(3) }));
        Assert.Equal(["exit-ok"], clock.FindAll(".actions .btn").Select(b => b.Id));  // the clock is the cause: nothing to send
    }

    [Theory]
    [InlineData("exit:noruntime", "The game folder has no components to install: verify the game in Steam, or install Microsoft Visual C++ 2010 Redistributable (x86) and DirectX End-User Runtime (June 2010) yourself.")]
    [InlineData("exit:runtime", null)]
    public void TheRuntimesButtonShowsTheErrorWhenTheGameFolderHasNoRuntimes(string mock, string? error)
    {
        Use(mock);
        var cut = Render<GameExitDialog>(p => p.Add(x => x.Exit, Early("runtime")));
        cut.Find("#exit-runtimes").Click();
        Assert.Equal(error is null ? [] : [error], cut.FindAll("#exit-error").Select(e => e.TextContent));
    }

    [Theory]
    [InlineData("exit:crash")]
    [InlineData("exit:steam")]
    public void TheMockedEarlyExitReachesTheDialogAndItsButtonOpensTheReportWithTheFailedStartsTrigger(string mock)
    {
        var bridge = Use(mock);
        var modal = Services.GetRequiredService<ModalService>();
        modal.GameStarted(bridge);
        SpinWait.SpinUntil(() => modal.Type is not null, TimeSpan.FromSeconds(10));
        Assert.Equal(typeof(GameExitDialog), modal.Type);

        var cut = Render<GameExitDialog>(p => p.Add(x => x.Exit, (GameExit)modal.Parameters![nameof(GameExitDialog.Exit)]!));
        cut.Find("#exit-report").Click();
        Assert.Equal(typeof(ReportModal), modal.Type);
        Assert.Empty(modal.Parameters ?? new Dictionary<string, object?>());
        Assert.Equal(mock == "exit:crash" ? "exitcode" : "nowindow", bridge.LastRun!.Trigger);
    }

    static readonly InstallCheck ModeWarning = new("display", "warn", "Check.Display.Mode", new Dictionary<string, string> { ["mode"] = "1366x768 60 Hz" }, "fix-display");

    [Theory]
    [InlineData("closed")]
    [InlineData("crash")]
    [InlineData("graphics")]
    public void ADisplayWarningReplacesTheGenericTextAndItsButtonWritesTheScreensMode(string cause)
    {
        Use(null);
        var modal = Services.GetRequiredService<ModalService>();
        var exit = Early(cause) with { Display = ModeWarning };
        modal.GameEnded(exit);
        var cut = Render<GameExitDialog>(p => p.Add(x => x.Exit, exit));
        Assert.Equal("Full screen is set to 1366x768 60 Hz, which your screen does not offer: the game may close at start.", cut.Find(".message").TextContent);
        Assert.Empty(cut.FindAll(".how"));
        Assert.Equal(["exit-fix", "exit-ok"], cut.FindAll(".actions .btn").Select(b => b.Id));
        Assert.Single(cut.FindAll(".btn-primary"));

        cut.Find("#exit-fix").Click();
        Assert.Contains("fix display", log.Seen);
        Assert.Null(modal.Type); // done: the dialog closes
    }

    [Fact]
    public void AWarningWithoutAFixKeepsTheReportButton()
    {
        Use(null);
        var virtualDisplay = new InstallCheck("display", "warn", "Check.Display.Virtual", new Dictionary<string, string> { ["adapter"] = "Remote Display Adapter" });
        var cut = Render<GameExitDialog>(p => p.Add(x => x.Exit, Early("closed") with { Display = virtualDisplay }));
        Assert.Equal("The game draws on Remote Display Adapter, which has no screen attached: make your real screen the main display, or disable that adapter in Device Manager.", cut.Find(".message").TextContent);
        Assert.Equal(["exit-report", "exit-ok"], cut.FindAll(".actions .btn").Select(b => b.Id));
    }

    [Fact]
    public void TheMockedDisplayExitReachesTheDialog()
    {
        var bridge = Use("exit:display");
        var modal = Services.GetRequiredService<ModalService>();
        modal.GameStarted(bridge);
        SpinWait.SpinUntil(() => modal.Type is not null, TimeSpan.FromSeconds(10));
        var cut = Render<GameExitDialog>(p => p.Add(x => x.Exit, (GameExit)modal.Parameters![nameof(GameExitDialog.Exit)]!));
        Assert.Contains("Full screen is set to 1366x768 60 Hz", cut.Find(".message").TextContent);
        Assert.Equal("exit-fix", cut.Find(".actions .btn").Id);
    }

    // #1111: the game's own exit codes, each with its advice and the report button, at any run time (the dialog is then titled "The game stopped.")
    [Theory]
    [InlineData("session", "invalid session")]
    [InlineData("connect", "could not connect to the server")]
    [InlineData("launch", "not started from here")]
    [InlineData("running", "Another copy of the game is already running")]
    [InlineData("graphics", "Update your graphics driver")]
    [InlineData("nowindow", "did not open a window")]
    public void AnOwnExitCodeShowsItsAdviceAndTheReportButtonEarlyOrLate(string cause, string advice)
    {
        Use(null);
        var modal = Services.GetRequiredService<ModalService>();
        foreach (var early in new[] { true, false })
        {
            var exit = new GameExit(16002, early ? 4 : 85, "steam", early, cause);
            modal.GameEnded(exit);
            Assert.Equal(typeof(GameExitDialog), modal.Type);
            var cut = Render<GameExitDialog>(p => p.Add(x => x.Exit, exit));
            Assert.Equal(early ? "The game closed right away" : "The game stopped.", cut.Find("h2").TextContent);
            Assert.Contains(advice, cut.Find(".message").TextContent);
            Assert.Contains("send a problem report", cut.Find(".message").TextContent);
            Assert.Equal(["exit-report", "exit-ok"], cut.FindAll(".actions .btn").Select(b => b.Id));
            Assert.Single(cut.FindAll(".btn-primary"));
        }
    }

    [Fact]
    public void ASettingsCauseOffersTheGraphicsFileFixAndThenTheReport()
    {
        Use(null);
        var cut = Render<GameExitDialog>(p => p.Add(x => x.Exit, new GameExit(16008, 85, "steam", false, "settings")));
        Assert.Contains("graphics settings file", cut.Find(".message").TextContent);
        Assert.Equal(["exit-fix", "exit-report", "exit-ok"], cut.FindAll(".actions .btn").Select(b => b.Id));
        Assert.Equal(["exit-fix"], cut.FindAll(".btn-primary").Select(b => b.Id));
        cut.Find("#exit-fix").Click();
        Assert.Contains("fix display", log.Seen);
    }

    [Fact]
    public void ALateExitWithoutAnOwnCodeOpensNoExitDialog()
    {
        Use(null);
        var modal = Services.GetRequiredService<ModalService>();
        modal.GameEnded(new GameExit(16003, 85, "steam", false, null));
        Assert.Equal(typeof(GameStartedModal), modal.Type);
    }

    [Theory]
    [InlineData("exit:launch", "not started from here", "exit-report")]
    [InlineData("exit:settings", "graphics settings file", "exit-fix")]
    public void TheMockedOwnCodeExitReachesTheDialog(string mock, string text, string firstButton)
    {
        var bridge = Use(mock);
        var modal = Services.GetRequiredService<ModalService>();
        modal.GameStarted(bridge);
        SpinWait.SpinUntil(() => modal.Type is not null, TimeSpan.FromSeconds(10));
        Assert.Equal(typeof(GameExitDialog), modal.Type);
        var cut = Render<GameExitDialog>(p => p.Add(x => x.Exit, (GameExit)modal.Parameters![nameof(GameExitDialog.Exit)]!));
        Assert.Contains(text, cut.Find(".message").TextContent);
        Assert.Equal(firstButton, cut.Find(".actions .btn").Id);
    }

    // #1057: a start Windows refuses with error 740 tells the player to untick the exe's administrator setting
    [Fact]
    public void TheElevationStartFailureTellsToUntickRunAsAdministrator()
    {
        Use(null);
        var text = System.Net.WebUtility.HtmlDecode(Render<StartFailedDialog>(p => p.Add(a => a.Error, "Launch.StartElevation")).Markup);
        Assert.Contains("untick \"Run this program as an administrator\"", text);
        Assert.Contains("\"Change settings for all users\"", text);
    }
}
