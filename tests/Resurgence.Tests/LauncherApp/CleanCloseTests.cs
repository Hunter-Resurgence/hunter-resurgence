using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Launcher;

namespace Resurgence.Tests.LauncherApp;

/// <summary>#1256: the window closes after its clean-up, also when the clean-up is done at once (no page: the restart without hardware acceleration) or hangs.</summary>
public class CleanCloseTests
{
    /// <summary>Closes a window with a <see cref="CleanClose"/> on a UI thread of its own and returns what happened: how often the clean-up ran, whether the window closed, the exception the dispatcher saw, how deep the Closing event was nested at most.
    /// <paramref name="answered"/> is told, on that thread, how many closes the window has answered so far.</summary>
    static (int Runs, bool Closed, Exception? Error, int MaxClosingDepth) Run(Func<Task> cleanUp, TimeSpan timeout, int closes = 1, Action<int>? answered = null)
    {
        var (runs, closed, error, depth, maxDepth, answers) = (0, false, (Exception?)null, 0, 0, 0);
        var thread = new Thread(() =>
        {
            var w = new Window { ShowActivated = false, Left = -10000, Top = -10000, Width = 50, Height = 50 };
            var clean = new CleanClose(w, () => { runs++; return cleanUp(); }, timeout, NullLogger.Instance);
            // a close that never comes is a failed test, not a hang. Its time counts anew from each close the window answers: a PC that stood still before one has not used it up
            var guard = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            guard.Tick += (_, _) => w.Dispatcher.InvokeShutdown();
            w.Closing += (_, e) => { guard.Stop(); guard.Start(); maxDepth = Math.Max(maxDepth, ++depth); clean.OnClosing(e); depth--; answered?.Invoke(++answers); };
            w.Closed += (_, _) => { closed = true; w.Dispatcher.InvokeShutdown(); };
            w.Dispatcher.UnhandledException += (_, e) => { error = e.Exception; e.Handled = true; w.Dispatcher.InvokeShutdown(); };
            w.Show();
            // the title bar's X: WM_CLOSE
            var handle = new System.Windows.Interop.WindowInteropHelper(w).Handle;
            for (var i = 0; i < closes; i++) PostMessage(handle, 0x0010, 0, 0);
            guard.Start();
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        return (runs, closed, error, maxDepth);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    [Fact]
    public void ACleanUpThatIsDoneAtOnceStillClosesTheWindow()
    {
        var (runs, closed, error, _) = Run(() => Task.CompletedTask, TimeSpan.FromSeconds(5));
        Assert.Null(error);
        Assert.True(closed);
        Assert.Equal(1, runs);
    }

    [Fact]
    public void ACleanUpThatFailsStillClosesTheWindow()
    {
        var (_, closed, error, _) = Run(() => throw new InvalidOperationException("no page"), TimeSpan.FromSeconds(5));
        Assert.Null(error);
        Assert.True(closed);
    }

    [Fact]
    public void ACleanUpThatHangsIsGivenUpAfterTheTimeout()
    {
        var (_, closed, error, _) = Run(() => new TaskCompletionSource().Task, TimeSpan.FromMilliseconds(200));
        Assert.Null(error);
        Assert.True(closed);
    }

    [Fact]
    public void ASecondCloseWhileCleaningUpRunsTheCleanUpOnce()
    {
        // the clean-up ends once the window has answered the three closes: all of them came while it ran, whatever the PC's load, and no thread of the pool has to end it
        var cleaned = new TaskCompletionSource();
        var (runs, closed, _, _) = Run(() => cleaned.Task, TimeSpan.FromSeconds(5), closes: 3, answered: n => { if (n == 3) cleaned.SetResult(); });
        Assert.True(closed);
        Assert.Equal(1, runs);
    }

    // a clean-up that is already done must not close the window from inside its Closing event (WPF would raise Closing again, nested)
    [Fact]
    public void TheFinalCloseComesAfterTheClosingEventHasReturned()
    {
        var (_, closed, error, depth) = Run(() => Task.CompletedTask, TimeSpan.FromSeconds(5));
        Assert.Null(error);
        Assert.True(closed);
        Assert.Equal(1, depth);
    }

    // #1256: a game that starts while the page is being cleaned up must not bring the question over the hidden window
    [Theory]
    [InlineData(false, false, false, true, true)]   // a running game, nothing begun: ask
    [InlineData(true, false, false, true, false)]   // answered
    [InlineData(false, true, false, true, false)]   // cleaning up, the game started meanwhile: no question
    [InlineData(false, false, true, true, false)]   // Windows shutdown or sign-out
    [InlineData(false, false, false, false, false)] // no game
    public void TheQuestionIsAskedOnlyBeforeTheCleanUp(bool closing, bool cleaning, bool ending, bool gameRunning, bool asks) =>
        Assert.Equal(asks, MainWindow.Asks(closing, cleaning, ending, () => gameRunning));
}
