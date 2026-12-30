using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Resurgence.Launcher;

/// <summary>
/// One copy of the game exe found running (#1552): the game itself, or one of the helper processes of its built-in browser (the same exe started with <c>--type=...</c>). <paramref name="ExitCode"/> is what <c>GetExitCodeProcess</c> says
/// (null: the process could not be opened); a copy that has an exit code is already exiting: Windows keeps it listed until whoever holds a handle to it lets go, and it can no longer be ended (<c>TerminateProcess</c> says access denied).
/// <paramref name="EndDenied"/>: a live copy Windows does not let the launcher end (<c>OpenProcess</c> with the right to terminate fails with access denied: the game runs elevated or under another user, or something guards it).
/// <paramref name="Overlays"/>: the known overlay modules loaded in it ("DiscordHook.dll (Discord overlay)"); null when its modules cannot be read, or were not asked for.
/// </summary>
public sealed record ClientCopy(int Id, int Parent, string? CommandLine, DateTime? Started, int? Session, bool HasWindow, uint? ExitCode, bool EndDenied, IReadOnlyList<string>? Overlays = null, string? NoRow = null)
{
    static readonly Regex TypeSwitch = new(@"(?<=\s)--type=([\w-]+)", RegexOptions.CultureInvariant);

    /// <summary>The <c>--type=</c> of a browser helper (<c>gpu-process</c>, <c>renderer</c>, ...); null for the game's main process, and when Windows does not tell the command line.</summary>
    public string? Type => CommandLine is { } c && TypeSwitch.Match(c) is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>
    /// Windows refuses the launcher even the limited-query right on the copy (<c>OpenProcess</c> failed: no exit code, so no start time either): it can neither be read nor ended. A running game, even an elevated one, opens with that right from a normal launcher, and so
    /// does the process the launcher itself started and holds a handle to: this is a copy of something else (or one that went in the meantime).
    /// </summary>
    public bool Unreadable => ExitCode is null;

    /// <summary>The WMI row (parent, command line, start) was taken by id alone because the process's own start could not be read (#1552): good for the report, never for deciding whose a copy is (#1829).</summary>
    public bool ByIdOnly { get; init; }

    /// <summary>#1999: a browser helper (<c>--type=</c>) without a window whose parent game process no longer runs: a leftover of a game that quit, no game of anyone. It never keeps a start from going ahead (<see cref="Stuck"/>); the launcher ends it.</summary>
    public bool Orphan { get; init; }

    /// <summary>The copy has an exit code: it is over, whatever still lists it (its handles may still be open: only a helper's are no reason to refuse, see <see cref="Stuck"/>).</summary>
    public bool Exiting => ExitCode is { } code && code != ClientCopies.StillActive;

    /// <summary>
    /// A copy that cannot keep a new game from starting or the game's files from being written, and has no window: a copy <see cref="Unreadable"/> (#1552: the command line, so the kind, is often lost with it), or a browser helper (<c>--type=</c>) that is already exiting,
    /// that Windows will not let the launcher end, or that is an <see cref="Orphan"/> (#1999). Never the game's main process that can be read (no <c>--type=</c>: even an exiting one can still hold the game's files and its lock open) and never a copy with a window.
    /// </summary>
    public bool Stuck => !HasWindow && (Unreadable || Type is not null && (Exiting || EndDenied || Orphan));
}

/// <summary>#1552: the running copies of the game exe, for the decision "does the game's running refuse this?" (<see cref="GameFiles.ClientBlocks"/>) and for the problem report.</summary>
public static class ClientCopies
{
    internal const uint StillActive = GameProcess.StillActive;
    const uint Terminate = 1; // PROCESS_TERMINATE
    const int CommandLineChars = 400;
    static readonly TimeSpan WmiTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Overlays and capture programs that load a DLL into a game: the part of the DLL's file name, and who it is. Data: a new one is a new line.</summary>
    static readonly (string Dll, string Name)[] OverlayModules =
    [
        ("DiscordHook", "Discord overlay"), ("nvspcap", "NVIDIA overlay"), ("GameOverlayRenderer", "Steam overlay"), ("RTSSHooks", "RivaTuner / MSI Afterburner overlay"),
        ("graphics-hook", "OBS capture"), ("ReShade", "ReShade"),
    ];

    /// <summary>The decision: whether one of the <paramref name="copies"/> is a reason to refuse (a start, a save, a file check, a cache clearing). None left, or every one <see cref="ClientCopy.Stuck"/>: no refusal.</summary>
    public static bool Blocking(IEnumerable<ClientCopy> copies) => copies.Any(c => !c.Stuck);

    /// <summary>Every process named like <paramref name="clientExe"/> that has not ended (<see cref="GameFiles.Named"/>), with what the problem report needs; empty without an exe. <paramref name="modules"/>: also read the known overlay modules loaded in each (slower; the report only). Never throws for a process that is gone or that Windows does not let be read.</summary>
    /// <param name="endDenied">Whether Windows refuses the launcher the right to end a process by id; null: asks Windows (<see cref="TerminateDenied"/>). A test feeds the answer: what a PC grants depends on its rights (an administrator with the debug privilege can end anything).</param>
    /// <param name="ended">The same seam as <see cref="GameFiles.Named"/>'s.</param>
    public static IReadOnlyList<ClientCopy> Read(string? clientExe, bool modules = false, Func<int, bool>? endDenied = null, Func<int, bool>? ended = null)
    {
        if (string.IsNullOrEmpty(clientExe)) return [];
        var details = Details(Path.GetFileName(clientExe));
        var all = GameFiles.Named(clientExe, ended);
        try
        {
            var name = Path.GetFileNameWithoutExtension(clientExe);
            return [.. all.Select(p =>
            {
                var start = GameFiles.StartTime(p);
                var why = WhyNoRow(details, p.Id, start);
                var c = Copy(p.Id, why is null ? details[p.Id] : default, modules ? Overlays(p) : null, endDenied ?? TerminateDenied) with { NoRow = why, ByIdOnly = why is null && start is null };
                return c with { Orphan = c.Type is not null && !c.HasWindow && !c.ByIdOnly && ParentGone(c.Parent, name, NameOf) };
            })];
        }
        finally { foreach (var p in all) p.Dispose(); }
    }


    /// <summary>
    /// Whether the parent of a helper is gone (#1999), judged without any clock (a clock set back must never make a running game look gone): its id is free, it has exited, or it now runs a program with another name than the game's
    /// (<paramref name="exeName"/>, without extension: the id was reused). The same name, or a parent Windows will not let be read, counts as alive: the copy keeps blocking. <paramref name="nameOf"/>: the process's name, null once it has exited,
    /// <see cref="ArgumentException"/> when no process has the id.
    /// </summary>
    internal static bool ParentGone(int parent, string exeName, Func<int, string?> nameOf)
    {
        if (parent <= 0) return false;
        try { return nameOf(parent) is not { } name || !name.Equals(exeName, StringComparison.OrdinalIgnoreCase); }
        catch (ArgumentException) { return true; }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException) { return false; }
    }

    static string? NameOf(int id)
    {
        using var p = Process.GetProcessById(id);
        return p.HasExited ? null : p.ProcessName;
    }

    /// <summary>Whether a process created at <paramref name="process"/> (its handle's creation time) is the one a WMI row says started at <paramref name="row"/>: both known and in the same microsecond, the row's precision (equal buckets, not a distance: the last tick of the previous microsecond is another time). No missing time, no tolerance (#1829): an id that went to another process is never taken for the one read.</summary>
    internal static bool SameCreation(DateTime? row, DateTime? process) => row is { } a && process is { } b && a.Ticks / 10 == b.Ticks / 10;

    /// <summary>The WMI row belongs to the process: both started in the same microsecond (Windows reuses ids: a helper that went between the two lists could hand its row, with its <c>--type=</c>, to a new game). A process start that cannot be read (#1552: Windows refuses the process) is no proof against the row, which was read milliseconds before: it is kept by id, for the report only (<see cref="ClientCopy.ByIdOnly"/>). A start the row lacks: the row is dropped.</summary>
    static bool RowIsOf(DateTime? wmiStart, DateTime? processStart) => wmiStart is not null && (processStart is null || SameCreation(wmiStart, processStart));

    /// <summary>Why the WMI row of <paramref name="id"/> is not used for it (null: it is).</summary>
    static string? WhyNoRow(IReadOnlyDictionary<int, (int Parent, string? CommandLine, DateTime? Started, int? Session)> details, int id, DateTime? processStart) =>
        !details.TryGetValue(id, out var row) ? "WMI lists no row for it"
        : RowIsOf(row.Started, processStart) ? null
        : row.Started is null ? "its WMI row has no start time" : $"its WMI row started at {row.Started:HH:mm:ss}Z, the process at {processStart:HH:mm:ss}Z (a reused id)";

    static ClientCopy Copy(int id, (int Parent, string? CommandLine, DateTime? Started, int? Session) d, IReadOnlyList<string>? overlays, Func<int, bool> endDenied)
    {
        var exit = ExitCodeOf(id);
        var live = exit is null || exit == StillActive;
        return new(id, d.Parent, d.CommandLine, d.Started, d.Session, GameProcess.HasVisibleWindow((uint)id), exit, live && endDenied(id), overlays);
    }

    /// <summary>The parent, command line, start (UTC) and session of each process of that exe name, by id (WMI; empty when Windows does not let them be listed: the copies are then judged without them).</summary>
    static Dictionary<int, (int Parent, string? CommandLine, DateTime? Started, int? Session)> Details(string exeName)
    {
        var found = new Dictionary<int, (int, string?, DateTime?, int?)>();
        try
        {
            using var s = new ManagementObjectSearcher($"SELECT ProcessId, ParentProcessId, CommandLine, CreationDate, SessionId FROM Win32_Process WHERE Name = '{exeName.Replace("'", "''")}'") { Options = { Timeout = WmiTimeout } };
            foreach (var o in s.Get())
                using (o)
                    found[Convert.ToInt32(o["ProcessId"], CultureInfo.InvariantCulture)] = (Convert.ToInt32(o["ParentProcessId"], CultureInfo.InvariantCulture), o["CommandLine"] as string,
                        o["CreationDate"] is string at ? ManagementDateTimeConverter.ToDateTime(at).ToUniversalTime() : null, o["SessionId"] is { } session ? Convert.ToInt32(session, CultureInfo.InvariantCulture) : null);
        }
        catch (Exception e) when (e is ManagementException or COMException or UnauthorizedAccessException or FormatException) { } // judged without them: a main process by default, which blocks
        return found;
    }

    internal static uint? ExitCodeOf(int id)
    {
        var handle = GameProcess.OpenProcess(GameProcess.QueryLimited, false, (uint)id);
        if (handle == 0) return null;
        try { return GameProcess.GetExitCodeProcess(handle, out var code) ? code : null; }
        finally { GameProcess.CloseHandle(handle); }
    }

    internal static bool TerminateDenied(int id)
    {
        var handle = GameProcess.OpenProcess(Terminate, false, (uint)id);
        if (handle != 0) { GameProcess.CloseHandle(handle); return false; }
        return Marshal.GetLastWin32Error() == GameFiles.AccessDenied;
    }

    static IReadOnlyList<string>? Overlays(Process p)
    {
        try { return [.. p.Modules.Cast<ProcessModule>().Select(m => m.ModuleName).SelectMany(n => OverlayModules.Where(o => n.Contains(o.Dll, StringComparison.OrdinalIgnoreCase)).Select(o => $"{n} ({o.Name})")).Distinct()]; }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException) { return null; }
    }

    /// <summary>"pid 41 (helper gpu-process, parent 40, cannot be ended: access denied)": for launcher.log.</summary>
    public static string Describe(IEnumerable<ClientCopy> copies) => string.Join(", ", copies.Select(c =>
        $"pid {c.Id} ({(c.Type is { } t ? (c.Orphan ? "orphaned helper " : "helper ") + t : c.CommandLine is null ? "kind unknown" : "main")}, parent {c.Parent}, {(c.Exiting ? $"already exiting, exit code {c.ExitCode}" : c.Unreadable ? "cannot be read or ended: access denied" : c.EndDenied ? "cannot be ended: access denied" : "running")}{(c.NoRow is { } no ? "; " + no : "")})"));

    /// <summary>The problem report's lines for one copy (system.txt): its kind, parent, start, session, whether it has a window and is already exiting, the overlay modules it holds, and its command line without the exe's path. No paths of the user's own: the report scrubs them.</summary>
    public static IEnumerable<string> Lines(ClientCopy c)
    {
        var kind = c.Type is { } t ? $"helper (--type={t}{(c.Orphan ? ", orphaned" : "")})" : c.CommandLine is null ? "kind unknown" : "main (no --type)";
        var state = c.Exiting ? $"already exiting (exit code {unchecked((int)c.ExitCode!.Value)})" : c.ExitCode is null ? "state not readable" : c.EndDenied ? "running, Windows refuses to end it (access denied)" : "running";
        yield return $"  pid {c.Id}: {kind}, parent {c.Parent}, started {(c.Started is { } at ? at.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture) : "unknown")}, session {c.Session?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}, {(c.HasWindow ? "window" : "no window")}, {state}";
        if (c.Overlays is not null) yield return "    overlay modules: " + (c.Overlays.Count == 0 ? "none known" : string.Join(", ", c.Overlays));
        else yield return "    overlay modules: not readable";
        if (c.CommandLine is { } line) yield return "    command line: " + Arguments(line);
    }

    /// <summary>The command line without the exe's own path (the first token, quoted or not), cut to <see cref="CommandLineChars"/>.</summary>
    internal static string Arguments(string commandLine)
    {
        var rest = Regex.Replace(commandLine.TrimStart(), @"^(""[^""]*""|\S+)\s*", "");
        return rest.Length > CommandLineChars ? rest[..CommandLineChars] + "…" : rest;
    }

}
