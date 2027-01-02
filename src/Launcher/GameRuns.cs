using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Resurgence.Services;

namespace Resurgence.Launcher;

/// <summary>The game's process as the watcher reads it while it runs. The delegates are the seam: a test needs no process.</summary>
public sealed class GameProcess(Func<bool> windowVisible, Func<int?> exitCode, Action? dispose = null) : IDisposable
{
    /// <summary>A visible top-level window of the process exists right now.</summary>
    public bool WindowVisible() => windowVisible();
    /// <summary>The exit code once the process is gone; null while it runs or when Windows does not tell.</summary>
    public int? ExitCode() => exitCode();
    /// <summary>The process id; 0 when not known.</summary>
    public int Id { get; init; }
    /// <summary>The handle the start gave, open until <see cref="Dispose"/>; 0: none. <see cref="HangWatch"/> watches the game through its own copy of it.</summary>
    internal nint Handle { get; init; }
    /// <summary>Whether Windows calls the game's window not responding right now; default <see cref="HangWatch.Hung"/>.</summary>
    public Func<bool>? Hung { get; init; }
    public bool WindowHung() => Hung?.Invoke() ?? HangWatch.Hung(Id);
    /// <summary><see cref="HangWatch"/>'s record of this game: completed once it is written, or there will be none. The game is not ended while one is being written.</summary>
    public Task Record { get; internal set; } = Task.CompletedTask;
    /// <summary>The process's memory (<see cref="GameMemory"/>); null for a process without one (a test's). Still answers after the process has exited, until it is disposed.</summary>
    public Func<GameMemory?>? Memory { get; init; }
    /// <summary>Where the exe is loaded and a read-only view of the process's memory (the bytes, null when they cannot all be read): set only for a game started through the patches (<see cref="GameConnect"/>), so the known exe; null for any other.</summary>
    public uint Image { get; init; }
    public Func<uint, int, byte[]?>? Read { get; init; }
    /// <summary>When the process was created and, once it has exited, when (UTC), read from its handle (null without one: a test's). The launcher's own game is told apart from a process that later gets its id by these times (#1812).</summary>
    public Func<(DateTime Created, DateTime? Exited)?>? Times { get; init; }

    DateTime? created, exited;

    /// <summary>When the process was created, from its handle; null when unknown. Kept once read, so it still answers after the handle is closed.</summary>
    public DateTime? Created => created ??= ReadTimes()?.Created;

    /// <summary>When the process exited, from its handle; null while it runs or when unknown. Read before the handle is closed (<see cref="Dispose"/>), so it still answers after.</summary>
    public DateTime? Exited => exited ??= ReadTimes()?.Exited;

    (DateTime Created, DateTime? Exited)? ReadTimes()
    {
        if (Times is null || disposed.IsCancellationRequested) return null;
        try { return Times(); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or ObjectDisposedException) { return null; }
    }

    readonly CancellationTokenSource disposed = new();

    /// <summary>Cancelled when this object is disposed (its handle closed), before anything else: what still reads the process stops.</summary>
    public CancellationToken Disposed => disposed.Token;

    /// <summary>
    /// The process has exited, or this object is disposed: its handle is closed then, and an exit code read through it fails and says null, which must not read as running. A delegate that throws because the process is gone
    /// says gone too.
    /// </summary>
    public bool Gone
    {
        get
        {
            if (disposed.IsCancellationRequested) return true;
            // the token is cancelled before the handle closes: a read that failed on a handle closed meanwhile is seen by the second look
            try { return ExitCode() is not null || disposed.IsCancellationRequested; }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or ObjectDisposedException) { return true; }
        }
    }

    /// <summary>The Windows error of the last start that failed on this thread (0: none): <see cref="LauncherBridge.StartFailure"/> tells the player what to do about it. A start is synchronous, so the thread is the start's.</summary>
    [ThreadStatic] internal static int StartError;

    /// <summary>Keeps and logs the Windows error that ended a start (number and Windows' own text).</summary>
    internal static void NoteStartError(int error, string call, ILogger? log)
    {
        StartError = error;
        log?.LogWarning("{Call} failed: Windows error {Code}, {Message}", call, error, new System.ComponentModel.Win32Exception(error).Message);
    }

    /// <summary>Once: the token first, then the handle.</summary>
    public void Dispose()
    {
        if (disposed.IsCancellationRequested) return;
        _ = Created; // the times are read while the handle is still open
        _ = Exited;
        disposed.Cancel();
        dispose?.Invoke();
    }

    /// <summary>
    /// Starts the client; null when Windows does not start it. This process is the launcher's own child, so its exit code is known however fast it quit.
    /// The known exe is started suspended and gets the patches of <see cref="Patch"/> with the server's <paramref name="launch"/> and time (<paramref name="now"/>, seconds since 1970, 0: not known); any other exe starts as it is.
    /// </summary>
    public static GameProcess? Start(ProcessStartInfo info, ILogger? log, GameLaunch? launch = null, long now = 0)
    {
        SkipNote = "";
        // the record of an earlier hung game goes with every try to start, also one that fails
        HangWatch.Clear(LauncherProfile.Current.DataDir, log);
        var sha = KnownExe.Sha256Of(info.FileName);
        if (sha != KnownExe.Sha256)
        {
            log?.LogInformation("The game's patches are not applied, the game starts without them: not the known exe ({Sha256})", sha ?? "unreadable");
            return HangWatch.Watch(StartUnpatched(info, log), info.FileName, log);
        }
        var skip = ReadSkips(log);
        if (SuspendedProcess.Create(info, log) is not { } game) return null;
        var outcome = Patch(game, null, log, launch: launch, now: now, skip: skip);
        if (outcome.Refused is { } refused) log?.LogWarning("The game was ended before it ran: {Why}", refused);
        return HangWatch.Watch(outcome.Resumed ? game.Started() : null, info.FileName, log);
    }

    /// <summary>A direct start (docs/launcher.md#direct-connection) of the known exe (the caller checked its SHA-256): started suspended, pointed at <paramref name="host"/> instead of <paramref name="canonical"/> by the host patch, then patched as <see cref="Start"/>
    /// (<paramref name="compression"/>: the server's switch of the decompression patch hr_core applies, docs/hr-core.md) with the server's <paramref name="launch"/> and time (<paramref name="now"/>, seconds since 1970, 0: not known).</summary>
    public static GameStart StartDirect(ProcessStartInfo info, string canonical, string host, bool compression, GameLaunch launch, long now, ILogger? log)
    {
        // the crash reporter's redirect (applied by hr_core) is for a start whose arguments turn the reporter off; its DLLs are checked before the game exists (a throw leaves no suspended game), in the folder the loader reads them from
        SkipNote = "";
        HangWatch.Clear(LauncherProfile.Current.DataDir, log);
        var off = info.Arguments.Contains(LauncherBridge.NoCrashReports, StringComparison.Ordinal);
        var clean = off && Path.GetDirectoryName(info.FileName) is { } folder && HrCore.ReporterDlls.All(d => CleanDlls.Clean(Path.Combine(folder, d)));
        var skip = ReadSkips(log);
        if (SuspendedProcess.Create(info, log) is not { } game) return new(null);
        var outcome = Patch(game, (canonical, host), log, off, clean, compression, launch, now, skip: skip);
        return new(HangWatch.Watch(outcome.Resumed ? game.Started() : null, info.FileName, log), outcome.Refused, outcome.CrashRedirected, Tampered, outcome.ExitCode, outcome.Ran);
    }

    /// <summary>Whether the last <see cref="Patch"/> applied all three lodge patches (the join, the mark and the far one): the game then loads a lodge another player's host allows, so a join may say so to the server (<see cref="ILauncherBridge.JoinsLodges"/>). The start that wants the answer (<see cref="LauncherBridge"/>) clears it first and reads it after, on its own thread: a start that does not call <see cref="Patch"/> (another exe) leaves it false. The floor, visibility and recount fixes of the lodge are left out on purpose: without them the game still loads another player's lodge.</summary>
    [ThreadStatic] internal static bool LodgePatches;

    /// <summary>What the last <see cref="Start"/> or <see cref="StartDirect"/> on this thread adds to the start's line in <c>launcher.log</c>: the patches the player's setting leaves out; empty without any.</summary>
    [ThreadStatic] internal static string? SkipNote;

    /// <summary>The patches this start leaves out, read from launcher.json at each start (<see cref="PatchSkips"/>).</summary>
    static string[] ReadSkips(ILogger? log)
    {
        var skip = PatchSkips.Read(Prefs.DefaultPath, log);
        SkipNote = skip.Length == 0 ? "" : ", skipped patches " + string.Join(", ", skip);
        return skip;
    }

    /// <summary>Input of <see cref="Patch"/>, set by <see cref="LauncherBridge"/> around a start (false otherwise, and after it): the start's display mode is Borderless, so the window is created without a frame (the frameless start patch hr_core applies, docs/hr-core.md). The start is synchronous, so the thread is the start's.</summary>
    [ThreadStatic] internal static bool Frameless;

    /// <summary>Input of <see cref="Patch"/>, set by <see cref="LauncherBridge"/> around a start (false otherwise, and after it): hr_core is to load the closed part, whose file the launcher has checked (<see cref="ClosedPart"/>).</summary>
    [ThreadStatic] internal static bool LoadClosed;

    /// <summary>How the closed part did in the last <see cref="Patch"/> on this thread; null when it was not to be loaded. Cleared by each <see cref="Patch"/>.</summary>
    [ThreadStatic] internal static HrCore.ClosedOutcome? Closed;

    /// <summary>The <see cref="HrCore.Outcome.Part"/> of the last <see cref="Patch"/> on this thread; cleared by each <see cref="Patch"/>.</summary>
    [ThreadStatic] internal static string? Part;

    /// <summary>Whether the last <see cref="Patch"/> on this thread was ended by the payload because it found the game's memory changed (<see cref="HrCore.Status.Tampered"/>); cleared by each <see cref="Patch"/>.</summary>
    [ThreadStatic] internal static bool Tampered;

    /// <summary>The launch block's flags for a start: the choices, <see cref="HrCore.Flag.Staging"/> for the staging profile only and <see cref="HrCore.Flag.NoContent"/> for a profile with a <see cref="LauncherProfile.Root"/> (the tests' sandbox, which never reads the Windows user's folders).</summary>
    internal static uint Flags(bool direct, bool frameless, bool compression, bool reporterOff, bool dllsClean, bool noDayEnd, LauncherProfile profile, bool closed = false) =>
        (direct ? HrCore.Flag.Direct : 0) | (frameless ? HrCore.Flag.Frameless : 0) | (compression ? HrCore.Flag.Compression : 0) | (reporterOff ? HrCore.Flag.ReporterOff : 0) | (dllsClean ? HrCore.Flag.DllsClean : 0)
        | (noDayEnd ? HrCore.Flag.NoDayEnd : 0) | (profile.Staging ? HrCore.Flag.Staging : 0) | (profile.Root is not null ? HrCore.Flag.NoContent : 0) | (closed ? HrCore.Flag.Closed : 0);

    /// <summary>
    /// Patches the known exe started suspended and resumes it: hr_core applies the patches in the game's own process (<see cref="HrCore"/>, <paramref name="dll"/>: its DLL, default <see cref="HrCore.DllPath"/>), with the server's
    /// <paramref name="launch"/> (its seed, launch id and payload) and time (<paramref name="now"/>), and the launcher logs each outcome as before. In a direct start (<paramref name="direct"/>: the name the game has built in and the one to use) the host patch comes first and must hold: when it refuses,
    /// the game is ended, never resumed, and the reason returned. Then the other fixes hr_core applies (docs/hr-core.md): the frameless start patch in a Borderless start only (<see cref="Frameless"/>), in a direct start only the key binding patch and the decompression patch
    /// (<paramref name="compression"/>: its remote switch; when off the log says so and its places are not even read) and, when the start's arguments turn the crash reporter off (<paramref name="reporterOff"/>), its redirect
    /// (<paramref name="dllsClean"/>: the reporter's two DLLs are the clean files, <see cref="HrCore.ReporterDlls"/>), and, whatever the start, the content folder patch only when the profile's content folder (<see cref="LauncherProfile.Folder"/>, hr_core is told the profile with <see cref="HrCore.Flag.Staging"/>) holds an archive (otherwise it reports off and the game starts as it is), each on its own: one that does not apply is logged and the game starts without it.
    /// Only the host patch's refusal, hr_core missing or silent, a payload that finds the game's memory changed and, for a game with a content folder, the species report (<see cref="GameLaunch.SpeciesReport"/>: a join whose species fixes are not applied or whose report the server did not take, or any report answered 409) end the game on purpose; every other patch that does not apply is logged and the game starts as it is, or with a harmless part of it (the joint guard's remove jump alone changes nothing that works today).
    /// A game that is not resumed, whatever the reason (a refusal, a failed resume, an exception), is ended: it is never left suspended.
    /// </summary>
    internal static HrCore.Outcome Patch(ISuspendedGame game, (string Canonical, string Host)? direct, ILogger? log, bool reporterOff = false, bool dllsClean = false, bool compression = true,
        GameLaunch? launch = null, long now = 0, string? dll = null, IReadOnlyList<string>? skip = null)
    {
        (LodgePatches, Tampered, Closed, Part) = (false, false, null, null);
        var flags = Flags(direct is not null, Frameless, compression, reporterOff, dllsClean, launch?.NoDayEnd == true, LauncherProfile.Current, LoadClosed);
        var outcome = HrCore.Start(game, new(flags, direct?.Canonical, direct?.Host, launch, now, skip), log, dll);
        (LodgePatches, Tampered, Closed, Part) = (outcome.LodgePatches, outcome.Tampered, outcome.Closed, outcome.Part);
        return outcome;
    }

    static GameProcess? StartUnpatched(ProcessStartInfo info, ILogger? log)
    {
        try
        {
            if (Process.Start(info) is not { } p) return null;
            return new(() => !p.HasExited && HasVisibleWindow((uint)p.Id), () => p.HasExited ? p.ExitCode : null, p.Dispose) { Id = p.Id, Handle = p.Handle, Memory = () => GameMemory.Read(p.Handle), Times = () => TimesOf(p.Handle) };
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            if (e is System.ComponentModel.Win32Exception w) NoteStartError(w.NativeErrorCode, "Process.Start", log);
            else log?.LogWarning("Process.Start failed: {Message}", e.Message);
            return null;
        }
    }

    /// <summary>Shows a window of the game over the others (restored when minimized).</summary>
    public static void BringToFront(nint window)
    {
        if (IsIconic(window)) ShowWindow(window, 9); // SW_RESTORE
        SetForegroundWindow(window);
    }

    /// <summary>The creation and, once exited, the exit time (UTC) of the process <paramref name="handle"/> holds; null when Windows does not tell.</summary>
    internal static (DateTime Created, DateTime? Exited)? TimesOf(nint handle) =>
        GetProcessTimes(handle, out var created, out var exited, out _, out _) && created > 0 ? (DateTime.FromFileTimeUtc(created), exited > 0 ? DateTime.FromFileTimeUtc(exited) : null) : null;

    internal static bool HasVisibleWindow(uint pid)
    {
        var found = false;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var owner);
            if (owner == pid && IsWindowVisible(h)) found = true;
            return !found;
        }, 0);
        return found;
    }

    /// <summary>Whether the process <paramref name="id"/> has ended (its handle is signalled). Windows' list of processes still shows an ended one for a moment, so a look-up by name asks this.
    /// False for one still exiting (#1552: such a copy is judged by <see cref="ClientCopies"/>) and for one Windows does not let the launcher open: it counts as running, as before.</summary>
    internal static bool Ended(int id)
    {
        var handle = OpenProcess(Synchronize, false, (uint)id);
        if (handle == 0) return Marshal.GetLastWin32Error() == InvalidParameter; // no process of that id any more
        try { return WaitForSingleObject(handle, 0) == 0; }
        finally { CloseHandle(handle); }
    }

    internal const uint Synchronize = 1048576; // SYNCHRONIZE
    const int InvalidParameter = 87;

    internal const uint QueryLimited = 4096, StillActive = 259; // PROCESS_QUERY_LIMITED_INFORMATION; the "has no exit code yet" value

    delegate bool EnumWindowsProc(nint window, nint param);

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc callback, nint param);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint window);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] internal static extern bool GetExitCodeProcess(nint process, out uint code);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(nint process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll")] internal static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")] internal static extern uint WaitForSingleObject(nint handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool TerminateProcess(nint process, uint exitCode);
}

/// <summary>A direct start: the game, null when it did not start; <paramref name="Refused"/> is why the host patch refused (that game was ended, never resumed); <paramref name="CrashRedirected"/> whether the crash reporter's call was retargeted, null when not tried;
/// <paramref name="Tampered"/>: the payload found the game's memory changed while it started, and that game was ended. <paramref name="ExitCode"/> and <paramref name="Ran"/>: of a refused start whose game ended by itself (<see cref="HrCore.Outcome"/>).</summary>
public sealed record GameStart(GameProcess? Game, string? Refused = null, bool? CrashRedirected = null, bool Tampered = false, int? ExitCode = null, TimeSpan Ran = default);

/// <summary>The last game starts the launcher watched, in runs.json next to launcher.json (at most <see cref="Keep"/>). A missing or damaged file is no history.</summary>
public sealed class RunHistory(string path, ILogger? log = null)
{
    public const int Keep = 10;
    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true };

    public static string PathNextTo(string prefsPath) => Path.Combine(Path.GetDirectoryName(prefsPath)!, "runs.json");

    public IReadOnlyList<GameRun> Load()
    {
        try
        {
            using var f = FileSwap.OpenRead(path);
            return JsonSerializer.Deserialize<List<GameRun>>(f, Json) ?? [];
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>Appends the run; a write that fails loses only that record and is logged (<see cref="FileSwap.Failed"/>). The new file replaces the old one whole (a reader that has it open, the problem report, keeps the old one and does not stop the replace).</summary>
    public void Add(GameRun run)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            FileSwap.Replace(path, JsonSerializer.SerializeToUtf8Bytes(Load().Append(run).TakeLast(Keep), Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { FileSwap.Failed(log, path, e); }
    }
}
