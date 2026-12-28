using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Resurgence.Launcher;

namespace Resurgence.Tests.LauncherApp;

public class LauncherLogTests
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void BoomWithCancellation(CancellationToken cancellationToken) => throw new InvalidOperationException("with a parameter");

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Boom(string message) => throw new InvalidOperationException(message);

    /// <summary>
    /// Faults a task on this thread and drops it: once this frame is gone nothing references the task, so one full collection finalizes it and raises <c>TaskScheduler.UnobservedTaskException</c>, with no thread-pool worker still holding it.
    /// The test then needs no polling of the file: a read with <c>File.ReadAllText</c> denies writers, and the log drops an entry its finalizer writes meanwhile (#1702).
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void FaultATaskNobodyObserves()
    {
        try { Boom("task failure"); }
        catch (Exception e) { _ = Task.FromException(e); }
    }

    [Fact]
    public void AnExceptionOnTheUiThreadAndOneOnATaskAreLoggedWithTheirStack()
    {
        using var temp = new TempDir("resurgence-test-");
        var log = new LauncherLog(Path.Combine(temp.Path, "launcher.log"));
        var ui = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            using var watch = log.WatchUi(dispatcher);
            dispatcher.UnhandledException += (_, e) => e.Handled = true; // after the log's handler: the test's dispatcher goes on
            dispatcher.BeginInvoke(new Action(() => Boom("ui failure"))); // InvokeAsync keeps the exception in its operation instead of reporting it
            dispatcher.BeginInvoke(new Action(dispatcher.InvokeShutdown));
            Dispatcher.Run();
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();

        using (log.WatchProcess())
        {
            FaultATaskNobodyObserves();
            GC.Collect(); // the exception is reported by the finalizer of the faulted task
            GC.WaitForPendingFinalizers();
        }

        var text = File.ReadAllText(log.FilePath);
        Assert.Contains("Error Unhandled exception on the UI thread", text);
        Assert.Contains("ui failure", text);
        Assert.Contains("Error Unobserved exception of a task", text);
        Assert.Contains("task failure", text);
        Assert.Equal(2, text.Split("at Resurgence.Tests.LauncherApp.LauncherLogTests.Boom").Length - 1); // each with its stack
    }

    /// <summary>
    /// The real exceptions of the real control, with no window and no browser: <c>CoreWebView2</c> of a <c>WebView2CompositionControl</c> whose private crashed flag is set. The JIT inlines the SDK's check (<c>WebView2Base</c>) into
    /// the getter once the getter is hot, and the frame of the check is gone from the stack (a first version of the filter looked for it). So the control is warmed up until an exception has no <c>WebView2Base</c> frame, within a time limit,
    /// and the exceptions come from that code. [INFERENCE: needs tiered PGO, the default; with <c>DOTNET_TieredPGO=0</c> the frame stays and the warm-up fails.]
    /// </summary>
    static List<Exception> RealSendsOfAReplacedPage(int count)
    {
        var errors = new List<Exception>();
        Exception? failed = null;
        var t = new Thread(() =>
        {
            try
            {
                var control = new Microsoft.Web.WebView2.Wpf.WebView2CompositionControl();
                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
                var b = control.GetType().GetField("m_webview2Base", flags)!.GetValue(control)!;
                var crashed = b.GetType().GetField("_browserCrashed", flags)!;
                Exception? Send()
                {
                    crashed.SetValue(b, true);
                    try { _ = control.CoreWebView2; return null; }
                    catch (Exception e) { return e; }
                    finally { crashed.SetValue(b, false); }
                }
                bool Inlined(Exception e) => !new System.Diagnostics.StackTrace(e).GetFrames().Any(f => f.GetMethod()?.DeclaringType?.Name == "WebView2Base");
                var give = DateTime.UtcNow.AddSeconds(20);
                while (!(Send() is { } e && Inlined(e)) && DateTime.UtcNow < give)
                {
                    for (var i = 0; i < 300; i++) _ = control.CoreWebView2;
                    Thread.Sleep(100); // the tier-up of a hot method runs on a timer
                }
                crashed.SetValue(b, true);
                for (var i = 0; i < count; i++)
                    try { _ = control.CoreWebView2; }
                    catch (Exception e) { errors.Add(e); _ = Task.FromException(e); }
                Assert.All(errors, e => Assert.True(Inlined(e), "the getter was not optimized within 20 s, so the test would not cover the inlined check"));
            }
            catch (Exception e) { failed = e; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failed).Throw();
        return errors;
    }

    [Fact]
    public void TheFailedSendsOfAReplacedPageLogOneWarningAndOtherTaskFailuresStayErrors()
    {
        using var temp = new TempDir("resurgence-test-");
        var log = new LauncherLog(Path.Combine(temp.Path, "launcher.log"));
        List<Exception> real;
        using (log.WatchProcess())
        {
            real = RealSendsOfAReplacedPage(6);
            FaultATaskNobodyObserves();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.Equal(6, real.Count); // the SDK still throws for a crashed browser
        Assert.All(real, e => Assert.True(LauncherLog.FromReplacedPage(e), e.Message));
        Assert.False(LauncherLog.FromReplacedPage(new InvalidOperationException("another failure")));
        Assert.False(LauncherLog.FromReplacedPage(new ObjectDisposedException("page")));
        var text = File.ReadAllText(log.FilePath);
        Assert.Equal(1, text.Split("Warning The replaced page's messages to the ended browser were dropped").Length - 1);
        Assert.DoesNotContain("browser process crashed", text);
        Assert.Contains("task failure", text);
        Assert.Equal(1, text.Split("at Resurgence.Tests.LauncherApp.LauncherLogTests.Boom").Length - 1); // the other failure is still logged, with its stack
    }

    [Fact]
    public void AFailedRebuildAfterADisplayChangeIsHandledAndLoggedAsAWarning()
    {
        var control = new Microsoft.Web.WebView2.Wpf.GraphicsItemD3DImage();
        var (withFrame, withoutFrame, retry) = control.OnDisplaySettingsChanged();
        using var temp = new TempDir("resurgence-test-");
        var log = new LauncherLog(Path.Combine(temp.Path, "launcher.log"));
        var handled = new List<bool>();
        var ui = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            using var watch = log.WatchUi(dispatcher);
            dispatcher.UnhandledException += (_, e) => { handled.Add(e.Handled); e.Handled = true; };
            dispatcher.BeginInvoke(withFrame);
            dispatcher.BeginInvoke(withoutFrame);
            dispatcher.BeginInvoke(retry);
            dispatcher.BeginInvoke(new Action(control.UpdateSize)); // the same error of the same call, not from a display change
            dispatcher.BeginInvoke(new Action(() => Boom("other failure")));
            dispatcher.BeginInvoke(new Action(dispatcher.InvokeShutdown));
            Dispatcher.Run();
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();

        Assert.Equal([true, true, true, false, false], handled); // only the display change's failures
        var text = File.ReadAllText(log.FilePath);
        Assert.Equal(3, text.Split("Warning WebView2 could not rebuild its drawing after a display change").Length - 1);
        Assert.Equal(2, text.Split("Error Unhandled exception on the UI thread").Length - 1);
        Assert.Equal(1, text.Split("at Microsoft.Web.WebView2.Wpf.GraphicsItemD3DImage.RecoverAfterDisplayChange(").Length - 1); // the other two have no such frame
        Assert.Contains("at Microsoft.Web.WebView2.Wpf.GraphicsItemD3DImage.<OnDisplaySettingsChanged>b__", text);
        Assert.Contains("other failure", text);
    }

    [Fact]
    public void TheMethodsOfADisplayChangeRebuildStillExistInTheReferencedWebView2()
    {
        // the filter goes by these names: a package update that renames them would switch it off unnoticed
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var control = typeof(Microsoft.Web.WebView2.Wpf.WebView2CompositionControl).Assembly.GetType("Microsoft.Web.WebView2.Wpf.GraphicsItemD3DImage", throwOnError: true)!;
        var found = control.GetNestedTypes(all).Prepend(control).SelectMany(t => t.GetMethods(all)).Where(LauncherLog.IsDisplayChangeRebuild).ToList();

        Assert.Contains(found, m => m.Name == "RecoverAfterDisplayChange");
        Assert.Contains(found, m => m.DeclaringType == control && m.Name.StartsWith("<OnDisplaySettingsChanged>", StringComparison.Ordinal)); // the dispatcher's callback
        Assert.Contains(found, m => m.DeclaringType != control); // the retry timer's
    }

    [Fact]
    public void OnlyTheLaunchersOwnClassesLogAndANewFileStartsWhenOneIsFull()
    {
        using var temp = new TempDir("resurgence-test-");
        var path = Path.Combine(temp.Path, "launcher.log");
        var log = new LauncherLog(path);
        log.CreateLogger("Resurgence.Launcher.MainWindow").LogWarning("WebView2 process failed: {Kind}, {Reason}, exit code {ExitCode}", "RenderProcessExited", "Crashed", 3);
        log.CreateLogger("Resurgence.Launcher.MainWindow").LogDebug("too detailed");
        log.CreateLogger("Resurgence.Services.ServerStoreService").LogWarning("another namespace");
        var text = File.ReadAllText(path);
        Assert.Contains("Warning WebView2 process failed: RenderProcessExited, Crashed, exit code 3", text);
        Assert.DoesNotContain("too detailed", text);
        Assert.DoesNotContain("another namespace", text);

        var line = new string('x', 1000);
        for (var i = 0; i < LauncherLog.MaxBytes / 1000 + 10; i++) log.Write(LogLevel.Information, line);
        log.Write(LogLevel.Information, "newest");
        Assert.True(File.Exists(LauncherLog.OlderOf(path)));
        Assert.Contains("WebView2 process failed", File.ReadAllText(LauncherLog.OlderOf(path)));
        Assert.Contains("newest", File.ReadAllText(path));
        Assert.InRange(new FileInfo(path).Length, 1, LauncherLog.MaxBytes);
    }

    [Fact]
    public void AnEntryIsScrubbedBeforeItIsWrittenAndKeepsItsStackFrames()
    {
        using var temp = new TempDir("resurgence-test-");
        var path = Path.Combine(temp.Path, "launcher.log");
        var log = new LauncherLog(path);
        Exception? caught = null;
        try { Boom(@"cannot open C:\Users\Jane Doe\AppData\x.cfg"); }
        catch (Exception e) { caught = e; }
        log.Write(LogLevel.Warning, "sign-in failed, token abcdef was sent", caught);
        var text = File.ReadAllText(path);
        Assert.DoesNotContain("token abcdef", text); // a credential line is replaced as a whole
        Assert.Contains("[line removed: it may hold a credential]", text);
        Assert.DoesNotContain("Jane Doe", text);
        Assert.Contains(@"C:\Users\<user>\AppData\x.cfg", text);
        Assert.Contains("at Resurgence.Tests.LauncherApp.LauncherLogTests.Boom", text); // the frame stays
        // a frame with a CancellationToken parameter stays in the log and in the report (the word is written Tk there); the line scrub itself stays strict
        try { BoomWithCancellation(CancellationToken.None); }
        catch (Exception e) { log.Write(LogLevel.Error, "with a parameter", e); }
        Assert.Contains("BoomWithCancellation(CancellationTk cancellationTk)", File.ReadAllText(path));
        var zip = new Diagnostics(() => null, [], "1", () => [], Path.Combine(temp.Path, "out"), () => [], () => [], () => [], _ => [], launcherLog: path).Build("manual").Path;
        using (var z = System.IO.Compression.ZipFile.OpenRead(zip))
            Assert.Contains("BoomWithCancellation(CancellationTk cancellationTk)", new StreamReader(z.GetEntry("launcher.log")!.Open()).ReadToEnd());
        Assert.Equal("[line removed: it may hold a credential]", Diagnostics.Scrub("   at X.Y() in C:\\x token=abc"));
        Assert.Equal("[line removed: it may hold a credential]", Diagnostics.Scrub("   at X.Y(string token)"));
    }

    [Fact]
    public void AStackTextThatACallerSuppliedIsNotWrittenAndTheZipScrubsBothFilesStrictly()
    {
        using var temp = new TempDir("resurgence-test-");
        var path = Path.Combine(temp.Path, "launcher.log");
        var log = new LauncherLog(path);
        var remote = new InvalidOperationException("remote failure");
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.SetRemoteStackTrace(remote, "   at Evil.Method() token=fictional-secret");
        try { throw remote; }
        catch (Exception e) { log.Write(LogLevel.Error, "remote", e); }
        var text = File.ReadAllText(path);
        Assert.Contains("remote failure", text);
        Assert.DoesNotContain("fictional-secret", text);

        // lines that are in either file when the zip is built (written by something else, or by an older version) go through the strict line scrub
        File.AppendAllText(path, "   at Other.Method() Authorization: fictional-bearer\n");
        File.WriteAllText(LauncherLog.OlderOf(path), "older line\n   at Other.Method() cookie=fictional-cookie\n");
        var zip = new Diagnostics(() => null, [], "1", () => [], Path.Combine(temp.Path, "out"), () => [], () => [], () => [], _ => [], launcherLog: path).Build("manual").Path;
        using var z = System.IO.Compression.ZipFile.OpenRead(zip);
        var both = new StreamReader(z.GetEntry("launcher.log")!.Open()).ReadToEnd() + new StreamReader(z.GetEntry("launcher.1.log")!.Open()).ReadToEnd();
        Assert.Contains("older line", both);
        Assert.DoesNotContain("fictional", both);
    }

    [Fact]
    public void OneHugeEntryIsCutAndNeitherFileGrowsPastTheLimit()
    {
        using var temp = new TempDir("resurgence-test-");
        var path = Path.Combine(temp.Path, "launcher.log");
        var log = new LauncherLog(path);
        for (var i = 0; i < 40; i++) log.Write(LogLevel.Error, new string('y', 3 * 1024 * 1024)); // entries of 3 MiB each, cut to 64 K characters: the file rotates and neither grows past the limit
        log.Write(LogLevel.Information, "after");
        foreach (var f in new[] { path, LauncherLog.OlderOf(path) }) Assert.InRange(new FileInfo(f).Length, 1, LauncherLog.MaxBytes);
        Assert.Contains("[cut]", File.ReadAllText(path));
    }

    [Fact]
    public void ACredentialThatCrossesTheCutIsRemovedNotSplit()
    {
        using var temp = new TempDir("resurgence-test-");
        var path = Path.Combine(temp.Path, "launcher.log");
        new LauncherLog(path).Write(LogLevel.Information, new string('x', LauncherLog.MaxEntryChars - 50) + " 0123456789abcdef0123456789abcdef0123"); // a fictional session id, cut by the limit if clipped first
        Assert.DoesNotContain("0123456789", File.ReadAllText(path));
    }
}
