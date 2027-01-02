using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;
using Velopack;

namespace Resurgence.Launcher;

static class Program
{
    static string Instance => LauncherProfile.Current.Instance;

    /// <summary>True in the one start Velopack makes right after the install: the clean-up of an older setup (<see cref="LauncherCleanup"/>) runs then.</summary>
    public static bool FirstRun { get; private set; }

    /// <summary>True in the start Velopack makes after it applied an update (the restart of <see cref="LauncherUpdater.ApplyAndRestart"/>): the new window is brought forward then.</summary>
    public static bool Restarted { get; private set; }

    [STAThread]
    static void Main(string[] args)
    {
        // the Vulkan check of the renderer (Vulkan.ProbeOnce) runs in this exe as its own short process: nothing of the launcher starts, a driver that crashes or hangs costs only this process
        if (args is [Vulkan.Argument, var answer]) { Vulkan.Answer(answer); return; }
        // before anything that can fail, so that a failure in the start-up is in launcher.log; not the elevated --hosts off copy, which only removes the old setup's hosts block
        var hostsOff = LegacyCleanup.IsHostsOff(args);
        if (!hostsOff) LauncherLog.Default.WatchProcess();
        // first: Velopack runs the install and uninstall hooks here and exits. A downloaded update is applied at start only by the first launcher (a second start, the link or the
        // elevated --hosts off copy, must not close the open one) and never while the game runs
        var applyUpdate = !Mutex.TryOpenExisting(Instance, out var other) && !hostsOff && !GameFiles.ClientBlocksNow();
        other?.Dispose();
        VelopackApp.Build()
            .SetAutoApplyOnStartup(applyUpdate)
            .OnAfterInstallFastCallback(_ => LinkScheme.Register(Registry.CurrentUser, Environment.ProcessPath!))
            .OnFirstRun(_ => FirstRun = true)
            .OnRestarted(_ => Restarted = true)
            // the questions are in Windows' display language: the hook runs before the launcher sets its own
            .OnBeforeUninstallFastCallback(_ =>
            {
                // the files the launcher wrote for the Vulkan renderer (#1637) go with it, first, as this takes no time and asks nothing; whatever fails here must not keep the rest of the uninstall from running
                try
                {
                    var saved = Prefs.Load(Prefs.DefaultPath);
                    new Dxvk(saved, () => saved.Save(Prefs.DefaultPath), "", "").Remove(); // the folder it wrote them to, whatever game folder is detected now
                }
                catch (Exception) { }
                // the hook is stopped after 30 seconds: the old connection setup and the link first, Steam's launch option last (it may wait for the player and for Steam)
                var steam = SteamOption.Uninstall(Prefs.DefaultPath, Settings.Load(), Steam.Running,
                    () => MessageBox.Show(Texts.S("Steam.UninstallClose"), Texts.S("App.Name"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes
                        && Steam.Shutdown(TimeSpan.FromSeconds(20)));
                Cleanup.Uninstall(LegacyCleanup.Place.Default, Registry.CurrentUser, LauncherProfile.Current.DataDir,
                    () => MessageBox.Show(Texts.S("Uninstall.DeleteData"), Texts.S("App.Name"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes, LauncherProfile.Current.DeviceKeyName);
                try { steam?.Invoke(); }
                catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException) { }
            })
            .Run();

        // #1256: the launcher ends here by Windows' own TerminateProcess instead of by returning. A normal exit runs every DLL's thread clean-up, and WebView2's releases its text-input bridge, which on Windows 10 makes
        // CoreMessaging fail fast (c0000602) after "Launcher closed" (MicrosoftEdge/WebView2Feedback#2575); the crashed process then stays until Windows Error Reporting is done. Everything is closed and written by now (the files are closed after each write)
        var code = Launch(args);
        TerminateProcess(GetCurrentProcess(), (uint)code);
    }

    /// <summary>The launcher's run and its exit code (the elevated hosts copy's: 0 done, 1 failed).</summary>
    static int Launch(string[] args)
    {
        var app = new App();
        app.InitializeComponent();

        // the elevated hosts edit (--hosts off) is its own short process, started while the normal launcher is often open: no single instance for it
        if (LegacyCleanup.IsHostsOff(args)) return app.Run();

        // one launcher: a second start (the link hunter-resurgence://open, a shortcut, Steam) brings the running one forward and exits
        using var one = new Mutex(true, Instance, out var first);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, Instance + ".show");
        // the restart without hardware acceleration (MainWindow) names the launcher it replaces, which holds the mutex until it has ended: wait for it
        if (!first && WebViewStart.ParseWaitFor(args) is { } old) first = TakeOver(one, old);
        if (!first)
        {
            AllowSetForegroundWindow(-1); // any process: the running launcher may take the foreground
            show.Set();
            return 0;
        }

        new Thread(() => { while (show.WaitOne()) app.Dispatcher.Invoke(() => Forward(app.MainWindow)); }) { IsBackground = true }.Start();
        return app.Run();
    }

    internal static bool TakeOver(Mutex one, int old, TimeSpan? timeout = null)
    {
        var wait = timeout ?? WebViewStart.OldLauncherTimeout;
        try
        {
            if (one.WaitOne(wait)) return true;
        }
        catch (AbandonedMutexException) { return true; } // the old launcher ended without releasing it: ours now
        LauncherLog.Default.Write(Microsoft.Extensions.Logging.LogLevel.Warning, $"The launcher {old} that this start replaces is still running after {wait.TotalSeconds:0} seconds");
        return false;
    }

    static void Forward(Window? w)
    {
        if (w is null) return;
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Activate();
    }

    /// <summary>Blinks the window's taskbar button until the player brings it forward; <paramref name="on"/> false stops it.</summary>
    public static void Flash(nint window, bool on = true)
    {
        var info = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = window, Flags = on ? 3u | 12 : 0 }; // FLASHW_ALL | FLASHW_TIMERNOFG, else FLASHW_STOP
        FlashWindowEx(ref info);
    }

    struct FlashInfo { public uint Size; public nint Window; public uint Flags, Count, Timeout; }

    [DllImport("user32.dll")]
    static extern bool FlashWindowEx(ref FlashInfo info);

    [DllImport("user32.dll")]
    static extern bool AllowSetForegroundWindow(int processId);

    [DllImport("kernel32.dll")]
    static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll")]
    static extern bool TerminateProcess(nint process, uint exitCode);
}
