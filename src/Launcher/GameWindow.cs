using System.Windows;
using System.Windows.Threading;
using Resurgence.Ui.Modals;

namespace Resurgence.Launcher;

/// <summary>
/// #1271: the launcher window follows <see cref="RunningGame"/>, the one state that already covers overlapping starts (true from a start until the LATEST start's watch has ended, also when the game never appeared or its watch failed).
/// On the edge to running the window is minimized (with the Game settings' box on); on the edge back it returns to the state it had before and comes to the front, before the exit dialogs, so they show. <see cref="Sync"/> runs on the UI thread
/// (<see cref="MainWindow"/> calls it from <see cref="RunningGame.Changed"/> through <see cref="OnUi"/>); it reads the state, so a burst of changes is one edge or none.
/// </summary>
/// <param name="enabled">The box "Minimize the launcher while the game runs", read at the edge to running.</param>
/// <param name="get">The window's state now.</param>
/// <param name="set">Sets the window's state.</param>
/// <param name="activate">Brings the window to the front.</param>
/// <param name="maximized">The window's state at its creation.</param>
/// <param name="signingIn">A sign-in waits for the player's browser now (<see cref="HeldBySignIn"/>).</param>
public sealed class GameWindow(RunningGame game, Func<bool> enabled, Func<WindowState> get, Action<WindowState> set, Action activate, bool maximized = false, Func<bool>? signingIn = null)
{
    /// <summary>The last state that was not minimized was Maximized: what the window goes back to (and what the next start saves).</summary>
    public bool Maximized { get; private set; } = maximized;

    /// <summary>The close question is open: it keeps the window minimized when answered No, and holds the move to minimized of a start, and the restore of a game that closes meanwhile, until its answer.</summary>
    public bool Asking { get; set; }

    bool running, minimizedByUs, restorePending, drawingLost;
    int rebuilds;
    // #2172: the recoveries after failed processes of the page are counted on their own, by time only: a display change, which a driver reset may raise too, does not start the count again
    int recoveries;
    DateTime lastFailure;
    /// <summary><c>graphics</c>: a graphics process failed and no new control has replaced the page since (its rebuild is due, or it was left alone). <c>dead</c>: the page was left alone after its renderer or browser process failed.</summary>
    bool minimized, graphics, dead;
    const string AfterDisplayChange = "The page lost its drawing after a display change";

    /// <summary>How long the display and the window have to be quiet before the page control is built again (<see cref="NeedsRedraw"/>): a game ending changes the display mode a moment after its window has gone.</summary>
    public static readonly TimeSpan RedrawQuiet = TimeSpan.FromSeconds(2);

    /// <summary>The most page rebuilds in a row after one display change (#2056): a driver that keeps failing must not make the page flash for ever. A new display change counts again, so a hunt with many alt-tabs rebuilds the page each time.
    /// Also the most recoveries in a row after failed processes of the page (<see cref="PageFailed"/>).</summary>
    public const int MaxRebuilds = 2;

    /// <summary>Failures of the page's processes less than this apart are one row, which gets <see cref="MaxRebuilds"/> recoveries (#2172).</summary>
    public static readonly TimeSpan FailureRow = TimeSpan.FromMinutes(1);

    /// <summary>The rebuilds since the last display change.</summary>
    public int Rebuilds => rebuilds;

    /// <summary>Why the page last lost its drawing, for launcher.log.</summary>
    public string Why { get; private set; } = AfterDisplayChange;

    /// <summary>A process of the page failed (#2172): what the launcher does about it now. A page that keeps failing is left alone after <see cref="MaxRebuilds"/> recoveries in a row (None); minimizing the window and showing it again then builds it once more (<see cref="Changed"/>).</summary>
    /// <param name="wanted">What this kind of failure needs (<see cref="MainWindow.Recover"/>).</param>
    public MainWindow.Recovery PageFailed(MainWindow.Recovery wanted, DateTime now)
    {
        if (wanted == MainWindow.Recovery.None) return wanted;
        if (now - lastFailure > FailureRow) recoveries = 0;
        lastFailure = now;
        if (recoveries >= MaxRebuilds)
        {
            if (wanted == MainWindow.Recovery.Redraw) graphics = true;
            else dead = true;
            return MainWindow.Recovery.None;
        }
        if (wanted == MainWindow.Recovery.Redraw)
        {
            rebuilds = 0; // a display change's rebuilds do not use up this one
            graphics = true; // the recovery is counted when it happens (Redrawn): several failures before it are one
            Lost("The page's graphics process ended");
            return wanted;
        }
        recoveries++;
        dead = false;
        if (wanted == MainWindow.Recovery.Recreate) drawingLost = graphics = false; // a new control; a page loaded again keeps the old control, and what its drawing lost
        return wanted;
    }

    /// <summary>The page that stopped responding answers again: it is not dead.</summary>
    public void PageAnswered() => dead = false;

    /// <summary>#1325: WebView2's control rebuilds its Direct3D devices on a display change, and cannot while the window is minimized (a game starting or ending switches the display mode then, #1279): the page stays black once the window is back.</summary>
    public void DisplayChanged() { rebuilds = 0; if (get() == WindowState.Minimized) Lost(AfterDisplayChange); }

    /// <summary>The control reported that its rebuild after a display change failed (<see cref="LauncherLog.FromDisplayChange"/>).</summary>
    public void DrawingLost() => Lost(AfterDisplayChange);

    void Lost(string why) { drawingLost = true; Why = why; }

    /// <summary>The page control has to be built again: its drawing was lost, the window is shown (after a game, or brought back by hand during one, #1749: the swap of the control touches only the window's own content, never the game or the window's focus, order or state) and no question is open.</summary>
    public bool NeedsRedraw => drawingLost && rebuilds < MaxRebuilds && !Asking && get() != WindowState.Minimized;

    /// <summary>The page is black, the window is shown and the cap stopped the rebuild.</summary>
    public bool CapReached => drawingLost && rebuilds >= MaxRebuilds && !Asking && get() != WindowState.Minimized;

    /// <summary>The rebuild is due but waits: it would cancel the sign-in that the living page waits for (#2172). Asked again when the rebuild is about to happen; a page whose renderer or browser is gone is not held.</summary>
    public bool HeldBySignIn => graphics && !dead && NeedsRedraw && signingIn?.Invoke() == true;

    /// <summary>The page control was built again.</summary>
    public void Redrawn()
    {
        if (graphics) recoveries++;
        drawingLost = graphics = dead = false;
        rebuilds++;
    }

    /// <summary>The window's state changed (<c>StateChanged</c>).</summary>
    public void Changed()
    {
        var now = get();
        if (now == WindowState.Minimized) { minimized = true; return; }
        Maximized = now == WindowState.Maximized;
        // #2172: a page left alone is black and offers nothing to click: each time the window comes back it gets one more rebuild (the player's own doing, so no loop)
        if (minimized && !drawingLost && (graphics || dead)) { rebuilds = 0; Lost("The page was left alone after failures in a row"); }
        minimized = false;
    }

    /// <summary>A minimized window goes back to the state it had before; one that is shown (restored by hand) stays as it is.</summary>
    public static WindowState Back(WindowState now, bool wasMaximized) => now != WindowState.Minimized ? now : wasMaximized ? WindowState.Maximized : WindowState.Normal;

    /// <summary>How <see cref="MainWindow"/> answers <see cref="RunningGame.Changed"/>: at once on the UI thread (a start, from the page: its edge is never queued behind a quick exit's, which would read both as no change),
    /// posted from any other thread (a game's end, from the watch's pool thread, never waits for the UI thread, #1482). The exit dialog's render is posted to the same queue after it, so the restore still comes first.</summary>
    public static void OnUi(Dispatcher ui, Action sync)
    {
        if (ui.CheckAccess()) sync();
        else ui.InvokeAsync(sync);
    }

    public void Sync()
    {
        if (game.Running == running) return;
        running = game.Running;
        if (running)
        {
            rebuilds = 0;
            // a start: once. A player who restores the window by hand keeps it until the game closes. The close question can be open already (it opens for the running process, a moment before the start is reported):
            // the move waits for its answer (No minimizes), but the exit stays ours
            if (!(minimizedByUs = enabled())) return;
            Changed(); // the state to go back to
            if (!Asking) set(WindowState.Minimized);
        }
        else
        {
            rebuilds = 0; // the rebuilds of the hunt do not use up the one the game's own display change at its end may need (#1325)
            if (minimizedByUs) Restore();
        }
    }

    void Restore()
    {
        // the close question is open: its answer decides (Answered)
        if (Asking) { restorePending = true; return; }
        minimizedByUs = false;
        set(Back(get(), Maximized));
        activate();
    }

    /// <summary>The state the close question is shown in: a dialog centres on a visible owner, and the remembered state is kept (Normal would forget a maximized window).</summary>
    public WindowState ForQuestion() => Back(get(), Maximized);

    /// <summary>The question was answered No: minimized again, unless the game closed while it was open (its exit dialog is waiting in this window); null: stays as it is. Ends the question.</summary>
    public WindowState? Answered()
    {
        Asking = false;
        var closed = restorePending;
        restorePending = false;
        if (closed) minimizedByUs = false;
        return closed ? null : WindowState.Minimized;
    }
}
