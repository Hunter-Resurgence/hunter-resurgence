using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services.Mocks;
using Resurgence.Ui.Modals;

namespace Resurgence.Tests.WebTests;

/// <summary>The start's Steam state: "Starting Steam…" with the button while the launcher waits, one line after a start without Steam (docs/website.md#starting-without-steam).</summary>
public sealed class SteamStartTests : UiContext
{
    MockLauncherBridge Use(string? state)
    {
        var bridge = new MockLauncherBridge(NullLogger<MockLauncherBridge>.Instance, state);
        Services.AddSingleton<Resurgence.Services.ILauncherBridge>(bridge);
        return bridge;
    }

    /// <summary>Makes a start and waits for its state <paramref name="reached"/>, heard after the page heard the same change (the page is rendered first).</summary>
    static Task<Task<T>> RunUntil<T>(MockLauncherBridge bridge, Func<T> run, Func<bool> reached, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(reached))] string? state = null) =>
        RunUntil(run, reached, h => bridge.StartStateChanged += h, h => bridge.StartStateChanged -= h, state);

    // #2793: the panel of a blocked start goes before another dialog than the one the start was made from
    [Fact]
    public async Task ABlockedStartsPanelIsNotShownOverAnotherDialog()
    {
        Use(null);
        var retry = Services.GetRequiredService<Resurgence.Services.StartRetry>();
        var modal = Services.GetRequiredService<ModalService>();
        await Renderer.Dispatcher.InvokeAsync(() => modal.Show<ReportModal>());
        var cut = Render<SteamStart>(p => p.Add(s => s.Inside, true));
        var pause = new TaskCompletionSource();
        Task<bool> paused = null!;
        await cut.InvokeAsync(() => { paused = retry.PauseAsync(pause.Task); });
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#start-retry")));

        await cut.InvokeAsync(() => modal.Show<StartAgainDialog>());
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("#start-retry")));
        var later = Render<SteamStart>(p => p.Add(s => s.Inside, true));
        Assert.Empty(later.FindAll("#start-retry"));

        pause.SetResult();
        Assert.True(await paused);
    }

    [Fact]
    public async Task WhileWaitingForSteamTheButtonEndsTheWaitAndTheStartGoesOnWithoutSteam()
    {
        var bridge = Use("steam:wait");
        bridge.SteamWait = Timeout.InfiniteTimeSpan; // only the button ends it
        var cut = Render<SteamStart>();
        Assert.Empty(cut.FindAll(".steam-start"));

        var start = await RunUntil(bridge, () => bridge.StartGame("x"), () => bridge.WaitingForSteam);
        await cut.InvokeAsync(() => Assert.Equal("Starting Steam…", cut.Find(".steam-start .text").TextContent));
        Assert.Equal("Start without Steam", cut.Find("#start-without-steam").TextContent);
        Assert.Empty(cut.FindAll("#no-steam-note")); // not yet: the start has not finished

        Click(cut, "#start-without-steam");
        Assert.True((await start.WaitAsync(Guard, Xunit.TestContext.Current.CancellationToken)).Ok);
        await cut.InvokeAsync(() => Assert.Equal("Started without Steam: Steam achievements are off for this session.", cut.Find("#no-steam-note .text").TextContent));
        Assert.Empty(cut.FindAll("#start-without-steam"));
        Assert.Equal("nosteam", bridge.LastStartMode);
        Assert.NotEmpty(cut.FindAll("#router-hint")); // under the Steam line
    }

    [Theory]
    [InlineData("content:download", "Downloading game content… (12\u00a0/\u00a085\u00a0MB)")]
    [InlineData("content:check", "Checking game content…")]  // nothing to count yet
    public async Task WhileTheContentDownloadsTheLineSaysHowMuchOfItIsDoneAndGoesWhenTheStartGoesOn(string state, string line)
    {
        var bridge = Use(state);
        bridge.Pause = Timeout.InfiniteTimeSpan;
        var cut = Render<SteamStart>();
        var start = await RunUntil(bridge, () => { bridge.PrepareStart([]); return true; }, () => bridge.ContentDownload is not null);  // the content step of a start, before the launch
        await cut.InvokeAsync(() => Assert.Equal(line, cut.Find("#content-download .text").TextContent));
        await cut.InvokeAsync(() => cut.Find("#skip-content-download").Click()); // the notice stays until now, however late the page renders on a loaded runner
        await start;
        Assert.True(bridge.StartGame("x").Ok);
        await cut.InvokeAsync(() => Assert.Empty(cut.FindAll("#content-download")));
        Assert.Null(bridge.ContentDownload);
    }

    [Theory]
    [InlineData(false, "Play without it")]
    [InlineData(true, "Play now, download later")]
    public async Task TheDownloadsButtonSaysWhatThePlayerGetsAndOnlyAPlayerWithoutTheContentGetsTheExplanation(bool finished, string button)
    {
        var bridge = Use("content:download");
        bridge.HasContentFolder = finished;
        bridge.Pause = Timeout.InfiniteTimeSpan;
        var cut = Render<SteamStart>();
        var start = await RunUntil(bridge, () => { bridge.PrepareStart([]); return true; }, () => bridge.ContentDownload is not null);
        await cut.InvokeAsync(() => Assert.Equal(button, cut.Find("#skip-content-download").TextContent));
        var skip = cut.Find("#skip-content-download");
        if (finished)
        {
            Assert.Empty(cut.FindAll("#content-first"));
            Assert.False(skip.HasAttribute("aria-describedby"));
        }
        else
        {
            Assert.Equal("The community content isn't downloaded yet. Without it, you'll play without event animals and other additions, and can't join hunts that use them.", cut.Find("#content-first").TextContent);
            Assert.Equal("content-first", skip.GetAttribute("aria-describedby"));
        }
        // the Enter that started the hunt may still be held: nothing moves the focus here, and a repeated key presses nothing
        Assert.False(skip.HasAttribute("autofocus"));
        Assert.Equal("if (event.repeat) event.preventDefault()", skip.GetAttribute("onkeydown"));
        bridge.FinishDownload();
        await start;
    }

    [Fact]
    public async Task WhileAStartWaitsForTheLastGameToCloseTheLauncherSaysSoAndThenTheStartGoesOn()
    {
        var bridge = Use("leftover:wait");
        bridge.Pause = Timeout.InfiniteTimeSpan;
        var cut = Render<SteamStart>();
        var start = await RunUntil(bridge, () => bridge.StartGame("x"), () => bridge.ClosingGame is not null);
        await cut.InvokeAsync(() => Assert.Equal("Closing the previous game…", cut.Find("#closing-game .text").TextContent));
        bridge.FinishClosing();
        Assert.True((await start).Ok);
        await cut.InvokeAsync(() => Assert.Empty(cut.FindAll("#closing-game")));
        Assert.Null(bridge.ClosingGame);
    }

    [Fact]
    public async Task WhileTheGameIsClosedTheLauncherSaysSoAndTheGoneNoteOfTheLastStartDoesNotComeBack()
    {
        var bridge = Use("leftover:wait");
        bridge.Pause = TimeSpan.Zero; // the start before: its previous game is gone at once
        var cut = Render<SteamStart>();
        Assert.True(bridge.StartGame("x").Ok);
        await cut.InvokeAsync(() => Assert.NotEmpty(cut.FindAll("#no-steam-note")));
        await cut.InvokeAsync(() => cut.Instance.Dismiss());
        await cut.InvokeAsync(() => Assert.Empty(cut.FindAll("#no-steam-note")));

        bridge.Pause = Timeout.InfiniteTimeSpan;
        var close = bridge.CloseGameAsync();
        await cut.InvokeAsync(() => Assert.Equal("Closing the game…", cut.Find("#closing-game .text").TextContent));
        bridge.FinishClosing();
        Assert.True((await close).Ok);
        await cut.InvokeAsync(() => Assert.Empty(cut.FindAll("#closing-game")));
        Assert.Empty(cut.FindAll("#no-steam-note"));
    }

    // #1325: the launcher builds its page again after a hunt; a new page has a new ModalService, the run's state is the launcher's (RunningGame)
    static Task<Resurgence.Services.GameExit?> Never => new TaskCompletionSource<Resurgence.Services.GameExit?>().Task;

    [Fact]
    public async Task AStartMadeWhileNoPageListenedShowsItsHintOnThePageBuiltAfterwards()
    {
        var bridge = Use(null);
        var game = Services.GetRequiredService<RunningGame>();
        var first = new TaskCompletionSource<Resurgence.Services.GameExit?>();
        var before = new ModalService(game);
        Assert.True(bridge.StartGame("x").Ok);
        before.GameStarted(first.Task);
        // the hunt ended: its panel is gone
        await Until(() => { first.SetResult(new Resurgence.Services.GameExit(0, 1800, "steam", false, null)); return null; }, () => !game.Running, h => game.Changed += h, h => game.Changed -= h);
        Assert.True(before.NoteGone("steam"));

        // between the old page and the new one nothing listens: the next start is made and recorded
        Assert.True(bridge.StartGame("x").Ok);
        new ModalService(game).GameStarted(Never);

        var page = Render<SteamStart>();
        Assert.NotEmpty(page.FindAll("#router-hint"));
    }

    [Fact]
    public async Task APageBuiltWhileTheGameClosesDoesNotBringTheEndedHuntsHintBack()
    {
        var bridge = Use("leftover:wait");
        bridge.Pause = TimeSpan.Zero; // the start before: its previous game is gone at once
        var game = Services.GetRequiredService<RunningGame>();
        Assert.True(bridge.StartGame("x").Ok);
        new ModalService(game).GameStarted(Never);
        var first = Render<SteamStart>();
        await first.InvokeAsync(() => Assert.NotEmpty(first.FindAll("#no-steam-note")));
        await first.InvokeAsync(() => first.Instance.Dismiss());

        bridge.Pause = Timeout.InfiniteTimeSpan;
        var close = bridge.CloseGameAsync();
        Assert.NotNull(bridge.ClosingGame);
        var rebuilt = Render<SteamStart>(); // the replacement starts while the game closes
        Assert.NotEmpty(rebuilt.FindAll("#closing-game"));
        bridge.FinishClosing();
        Assert.True((await close).Ok);
        await rebuilt.InvokeAsync(() => Assert.Empty(rebuilt.FindAll("#closing-game")));
        Assert.Empty(rebuilt.FindAll("#no-steam-note"));
    }

    [Fact]
    public async Task ALateExitOfAnOlderPagesWatchDoesNotHideTheNextHuntsHint()
    {
        var bridge = Use(null);
        var game = Services.GetRequiredService<RunningGame>();
        var a = new ModalService(game);
        var exitA = new TaskCompletionSource<Resurgence.Services.GameExit?>();
        Assert.True(bridge.StartGame("x").Ok);
        var watched = Ran(() => a.GameStarted(exitA.Task));

        var b = new ModalService(game); // the rebuilt page starts the next hunt before A's watch completes
        Assert.True(bridge.StartGame("x").Ok);
        b.GameStarted(Never);
        var page = Render<SteamStart>();
        Assert.NotEmpty(page.FindAll("#router-hint"));

        exitA.SetResult(new Resurgence.Services.GameExit(0, 1800, "steam", false, null));
        await watched; // A's watch has run: nothing is observable but its absence
        Assert.Null(a.Type); // an older run's exit never opens its dialog over the newer run, nor is it kept for a page built again
        Assert.Null(game.PendingExit);
        Assert.False(b.NoteGone("steam"));
        Assert.True(game.Running);
        page.Render();
        Assert.NotEmpty(page.FindAll("#router-hint"));
    }

    [Fact]
    public void APageBuiltInTheMiddleOfAStartRedrawsWhenTheRunIsReported()
    {
        var bridge = Use(null);
        var game = Services.GetRequiredService<RunningGame>();
        Assert.True(bridge.StartGame("x").Ok);
        new ModalService(game).GameStarted(Never);
        game.DismissRun(); // the first hunt's panel is gone
        Assert.True(bridge.StartGame("x").Ok); // the next start is recorded; its run is not reported yet
        var page = Render<SteamStart>();
        Assert.Empty(page.FindAll("#router-hint"));

        new ModalService(game).GameStarted(Never); // reported by the page that started it, not by this page's service
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("#router-hint")));
    }

    [Fact]
    public void WithoutSteamInstalledTheStartDoesNotWaitAndSaysSo()
    {
        var bridge = Use("steam:none");
        var cut = Render<SteamStart>();
        Assert.True(bridge.StartGame("x").Ok);
        Assert.False(bridge.WaitingForSteam);
        cut.WaitForAssertion(() => Assert.Equal("Started without Steam: Steam achievements are off for this session.", cut.Find("#no-steam-note .text").TextContent));
    }

    [Fact]
    public void AStartWithSteamOnlyHintsThatTheRouterSearchTakesTime()
    {
        var bridge = Use(null);
        var cut = Render<SteamStart>();
        Assert.Empty(cut.FindAll(".steam-start"));
        Assert.True(bridge.StartGame("x").Ok);
        Assert.Equal("steam", bridge.LastStartMode);
        cut.WaitForAssertion(() => Assert.Equal("Starting a hunt can take up to 30 seconds while the game looks for your router. Its window may not respond: please wait.", cut.Find("#router-hint").TextContent));
        Assert.Single(cut.FindAll("#no-steam-note .text")); // no Steam line besides it
    }

    // #1217: the router hint is up for 30 s, the game may exit before: the panel must not hide the exit dialog
    [Fact]
    public void TheStartPanelGoesWhenTheGameExits()
    {
        var bridge = Use(null);
        var modal = Services.GetRequiredService<ModalService>();
        var page = Render<SteamStart>();
        Assert.True(bridge.StartGame("x").Ok);
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("#router-hint")));

        modal.GameEnded(new Resurgence.Services.GameExit(0, 12, "steam", true, "closed", Router: true));
        Assert.Equal(typeof(GameExitDialog), modal.Type);
        var inside = Render<SteamStart>(p => p.Add(a => a.Inside, true));
        page.WaitForAssertion(() => Assert.Empty(page.FindAll(".steam-start")));
        Assert.Empty(inside.FindAll(".steam-start"));

        Assert.True(bridge.StartGame("x").Ok); // the next start brings the hint back
        modal.GameStarted(new TaskCompletionSource<Resurgence.Services.GameExit?>().Task);
        page.WaitForAssertion(() => Assert.NotEmpty(inside.FindAll("#router-hint")));
    }

    [Fact]
    public void AnOpenDialogShowsTheLineInsideItAndNotOnThePage()
    {
        var bridge = Use("steam:none");
        bridge.StartGame("x");
        var page = Render<SteamStart>();
        var inside = Render<SteamStart>(p => p.Add(a => a.Inside, true));
        Assert.NotEmpty(page.FindAll("#no-steam-note"));
        Assert.Empty(inside.FindAll("#no-steam-note"));

        Services.GetRequiredService<ModalService>().Show<AlertDialog>();
        page.WaitForAssertion(() => Assert.Empty(page.FindAll("#no-steam-note")));
        inside.WaitForAssertion(() => Assert.NotEmpty(inside.FindAll("#no-steam-note")));
    }

    [Fact]
    public async Task TheNoteGoesAtAClickAndComesBackAtTheNextStartAndAClickDuringTheWaitLeavesTheWaitAlone()
    {
        var bridge = Use("steam:wait");
        bridge.SteamWait = Timeout.InfiniteTimeSpan;
        var cut = Render<SteamStart>();
        var start = await RunUntil(bridge, () => bridge.StartGame("x"), () => bridge.WaitingForSteam);
        await cut.InvokeAsync(() => Assert.NotEmpty(cut.FindAll("#start-without-steam")));
        await cut.InvokeAsync(() => cut.Instance.Dismiss()); // a click elsewhere while it waits: nothing waits to go
        Assert.NotEmpty(cut.FindAll("#start-without-steam"));
        bridge.StartWithoutSteam();
        Assert.True((await start.WaitAsync(Guard, Xunit.TestContext.Current.CancellationToken)).Ok);
        var modal = Services.GetRequiredService<ModalService>();
        modal.GameStarted(Never); // as the page that started it
        await cut.InvokeAsync(() => Assert.NotEmpty(cut.FindAll("#no-steam-note"))); // the note is still shown after the wait

        await cut.InvokeAsync(() => cut.Instance.Dismiss());
        await cut.InvokeAsync(() => Assert.Empty(cut.FindAll("#no-steam-note")));

        var next = await RunUntil(bridge, () => { var r = bridge.StartGame("x"); modal.GameStarted(Never); return r; }, () => bridge.WaitingForSteam); // the next start: its wait, then its note
        await cut.InvokeAsync(() => Assert.NotEmpty(cut.FindAll("#start-without-steam")));
        bridge.StartWithoutSteam();
        Assert.True((await next.WaitAsync(Guard, Xunit.TestContext.Current.CancellationToken)).Ok);
        await cut.InvokeAsync(() => Assert.NotEmpty(cut.FindAll("#no-steam-note")));
    }

    [Fact]
    public async Task ADismissedNoteStaysGoneWhenADialogOpensAndCloses()
    {
        var bridge = Use("steam:none");
        bridge.StartGame("x");
        var modal = Services.GetRequiredService<ModalService>();
        var page = Render<SteamStart>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("#no-steam-note")));
        await page.InvokeAsync(() => page.Instance.Dismiss());
        var inside = Render<SteamStart>(p => p.Add(a => a.Inside, true));
        modal.Show<AlertDialog>();
        inside.WaitForAssertion(() => Assert.Empty(inside.FindAll("#no-steam-note"))); // the copy inside the dialog does not bring it back
        modal.Close();
        page.WaitForAssertion(() => Assert.Empty(page.FindAll("#no-steam-note")));
    }
}
