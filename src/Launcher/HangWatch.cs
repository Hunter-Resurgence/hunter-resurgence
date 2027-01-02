using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Resurgence.Launcher;

/// <summary>How long a game's window has not responded, from what Windows says at each look: true at each look from the moment it has been <paramref name="notResponding"/> in a row.</summary>
sealed class HangTimer(TimeSpan notResponding)
{
    /// <summary>Looks further apart than this (the PC slept, the launcher stood still) say nothing about the time between them.</summary>
    static readonly TimeSpan Gap = TimeSpan.FromSeconds(5);
    TimeSpan? since, last;

    public bool Look(bool hung, TimeSpan now)
    {
        if (now - last > Gap) since = null;
        last = now;
        if (!hung) { since = null; return false; }
        since ??= now - HangWatch.WindowsSaysAfter; // Windows had waited this long before it said so
        return now - since >= notResponding;
    }
}

/// <summary>A thread of a hung game: what Windows says it is doing and the CPU time it has had, with the part of it since the window stopped responding (null: not known).</summary>
sealed record HungThread(int Id, System.Diagnostics.ThreadState State, ThreadWaitReason? Wait, TimeSpan Cpu, TimeSpan? Since, bool Window);

/// <summary>A browser helper of a hung game: a process of the game's exe that it started, its kind the <c>--type=</c> of its command line.</summary>
sealed record HungHelper(int Id, string Kind, TimeSpan Cpu, int Threads);

/// <summary>
/// The hang record (docs/launcher.md#the-hang-record, #1836): while a game this launcher started runs, a look every second at whether its window responds (<c>IsHungAppWindow</c>, which asks Windows and sends the game nothing); after
/// <see cref="NotResponding"/> in a row, once per game process, a line in <c>launcher.log</c> per thread of the game and per browser helper, and a small dump (<c>hr_dump.exe</c>: threads' stacks and the module list) next to the log,
/// which the problem report of that run takes (<see cref="Diagnostics"/>). The record itself only observes: the game is never ended by it (the launcher ends a hung game only after a lost graphics card, <see cref="Dxvk.CardLost"/>). Windows only: under Wine nothing runs.
/// A long load that blocks the window uses up the game's one record, and a later real hang is not recorded.
/// </summary>
static class HangWatch
{
    public static readonly TimeSpan NotResponding = TimeSpan.FromSeconds(30);

    /// <summary>What Windows waits for a window's thread to take a message before it calls the window hung.</summary>
    internal static readonly TimeSpan WindowsSaysAfter = TimeSpan.FromSeconds(5);

    // a look costs about 0.2 ms
    static readonly TimeSpan Every = TimeSpan.FromSeconds(1);

    /// <summary>How long the dump's writer may take; then it is ended, as the snapshot it holds keeps memory charged. The game's threads are not stopped for it.</summary>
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
        if (game is { Id: > 0 } && !Wine) game.Record = Start(game, Path.GetFileName(exe), LauncherProfile.Current.DataDir, Writer, NotResponding, log);
        return game;
    }

    /// <summary>Whether Windows calls a visible window of <paramref name="pid"/> not responding; never under Wine.</summary>
    internal static bool Hung(int pid) => pid > 0 && !Wine && HungWindowThread(pid) != 0;

    /// <summary>The set-up of <see cref="Watch"/>, done before it returns; the task is the watch.</summary>
    internal static Task Start(GameProcess game, string exe, string folder, string writer, TimeSpan notResponding, ILogger? log)
    {
        var handle = HandleFor(game.Handle, game.Id, log); // now, while the start's handle is surely open
        if (handle is null) return Task.CompletedTask;
        try
        {
            var process = Process.GetProcessById(game.Id); // for its threads: nothing of it may open the process
            return Task.Run(async () =>
            {
                using (process)
                using (handle)
                    await RunAsync(process, handle, exe, folder, writer, notResponding, log);
            });
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            handle.Dispose();
            log?.LogWarning("The game's window is not watched for hangs: {Message}", e.Message);
            return Task.CompletedTask;
        }
    }

    /// <summary>The watch's own handle of the game, with only the rights the watch and the dump's writer need: a copy of the one the start gave, which keeps its rights
    /// whatever the process allows to those who open it later; the process is opened by its id only when there is none. Null: neither works, and the log says why.</summary>
    internal static SafeProcessHandle? HandleFor(nint start, int pid, ILogger? log)
    {
        const uint rights = QueryInformation | VmRead | CreateProcess;
        nint handle = 0;
        if (start == 0) handle = OpenProcess(rights, false, pid);
        else DuplicateHandle(-1, start, -1, out handle, rights, false, 0);
        if (handle != 0) return new(handle, ownsHandle: true);
        log?.LogWarning("The game's window is not watched for hangs: {Message}", Marshal.GetLastPInvokeErrorMessage());
        return null;
    }

    /// <summary>The loop of <see cref="Watch"/>: returns when the game has exited or the one record is made. Never throws.</summary>
    internal static async Task RunAsync(Process process, SafeProcessHandle handle, string exe, string folder, string writer, TimeSpan notResponding, ILogger? log)
    {
        try
        {
            var (timer, clock) = (new HangTimer(notResponding), Stopwatch.StartNew());
            Dictionary<int, TimeSpan>? atStart = null; // the threads' CPU times when the window was first seen hung
            // not Process.HasExited, which opens the process by its id
            for (; GetExitCodeProcess(handle, out var code) && code == StillActive; await Task.Delay(Every))
            {
                var window = HungWindowThread(process.Id);
                var record = timer.Look(window != 0, clock.Elapsed);
                if (window == 0) atStart = null;
                else atStart ??= CpuTimes(process);
                if (!record) continue;
                log?.LogWarning("The game's window has not responded for {Seconds} s (process {Pid}): what it is doing follows", (int)notResponding.TotalSeconds, process.Id);
                await RecordAsync(process, handle, exe, folder, writer, window, atStart!, log);
                return;
            }
        }
        catch (Exception e) { log?.LogWarning(e, "The record of the hung game failed"); } // observing must never take the launcher down
    }

    static async Task RecordAsync(Process process, SafeProcessHandle handle, string exe, string folder, string writer, int window, Dictionary<int, TimeSpan> atStart, ILogger? log)
    {
        // the threads first: the dump stops them
        foreach (var thread in Threads(process, window, atStart)) log?.LogInformation("{Line}", Line(thread));
        process.Refresh();
        await DumpIfRoomAsync(GameMemory.AvailableCommit(), process.PrivateMemorySize64, process.Id, folder, writer, log, handle);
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
        var needed = gamePrivate * 5 / 2 + (1L << 30);
        if (freeCommit >= needed) return DumpAsync(pid, folder, writer, log, handle);
        if (freeCommit is { } free) log?.LogWarning("No dump of the hung game: too little free memory ({Free} MB free to commit, {Needed} MB needed)", free >> 20, needed >> 20);
        else log?.LogWarning("No dump of the hung game: Windows does not say how much memory is free");
        return Task.CompletedTask;
    }

    /// <summary>Has <paramref name="writer"/> write the dump of <paramref name="pid"/> into <paramref name="folder"/>, through <paramref name="handle"/> (<see cref="HandleFor"/>) when given, which is copied into the writer; the log says how long it took and how big it is, or why there is none, and what the game noted about a file read that Windows refused, when its stacks hold that (#2616). The writer dumps a snapshot, so the game is held only while that is taken; a writer that takes longer than <paramref name="within"/> is ended.</summary>
    internal static async Task DumpAsync(int pid, string folder, string writer, ILogger? log, SafeProcessHandle? handle = null, TimeSpan? within = null)
    {
        var path = DumpPath(folder, pid);
        try
        {
            Directory.CreateDirectory(folder);
            var info = new ProcessStartInfo(writer) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = handle is not null, RedirectStandardOutput = true, RedirectStandardError = true };
            info.ArgumentList.Add(pid.ToString(CultureInfo.InvariantCulture));
            info.ArgumentList.Add(path);
            if (handle is not null) info.ArgumentList.Add("-");
            using var p = Process.Start(info)!;
            var (output, error) = (p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync());
            if (handle is not null) Hand(handle, p);
            var limit = within ?? DumpWithin;
            using var wait = new CancellationTokenSource(limit);
            try { await p.WaitForExitAsync(wait.Token); }
            catch (OperationCanceledException)
            {
                p.Kill(entireProcessTree: true);
                log?.LogWarning("No dump of the hung game: its writer was not done after {Seconds} s and was ended", (int)limit.TotalSeconds);
                return;
            }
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

    /// <summary>Puts a copy of <paramref name="handle"/> into the running <paramref name="writer"/> and sends it the copy's number: no handle is ever inheritable,
    /// so no other child of the launcher can get it.</summary>
    static void Hand(SafeProcessHandle handle, Process writer)
    {
        // closed also when the copy fails: the writer then stops waiting for the number
        using var input = writer.StandardInput;
        if (!DuplicateHandle(-1, handle, writer.SafeHandle, out var theirs, 0, false, SameAccess)) throw new Win32Exception();
        input.WriteLine(theirs.ToString(CultureInfo.InvariantCulture));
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
    const uint QueryInformation = 0x400, VmRead = 0x10, CreateProcess = 0x80, SameAccess = 2, StillActive = 259;

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool DuplicateHandle(nint fromProcess, nint handle, nint toProcess, out nint copy, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool DuplicateHandle(nint fromProcess, SafeProcessHandle handle, SafeProcessHandle toProcess, out nint copy, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll", SetLastError = true)] static extern nint OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);

    delegate bool EnumWindowsProc(nint window, nint param);

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc callback, nint param);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] static extern bool IsHungAppWindow(nint window);
}
