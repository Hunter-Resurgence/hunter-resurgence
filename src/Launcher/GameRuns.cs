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
    /// The known exe is started suspended and gets the patches of <see cref="Patch"/>; any other exe starts as it is.
    /// </summary>
    public static GameProcess? Start(ProcessStartInfo info, ILogger? log)
    {
        var sha = LogLock.Sha256(info.FileName);
        if (sha != LogLock.Known.ExeSha256)
        {
            log?.LogInformation("The game's patches are not applied, the game starts without them: not the known exe ({Sha256})", sha ?? "unreadable");
            return StartUnpatched(info, log);
        }
        if (SuspendedProcess.Create(info, log) is not { } game) return null;
        return Patch(game, null, log).Resumed ? game.Started() : null;
    }

    /// <summary>A direct start (docs/launcher.md#direct-connection) of the known exe (the caller checked its SHA-256): started suspended, pointed at <paramref name="host"/> instead of <paramref name="canonical"/> by the host patch, then patched as <see cref="Start(ProcessStartInfo, ILogger?)"/>
    /// (<paramref name="compression"/>: the server's switch of <see cref="Decompression"/>).</summary>
    public static GameStart StartDirect(ProcessStartInfo info, string canonical, string host, bool compression, ILogger? log)
    {
        // the crash reporter's redirect (CrashRedirect) is for a start whose arguments turn the reporter off; its DLLs are checked before the game exists (a throw leaves no suspended game), in the folder the loader reads them from
        var off = info.Arguments.Contains(LauncherBridge.NoCrashReports, StringComparison.Ordinal);
        var clean = off && Path.GetDirectoryName(info.FileName) is { } folder && CrashRedirect.Dlls.All(d => CleanDlls.Clean(Path.Combine(folder, d)));
        if (SuspendedProcess.Create(info, log) is not { } game) return new(null);
        var (resumed, refused, redirected) = Patch(game, (canonical, host), log, off, clean, compression);
        return new(resumed ? game.Started() : null, refused, redirected);
    }

    /// <summary>Whether the last <see cref="Patch"/> applied all three lodge patches (the join, the mark and the far one): the game then loads a lodge another player's host allows, so a join may say so to the server (<see cref="ILauncherBridge.JoinsLodges"/>). The start that wants the answer (<see cref="LauncherBridge"/>) clears it first and reads it after, on its own thread: a start that does not call <see cref="Patch"/> (another exe) leaves it false.</summary>
    [ThreadStatic] internal static bool LodgePatches;

    /// <summary>Input of <see cref="Patch"/>, set by <see cref="LauncherBridge"/> around a start (false otherwise, and after it): the start's display mode is Borderless, so the window is created without a frame (<see cref="FramelessStart"/>). The start is synchronous, so the thread is the start's.</summary>
    [ThreadStatic] internal static bool Frameless;

    /// <summary>The three lodge patches, each on its own (a refused one is logged and the others still apply); true when all three applied.</summary>
    internal static bool ApplyLodgePatches(ISuspendedGame game, ILogger? log)
    {
        var join = LodgeJoin.Known.ApplyAndLog(game, log);
        var mark = LodgeFlag.Known.ApplyAndLog(game, log);
        var far = LodgeFar.Known.ApplyAndLog(game, log);
        return join && mark && far;
    }

    /// <summary>
    /// Patches the known exe started suspended and resumes it. In a direct start (<paramref name="direct"/>: the name the game has built in and the one to use) the host patch (<see cref="HostPatch"/>) comes first and must hold: when it refuses,
    /// the game is ended, never resumed, and the reason returned. Then the goose call patch (<see cref="GooseCall"/>), the rabbit sound patch (<see cref="RabbitSound"/>), the coat table patch (<see cref="CoatTable"/>), the dog answer patch (<see cref="DogAnswer"/>), the joint guard (<see cref="JointGuard"/>), the empty fetch patch (<see cref="EmptyFetch"/>), the shot weapon name patch (<see cref="ShotWeaponName"/>), the help hint patch (<see cref="HelpHint"/>), the confirm kill score patch (<see cref="ConfirmScore"/>), the own-predator patch (<see cref="PredatorSelf"/>), the antler build patch (<see cref="RackDraw"/>), the pellet organ patch (<see cref="PelletOrgans"/>), the lodge join patch (<see cref="LodgeJoin"/>), the lodge mark patch (<see cref="LodgeFlag"/>), the far lodge patch (<see cref="LodgeFar"/>), the lodge visibility patch (<see cref="LodgeVisibility"/>), the lodge recount patch (<see cref="LodgeRecount"/>),
    /// the remote kill patch (<see cref="RemoteKill"/>), the spawn fuel patch (<see cref="SpawnFuel"/>), the screenshot size patch (<see cref="ShotScale"/>), in a Borderless start only (<see cref="Frameless"/>) the frameless start patch (<see cref="FramelessStart"/>),
    /// in a direct start only the key binding patch (<see cref="KeyBindings"/>, under the server's switch like the host patch), the decompression patch (<see cref="Decompression"/>, under that switch too and its own remote switch,
    /// <paramref name="compression"/>: when off the log says so and its places are not even read) and, when the start's arguments turn the crash reporter off (<paramref name="reporterOff"/>), its redirect
    /// (<see cref="CrashRedirect"/>; <paramref name="dllsClean"/>: the reporter's two DLLs are the clean files), and the log lock (<see cref="LogLock"/>), each on its own: one that does not apply is logged and the game starts without it.
    /// Only the host patch's refusal ends the game on purpose; every other patch that does not apply is logged and the game starts as it is, or with a harmless part of it (the joint guard's remove jump alone changes nothing that works today).
    /// A game that is not resumed, whatever the reason (a refusal, a failed resume, an exception), is ended: it is never left suspended. Redirected: whether the crash reporter's call was retargeted (written and read back); null when the redirect was not tried.
    /// </summary>
    internal static (bool Resumed, string? Refused, bool? Redirected) Patch(ISuspendedGame game, (string Canonical, string Host)? direct, ILogger? log, bool reporterOff = false, bool dllsClean = false, bool compression = true)
    {
        var resumed = false;
        LodgePatches = false;
        try
        {
            if (direct is { } d && HostPatch.Known.Apply(game, d.Canonical, d.Host) is { } why) return (false, why, null);
            GooseCall.Known.ApplyAndLog(game, log);
            RabbitSound.Known.ApplyAndLog(game, log);
            CoatTable.Known.ApplyAndLog(game, log);
            DogAnswer.Known.ApplyAndLog(game, log);
            JointGuard.Known.ApplyAndLog(game, log);
            EmptyFetch.Known.ApplyAndLog(game, log);
            ShotWeaponName.Known.ApplyAndLog(game, log);
            HelpHint.Known.ApplyAndLog(game, log);
            ConfirmScore.Known.ApplyAndLog(game, log);
            PredatorSelf.Known.ApplyAndLog(game, log);
            RackDraw.Known.ApplyAndLog(game, log);
            PelletOrgans.Known.ApplyAndLog(game, log);
            LodgePatches = ApplyLodgePatches(game, log);
            LodgeVisibility.Known.ApplyAndLog(game, log);
            LodgeRecount.Known.ApplyAndLog(game, log);
            RemoteKill.Known.ApplyAndLog(game, log);
            SpawnFuel.Known.ApplyAndLog(game, log);
            ShotScale.Known.ApplyAndLog(game, log);
            if (Frameless) FramelessStart.Known.ApplyAndLog(game, log);
            if (direct is not null)
            {
                KeyBindings.Known.ApplyAndLog(game, log);
                Decompression.Known.ApplyAndLog(game, compression, log);
            }
            bool? redirected = direct is { } to && reporterOff ? CrashRedirect.Known.ApplyAndLog(game, to.Host, dllsClean, log) : null;
            return (resumed = LogLock.Known.ApplyAndResume(game, log), null, redirected);
        }
        finally { if (!resumed) game.Kill(); }
    }

    static GameProcess? StartUnpatched(ProcessStartInfo info, ILogger? log)
    {
        try
        {
            if (Process.Start(info) is not { } p) return null;
            return new(() => !p.HasExited && HasVisibleWindow((uint)p.Id), () => p.HasExited ? p.ExitCode : null, p.Dispose) { Id = p.Id, Memory = () => GameMemory.Read(p.Handle), Times = () => TimesOf(p.Handle) };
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

    const uint Synchronize = 1048576; // SYNCHRONIZE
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
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(nint handle, uint milliseconds);
}

/// <summary>A direct start: the game, null when it did not start; <paramref name="Refused"/> is why the host patch refused (that game was ended, never resumed); <paramref name="CrashRedirected"/> whether the crash reporter's call was retargeted, null when not tried.</summary>
public sealed record GameStart(GameProcess? Game, string? Refused = null, bool? CrashRedirected = null);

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
