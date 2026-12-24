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

    [Fact]
    public async Task WhileWaitingForSteamTheButtonEndsTheWaitAndTheStartGoesOnWithoutSteam()
    {
        var bridge = Use("steam:wait");
        var cut = Render<SteamStart>();
        Assert.Empty(cut.FindAll(".steam-start"));

        var start = Task.Run(() => bridge.StartGame("x"));
        cut.WaitForAssertion(() => Assert.Equal("Starting Steam…", cut.Find(".steam-start .text").TextContent));
        Assert.Equal("Start without Steam", cut.Find("#start-without-steam").TextContent);
        Assert.Empty(cut.FindAll("#no-steam-note")); // not yet: the start has not finished

        cut.Find("#start-without-steam").Click();
        Assert.True((await start).Ok);
        cut.WaitForAssertion(() => Assert.Equal("Started without Steam: Steam achievements are off for this session.", cut.Find("#no-steam-note .text").TextContent));
        Assert.Empty(cut.FindAll("#start-without-steam"));
        Assert.Equal("nosteam", bridge.LastStartMode);
        Assert.NotEmpty(cut.FindAll("#router-hint")); // under the Steam line
    }

    [Fact]
    public async Task WhileTheContentDownloadsTheLineSaysHowMuchOfItIsDoneAndGoesWhenTheStartGoesOn()
    {
        var bridge = Use("content:download");
        var cut = Render<SteamStart>();
        var start = Task.Run(() => bridge.PrepareStart([]));  // the content step of a start, before the launch
        cut.WaitForAssertion(() => Assert.Equal("Downloading game content… (12 / 85 MB)", cut.Find("#content-download .text").TextContent));
        bridge.FinishDownload(); // the notice stays until now, however late the page renders on a loaded runner
        await start;
        Assert.True(bridge.StartGame("x").Ok);
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("#content-download")));
        Assert.Null(bridge.ContentDownload);
    }

    [Fact]
    public async Task WhileAStartWaitsForTheLastGameToCloseTheLauncherSaysSoAndThenTheStartGoesOn()
    {
        var bridge = Use("leftover:wait");
        bridge.Pause = TimeSpan.FromMilliseconds(500);
        var cut = Render<SteamStart>();
        var start = Task.Run(() => bridge.StartGame("x"));
        cut.WaitForAssertion(() => Assert.Equal("Closing the previous game…", cut.Find("#closing-game .text").TextContent));
        Assert.True((await start).Ok);
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("#closing-game")));
        Assert.Null(bridge.ClosingGame);
    }

    [Fact]
    public async Task WhileTheGameIsClosedTheLauncherSaysSoAndTheGoneNoteOfTheLastStartDoesNotComeBack()
    {
        var bridge = Use("leftover:wait");
        bridge.Pause = TimeSpan.FromMilliseconds(500);
        var cut = Render<SteamStart>();
        await Task.Run(() => bridge.StartGame("x"));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#no-steam-note")));
        await cut.InvokeAsync(() => cut.Instance.Dismiss());
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("#no-steam-note")));

        var close = bridge.CloseGameAsync();
        cut.WaitForAssertion(() => Assert.Equal("Closing the game…", cut.Find("#closing-game .text").TextContent));
        Assert.True((await close).Ok);
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("#closing-game")));
        Assert.Empty(cut.FindAll("#no-steam-note"));
    }

    // #1325: the launcher builds its page again after a hunt; a new page has a new ModalService, the run's state is the launcher's (RunningGame)
    static Task<Resurgence.Services.GameExit?> Never => new TaskCompletionSource<Resurgence.Services.GameExit?>().Task;

    [Fact]
    public void AStartMadeWhileNoPageListenedShowsItsHintOnThePageBuiltAfterwards()
    {
        var bridge = Use(null);
        var game = Services.GetRequiredService<RunningGame>();
        var first = new TaskCompletionSource<Resurgence.Services.GameExit?>();
        var before = new ModalService(game);
        Assert.True(bridge.StartGame("x").Ok);
        before.GameStarted(first.Task);
        first.SetResult(new Resurgence.Services.GameExit(0, 1800, "steam", false, null)); // the hunt ended: its panel is gone
        SpinWait.SpinUntil(() => !game.Running, TimeSpan.FromSeconds(5));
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
        bridge.Pause = TimeSpan.FromMilliseconds(500);
        var game = Services.GetRequiredService<RunningGame>();
        await Task.Run(() => bridge.StartGame("x"));
        new ModalService(game).GameStarted(Never);
        var first = Render<SteamStart>();
        first.WaitForAssertion(() => Assert.NotEmpty(first.FindAll("#no-steam-note")));
        await first.InvokeAsync(() => first.Instance.Dismiss());

        var close = bridge.CloseGameAsync();
        first.WaitForAssertion(() => Assert.NotNull(bridge.ClosingGame));
        var rebuilt = Render<SteamStart>(); // the replacement starts while the game closes
        Assert.True((await close).Ok);
        rebuilt.WaitForAssertion(() => Assert.Empty(rebuilt.FindAll("#closing-game")));
        Assert.Empty(rebuilt.FindAll("#no-steam-note"));
    }

    [Fact]
    public void ALateExitOfAnOlderPagesWatchDoesNotHideTheNextHuntsHint()
    {
        var bridge = Use(null);
        var game = Services.GetRequiredService<RunningGame>();
        var a = new ModalService(game);
        var exitA = new TaskCompletionSource<Resurgence.Services.GameExit?>();
        Assert.True(bridge.StartGame("x").Ok);
        a.GameStarted(exitA.Task);

        var b = new ModalService(game); // the rebuilt page starts the next hunt before A's watch completes
        Assert.True(bridge.StartGame("x").Ok);
        b.GameStarted(Never);
        var page = Render<SteamStart>();
        Assert.NotEmpty(page.FindAll("#router-hint"));

        exitA.SetResult(new Resurgence.Services.GameExit(0, 1800, "steam", false, null));
        Thread.Sleep(300); // A's watch has completed: nothing is observable but its absence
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
        var cut = Render<SteamStart>();
        var start = Task.Run(() => bridge.StartGame("x"));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#start-without-steam")));
        await cut.InvokeAsync(() => cut.Instance.Dismiss()); // a click elsewhere while it waits: nothing waits to go
        Assert.NotEmpty(cut.FindAll("#start-without-steam"));
        bridge.StartWithoutSteam();
        await start;
        var modal = Services.GetRequiredService<ModalService>();
        modal.GameStarted(Never); // as the page that started it
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#no-steam-note"))); // the note is still shown after the wait

        await cut.InvokeAsync(() => cut.Instance.Dismiss());
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("#no-steam-note")));

        Task.Run(() => { var r = bridge.StartGame("x"); modal.GameStarted(Never); return r; }); // the next start: its wait, then its note
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#start-without-steam")));
        bridge.StartWithoutSteam();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#no-steam-note")));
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
