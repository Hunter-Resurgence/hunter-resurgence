using System.ComponentModel;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Resurgence.Launcher;

/// <summary>One process of the client: its id, its main window (0 when it has none) and when it started (UTC; null when Windows does not tell).</summary>
public readonly record struct ClientProcess(int Id, nint Window, DateTime? Started = null);

public enum FileProblem { None, NotConfigured, Missing, BadFormat }

/// <summary>The graphics file as the client reads it (line numbers are the file's, line 1 is the format marker).</summary>
public sealed record GraphicsSettings
{
    public bool Fullscreen { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int Hz { get; set; }
    /// <summary>0 Low .. 3 Very high.</summary>
    public int Scene { get; set; }
    /// <summary>0 Low .. 2 High.</summary>
    public int Texture { get; set; }
    /// <summary>0 Low .. 3 Very high.</summary>
    public int Shadow { get; set; }
    /// <summary>0 Off, 1 2x, 2 4x, 3 8x.</summary>
    public int Msaa { get; set; }
    /// <summary>0 Default, 1 Off, 2 2x, 3 4x, 4 8x, 5 16x.</summary>
    public int Aniso { get; set; }
    public bool Vsync { get; set; }
    /// <summary>The contextual help line (10th): the number the file holds, 0 off; null when the line is missing or holds no number. The game applies it over the options file's key.</summary>
    public int? ContextualHelp { get; set; }
    /// <summary>The extended audio memory line (11th): the number the file holds, 0 off; null when the line is missing or holds no number. On, the game's sound pool is 250 MB instead of 220 MB and it uses about 30 MB more memory (#974).</summary>
    public int? ExtendedAudio { get; set; }
}

/// <summary>
/// Reads and writes the game's graphics file in %APPDATA%. Only the edited values change; every other byte stays (the file is handled as Latin-1,
/// which maps every byte to one char). The client reads it once at start, so nothing is written while it runs. Before every start <see cref="CarryGraphics"/> also replaces the start mode's graphics file by the newest one.
/// </summary>
public static class GameFiles
{
    public const string BackupSuffix = ".resurgence-backup";
    const int Marker = 129;

    static readonly Encoding Latin1 = Encoding.Latin1;
    static readonly Regex Int = new(@"-?\d+");

    public static string AppData => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    /// <summary>True while a process named like the client exe (without extension) runs.</summary>
    public static bool ClientRunning(string? clientExe)
    {
        if (string.IsNullOrEmpty(clientExe)) return false;
        var all = Named(clientExe);
        foreach (var p in all) p.Dispose();
        return all.Length > 0;
    }

    /// <summary>The processes named like the client exe (without extension), without the ones that have ended: Windows still lists a process for a moment after it has ended (<see cref="GameProcess.Ended"/>). The caller disposes them.
    /// The launcher's looks by name for the game and for Steam go through here.</summary>
    /// <param name="ended">Whether the process of an id has ended; null: asks Windows (<see cref="GameProcess.Ended"/>). A test feeds the answer: how long Windows lists an ended process is not in its hands.</param>
    internal static Process[] Named(string clientExe, Func<int, bool>? ended = null) =>
        [.. Process.GetProcessesByName(Path.GetFileNameWithoutExtension(clientExe)).Where(p =>
        {
            if (!(ended ?? GameProcess.Ended)(p.Id)) return true;
            p.Dispose();
            return false;
        })];

    /// <summary>
    /// #1551, #1552: the one answer to "does the game's running refuse this?" for Play, Game settings → Save, the file check and the cache clearing (the other readers of <see cref="ClientRunning"/> only ask whether it runs).
    /// A client of this launcher's own (<paramref name="own"/>, <see cref="GameOwner.Ids"/>) that Windows' error-reporting window holds is a crashed game, never a running one: it and its window are ended first (<see cref="EndHeldByErrorReportingAsync"/>, logged once in <paramref name="log"/>);
    /// one that this launcher did not start is never ended, it keeps blocking (#1812).
    /// Then the copies still there decide (<see cref="ClientCopies.Blocking"/>): only windowless copies that Windows lets the launcher neither read nor end, or browser helpers that are already exiting or that Windows will not let the launcher end (<see cref="ClientCopy.Stuck"/>)
    /// are no reason to refuse; they are logged once as a warning, and so is a copy whose WMI row (its command line) was not used, with the reason. Runs the WMI queries off the calling thread; nothing is asked when no client runs.
    /// </summary>
    /// <param name="reporterAge">How long an error-reporting window must have run before it is ended (default 10 s: it is still collecting what the problem report reads, and the callers that are no player's action, the update poll and the start, must not cut it short); a younger one holds its game, which then blocks for now.</param>
    /// <param name="own">The ids of the games this launcher started and that run. Null (no list given): a read-only question, nothing is ended. An empty list: no game of this launcher runs, and what is no game of anyone (a held crashed game, a leftover helper whose game is gone, #1999) may be ended.</param>
    public static bool ClientBlocks(string? clientExe, ILogger? log = null, Func<int, bool>? endDenied = null, TimeSpan? reporterAge = null, IReadOnlyCollection<int>? own = null, Func<int, bool>? ended = null)
    {
        if (!ClientRunning(clientExe)) return false;
        var asked = Task.Run(() => ClientBlocksAsync(clientExe!, log, endDenied, reporterAge ?? ReporterAge, own, ended));
        // the WMI queries (their connecting is not covered by their own timeout) and a held client's grace run on a pool thread: a service that hangs must not freeze the caller. No answer in time: the game blocks, as before this check existed
        if (asked.Wait(ClientBlocksWithin)) return asked.Result;
        log?.LogWarning("The client check had no answer after {Seconds} s: the game is taken as running", (int)ClientBlocksWithin.TotalSeconds);
        return true;
    }

    static readonly TimeSpan ReporterAge = TimeSpan.FromSeconds(10), ClientBlocksWithin = TimeSpan.FromSeconds(10), OrphanEndWithin = TimeSpan.FromSeconds(1);
    static string? lastStuck, lastNoRow;

    /// <summary><see cref="ClientBlocks"/> for the configured client exe, logging to launcher.log: the launcher's own questions (update now?) ask it too.</summary>
    internal static bool ClientBlocksNow() => ClientBlocks(Settings.Load().ClientExe, LauncherLog.Default.CreateLogger(typeof(GameFiles).FullName!), own: GameOwner.Launcher.Ids);

    static async Task<bool> ClientBlocksAsync(string clientExe, ILogger? log, Func<int, bool>? endDenied, TimeSpan reporterAge, IReadOnlyCollection<int>? own, Func<int, bool>? ended)
    {
        if (await EndHeldByErrorReportingAsync(own ?? [], TimeSpan.FromSeconds(3), log, reporterAge) is { Count: > 0 } held)
            log?.LogWarning("The client was held by Windows' error reporting, a crashed game: ended pid {Ended}", string.Join(", ", held));
        var left = ClientCopies.Read(clientExe, endDenied: endDenied, ended: ended);
        // #1999: a helper whose game is gone belongs to no game: ended alone and no longer counted. Only when the caller gives its list of own games (own, even an empty one): a question without one is read-only (RefuseStart, #1832) and ends nothing.
        // The wait is short and bounded: the whole check has ClientBlocksWithin, and the end goes on in the background when it takes longer
        if (own is not null && left.Where(c => c.Orphan && !c.ByIdOnly && !c.Exiting && !c.EndDenied).ToArray() is { Length: > 0 } orphans)
        {
            log?.LogInformation("Ending the leftover helper of a game that quit: {Copies}", ClientCopies.Describe(orphans));
            var ending = StopCopiesAsync(orphans, TimeSpan.Zero, log, "Ending the leftover helper");
            await Task.WhenAny(ending, Task.Delay(OrphanEndWithin));
            left = [.. left.Where(c => !orphans.Contains(c))];
        }
        var blocking = ClientCopies.Blocking(left);
        // once per set of copies: the update poll asks every 10 s
        var key = blocking || left.Count == 0 ? null : string.Join(',', left.Select(c => c.Id).Order());
        if (Interlocked.Exchange(ref lastStuck, key) != key && key is not null) log?.LogWarning("Only copies of the game that cannot keep it from starting are left, so nothing is refused: {Copies}", ClientCopies.Describe(left));
        // a blocking set has no line above: say why a copy was read without its command line (#1552), once per set
        var noRow = left.Where(c => c.NoRow is not null).ToArray();
        var noRowKey = noRow.Length == 0 ? null : string.Join(',', noRow.Select(c => c.Id).Order());
        if (Interlocked.Exchange(ref lastNoRow, noRowKey) != noRowKey && noRowKey is not null && key is null) log?.LogWarning("Copies of the game were read without their WMI row, so their kind is unknown: {Copies}", ClientCopies.Describe(noRow));
        return blocking;
    }

    /// <summary>The processes named like the client exe (the same match as <see cref="ClientRunning"/>) with their main windows.</summary>
    public static IReadOnlyList<ClientProcess> ClientProcesses(string? clientExe)
    {
        if (string.IsNullOrEmpty(clientExe)) return [];
        var all = Named(clientExe);
        try { return [.. all.Select(p => new ClientProcess(p.Id, p.MainWindowHandle, StartTime(p)))]; }
        finally { foreach (var p in all) p.Dispose(); }
    }

    internal static DateTime? StartTime(Process p)
    {
        try { return p.StartTime.ToUniversalTime(); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return null; }
    }

    /// <summary>Asks the game this launcher started to close like its window's × (the hunt ends as a normal quit) and stops it when it still runs after <paramref name="grace"/> (#1812: never a process found by name).
    /// An error-reporting window that holds it (<c>WerFault.exe -p &lt;id&gt;</c>) is ended first: a crashed client stays alive behind it. Every step goes to <paramref name="log"/> (launcher.log).
    /// True when Windows refused to end it (access denied: the game runs elevated or under another user).</summary>
    public static async Task<bool> StopGameAsync(GameProcess game, TimeSpan grace, ILogger? log = null)
    {
        if (game.Gone) return false;
        Process p;
        // the handle the launcher holds from the game's start keeps its id from being given to another process
        try { p = Process.GetProcessById(game.Id); }
        catch (ArgumentException) { return false; } // gone already
        await Task.Run(() => EndErrorReporting(ErrorReportingHolding([p.Id], log).Select(h => h.Reporter), log)); // a WMI query: never on the window's thread
        return await StopAsync([p], grace, log);
    }

    /// <summary>
    /// Ends the leftover <paramref name="copies"/> of a game this launcher started (its browser helpers, which stay when the game quit or crashed), each one alone (#1829): the process is opened first and its handle's creation time must equal the one read, to the microsecond
    /// (<see cref="ClientCopies.SameCreation"/>; no time read, no match: not ours), and that same handle is waited on for <paramref name="grace"/> and then terminated. Never <c>Kill(true)</c>: a helper's own children were not verified and stay. True when Windows refused to end one.
    /// </summary>
    public static async Task<bool> StopCopiesAsync(IReadOnlyList<ClientCopy> copies, TimeSpan grace, ILogger? log = null, string say = "Close the game")
    {
        var held = new List<(int Id, nint Handle)>();
        var denied = false;
        try
        {
            foreach (var c in copies)
            {
                var handle = GameProcess.OpenProcess(GameProcess.Synchronize | GameProcess.QueryLimited | Terminate, false, (uint)c.Id);
                if (handle == 0)
                {
                    denied |= System.Runtime.InteropServices.Marshal.GetLastWin32Error() == AccessDenied; // gone already, or not ours to end
                    continue;
                }
                if (!ClientCopies.SameCreation(c.Started, GameProcess.TimesOf(handle)?.Created))
                {
                    log?.LogInformation("{Say}: {Id} is not the process that was read (another creation time, or none), left alone", say, c.Id);
                    GameProcess.CloseHandle(handle);
                    continue;
                }
                held.Add((c.Id, handle));
            }
            var waited = Stopwatch.StartNew();
            while (waited.Elapsed < grace && held.Any(h => GameProcess.WaitForSingleObject(h.Handle, 0) != 0)) await Task.Delay(50);
            foreach (var (id, handle) in held)
            {
                if (GameProcess.WaitForSingleObject(handle, 0) == 0) { log?.LogInformation("{Say}: {Id} exited after {Seconds:0.0} s", say, id, waited.Elapsed.TotalSeconds); continue; }
                log?.LogInformation("{Say}: {Id} still runs after {Seconds:0.0} s, ending it alone", say, id, waited.Elapsed.TotalSeconds);
                if (GameProcess.TerminateProcess(handle, 1)) continue;
                var error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                denied |= error == AccessDenied;
                log?.LogWarning("{Say}: the end of {Id} failed: Windows error {Code}", say, id, error);
            }
            foreach (var (id, handle) in held)
                if (await Task.Run(() => GameProcess.WaitForSingleObject(handle, 5000)) != 0) log?.LogWarning("{Say}: {Id} still runs after the end", say, id);
            return denied;
        }
        finally { foreach (var (_, handle) in held) GameProcess.CloseHandle(handle); }
    }

    const uint Terminate = 1; // PROCESS_TERMINATE

    /// <summary>The <c>WerFault.exe</c> processes whose command line names one of <paramref name="clients"/> as <c>-p &lt;id&gt;</c>: the client's id and the error-reporting window's.</summary>
    internal static IEnumerable<(int Client, int Reporter)> ErrorReportingOf(IReadOnlyCollection<int> clients, IEnumerable<(int Id, string? CommandLine)> werFaults) =>
        from w in werFaults
        where w.CommandLine is not null
        from id in clients
        where Regex.IsMatch(w.CommandLine, $@"(?<=\s)-p\s+{id}(?!\d)")
        select (id, w.Id);

    /// <summary>The error-reporting windows that hold one of <paramref name="clients"/> (a WMI query: never on the window's thread). Empty when none, or when Windows does not let them be listed.</summary>
    static IReadOnlyList<(int Client, int Reporter)> ErrorReportingHolding(IReadOnlyCollection<int> clients, ILogger? log, TimeSpan minAge = default)
    {
        if (clients.Count == 0) return [];
        try
        {
            using var s = new ManagementObjectSearcher("SELECT ProcessId, CommandLine, CreationDate FROM Win32_Process WHERE Name = 'WerFault.exe'") { Options = { Timeout = TimeSpan.FromSeconds(5) } };
            var found = new List<(int, string?)>();
            foreach (var o in s.Get())
                using (o)
                    if (minAge <= TimeSpan.Zero || o["CreationDate"] is string at && DateTime.Now - ManagementDateTimeConverter.ToDateTime(at) >= minAge) found.Add((Convert.ToInt32(o["ProcessId"]), o["CommandLine"] as string));
            return [.. ErrorReportingOf(clients, found)];
        }
        catch (Exception e) when (e is ManagementException or COMException or UnauthorizedAccessException) { log?.LogInformation("The error-reporting windows could not be listed: {Error}", e.Message); return []; } // the client is still stopped by its own id
    }

    static void EndErrorReporting(IEnumerable<int> reporters, ILogger? log)
    {
        foreach (var id in reporters.Distinct())
            try { using var p = Process.GetProcessById(id); p.Kill(); log?.LogInformation("Ended the error-reporting window {Id}", id); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { log?.LogInformation("The error-reporting window {Id} could not be ended: {Error}", id, e.Message); } // gone already, or not ours to end
    }

    /// <summary>#1325: ends the clients among <paramref name="clients"/> that an error-reporting window holds (a crashed game that stays alive behind it) and those windows, and nothing else: no other process named like the client. Returns the ids of the clients that were held, none when no window holds any.</summary>
    public static async Task<IReadOnlyList<int>> EndHeldByErrorReportingAsync(IReadOnlyCollection<int> clients, TimeSpan grace, ILogger? log = null, TimeSpan minAge = default)
    {
        var held = await Task.Run(() => ErrorReportingHolding(clients, log, minAge));
        if (held.Count == 0) return [];
        var ids = held.Select(h => h.Client).Distinct().ToArray();
        // opened before the windows are ended: the handle keeps an id from being given to another process in between
        var processes = new List<Process>();
        foreach (var id in ids)
            try { processes.Add(Process.GetProcessById(id)); }
            catch (ArgumentException) { } // gone already
        EndErrorReporting(held.Select(h => h.Reporter), log);
        await StopAsync([.. processes], grace, log);
        return ids;
    }

    /// <summary>Close, wait up to <paramref name="grace"/>, then kill what is left; disposes <paramref name="processes"/>. True when a kill was refused with access denied.</summary>
    internal static async Task<bool> StopAsync(Process[] processes, TimeSpan grace, ILogger? log = null)
    {
        var denied = false;
        var ids = processes.Select(p => p.Id).ToArray();
        try
        {
            foreach (var p in processes)
                try { var sent = p.CloseMainWindow(); log?.LogInformation("Close the game: close sent to {Id} (window {Window}): {Sent}", p.Id, p.MainWindowHandle, sent); }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception) { log?.LogInformation("Close the game: {Id} is gone already ({Error})", p.Id, e.Message); }
            var waited = Stopwatch.StartNew();
            using var cts = new CancellationTokenSource(grace);
            var exited = await Task.WhenAll(processes.Select(p => ExitedAsync(p, cts.Token, log)));
            for (var i = 0; i < processes.Length; i++)
            {
                if (exited[i]) { log?.LogInformation("Close the game: {Id} exited after {Seconds:0.0} s", ids[i], waited.Elapsed.TotalSeconds); continue; }
                try
                {
                    if (processes[i].HasExited) continue;
                    log?.LogInformation("Close the game: {Id} still runs after {Seconds:0.0} s, killing it", ids[i], waited.Elapsed.TotalSeconds);
                    processes[i].Kill(true); // its child processes (the browser helpers) with it, by parent: never another process of the same name
                    log?.LogInformation("Close the game: killed {Id}", ids[i]);
                }
                catch (InvalidOperationException) { } // gone already
                catch (Win32Exception e)
                {
                    denied |= e.NativeErrorCode == AccessDenied;
                    log?.LogWarning("Close the game: the kill of {Id} failed: {Error} (code {Code})", ids[i], e.Message, e.NativeErrorCode);
                }
                catch (AggregateException e) // Kill(true): Windows refused the end of part of the process tree
                {
                    var refused = e.Flatten().InnerExceptions.OfType<Win32Exception>().ToArray();
                    denied |= refused.Any(w => w.NativeErrorCode == AccessDenied);
                    log?.LogWarning("Close the game: the kill of {Id} failed for part of its process tree: {Error}", ids[i], string.Join("; ", refused.Select(w => $"{w.Message} (code {w.NativeErrorCode})")));
                }
            }
            for (var i = 0; i < processes.Length; i++)
            {
                try { processes[i].WaitForExit(5000); } catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
                if (StillRunning(processes[i])) log?.LogWarning("Close the game: {Id} still runs after the kill", ids[i]);
            }
            return denied;
        }
        finally { foreach (var p in processes) p.Dispose(); }
    }

    internal const int AccessDenied = 5;

    /// <summary>True once the process has exited; false when <paramref name="stop"/> fires first, or when Windows does not let this process wait for it (access denied: the kill then says whether it can be ended).</summary>
    static async Task<bool> ExitedAsync(Process p, CancellationToken stop, ILogger? log)
    {
        try { await p.WaitForExitAsync(stop); return true; }
        catch (OperationCanceledException) { return false; }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception) { log?.LogInformation("Close the game: {Id} cannot be waited for: {Error}", p.Id, e.Message); return false; }
    }

    static bool StillRunning(Process p)
    {
        try { return !p.HasExited; }
        catch (InvalidOperationException) { return false; }
        catch (Win32Exception) { return true; }
    }

    // ---------- graphics file ----------

    public static (GraphicsSettings? Value, FileProblem Problem) ReadGraphics(string path)
    {
        if (!File.Exists(path)) return (null, FileProblem.Missing);
        return ParseGraphics(Latin1.GetString(File.ReadAllBytes(path)).Split('\n')) is { } g ? (g, FileProblem.None) : (null, FileProblem.BadFormat);
    }

    /// <summary>Throws InvalidDataException when the file is not in the known format (marker line); the file is then left alone.</summary>
    public static void WriteGraphics(string path, GraphicsSettings g)
    {
        var text = Latin1.GetString(File.ReadAllBytes(path));
        var lines = text.Split('\n');
        if (ParseGraphics(lines) is null) throw new InvalidDataException("graphics file format");
        int[][] want = [[g.Fullscreen ? 1 : 0], [g.Width, g.Height, g.Hz], [g.Scene], [g.Texture], [g.Shadow], [g.Msaa], [g.Aniso], [g.Vsync ? 1 : 0]];
        for (var i = 0; i < want.Length; i++) lines[i + 1] = SetInts(lines[i + 1], want[i]);
        if (g.ContextualHelp is { } help && lines.Length > 9) lines[9] = SetInts(lines[9], [help]);
        if (g.ExtendedAudio is { } audio && lines.Length > 10) lines[10] = SetInts(lines[10], [audio]);
        Save(path, text, string.Join('\n', lines));
    }

    /// <summary>The game only reads the graphics file (the old launcher wrote it): without one it runs on built-in values. These stand in for them in the dialog:
    /// windowed at the desktop's mode, medium quality, vertical sync on.</summary>
    public static GraphicsSettings DefaultGraphics() => CurrentDisplayMode() is var (w, h, hz)
        ? new() { Width = w, Height = h, Hz = hz, Scene = 1, Texture = 1, Shadow = 1, Vsync = true, ContextualHelp = 1 }
        : new() { Width = 1280, Height = 720, Hz = 60, Scene = 1, Texture = 1, Shadow = 1, Vsync = true, ContextualHelp = 1 };

    /// <summary>The game starts windowed: the graphics file of the start (<see cref="GameSettingsService.PrepareStart"/> chooses it the same way) says so. A missing, unreadable or bad file is not known to: false.</summary>
    public static bool StartsWindowed(Settings settings, string appData, bool withSteam)
    {
        if ((withSteam ? settings.GraphicsFile : settings.GraphicsFileNoSteam ?? settings.GraphicsFile) is not { } file) return false;
        try { return ReadGraphics(Path.Combine(appData, file)).Value is { Fullscreen: false }; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Writes a new graphics file in the game's format: 12 lines, CRLF; the three after vertical sync are contextual help (1, the game's built-in default, unless the caller says otherwise), extended audio memory (0 unless the caller has the switch) and one unknown (0).
    /// Never replaces a file: one that appeared in the meantime is an IOException. Older launchers wrote 0 on the contextual help line; such files are not repaired, so help stays off until the player ticks it.</summary>
    public static void CreateGraphics(string path, GraphicsSettings g)
    {
        string[] lines = [$"{Marker}", $"{(g.Fullscreen ? 1 : 0)}", $"{g.Width} {g.Height} {g.Hz}", $"{g.Scene}", $"{g.Texture}", $"{g.Shadow}", $"{g.Msaa}", $"{g.Aniso}", $"{(g.Vsync ? 1 : 0)}", $"{g.ContextualHelp ?? 1}", $"{g.ExtendedAudio ?? 0}", "0"];
        var text = string.Concat(lines.Select(v => v + "\r\n"));
        using var f = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        f.Write(Latin1.GetBytes(text));
    }

    static GraphicsSettings? ParseGraphics(string[] lines)
    {
        if (lines.Length < 9) return null;
        int[]? Ints(int line, int n)
        {
            var m = Int.Matches(lines[line]);
            return m.Count >= n && m.Take(n).All(x => int.TryParse(x.Value, out _)) ? [.. m.Take(n).Select(x => int.Parse(x.Value))] : null;
        }
        if (Ints(0, 1) is not [Marker, ..] || Ints(1, 1) is not [var fs] || Ints(2, 3) is not [var w, var h, var hz] || Ints(3, 1) is not [var scene] ||
            Ints(4, 1) is not [var tex] || Ints(5, 1) is not [var shadow] || Ints(6, 1) is not [var msaa] || Ints(7, 1) is not [var aniso] || Ints(8, 1) is not [var vsync])
            return null;
        return fs is 0 or 1 && vsync is 0 or 1 && w > 0 && h > 0 && hz > 0 && scene is >= 0 and <= 3 && tex is >= 0 and <= 2 && shadow is >= 0 and <= 3 && msaa is >= 0 and <= 3 && aniso is >= 0 and <= 5
            ? new() { Fullscreen = fs == 1, Width = w, Height = h, Hz = hz, Scene = scene, Texture = tex, Shadow = shadow, Msaa = msaa, Aniso = aniso, Vsync = vsync == 1, ContextualHelp = lines.Length > 9 && Ints(9, 1) is [var help] ? help : null, ExtendedAudio = lines.Length > 10 && Ints(10, 1) is [var audio] ? audio : null }
            : null;
    }

    // replaces the n-th integer of the line only when its value differs: spacing and everything else stay
    static string SetInts(string line, int[] vals)
    {
        var k = 0;
        return Int.Replace(line, m =>
        {
            var i = k++;
            return i < vals.Length && int.Parse(m.Value) != vals[i] ? vals[i].ToString() : m.Value;
        });
    }

    // ---------- common ----------

    /// <summary>Nothing to do when the text is unchanged. Otherwise: one-time copy beside the file (never overwritten), then temp file + replace.</summary>
    static void Save(string path, string before, string after)
    {
        if (before == after) return;
        var backup = path + BackupSuffix;
        if (!File.Exists(backup)) File.Copy(path, backup);
        var tmp = path + ".resurgence-tmp";
        try
        {
            File.WriteAllBytes(tmp, Latin1.GetBytes(after));
            File.Replace(tmp, path, null);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    // ---------- display modes ----------

    /// <summary>Distinct width x height @ refresh modes of the primary display, sorted.</summary>
    public static IReadOnlyList<(int W, int H, int Hz)> DisplayModes()
    {
        var set = new SortedSet<(int, int, int)>();
        var dm = new DevMode { dmSize = (ushort)Marshal.SizeOf<DevMode>() };
        for (var i = 0; EnumDisplaySettings(null, i, ref dm); i++)
            if (dm.dmDisplayFrequency > 1) set.Add(((int)dm.dmPelsWidth, (int)dm.dmPelsHeight, (int)dm.dmDisplayFrequency));
        return [.. set];
    }

    /// <summary>The primary display's current mode (the monitor the game starts on); null when Windows does not say.</summary>
    internal static (int W, int H, int Hz)? CurrentDisplayMode()
    {
        var dm = new DevMode { dmSize = (ushort)Marshal.SizeOf<DevMode>() };
        return EnumDisplaySettings(null, -1, ref dm) && dm.dmPelsWidth > 0 && dm.dmDisplayFrequency > 1 ? ((int)dm.dmPelsWidth, (int)dm.dmPelsHeight, (int)dm.dmDisplayFrequency) : null;  // -1: ENUM_CURRENT_SETTINGS
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplaySettings(string? deviceName, int modeNum, ref DevMode devMode);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY;
        public uint dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency, dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    /// <summary>
    /// Before a start: the graphics file of the start's mode (<c>/steam</c> or not, <see cref="Settings.GraphicsFileNoSteam"/>) is replaced by the other mode's when it is missing or older, so the newest settings
    /// follow the player to the mode he starts in. Nothing when the two are one file, the other is missing or there is no graphics_file. A copy that fails is returned as its message (the start goes on).
    /// </summary>
    public static string? CarryGraphics(Settings settings, string appData, bool withSteam)
    {
        if (settings.GraphicsFile is not { } steam || settings.GraphicsFileNoSteam is not { } noSteam) return null;
        var (from, to) = withSteam ? (noSteam, steam) : (steam, noSteam);
        FileInfo source = new(Path.Combine(appData, from)), target = new(Path.Combine(appData, to));
        try
        {
            if (!source.Exists || (target.Exists && target.LastWriteTimeUtc >= source.LastWriteTimeUtc)) return null;
            Directory.CreateDirectory(target.DirectoryName!);
            var backup = target.FullName + BackupSuffix;
            if (target.Exists && !File.Exists(backup)) File.Copy(target.FullName, backup);
            source.CopyTo(target.FullName, true);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return e.Message; }
    }
}
