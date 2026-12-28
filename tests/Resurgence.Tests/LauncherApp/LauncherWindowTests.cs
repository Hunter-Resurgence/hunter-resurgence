using System.Windows.Threading;
using System.Windows;
using Resurgence.Launcher;
using Resurgence.Services;
using Resurgence.Ui.Modals;

namespace Resurgence.Tests.LauncherApp;

/// <summary>#1271: the launcher window follows <see cref="RunningGame"/> (<see cref="GameWindow"/>), driven here through the real <see cref="ModalService"/> the pages call at a start.</summary>
public class LauncherWindowTests
{
    /// <summary>A window that records what is done to it and reports its changes as WPF does (<c>StateChanged</c>).</summary>
    sealed class Fake
    {
        public WindowState State;
        public int Activated;
        public readonly List<WindowState> Sets = [];
        public readonly RunningGame Game = new();
        public readonly GameWindow Window;
        public bool Box = true;
        public bool SigningIn;

        public Fake(WindowState state = WindowState.Normal, bool maximized = false)
        {
            State = state;
            Window = new(Game, () => Box, () => State, s => { Sets.Add(s); State = s; Window!.Changed(); }, () => Activated++, maximized, () => SigningIn);
            Game.Changed += () => GameWindow.OnUi(Dispatcher.CurrentDispatcher, Window.Sync); // as the launcher: this thread is the UI thread
        }
    }

    static GameExit Early => new(0, 3, "steam", true, null);

    // #1482: a change on the UI thread (a start) runs at once; one from another thread (a game's end) is posted and never waits for a busy UI thread
    [Fact]
    public void AChangeRunsAtOnceOnTheUiThreadAndIsOnlyPostedFromAnother()
    {
        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var ready = new ManualResetEventSlim();
        using var busy = new ManualResetEventSlim();
        Dispatcher ui = null!;
        var thread = new Thread(() => { ui = Dispatcher.CurrentDispatcher; ready.Set(); Dispatcher.Run(); });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        try
        {
            ui.Invoke(() => { GameWindow.OnUi(ui, () => ran.Enqueue("start")); ran.Enqueue("returned"); });
            ui.InvokeAsync(busy.Wait);
            Assert.True(Task.Run(() => GameWindow.OnUi(ui, () => ran.Enqueue("end"))).Wait(TimeSpan.FromSeconds(5)));
            Assert.Equal(["start", "returned"], ran);
            busy.Set();
            ui.Invoke(() => { }, DispatcherPriority.Normal); // behind the posted change (Invoke's default, Send, would overtake it)
            Assert.Equal(["start", "returned", "end"], ran);
        }
        finally
        {
            busy.Set();
            ui.InvokeShutdown();
        }
    }

    [Fact]
    public void AStartMinimizesOnceAndTheGameClosingBringsTheWindowBackInFront()
    {
        var f = new Fake();
        var start = f.Game.Started();
        Assert.Equal(WindowState.Minimized, f.State);
        f.Game.Ended(start);
        Assert.Equal(WindowState.Normal, f.State);
        Assert.Equal(1, f.Activated);
        Assert.Equal([WindowState.Minimized, WindowState.Normal], f.Sets);
    }

    [Fact]
    public void AMaximizedWindowComesBackMaximized()
    {
        var f = new Fake(WindowState.Maximized, maximized: true);
        f.Game.Ended(f.Game.Started());
        Assert.Equal(WindowState.Maximized, f.State);
    }

    // review: a saved maximized placement is the window's state at its creation, not the default
    [Fact]
    public void TheWindowKeepsTheMaximizedStateItWasCreatedWith()
    {
        var f = new Fake(WindowState.Maximized, maximized: true);
        Assert.True(f.Window.Maximized);
        Assert.False(new Fake().Window.Maximized);
    }

    [Fact]
    public void WithTheBoxUncheckedTheWindowIsNeverMoved()
    {
        var f = new Fake { Box = false };
        f.Game.Ended(f.Game.Started());
        Assert.Empty(f.Sets);
        Assert.Equal(0, f.Activated);
    }

    [Fact]
    public void AWindowRestoredByHandDuringTheHuntIsNotMinimizedAgainBeforeTheNextStart()
    {
        var f = new Fake();
        var first = f.Game.Started();
        f.State = WindowState.Normal; // the player restores it
        f.Window.Changed();
        var second = f.Game.Started(); // a second start while the game runs: no new edge
        Assert.Equal([WindowState.Minimized], f.Sets);
        f.Game.Ended(first); // the older watch ends: the game still runs for the latest start
        Assert.Equal(WindowState.Normal, f.State);
        Assert.Equal(0, f.Activated);
        f.Game.Ended(second);
        Assert.Equal(WindowState.Normal, f.State);
        Assert.Equal(1, f.Activated);
        f.Game.Started(); // the next start minimizes again
        Assert.Equal(WindowState.Minimized, f.State);
    }

    // review: overlapping starts, whatever the order of their watches, restore once at the end of the latest
    [Fact]
    public void OverlappingStartsMinimizeOnceAndRestoreOnceWhenTheLatestWatchEnds()
    {
        var f = new Fake();
        var first = f.Game.Started();
        var second = f.Game.Started();
        f.Game.Ended(first);
        Assert.Equal(WindowState.Minimized, f.State);
        f.Game.Ended(second);
        Assert.Equal([WindowState.Minimized, WindowState.Normal], f.Sets);
        Assert.Equal(1, f.Activated);
        f.Game.Ended(second); // never twice
        Assert.Equal(1, f.Activated);
    }

    // the exit dialog opens only after the window is back (also for an early exit), and a start that failed never minimizes
    [Fact]
    public async Task TheWindowIsBackBeforeTheEarlyExitDialogOpens()
    {
        var f = new Fake();
        var modal = new ModalService(f.Game);
        var seen = new TaskCompletionSource<WindowState>();
        // GameEnded raises Changed once before the dialog is set: only the dialog's own notification counts
        modal.Changed += () => { if (modal.Type == typeof(GameExitDialog)) seen.TrySetResult(f.State); };
        var watch = new TaskCompletionSource<GameExit?>();
        modal.GameStarted(watch.Task);
        Assert.Equal(WindowState.Minimized, f.State);
        watch.SetResult(Early);
        Assert.Equal(WindowState.Normal, await seen.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void AStartThatFailsNeverMinimizes()
    {
        var f = new Fake();
        new ModalService(f.Game).StartFailed(Result.Fail("Launch.Failed")); // the pages call GameStarted only for a start that ran
        Assert.Empty(f.Sets);
    }

    // review: a watch that ends without a result (install detection gone, the game never appeared) or fails still brings the window back
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWatchThatEndsWithoutAnExitOrFailsStillRestoresTheWindow(bool fails)
    {
        var f = new Fake();
        var back = new TaskCompletionSource();
        f.Game.Changed += () => { if (!f.Game.Running) back.TrySetResult(); };
        var watch = new TaskCompletionSource<GameExit?>();
        new ModalService(f.Game).GameStarted(watch.Task);
        if (fails) watch.SetException(new InvalidOperationException("no install"));
        else watch.SetResult(null);
        await back.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(WindowState.Normal, f.State);
    }

    // the close question: shown in the remembered state, so a maximized window that was minimized by the start is not forgotten
    [Fact]
    public void TheCloseQuestionOfAnAutoMinimizedMaximizedWindowKeepsItMaximizedForTheFinalRestore()
    {
        var f = new Fake(WindowState.Maximized, maximized: true);
        var start = f.Game.Started();
        f.Window.Asking = true;
        f.State = f.Window.ForQuestion();
        f.Window.Changed(); // the window's StateChanged
        Assert.Equal(WindowState.Maximized, f.State);
        Assert.Equal(WindowState.Minimized, f.Window.Answered()); // No, the game still runs
        f.State = WindowState.Minimized;
        f.Game.Ended(start);
        Assert.Equal(WindowState.Maximized, f.State);
    }

    [Fact]
    public void AGameThatClosesWhileTheQuestionIsOpenKeepsTheWindowVisibleWhenTheAnswerIsNo()
    {
        var f = new Fake();
        var start = f.Game.Started();
        f.Window.Asking = true;
        f.State = f.Window.ForQuestion();
        f.Game.Ended(start); // held until the answer
        Assert.Equal(WindowState.Normal, f.State);
        Assert.Null(f.Window.Answered()); // No: the exit dialog is waiting in this window, it stays
        Assert.Equal(0, f.Activated);
        f.Window.Asking = false;
    }

    [Fact]
    public void ANoBeforeTheGameClosesMinimizesAndTheExitThenRestores()
    {
        var f = new Fake();
        var start = f.Game.Started();
        f.Window.Asking = true;
        f.State = f.Window.ForQuestion();
        f.State = f.Window.Answered() ?? f.State;
        Assert.Equal(WindowState.Minimized, f.State);
        f.Game.Ended(start);
        Assert.Equal(WindowState.Normal, f.State);
        Assert.Equal(1, f.Activated);
    }

    // review: the question opens for the running process a moment before the start is reported
    [Fact]
    public void AQuestionOpenedBeforeTheStartIsReportedMinimizesOnNoAndTheExitThenRestores()
    {
        var f = new Fake();
        f.Window.Asking = true;
        f.State = f.Window.ForQuestion();
        var start = f.Game.Started();
        Assert.Empty(f.Sets); // the move waits for the answer
        f.State = f.Window.Answered() ?? f.State; // No, the game runs
        Assert.Equal(WindowState.Minimized, f.State);
        f.Game.Ended(start);
        Assert.Equal(WindowState.Normal, f.State);
        Assert.Equal(1, f.Activated);
    }

    [Fact]
    public void AQuestionOpenedBeforeTheStartIsReportedKeepsTheWindowForAnExitThatComesBeforeNo()
    {
        var f = new Fake();
        f.Window.Asking = true;
        f.State = f.Window.ForQuestion();
        var start = f.Game.Started();
        f.Game.Ended(start); // an early exit while the question is open: its dialog is waiting in this window
        Assert.Empty(f.Sets);
        Assert.Null(f.Window.Answered()); // No: stays visible
        Assert.Equal(WindowState.Normal, f.State);
    }

    [Fact]
    public void AGameThatClosesWhileTheQuestionIsOpenDoesNotBringTheWindowBackWhenTheAnswerIsYes()
    {
        var f = new Fake();
        var start = f.Game.Started();
        f.Window.Asking = true; // Yes: the launcher closes while the game stops; Answered is never called
        f.Game.Ended(start);
        Assert.Equal(WindowState.Minimized, f.State);
        Assert.Equal(0, f.Activated);
    }

    [Theory]
    [InlineData(WindowState.Minimized, true, WindowState.Maximized)]
    [InlineData(WindowState.Minimized, false, WindowState.Normal)]
    [InlineData(WindowState.Normal, true, WindowState.Normal)] // restored by hand: it stays
    [InlineData(WindowState.Maximized, false, WindowState.Maximized)]
    public void TheWindowGoesBackToTheStateItHadBeforeTheStart(WindowState now, bool wasMaximized, WindowState expected) =>
        Assert.Equal(expected, GameWindow.Back(now, wasMaximized));

    // #1325: the display mode changes when the game starts and ends, with the window minimized: the page control cannot rebuild its drawing then and is black once the window is back
    [Fact]
    public void ADisplayChangeWhileTheGameMinimizedTheWindowBuildsThePageAgainAfterTheGame()
    {
        var f = new Fake();
        var start = f.Game.Started();
        f.Window.DisplayChanged();
        Assert.False(f.Window.NeedsRedraw); // the game runs and the window stays minimized: it waits
        f.Game.Ended(start);
        Assert.Equal(WindowState.Normal, f.State);
        Assert.True(f.Window.NeedsRedraw);
        f.Window.Redrawn();
        Assert.False(f.Window.NeedsRedraw);
    }

    [Fact]
    public void ADisplayChangeOfAShownWindowNeedsNoRebuildUnlessTheControlSaidItFailed()
    {
        var f = new Fake();
        f.Window.DisplayChanged();
        Assert.False(f.Window.NeedsRedraw);
        f.Window.DrawingLost(); // WebView2's rebuild threw (LauncherLog.FromDisplayChange)
        Assert.True(f.Window.NeedsRedraw);
    }

    // #2311: display changes one after another, each with a failed rebuild: each gets its page, the cap of one change does not hold the next
    [Fact]
    public void DisplayChangesInARowEachBuildThePageAgain()
    {
        var f = new Fake();
        for (var change = 0; change <= GameWindow.MaxRebuilds; change++)
        {
            f.Window.DisplayChanged();
            f.Window.DrawingLost();
            Assert.True(f.Window.NeedsRedraw);
            f.Window.Redrawn();
            Assert.False(f.Window.NeedsRedraw);
        }
    }

    // #2311: a change while the page is being rebuilt: before the quiet display both are one rebuild, and a failure after it (the new page's) gets another
    [Fact]
    public void ADisplayChangeWhileThePageIsBeingRebuiltIsNotLost()
    {
        var f = new Fake();
        f.Window.DrawingLost();
        f.Window.DisplayChanged(); // the next change while the rebuild still waits for a quiet display
        f.Window.DrawingLost();
        f.Window.Redrawn();
        Assert.False(f.Window.NeedsRedraw);
        f.Window.DisplayChanged();
        f.Window.DrawingLost();
        Assert.True(f.Window.NeedsRedraw);
    }

    [Fact]
    public void AMinimizedWindowIsNotRebuiltUntilItIsShown()
    {
        var f = new Fake(WindowState.Minimized);
        f.Window.DisplayChanged(); // minimized by hand, no game
        Assert.False(f.Window.NeedsRedraw);
        f.State = WindowState.Normal;
        Assert.True(f.Window.NeedsRedraw);
    }

    [Fact]
    public void AStartedGameCostsAtMostTwoRebuildsAndTheNextStartCountsAgain()
    {
        var f = new Fake();
        for (var i = 0; i < 3; i++) { f.Window.DrawingLost(); if (f.Window.NeedsRedraw) f.Window.Redrawn(); }
        f.Window.DrawingLost();
        Assert.False(f.Window.NeedsRedraw);
        f.Game.Ended(f.Game.Started());
        f.Window.DrawingLost();
        Assert.True(f.Window.NeedsRedraw);
    }

    // #2172: the graphics process of the page failed during a hunt: the page is built again when the window is shown after the game, not while it is minimized
    [Fact]
    public void AFailedGraphicsProcessDuringAHuntBuildsThePageAgainAfterTheGame()
    {
        var f = new Fake();
        var start = f.Game.Started();
        Assert.Equal(MainWindow.Recovery.Redraw, f.Window.PageFailed(MainWindow.Recovery.Redraw, DateTime.UtcNow));
        Assert.False(f.Window.NeedsRedraw);
        f.Game.Ended(start);
        Assert.True(f.Window.NeedsRedraw);
    }

    // #2172: a page that keeps failing is not loaded or built for ever
    [Theory]
    [InlineData(MainWindow.Recovery.Reload)]
    [InlineData(MainWindow.Recovery.Recreate)]
    [InlineData(MainWindow.Recovery.Redraw)]
    public void FailuresInARowGetTwoRecoveriesAndALaterOneCountsAnew(MainWindow.Recovery wanted)
    {
        var f = new Fake();
        var at = DateTime.UtcNow;
        MainWindow.Recovery Fail(TimeSpan after)
        {
            var now = f.Window.PageFailed(wanted, at += after);
            if (f.Window.NeedsRedraw && now == MainWindow.Recovery.Redraw) f.Window.Redrawn(); // the quiet display after it
            return now;
        }
        Assert.Equal(wanted, Fail(TimeSpan.Zero));
        Assert.Equal(wanted, Fail(TimeSpan.FromSeconds(5)));
        Assert.Equal(MainWindow.Recovery.None, Fail(TimeSpan.FromSeconds(5)));
        Assert.Equal(MainWindow.Recovery.None, Fail(GameWindow.FailureRow)); // still the same row: it is measured from the last failure
        Assert.Equal(wanted, Fail(GameWindow.FailureRow + TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void APageLeftAloneAfterARowOfFailuresIsBuiltAgainAfterTheNextGame()
    {
        var f = new Fake();
        var now = DateTime.UtcNow;
        for (var i = 0; i < 3; i++) f.Window.PageFailed(MainWindow.Recovery.Reload, now);
        Assert.False(f.Window.NeedsRedraw);
        f.Game.Ended(f.Game.Started());
        Assert.True(f.Window.NeedsRedraw);
    }

    // #2172: a page left alone is black and offers nothing to click: the window coming back from minimized builds it once more, each time the player does that
    [Fact]
    public void APageLeftAloneIsBuiltOnceMoreEachTimeTheWindowComesBack()
    {
        var f = new Fake();
        var now = DateTime.UtcNow;
        for (var i = 0; i < 3; i++) f.Window.PageFailed(MainWindow.Recovery.Recreate, now);
        f.Window.Changed();
        Assert.False(f.Window.NeedsRedraw); // still shown: nothing happens by itself
        for (var i = 0; i < 2; i++)
        {
            f.State = WindowState.Minimized; f.Window.Changed();
            f.State = WindowState.Normal; f.Window.Changed();
            Assert.True(f.Window.NeedsRedraw);
            f.Window.Redrawn();
            Assert.False(f.Window.NeedsRedraw);
            Assert.Equal(MainWindow.Recovery.None, f.Window.PageFailed(MainWindow.Recovery.Recreate, now));
            Assert.False(f.Window.NeedsRedraw);
        }
    }

    // #2172: "unresponsive" is raised while a PC is busy; a page that answers again is not built again the next time the window comes back
    [Fact]
    public void APageThatAnswersAgainIsNotLeftAlone()
    {
        var f = new Fake();
        var now = DateTime.UtcNow;
        for (var i = 0; i < 3; i++) f.Window.PageFailed(MainWindow.Recovery.Reload, now);
        f.Window.PageAnswered();
        f.State = WindowState.Minimized; f.Window.Changed();
        f.State = WindowState.Normal; f.Window.Changed();
        Assert.False(f.Window.NeedsRedraw);
    }

    // #2172: loading the page again keeps the old control, so it brings no drawing back that a graphics failure took
    [Fact]
    public void APageLoadedAgainLaterKeepsTheWayBackOfAGraphicsFailure()
    {
        var f = new Fake();
        var now = DateTime.UtcNow;
        for (var i = 0; i < 3; i++)
        {
            f.Window.PageFailed(MainWindow.Recovery.Redraw, now);
            if (f.Window.NeedsRedraw) f.Window.Redrawn();
        }
        Assert.Equal(MainWindow.Recovery.Reload, f.Window.PageFailed(MainWindow.Recovery.Reload, now + GameWindow.FailureRow + TimeSpan.FromSeconds(1)));
        f.State = WindowState.Minimized; f.Window.Changed();
        f.State = WindowState.Normal; f.Window.Changed();
        Assert.True(f.Window.NeedsRedraw);
    }

    // #2172: a driver reset may raise a display change too, which must not start the count of failures again
    [Fact]
    public void ADisplayChangeDoesNotStartTheCountOfFailuresAgain()
    {
        var f = new Fake();
        var now = DateTime.UtcNow;
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(MainWindow.Recovery.Redraw, f.Window.PageFailed(MainWindow.Recovery.Redraw, now));
            f.Window.DisplayChanged();
            f.Window.Redrawn();
        }
        f.Window.DisplayChanged();
        Assert.Equal(MainWindow.Recovery.None, f.Window.PageFailed(MainWindow.Recovery.Redraw, now));
        Assert.False(f.Window.NeedsRedraw);
    }

    // #2172: the sign-in is asked for when the rebuild is about to happen: one started after the failure is not cut off either, also not by the rebuild of a page left alone that still runs
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void TheRebuildAfterAFailedGraphicsProcessWaitsForASignIn(int failures)
    {
        var f = new Fake();
        var now = DateTime.UtcNow;
        for (var i = 0; i < failures; i++)
        {
            if (f.Window.NeedsRedraw) f.Window.Redrawn();
            f.Window.PageFailed(MainWindow.Recovery.Redraw, now);
        }
        f.State = WindowState.Minimized; f.Window.Changed();
        f.State = WindowState.Normal; f.Window.Changed();
        Assert.False(f.Window.HeldBySignIn);
        f.SigningIn = true;
        Assert.True(f.Window.HeldBySignIn);
        f.SigningIn = false;
        Assert.False(f.Window.HeldBySignIn);
        Assert.True(f.Window.NeedsRedraw);
    }

    // #2172: the page of a dead renderer or browser process is gone with its sign-in: nothing waits
    [Theory]
    [InlineData(MainWindow.Recovery.Reload)]
    [InlineData(MainWindow.Recovery.Recreate)]
    public void ADeadPageIsRecoveredAtOnceDuringASignIn(MainWindow.Recovery wanted)
    {
        var f = new Fake { SigningIn = true };
        var now = DateTime.UtcNow;
        Assert.Equal(wanted, f.Window.PageFailed(wanted, now));
        f.Window.PageFailed(wanted, now);
        f.Window.PageFailed(wanted, now); // left alone
        f.State = WindowState.Minimized; f.Window.Changed();
        f.State = WindowState.Normal; f.Window.Changed();
        Assert.True(f.Window.NeedsRedraw);
        Assert.False(f.Window.HeldBySignIn);
    }

    // #2172: launcher.log names the latest cause of the rebuild
    [Fact]
    public void TheReasonOfARebuildIsTheLatestOne()
    {
        var f = new Fake();
        f.Window.PageFailed(MainWindow.Recovery.Redraw, DateTime.UtcNow);
        Assert.Contains("graphics process", f.Window.Why);
        f.Window.PageFailed(MainWindow.Recovery.Recreate, DateTime.UtcNow); // replaced before the rebuild
        f.State = WindowState.Minimized;
        f.Window.DisplayChanged();
        Assert.Contains("display change", f.Window.Why);
    }

    // #1749: the player brings the launcher back during the hunt: the page is built again then, not when the game has ended
    [Fact]
    public void AWindowBroughtBackByHandDuringTheGameBuildsThePageAgain()
    {
        var f = new Fake();
        f.Game.Started();
        Assert.Equal(WindowState.Minimized, f.State);
        f.Window.DisplayChanged(); // the game's display mode change
        Assert.False(f.Window.NeedsRedraw); // still minimized
        f.State = WindowState.Normal; // Alt+Tab
        Assert.True(f.Window.NeedsRedraw);
        f.Window.Redrawn();
        Assert.False(f.Window.NeedsRedraw);
    }

    [Fact]
    public void ARunningGameCostsAtMostTwoRebuildsToo()
    {
        var f = new Fake();
        var start = f.Game.Started();
        f.State = WindowState.Normal;
        var rebuilt = 0;
        for (var i = 0; i < 5; i++) { f.Window.DrawingLost(); if (f.Window.NeedsRedraw) { f.Window.Redrawn(); rebuilt++; } }
        Assert.Equal(2, rebuilt);
        // the hunt's rebuilds do not use up the repair after the game (#1325): its display change comes with the window minimized again
        f.State = WindowState.Minimized;
        f.Window.DisplayChanged();
        f.Game.Ended(start);
        Assert.True(f.Window.NeedsRedraw);
    }

    // #2056: every alt-tab of a hunt is a new display change; a rebuild after which the page draws must not use up the cap
    [Fact]
    public void FiveDisplayChangesInOneHuntEachGetTheirRebuild()
    {
        var f = new Fake();
        f.Game.Started();
        var rebuilt = 0;
        for (var i = 0; i < 5; i++)
        {
            f.State = WindowState.Minimized;
            f.Window.DisplayChanged();
            f.State = WindowState.Normal;
            if (f.Window.NeedsRedraw) { f.Window.Redrawn(); rebuilt++; } // the page draws: no DrawingLost follows
            Assert.False(f.Window.NeedsRedraw);
        }
        Assert.Equal(5, rebuilt);
    }

    [Fact]
    public void ADriverThatFailsEveryRebuildStopsAtTheCapAndNewDisplayChangeTriesAgain()
    {
        var f = new Fake();
        f.Game.Started();
        f.State = WindowState.Normal;
        f.Window.DisplayChanged();
        f.Window.DrawingLost();
        var rebuilt = 0;
        for (var i = 0; i < 6; i++) { if (f.Window.NeedsRedraw) { f.Window.Redrawn(); rebuilt++; } f.Window.DrawingLost(); }
        Assert.Equal(GameWindow.MaxRebuilds, rebuilt);
        Assert.True(f.Window.CapReached);
        f.Window.DisplayChanged();
        f.Window.DrawingLost();
        Assert.True(f.Window.NeedsRedraw);
    }

    [Fact]
    public void TheCloseQuestionHoldsTheRebuild()
    {
        var f = new Fake();
        f.Window.DrawingLost();
        f.Window.Asking = true;
        Assert.False(f.Window.NeedsRedraw);
    }
}
