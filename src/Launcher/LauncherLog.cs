using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Resurgence.Launcher;

/// <summary>
/// The launcher's own log, <c>launcher.log</c> next to launcher.json (docs/launcher.md, "The launcher's log"): what the launcher did and the errors it did not handle, one entry per write, read by the problem report.
/// It is also the launcher's <see cref="ILoggerProvider"/>: what the launcher's own classes (the <c>Resurgence.Launcher</c> namespace) log at Information or above lands here, nothing else does.
/// A file that an entry would take over <see cref="MaxBytes"/> becomes <c>launcher.1.log</c> (the older one is dropped), so the launcher keeps at most about 2 MiB; one entry is cut at <see cref="MaxEntryChars"/> characters.
/// Every entry goes through the report's scrub (<see cref="Diagnostics.Scrub(string)"/>) before it is written: no credential line and no Windows user name reaches the disk. A log that cannot be written is silently skipped: it never takes the launcher down.
/// </summary>
public sealed class LauncherLog(string path) : ILoggerProvider
{
    public const long MaxBytes = 1024 * 1024;
    public const int MaxEntryChars = 64 * 1024;

    public static LauncherLog Default { get; } = new(Path.Combine(Path.GetDirectoryName(Prefs.DefaultPath)!, "launcher.log"));

    public string FilePath => path;

    /// <summary>The file the log rotates to: <c>launcher.log</c> becomes <c>launcher.1.log</c>.</summary>
    public static string OlderOf(string path) => Path.ChangeExtension(path, ".1.log");

    readonly object gate = new();

    /// <summary>
    /// Appends one entry (a time in UTC, the level, the text, then the exceptions with their stacks); the file is closed again at once, so the report can read it while the launcher runs. The text and the exception messages go through the
    /// report's line scrub (<see cref="Diagnostics.Scrub(string)"/>); the stack frames are written from the frames' own metadata (type, method, parameters, file, line; see <see cref="Frames"/>), never from the exception's text, and lose the Windows
    /// user name. The cut at <see cref="MaxEntryChars"/> comes after the scrub: a credential is never cut in two.
    /// </summary>
    public void Write(LogLevel level, string text, Exception? error = null)
    {
        var entry = Diagnostics.Scrub($"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z {level} {text}") + (error is null ? "" : "\n" + Describe(error));
        if (entry.Length > MaxEntryChars) entry = entry[..MaxEntryChars] + "\n[cut]";
        var bytes = Encoding.UTF8.GetBytes(entry + "\n");
        lock (gate)
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (new FileInfo(path) is { Exists: true, Length: > 0 } f && f.Length + bytes.Length > MaxBytes) File.Move(path, OlderOf(path), true);
                using var o = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                o.Write(bytes);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>What <c>Exception.ToString()</c> says, with the messages scrubbed as free text: the type and message of the exception, its frames, then each inner exception.</summary>
    static string Describe(Exception error)
    {
        var sb = new StringBuilder();
        void Add(Exception e, string label)
        {
            sb.Append(label).Append(e.GetType().FullName).Append(": ").Append(Diagnostics.Scrub(e.Message)).Append('\n').Append(Frames(e));
            if (e is AggregateException all) foreach (var inner in all.InnerExceptions) Add(inner, "caused by ");
            else if (e.InnerException is { } one) Add(one, "caused by ");
        }
        Add(error, "");
        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>
    /// The frames of the stack the runtime captured, as <c>   at Type.Method(ParameterType name) in file:line n</c>, built from each frame's metadata. <c>Exception.StackTrace</c> is text (a type may override it and a caller may set a remote stack
    /// text), which could hold a credential, so it is not used; code names and parameter types carry none; the word Token is shortened to Tk so that these frames pass the strict line scrub.
    /// </summary>
    static string Frames(Exception e)
    {
        var sb = new StringBuilder();
        foreach (var f in new StackTrace(e, true).GetFrames() ?? [])
            if (f.GetMethod() is { } m)
            {
                sb.Append("   at ").Append(m.DeclaringType?.FullName).Append('.').Append(m.Name).Append('(').AppendJoin(", ", m.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}")).Append(')');
                if (f.GetFileName() is { } file) sb.Append(" in ").Append(file).Append(":line ").Append(f.GetFileLineNumber());
                sb.Append('\n');
            }
        // the word Token is written Tk (CancellationToken parameters are in every async frame): the report's line scrub, which stays strict, would take the frame for a credential
        return Diagnostics.ScrubNames(sb.ToString().Replace("Token", "Tk", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Logs the exceptions that no thread handled, with their stack: any thread's (<c>AppDomain.UnhandledException</c>, after which the launcher closes) and a task's that nobody awaited
    /// (<c>TaskScheduler.UnobservedTaskException</c>). It only logs: the launcher closes or goes on as it would without. Started first thing in <c>Main</c>, so that a failure in the start-up is in the log too.
    /// A fail-fast inside a Windows DLL (c0000602) runs neither handler; only Windows' Application Error event (events.txt of a problem report) shows it.
    /// </summary>
    /// <returns>Stops the logging (only a test does).</returns>
    public IDisposable WatchProcess()
    {
        UnhandledExceptionEventHandler domain = (_, e) => Write(LogLevel.Critical, $"Unhandled exception{(e.IsTerminating ? ", the launcher is closing" : "")}", e.ExceptionObject as Exception ?? new InvalidOperationException(e.ExceptionObject?.ToString()));
        EventHandler<UnobservedTaskExceptionEventArgs> task = (_, e) =>
        {
            if (e.Exception.InnerExceptions.All(FromReplacedPage)) ReplacedPageSend();
            else Write(LogLevel.Error, "Unobserved exception of a task", e.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += domain;
        TaskScheduler.UnobservedTaskException += task;
        return new Stop(() =>
        {
            AppDomain.CurrentDomain.UnhandledException -= domain;
            TaskScheduler.UnobservedTaskException -= task;
        });
    }

    /// <summary>
    /// Logs the exceptions of the UI thread that nothing handled: the dispatcher's <c>UnhandledException</c>, the event <c>Application.DispatcherUnhandledException</c> raises. It only logs, except for
    /// <see cref="FromDisplayChange"/>, which it marks handled so that the launcher stays open (#1262).
    /// </summary>
    public IDisposable WatchUi(Dispatcher dispatcher)
    {
        DispatcherUnhandledExceptionEventHandler ui = (_, e) =>
        {
            if (FromDisplayChange(e.Exception))
            {
                e.Handled = true;
                Write(LogLevel.Warning, "WebView2 could not rebuild its drawing after a display change, the launcher builds the page again once its window is shown and the display is quiet (a cap stops rebuilds that fail in a row)", e.Exception);
            }
            else Write(LogLevel.Error, "Unhandled exception on the UI thread", e.Exception);
        };
        dispatcher.UnhandledException += ui;
        return new Stop(() => dispatcher.UnhandledException -= ui);
    }

    /// <summary>
    /// An exception of WebView2's composition control (<c>WebView2CompositionControl</c>, the only one BlazorWebView uses) rebuilding its Direct3D devices after a display change, for example a game that switches to exclusive full screen:
    /// <c>GraphicsItemD3DImage.RecoverAfterDisplayChange</c> retries only a <c>COMException</c>, and an HRESULT that maps to another type (E_INVALIDARG, E_NOTIMPL) reaches the dispatcher.
    /// Nothing is left half-drawn: the control drops every frame until its next display change runs the rebuild again (MicrosoftEdge/WebView2Feedback#5792). Judged by the runtime's frames, not the stack text.
    /// </summary>
    internal static bool FromDisplayChange(Exception e) => new StackTrace(e).GetFrames().Any(f => f.GetMethod() is { } method && IsDisplayChangeRebuild(method));

    /// <summary>
    /// A method of the control's rebuild after a display change: <c>RecoverAfterDisplayChange</c>, or a callback made in <c>OnDisplaySettingsChanged</c> (the dispatcher's, and its retry timer's, which is in a nested closure class).
    /// Not the first alone: its frame can be gone (#2311, likely inlined by the runtime once it is hot), while both callbacks contain a try/catch, which keeps the runtime from inlining them.
    /// </summary>
    internal static bool IsDisplayChangeRebuild(MethodBase method) =>
        (method.DeclaringType?.DeclaringType ?? method.DeclaringType)?.FullName == "Microsoft.Web.WebView2.Wpf.GraphicsItemD3DImage"
        && (method.Name == "RecoverAfterDisplayChange" || method.Name.StartsWith("<OnDisplaySettingsChanged>", StringComparison.Ordinal));

    /// <summary>
    /// A send of the replaced page to its ended browser: afterwards the old page's Blazor still sends its pending messages (<c>IpcSender</c>, started inside Blazor, where the launcher cannot observe the tasks) and each read of the control's
    /// <c>CoreWebView2</c> throws the SDK's fixed message (#1837). Each failed send makes two discarded tasks in Blazor (the error notice it sends and the rethrow of the original exception): the about 6 lines are 3 sends times 2 tasks.
    /// Judged by type and message, not by a frame: the SDK's check is a tiny private method that the JIT inlines into the getter once it is hot, so the frame is gone in a page that was in use.
    /// </summary>
    internal static bool FromReplacedPage(Exception e) =>
        e is InvalidOperationException && e.Message.StartsWith("The WebView control is no longer valid because the browser process crashed", StringComparison.Ordinal);

    long lastReplacedPage = long.MinValue;

    /// <summary>One warning per browser exit: the failures of the old page come together (about 6 within seconds, once the finalizer runs), so one line within <see cref="ReplacedPageQuiet"/> of the last. ponytail: a second browser exit inside that window is not logged again.</summary>
    void ReplacedPageSend()
    {
        var now = Stopwatch.GetTimestamp();
        lock (gate)
        {
            if (lastReplacedPage != long.MinValue && Stopwatch.GetElapsedTime(lastReplacedPage, now) < ReplacedPageQuiet) return;
            lastReplacedPage = now;
        }
        Write(LogLevel.Warning, "The replaced page's messages to the ended browser were dropped (#1837)");
    }

    static readonly TimeSpan ReplacedPageQuiet = TimeSpan.FromMinutes(1);

    sealed class Stop(Action stop) : IDisposable
    {
        public void Dispose() => stop();
    }

    public ILogger CreateLogger(string category) => category.StartsWith("Resurgence.Launcher", StringComparison.Ordinal) ? new Logger(this) : NullLogger.Instance;

    public void Dispose() { }

    sealed class Logger(LauncherLog log) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level is >= LogLevel.Information and not LogLevel.None;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(level)) log.Write(level, formatter(state, error), error);
        }
    }
}
