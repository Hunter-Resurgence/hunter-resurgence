using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Resurgence.Launcher;

/// <summary>How long a game's window has not responded, from what Windows says at each look: true once, when it is <paramref name="notResponding"/> in a row.</summary>
sealed class HangTimer(TimeSpan notResponding)
{
    /// <summary>Looks further apart than this (the PC slept, the launcher stood still) say nothing about the time between them.</summary>
    static readonly TimeSpan Gap = TimeSpan.FromSeconds(5);
    TimeSpan? since, last;
    bool done;

    public bool Look(bool hung, TimeSpan now)
    {
        if (done) return false;
        if (now - last > Gap) since = null;
        last = now;
        if (!hung) { since = null; return false; }
        since ??= now - HangWatch.WindowsSaysAfter; // Windows had waited this long before it said so
        return done = now - since >= notResponding;
    }
}

/// <summary>A thread of a hung game: what Windows says it is doing and the CPU time it has had, with the part of it since the window stopped responding (null: not known).</summary>
sealed record HungThread(int Id, System.Diagnostics.ThreadState State, ThreadWaitReason? Wait, TimeSpan Cpu, TimeSpan? Since, bool Window);

/// <summary>A browser helper of a hung game: a process of the game's exe that it started, its kind the <c>--type=</c> of its command line.</summary>
sealed record HungHelper(int Id, string Kind, TimeSpan Cpu, int Threads);

/// <summary>
/// The hang record (docs/launcher.md#the-hang-record, #1836): while a game this launcher started runs, a look every second at whether its window responds (<c>IsHungAppWindow</c>, which asks Windows and sends the game nothing); after
/// <see cref="NotResponding"/> in a row, once per game process, a line in <c>launcher.log</c> per thread of the game and per browser helper, and a small dump (<c>hr_dump.exe</c>: threads' stacks and the module list) next to the log,
/// which the problem report of that run takes (<see cref="Diagnostics"/>). It only observes: the game is never ended or restarted. Windows only: under Wine nothing runs.
/// A long load that blocks the window uses up the game's one record, and a later real hang is not recorded.
/// </summary>
static class HangWatch
{
    public static readonly TimeSpan NotResponding = TimeSpan.FromSeconds(30);

    /// <summary>What Windows waits for a window's thread to take a message before it calls the window hung.</summary>
    internal static readonly TimeSpan WindowsSaysAfter = TimeSpan.FromSeconds(5);

    // a look costs about 0.2 ms
    static readonly TimeSpan Every = TimeSpan.FromSeconds(1);

    /// <summary>How long the launcher waits for the dump's writer before it says so; the writer is never ended (one ended half way would leave the game's threads stopped).</summary>
    static readonly TimeSpan DumpWithin = TimeSpan.FromSeconds(60);

    /// <summary>The dump's writer: 32-bit like the game, next to the launcher's exe.</summary>
    static string Writer => Path.Combine(AppContext.BaseDirectory, "hr_dump.exe");

    static bool Wine => NativeLibrary.TryGetExport(NativeLibrary.Load("ntdll.dll"), "wine_get_version", out _);

    /// <summary>The dump of the game process <paramref name="pid"/> in <paramref name="folder"/>.</summary>
    internal static string DumpPath(string folder, int pid) => Path.Combine(folder, $"hang-{pid.ToString(CultureInfo.InvariantCulture)}.dmp");

    /// <summary>The dumps in <paramref name="folder"/> with the id of the process each is of, newest first. At most one game's is there: the next try to start deletes it (<see cref="Clear"/>).</summary>
    internal static IEnumerable<(string Path, int Pid)> Dumps(string folder) =>
        Directory.Exists(folder)
            ? new DirectoryInfo(folder).GetFiles("hang-*.dmp").OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => (f.FullName, Ok: int.TryParse(Path.GetFileNameWithoutExtension(f.Name).AsSpan("hang-".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var pid), pid))
                .Where(f => f.Ok).Select(f => (f.FullName, f.pid))
            : [];

    /// <summary>Deletes what an earlier game left: with a new game the run its dump belongs to is no longer the last one, so no report takes it. A file that cannot be deleted now goes at the next start.</summary>
    internal static void Clear(string folder, ILogger? log)
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            foreach (var file in Directory.GetFiles(folder, "hang-*"))
                File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log?.LogWarning("The record of an earlier hung game could not be deleted: {Message}", e.Message); }
    }

    /// <summary>Watches <paramref name="game"/>, just started from <paramref name="exe"/>, until it exits; returns it.</summary>
    public static GameProcess? Watch(GameProcess? game, string exe, ILogger? log)
    {
        if (game is not { Id: > 0 }) return game;
        var folder = LauncherProfile.Current.DataDir;
        if (Wine) return game;
        try
        {
            var process = Process.GetProcessById(game.Id);
            _ = process.SafeHandle; // held from now on: the id stays this process's
            var forDump = ForDump(game.Handle, log); // now, while the game's handle is surely open
            _ = Task.Run(async () =>
            {
                using (process)
                using (forDump)
                    await RunAsync(process, Path.GetFileName(exe), folder, Writer, forDump, NotResponding, log);
            });
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { log?.LogWarning("The game's window is not watched for hangs: {Message}", e.Message); }
        return game;
    }

    /// <summary>A copy of the handle the start gave, with only the rights the dump's writer needs; null: there is none, and the writer opens the process itself.
    /// A handle from the start keeps its rights whatever the process allows to those who open it later.</summary>
    internal static SafeProcessHandle? ForDump(nint start, ILogger? log)
    {
        if (start == 0) return null;
        if (DuplicateHandle(-1, start, -1, out var copy, QueryInformation | VmRead | CreateProcess, false, 0)) return new(copy, ownsHandle: true);
        log?.LogWarning("The game's handle could not be copied for the dump of a hung game: {Message}", Marshal.GetLastPInvokeErrorMessage());
        return null;
    }

    /// <summary>The loop of <see cref="Watch"/>: returns when <paramref name="process"/> has exited or the one record is made. Never throws.</summary>
    internal static async Task RunAsync(Process process, string exe, string folder, string writer, SafeProcessHandle? forDump, TimeSpan notResponding, ILogger? log)
    {
        try
        {
            var (timer, clock) = (new HangTimer(notResponding), Stopwatch.StartNew());
            Dictionary<int, TimeSpan>? atStart = null; // the threads' CPU times when the window was first seen hung
            for (; !process.HasExited; await Task.Delay(Every))
            {
                var window = HungWindowThread(process.Id);
                var record = timer.Look(window != 0, clock.Elapsed);
                if (window == 0) atStart = null;
                else atStart ??= CpuTimes(process);
                if (!record) continue;
                log?.LogWarning("The game's window has not responded for {Seconds} s (process {Pid}): what it is doing follows", (int)notResponding.TotalSeconds, process.Id);
                await RecordAsync(process, exe, folder, writer, forDump, window, atStart!, log);
                return;
            }
        }
        catch (Exception e) { log?.LogWarning(e, "The record of the hung game failed"); } // observing must never take the launcher down
    }

    static async Task RecordAsync(Process process, string exe, string folder, string writer, SafeProcessHandle? forDump, int window, Dictionary<int, TimeSpan> atStart, ILogger? log)
    {
        // the threads first: the dump stops them
        foreach (var thread in Threads(process, window, atStart)) log?.LogInformation("{Line}", Line(thread));
        process.Refresh();
        await DumpIfRoomAsync(GameMemory.AvailableCommit(), process.PrivateMemorySize64, process.Id, folder, writer, log, forDump);
        foreach (var helper in Helpers(process.Id, exe)) log?.LogInformation("{Line}", Line(helper));
    }

    /// <summary>One <c>launcher.log</c> line of a thread.</summary>
    internal static string Line(HungThread t) => string.Create(CultureInfo.InvariantCulture,
        $"Hung game thread {t.Id}: state {t.State}{(t.Wait is { } wait ? $", wait reason {wait}" : "")}, CPU {t.Cpu.TotalSeconds:0.000} s{(t.Since is { } since ? string.Create(CultureInfo.InvariantCulture, $" ({since.TotalSeconds:0.000} s of it since it stopped responding)") : "")}{(t.Window ? ", runs the window" : "")}");

    /// <summary>One <c>launcher.log</c> line of a browser helper.</summary>
    internal static string Line(HungHelper h) => string.Create(CultureInfo.InvariantCulture, $"Hung game helper {h.Id}: kind {h.Kind}, CPU {h.Cpu.TotalSeconds:0.000} s, {h.Threads} threads");

    static Dictionary<int, TimeSpan> CpuTimes(Process process)
    {
        var times = new Dictionary<int, TimeSpan>();
        process.Refresh();
        foreach (ProcessThread thread in process.Threads)
            if (Read(() => thread.TotalProcessorTime) is { } cpu) times[thread.Id] = cpu;
        return times;
    }

    static IEnumerable<HungThread> Threads(Process process, int window, Dictionary<int, TimeSpan> atStart)
    {
        process.Refresh();
        foreach (ProcessThread thread in process.Threads)
        {
            // a thread that ended meanwhile says nothing
            if (Read(() => thread.ThreadState) is not { } state || Read(() => thread.TotalProcessorTime) is not { } cpu) continue;
            var wait = state == System.Diagnostics.ThreadState.Wait ? Read(() => thread.WaitReason) : null;
            yield return new(thread.Id, state, wait, cpu, atStart.TryGetValue(thread.Id, out var before) ? cpu - before : null, thread.Id == window);
        }
    }

    static T? Read<T>(Func<T> read) where T : struct
    {
        try { return read(); }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException) { return null; }
    }

    static IEnumerable<HungHelper> Helpers(int game, string exe)
    {
        foreach (var copy in ClientCopies.Read(exe).Where(c => c.Parent == game && c.Type is not null))
        {
            HungHelper? helper = null;
            try
            {
                using var p = Process.GetProcessById(copy.Id);
                helper = new(copy.Id, copy.Type!, p.TotalProcessorTime, p.Threads.Count);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { } // gone meanwhile
            if (helper is not null) yield return helper;
        }
    }

    /// <summary><see cref="DumpAsync"/>, unless the PC is too short of memory for the snapshot it takes: Windows charges a copy of the game's private memory while there is one
    /// (twice over while it is made), so <paramref name="freeCommit"/> has to be 2.5 times <paramref name="gamePrivate"/> and 1 GB more; else, or when it is not known, the log says so.</summary>
    internal static Task DumpIfRoomAsync(long? freeCommit, long gamePrivate, int pid, string folder, string writer, ILogger? log, SafeProcessHandle? handle = null)
    {
        if (freeCommit >= gamePrivate * 5 / 2 + (1L << 30)) return DumpAsync(pid, folder, writer, log, handle);
        log?.LogWarning("No memory record: too little free memory");
        return Task.CompletedTask;
    }

    /// <summary>Has <paramref name="writer"/> write the dump of <paramref name="pid"/> into <paramref name="folder"/>, through <paramref name="handle"/> (<see cref="ForDump"/>) when given, which the writer inherits; the log says how long it took and how big it is, or why there is none, and what the game noted about a file read that Windows refused, when its stacks hold that (#2616). The writer dumps a snapshot, so the game is held only while that is taken.</summary>
    internal static async Task DumpAsync(int pid, string folder, string writer, ILogger? log, SafeProcessHandle? handle = null)
    {
        var path = DumpPath(folder, pid);
        try
        {
            Directory.CreateDirectory(folder);
            var info = new ProcessStartInfo(writer) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            info.ArgumentList.Add(pid.ToString(CultureInfo.InvariantCulture));
            info.ArgumentList.Add(path);
            if (handle is not null) info.ArgumentList.Add(handle.DangerousGetHandle().ToString(CultureInfo.InvariantCulture));
            using var p = StartWith(info, handle);
            var (output, error) = (p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync());
            using var wait = new CancellationTokenSource(DumpWithin);
            try { await p.WaitForExitAsync(wait.Token); }
            catch (OperationCanceledException) { log?.LogWarning("The dump of the hung game is not written after {Seconds} s; its writer is left to finish", (int)DumpWithin.TotalSeconds); return; }
            if (p.ExitCode == 0 && File.Exists(path))
            {
                var lines = (await output).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                log?.LogInformation("Dump of the hung game written: {Bytes} bytes in {Ms} ms", new FileInfo(path).Length, lines.FirstOrDefault());
                if (lines.ElementAtOrDefault(1) is { } refused) log?.LogWarning("Windows refused the hung game a file: {Text}", refused);
            }
            else log?.LogWarning("No dump of the hung game: its writer ended with exit code {Code}: {Why}", p.ExitCode, (await error).Trim());
        }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException) { log?.LogWarning("No dump of the hung game: {Why}", e.Message); }
    }

    /// <summary>Starts <paramref name="info"/>, which redirects its output and so inherits what is inheritable: <paramref name="handle"/> is that only for this start.</summary>
    static Process StartWith(ProcessStartInfo info, SafeProcessHandle? handle)
    {
        if (handle is null) return Process.Start(info)!;
        if (!SetHandleInformation(handle, Inherit, Inherit)) throw new Win32Exception();
        try { return Process.Start(info)!; }
        finally { SetHandleInformation(handle, Inherit, 0); }
    }

    /// <summary>The thread of a visible top-level window of <paramref name="pid"/> that Windows calls not responding; 0: none.</summary>
    internal static int HungWindowThread(int pid)
    {
        var thread = 0;
        EnumWindows((window, _) =>
        {
            var owning = GetWindowThreadProcessId(window, out var owner);
            if (owner == pid && IsWindowVisible(window) && IsHungAppWindow(window)) thread = (int)owning;
            return thread == 0;
        }, 0);
        return thread;
    }

    // CreateProcess: what a snapshot of the process needs besides reading it
    const uint QueryInformation = 0x400, VmRead = 0x10, CreateProcess = 0x80, Inherit = 1;

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool DuplicateHandle(nint fromProcess, nint handle, nint toProcess, out nint copy, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetHandleInformation(SafeProcessHandle handle, uint mask, uint flags);

    delegate bool EnumWindowsProc(nint window, nint param);

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc callback, nint param);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] static extern bool IsHungAppWindow(nint window);
}
