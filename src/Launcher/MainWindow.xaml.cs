using Microsoft.AspNetCore.Components.WebView.Wpf;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Input;
using Resurgence.Services;
using Resurgence.Ui.Modals;

namespace Resurgence.Launcher;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        // dev aid: resurgence-launcher.exe --mock=patch:new-patch shows a patch state, --mock=settings:first the first start dialog, --mock=session:signup an account without a username
        var mock = Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith("--mock="))?[7..];
        var server = Settings.Load().ServerUrl;
        var services = LauncherServices.Build(mock, server);
        if (mock is null && server is not null) _ = LauncherServices.Keys.Get();  // the device key, opened or made in the background before a page needs it (docs/launcher.md#device-key)
        this.services = services;
        log = services.GetRequiredService<ILogger<MainWindow>>();
        env = services.GetRequiredService<LauncherEnv>();
        // #1725: the netlogs of earlier runs go into the game's logs folder, the oldest are deleted
        if (mock is null && env.ClientFolder is { } clientFolder) _ = GameLog.TidyLater(clientFolder, env.Log);
        InitializeComponent();
        clean = new(this, CleanUp, CleanUpTimeout, log);
        startPath = Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith("--route="))?[8..] ?? "/splash";
        Content = NewBlazor();
        // a driver that cannot draw leaves the window black without any failure: no first successful navigation after the timeout is reported too (counted from the browser's start, NewBlazor: a window started minimized starts it once shown)
        // not over the close question (asking): that one is about a running game
        // also the only catch when the browser environment cannot be created at all: no CoreWebView2InitializationCompleted comes then
        late.Tick += (_, _) => { late.Stop(); if (!pageLoaded && !gameWindow.Asking && !clean.Cleaning) ShowProblem(WebViewStart.Problem.NotLoaded, null); };
        Title += " v" + LauncherEnv.AppVersion;
        // dev aid: resurgence-launcher.exe --route=/store opens that route first
        // the window opens where it was closed (on a screen that is still there); else it is sized so that the page area is exactly 1280x760, as in every reference picture
        // ponytail: one rectangle around all monitors, so a corner no monitor covers counts as on screen; test each monitor (EnumDisplayMonitors) if players get lost there
        if (env.Prefs.Window is { } place && place.OnScreen(new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight)))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            (Left, Top, Width, Height) = (place.Left, place.Top, place.Width, place.Height);
            if (place.Maximized) WindowState = WindowState.Maximized;
        }
        // the window's own drawing area, not the page: a page that has not started is collapsed (PageVisibility) and has no size
        else Loaded += (_, _) => { var area = (FrameworkElement)System.Windows.Media.VisualTreeHelper.GetChild(this, 0); Width += 1280 - area.ActualWidth; Height += 760 - area.ActualHeight; };
        // the close-game answer minimizes before closing: the last state that was not minimized is the one to keep
        // #1271: the window follows the one RunningGame (minimized from a start until the game has closed), see GameWindow.OnUi
        running = services.GetRequiredService<RunningGame>();
        gameWindow = new(running, () => env.Prefs.MinimizeWhileRunning, () => WindowState, s => WindowState = s, () => Activate(), WindowState == WindowState.Maximized, () => SigningIn);
        StateChanged += (_, _) => gameWindow.Changed();
        running.Changed += () => GameWindow.OnUi(Dispatcher, () => { gameWindow.Sync(); RedrawSoon(); });
        var startQuestion = services.GetRequiredService<StartQuestion>();
        startQuestion.Changed += () => Dispatcher.InvokeAsync(() => Notice(startQuestion.Open is not null));
        // #1171: the page control (WebView2CompositionControl) keeps drawing a minimized window's page and copying every frame; hidden, the browser stops drawing it (document.hidden) until the window is shown again.
        // A control built before the window is shown or while it is minimized (a start minimized, the busy-start retry, the browser-process recovery) waits collapsed until the window is shown (PageVisibility, #1831)
        Loaded += (_, _) => ShowPage();
        SourceInitialized += (_, _) => AddReportToSystemMenu();
        StateChanged += (_, _) => { ShowPage(); RedrawSoon(); };
        // #1325: a display change (the game switching its display mode when it starts and ends) while the window is minimized leaves the page control without its Direct3D devices: the rebuild WebView2 runs fails on a window without a drawing area,
        // or is not reported when it gives up, and the page stays black once the window is back. The control is built again when the window is shown (after the game, or brought back by hand during it, #1749) and the display is quiet
        redraw.Tick += (_, _) =>
        {
            redraw.Stop();
            if (clean.Cleaning || Content is null) return; // null: the restart without hardware acceleration has taken the page away
            if (gameWindow.HeldBySignIn) { redraw.Start(); return; } // asked again in a moment
            if (!gameWindow.NeedsRedraw) { if (gameWindow.CapReached) log.LogWarning("page still black: rebuild cap reached"); return; }
            gameWindow.Redrawn();
            log.LogWarning("{Why}: building the page again ({N} of {Max})", gameWindow.Why, gameWindow.Rebuilds, GameWindow.MaxRebuilds);
            RecreatePage();
        };
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        Dispatcher.UnhandledException += (_, e) => { if (LauncherLog.FromDisplayChange(e.Exception)) { gameWindow.DrawingLost(); RedrawSoon(); } };
        // closing while the game runs closes the game too, so the player is asked; Windows shutdown and sign-out are never held up
        Application.Current.SessionEnding += (_, _) => { ending = true; running.LauncherClosing = true; services.GetRequiredService<StartRetry>().Close(); }; // Windows ends the session: the game's exit is no news, and no cleanup may start
        _ = env.Gamma.RecoverAsync(TimeSpan.FromSeconds(1)); // a ramp a launcher that was killed left on the display (#1710)
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.IsTerminating) env.Gamma.Stop(); }; // an exception that ends the launcher puts the ramp back too
        Closed += (_, _) =>
        {
            env.Gamma.Stop(); // the ramp back, and no worker sets it again
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            Application.Current.Shutdown(); // App.ShutdownMode: the window decides when the launcher ends
        };
        Closing += (_, e) =>
        {
            // a start waiting on its question (docs/launcher.md#start-again) is given up; the window closes once its game is ended and the server told that the hunt is over
            if (services.GetRequiredService<StartQuestion>() is { Open: not null } question)
            {
                e.Cancel = true;
                var cancelled = question.CancelAsync();
                Dispatcher.InvokeAsync(async () => { await Task.WhenAny(cancelled, Task.Delay(TimeSpan.FromSeconds(5))); Close(); });
                return;
            }
            // closing with the game this launcher started running asks; a game it did not start (#1812) is nothing to close
            if (Asks(closing, clean.Cleaning, ending, () => GameOwner.Launcher.Running))
            {
                e.Cancel = true;
                // the dialog opens after this event: a window cannot own a dialog while it is closing
                if (!gameWindow.Asking) Dispatcher.InvokeAsync(Ask);
                return;
            }
            // #1256: the page is cleaned up first, while the window and its message loop still run; the window then closes again
            services.GetRequiredService<StartRetry>().Close(); // no blocked start is tried again while the page is cleaned up
            if (!clean.Cleaning) RememberPlace();
            clean.OnClosing(e);
        };
    }

    readonly LauncherEnv env;
    readonly IServiceProvider services;
    readonly ILogger<MainWindow> log;
    string startPath;
    readonly System.Windows.Threading.DispatcherTimer redraw = new() { Interval = GameWindow.RedrawQuiet };
    readonly System.Windows.Threading.DispatcherTimer late = new() { Interval = WebViewStart.LoadTimeout };

    /// <summary>The longest the launcher waits for its page to stop when it closes.</summary>
    static readonly TimeSpan CleanUpTimeout = TimeSpan.FromSeconds(5);

    // the event comes on the thread that started SystemEvents
    void OnDisplaySettingsChanged(object? sender, EventArgs e) => Dispatcher.InvokeAsync(() => { gameWindow.DisplayChanged(); RedrawSoon(); });

    /// <summary>Waits for the display to be quiet (<see cref="GameWindow.RedrawQuiet"/> after the last change of state) before <see cref="GameWindow.NeedsRedraw"/> is asked.</summary>
    void RedrawSoon() { redraw.Stop(); redraw.Start(); }
    BlazorWebView Blazor => (BlazorWebView)Content;

    /// <summary>The window's state as the page sees it: minimized until the window is shown (Loaded), as WPF lays out the page before it knows whether the window opens minimized.</summary>
    WindowState PageWindow => IsLoaded ? WindowState : WindowState.Minimized;

    void ShowPage() { if (Content is BlazorWebView page) page.Visibility = PageVisibility(PageWindow, started: page.WebView is not null); }

    /// <summary>The page control's visibility: shown in a window that is not minimized; in a minimized one hidden (#1171: the browser stops drawing), or collapsed while its browser has not <paramref name="started"/> (#1831): WebView2's control makes its
    /// Direct3D device when it is laid out, and that fails on a minimized window (it has no drawing area), which closed a launcher started minimized. Collapsed, it is not laid out, and starts when the window is shown.</summary>
    public static Visibility PageVisibility(WindowState window, bool started) => window != WindowState.Minimized ? Visibility.Visible : started ? Visibility.Hidden : Visibility.Collapsed;

    BlazorWebView NewBlazor()
    {
        // the load check runs from the first browser start (BlazorWebViewInitializing; Start leaves a running deadline alone, so a page rebuilt in a shown window gets no new time). A page built collapsed in a minimized window starts nothing until the window
        // is shown: its check starts with it then, so no question over a minimized window
        if (PageWindow == WindowState.Minimized) late.Stop();
        var b = new BlazorWebView { HostPage = @"wwwroot\index.html", Services = services, StartPath = startPath, Visibility = PageVisibility(PageWindow, started: false) };
        b.RootComponents.Add(new RootComponent { Selector = "head::after", ComponentType = typeof(Microsoft.AspNetCore.Components.Web.HeadOutlet) });
        b.RootComponents.Add(new RootComponent { Selector = "#app", ComponentType = typeof(Routes) });
        b.BlazorWebViewInitializing += (_, e) =>
        {
            if (!pageLoaded) late.Start();
            if (LauncherProfile.Current.WebViewFolder is { } folder) e.UserDataFolder = folder;
            if (env.Prefs.DisableGpu) e.EnvironmentOptions = new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = WebViewStart.NoGpuArgument };
            // before the browser starts, so that a failed start is heard; once the page has loaded, a control that is created again after a crash (OnProcessFailed) is no start problem: the game's question stays with Closing
            b.WebView.CoreWebView2InitializationCompleted += (_, c) =>
            {
                if (c.IsSuccess || pageLoaded) return;
                var problem = WebViewStart.Classify(c.InitializationException);
                // an older browser process still holds the user data folder: it ends by itself, so the control is built once more before anything is said
                if (problem == WebViewStart.Problem.Busy && !busyRetried) { busyRetried = true; RebuildAfterBusy(c.InitializationException); }
                else ShowProblem(problem, c.InitializationException);
            };
        };
        b.BlazorWebViewInitialized += (_, e) =>
        {
            e.WebView.CoreWebView2.ProcessFailed += (_, f) => OnProcessFailed(f.ProcessFailedKind, f.Reason.ToString(), f.ExitCode);
            e.WebView.CoreWebView2.NavigationCompleted += (_, n) => pageLoaded |= n.IsSuccess;
            // #1482: after an unhandled exception Blazor stops the page for good (it answers nothing, a still picture); index.html tells when Blazor shows its error marker. The exception itself is logged later, with its stack, as an unobserved task's
            // the page that sent it, without its query (a sign-in link's code)
            e.WebView.CoreWebView2.WebMessageReceived += (_, m) => { if (m.TryGetWebMessageAsString() == "page-stopped") log.LogError("The page stopped after an unhandled exception at {Page}", new Uri(m.Source).AbsolutePath); };
            // the browser process outlives its control: the restart waits for it (a new environment with other browser arguments fails while it still runs)
            var exited = new TaskCompletionSource();
            e.WebView.CoreWebView2.Environment.BrowserProcessExited += (_, _) => exited.TrySetResult();
            browserExited = exited.Task;
        };
        return b;
    }

    bool pageLoaded, problemShown, busyRetried;
    Task? browserExited; // null: the browser never started, or failed to start (then its processes are looked for, see RestartWithoutGpu)

    void RebuildAfterBusy(Exception? cause) => Dispatcher.InvokeAsync(async () =>
    {
        log.LogWarning(cause, "WebView2 is busy with an earlier start (ERROR_INVALID_STATE): building the page again in {Seconds} seconds", WebViewStart.BusyDelay.TotalSeconds);
        late.Stop(); // the one retry has its own check, from its browser start: the first one must not report while the retry waits
        await Task.Delay(WebViewStart.BusyDelay);
        var old = Content as BlazorWebView;
        Content = NewBlazor();
        if (old is IAsyncDisposable d)
            try { await d.DisposeAsync(); }
            catch (Exception e) when (e is not OutOfMemoryException) { log.LogWarning(e, "the WebView2 page that failed to start did not clean up"); }
    });

    /// <summary>The browser did not start or the page did not load: the player is told once (<see cref="WebViewStart"/>) and the answer is carried out.</summary>
    void ShowProblem(WebViewStart.Problem problem, Exception? cause) => Dispatcher.InvokeAsync(async () =>
    {
        if (problemShown || clean.Cleaning) return;
        problemShown = true;
        var next = WebViewStart.Report(problem, env.Prefs.DisableGpu, cause, this);
        // the box runs a message loop of its own: the page may have loaded while it was open, then nothing is wrong any more
        if (pageLoaded && next != WebViewStart.Next.Close) { log.LogInformation("The page loaded while the message was open: nothing to do"); return; }
        switch (next)
        {
            case WebViewStart.Next.Restart:
                try { await RestartWithoutGpu(); }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    // no empty window without a word
                    LauncherLog.Default.Write(LogLevel.Error, "The launcher could not restart without hardware acceleration", e);
                    MessageBox.Show(this, Texts.S(WebViewStart.Key(WebViewStart.Notice.Last)), Texts.S("App.Name"), MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                break;
            case WebViewStart.Next.Close: closing = true; Close(); break;
        }
    });

    /// <summary>Remembers "no hardware acceleration", lets this launcher's browser process end (a new one with other browser arguments would fail to start while it runs) and starts the launcher again with the same arguments; the new one waits for this one to end (it holds the single-instance mutex). After a failed start no environment was handed out to tell when the browser ended, so its processes (children of this launcher) are looked for.</summary>
    async Task RestartWithoutGpu()
    {
        log.LogInformation("Restarting the launcher without hardware acceleration");
        env.Prefs.DisableGpu = true;
        env.Save();
        var old = Content as BlazorWebView;
        Content = null;
        try
        {
            var ended = browserExited ?? Task.Run(async () =>
            {
                var until = DateTime.UtcNow + WebViewStart.BrowserExitTimeout;
                while (!WebViewStart.BrowserChildrenGone(Environment.ProcessId) && DateTime.UtcNow < until) await Task.Delay(250);
            });
            var gone = Task.WhenAll(old is IAsyncDisposable d ? d.DisposeAsync().AsTask() : Task.CompletedTask, ended);
            if (await Task.WhenAny(gone, Task.Delay(WebViewStart.BrowserExitTimeout)) != gone) log.LogWarning("The WebView2 browser process did not end within {Seconds} seconds", WebViewStart.BrowserExitTimeout.TotalSeconds);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { log.LogWarning(e, "the WebView2 page did not clean up before the restart"); }
        var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!);
        foreach (var a in WebViewStart.RestartArgs(Environment.GetCommandLineArgs().Skip(1), Environment.ProcessId)) start.ArgumentList.Add(a);
        System.Diagnostics.Process.Start(start)?.Dispose();
        closing = true;
        Close();
    }

    /// <summary><see cref="Reload"/> and <see cref="Recreate"/> happen at once; <see cref="Redraw"/> builds the control again once the window is shown and the display is quiet (<see cref="GameWindow.NeedsRedraw"/>).</summary>
    public enum Recovery { None, Reload, Recreate, Redraw }

    /// <summary>What to do when one of WebView2's processes fails: a failed renderer only needs the page loaded again; a failed browser process takes the whole control with it. A failed GPU process needs a new control too: what ends it (likely a reset of the
    /// graphics driver) can take the drawing of the launcher's own control with it, which a reload leaves black (#2172). Other kinds (utility, sandbox helper, plug-in) leave the page working.</summary>
    public static Recovery Recover(CoreWebView2ProcessFailedKind kind) => kind switch
    {
        CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive => Recovery.Reload,
        CoreWebView2ProcessFailedKind.GpuProcessExited => Recovery.Redraw,
        CoreWebView2ProcessFailedKind.BrowserProcessExited => Recovery.Recreate,
        _ => Recovery.None,
    };

    /// <summary>A sign-in waits for the player's browser. It belongs to the page that started it, which cancels it when it goes away (loaded or built again).</summary>
    bool SigningIn => services.GetRequiredService<ISessionService>().BrowserSignInUrl is not null;

    // the event may come on any thread. Only the page is replaced: the launcher's services, and the watch of a running game, live on
    // a dead renderer or browser process is recovered at once, sign-in or not: the page that waits for it is gone. Only the rebuild after a GPU failure waits for the sign-in (GameWindow.HeldBySignIn)
    void OnProcessFailed(CoreWebView2ProcessFailedKind kind, string reason, int exitCode) => Dispatcher.InvokeAsync(() =>
    {
        var wanted = Recover(kind);
        var now = clean.Cleaning ? Recovery.None : gameWindow.PageFailed(wanted, DateTime.UtcNow);
        log.LogWarning("WebView2 process failed: {Kind}, {Reason}, exit code {ExitCode}: {Action}", kind, reason, exitCode, now switch
        {
            Recovery.Reload => "loading the page again",
            Recovery.Recreate => "building the page again",
            Recovery.Redraw when SigningIn => "building the page again once the sign-in in the browser has ended",
            Recovery.Redraw => "building the page again once the window is shown and the display is quiet",
            _ when clean.Cleaning => "nothing to do, the launcher is closing",
            _ when wanted == Recovery.None => "nothing to do, the page keeps working",
            _ => $"left as it is after {GameWindow.MaxRebuilds} recoveries in a row; minimizing the launcher and showing it again tries once more",
        });
        switch (now)
        {
            case Recovery.Reload: Blazor.WebView.CoreWebView2?.Reload(); break;
            case Recovery.Recreate: RecreatePage(); break;
            case Recovery.Redraw: RedrawSoon(); break;
        }
        // raised again every few seconds while the page is busy, which can end by itself
        if (kind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive && now == Recovery.None && !clean.Cleaning) _ = NoteWhenAnswered();
    });

    /// <summary>The script runs once the page responds again; a page that is gone answers nothing and stays left alone.</summary>
    async Task NoteWhenAnswered()
    {
        try { if (await Blazor.WebView.CoreWebView2.ExecuteScriptAsync("1") == "1") gameWindow.PageAnswered(); }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException or ObjectDisposedException) { }
    }

    /// <summary>Replaces the page control by a new one that opens at the route the old one showed (the app restores the rest from the services, which belong to the launcher, not to the page). The old control's cleanup may wait for a browser that is gone: it runs on in the background, a failure is only logged.</summary>
    void RecreatePage()
    {
        var old = Blazor;
        startPath = PageRoute(old) ?? startPath;
        Content = NewBlazor();
        _ = Dispatcher.InvokeAsync(async () =>
        {
            try { await ((IAsyncDisposable)old).DisposeAsync(); }
            catch (Exception e) when (e is not OutOfMemoryException) { log.LogWarning(e, "the replaced WebView2 page did not clean up"); }
        });
    }

    /// <summary>The route the page shows (<c>/store</c>); null when the browser is gone or the page has not loaded.</summary>
    static string? PageRoute(BlazorWebView page)
    {
        try { return Route(page.WebView.Source); }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException or ObjectDisposedException) { return null; }
    }

    /// <summary>The route of an address of the app (<c>https://0.0.0.1/store</c>: the WPF BlazorWebView's origin in .NET 10); null for any other address.</summary>
    public static string? Route(Uri? source) => source is { IsAbsoluteUri: true, Scheme: "https", Host: "0.0.0.1", IsDefaultPort: true } ? source.PathAndQuery : null;

    bool ending, closing;
    CleanClose clean = null!;

    /// <summary>Stops the page control; the window is still shown and its message loop runs.</summary>
    Task CleanUp()
    {
        var page = Content as BlazorWebView;
        Content = null;
        return page?.DisposeAsync().AsTask() ?? Task.CompletedTask;
    }

    /// <summary>Closes the launcher without the game question (the update restart: its updater already waits for this process to end).</summary>
    public static void CloseForUpdate() => Application.Current.Dispatcher.InvokeAsync(() =>
    {
        var w = (MainWindow)Application.Current.MainWindow;
        w.closing = true;
        w.Close();
    });

    readonly GameWindow gameWindow;

    // #2056: a way to send the problem report that does not need the page (it can be black): the window's system menu (Alt+Space, the title bar's icon)
    const int ReportCommand = 0x8F00, WmSysCommand = 0x112, WmInitMenuPopup = 0x117, MfString = 0, MfSeparator = 0x800;
    /// <summary>A start waits for the player's answer: a minimized window comes back and one that is not in front flashes in the taskbar, neither takes the focus.</summary>
    void Notice(bool waiting)
    {
        var window = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (waiting && WindowState == WindowState.Minimized) ShowWindow(window, 4); // SW_SHOWNOACTIVATE
        Program.Flash(window, waiting && !IsActive);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool ShowWindow(nint window, int command);

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern nint GetSystemMenu(nint window, bool revert);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern bool AppendMenuW(nint menu, uint flags, nuint id, string text);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern bool ModifyMenuW(nint menu, uint command, uint flags, nuint id, string text);

    void AddReportToSystemMenu()
    {
        var source = System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        if (source is null) return;
        var menu = GetSystemMenu(source.Handle, false);
        if (menu == 0) return;
        AppendMenuW(menu, MfSeparator, 0, null!);
        AppendMenuW(menu, MfString, ReportCommand, Texts.S("Report.Menu"));
        source.AddHook((nint hwnd, int msg, nint wParam, nint lParam, ref bool handled) =>
        {
            if (msg == WmInitMenuPopup) ModifyMenuW(wParam, ReportCommand, MfString, ReportCommand, Texts.S("Report.Menu")); // the language may have changed since the window opened; fails harmlessly on other menus
            if (msg != WmSysCommand || (wParam.ToInt64() & 0xFFF0) != ReportCommand) return 0;
            handled = true;
            _ = SendReportFromMenu();
            return 0;
        });
    }

    bool reporting;

    /// <summary>Builds and sends the window menu's report. Nothing is shown before it, so a report that holds the hang dump asks first: Yes sends it with the dump, No without, anything else sends nothing (null).</summary>
    internal static async Task<ReportSent?> ReportFromMenu(Func<Task<ProblemReport>> build, Func<ProblemReport, Task<ReportSent>> send, Func<MessageBoxResult> ask)
    {
        var report = await build();
        if (Diagnostics.HoldsHangDump(report))
            switch (ask())
            {
                case MessageBoxResult.Yes: break;
                case MessageBoxResult.No: report = Diagnostics.LeaveOutHangDump(report); break;
                default: File.Delete(report.Path); return null; // the packed report holds the dump he did not agree to send
            }
        return await send(report);
    }

    async Task SendReportFromMenu()
    {
        if (reporting) return;
        reporting = true;
        ReportSent? sent;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            var bridge = services.GetRequiredService<ILauncherBridge>();
            sent = await ReportFromMenu(() => bridge.BuildReportAsync("manual"), bridge.SendReportAsync, () =>
            {
                Mouse.OverrideCursor = null;
                var answer = MessageBox.Show(this, Texts.S("Report.Info") + "\n\n" + Texts.S("Report.HangAsk"), Texts.S("Report.Menu"), MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                Mouse.OverrideCursor = Cursors.Wait;
                return answer;
            });
        }
        finally { Mouse.OverrideCursor = null; reporting = false; }
        if (sent is null) return;
        var text = sent.Reference is { } r ? $"{Texts.S("Report.Sent")}\n{Texts.S("Report.Give")}: {r}" : Texts.S(ReportModal.ErrorKey(sent.Error));
        MessageBox.Show(this, text, Texts.S("Report.Menu"), MessageBoxButton.OK, sent.Reference is null ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }
    readonly RunningGame running;

    /// <summary>Saves the window's normal bounds and whether it was maximized for the next start, through the launcher's one copy of its preferences (a failed save is ignored there).</summary>
    void RememberPlace()
    {
        var b = RestoreBounds;
        if (b.IsEmpty) return;
        env.Prefs.Window = new(b.Left, b.Top, b.Width, b.Height, gameWindow.Maximized);
        env.Save();
    }

    public enum CloseChoice { Exit, CloseGame, Minimize }

    /// <summary>Only a running game and no Windows shutdown or sign-out call for a question.</summary>
    public static bool NeedsAnswer(bool sessionEnding, Func<bool> gameRunning) => !sessionEnding && gameRunning();

    /// <summary>Whether a close opens the question: not after the player's answer (<paramref name="closing"/>), and not once the clean-up has begun (<paramref name="cleaning"/>): the window is hidden then, and a game that started meanwhile must not put the question over it.</summary>
    public static bool Asks(bool closing, bool cleaning, bool sessionEnding, Func<bool> gameRunning) => !closing && !cleaning && NeedsAnswer(sessionEnding, gameRunning);

    /// <summary>Exit at once when there is nothing to ask; else the player's answer: Yes closes the game and then the launcher, No minimizes the launcher and leaves the game running.</summary>
    public static CloseChoice Decide(bool sessionEnding, Func<bool> gameRunning, Func<bool> closeBoth) =>
        !NeedsAnswer(sessionEnding, gameRunning) ? CloseChoice.Exit : closeBoth() ? CloseChoice.CloseGame : CloseChoice.Minimize;

    async Task Ask()
    {
        gameWindow.Asking = true;
        try
        {
            var ownRunning = GameOwner.Launcher.Running;
            var d = Decide(ending, () => ownRunning, () =>
            {
                WindowState = gameWindow.ForQuestion(); // a dialog centres on a visible owner; a maximized window is shown maximized again
                return new CloseDialog { Owner = this }.ShowDialog() == true;
            });
            if (d == CloseChoice.Minimize)
            {
                // the game closed while the question was open: its exit dialog is waiting here, so the window stays
                if (gameWindow.Answered() is { } state) WindowState = state; else Activate();
                return;
            }
            if (d == CloseChoice.CloseGame)
            {
                // the game ends its hunt on the server while it closes
                WindowState = WindowState.Minimized; // still in the taskbar while the game closes, so no second copy is started by mistake
                running.LauncherClosing = true; // its exit is no news: no cleanup may start while the launcher shuts down
                try { if (GameOwner.Launcher.Game is { } own) await GameFiles.StopGameAsync(own, TimeSpan.FromSeconds(10)); }
                finally { closing = true; Close(); }
                return;
            }
            closing = true; // the game ended before the dialog opened
            Close();
        }
        finally { gameWindow.Asking = false; }
    }

    /// <summary>Game settings, Clear launcher cache: the launcher's own browser drops its disk cache and cache storage while it runs; cookies, local storage and settings stay.</summary>
    public static Task ClearBrowserCache() => Application.Current.Dispatcher.InvokeAsync(() =>
        (((MainWindow)Application.Current.MainWindow).Blazor.WebView.CoreWebView2 ?? throw new InvalidOperationException("the browser has not started"))
            .Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.DiskCache | CoreWebView2BrowsingDataKinds.CacheStorage)).Task.Unwrap();
}
