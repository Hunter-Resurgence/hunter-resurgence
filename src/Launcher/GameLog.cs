using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Resurgence.Launcher;

/// <summary>Reads the game's newest <c>*.netlog</c> to tell a quit from a failure, and whether a direct session connected. The client logs <c>CGameStateRun::OnEnter()</c> when a hunt starts (it has no state for the main menu) and <c>CGameStatePause::OnEnter()</c> for the pause.</summary>
static class GameLog
{
    /// <summary>The line the game's own Quit writes (the <c>exit_game</c> event, sent by the quit button and the in-game menu); it is not a window message, so a quit from the menu has no <c>WM_CLOSE</c>.</summary>
    const string ExitEvent = "CGame::m_ExitGameEvent";

    /// <summary>Lines that say the connection ended the session; a close or exit event after one is the player leaving a dead game, not a quit.</summary>
    static readonly string[] Dropped = ["CGameStateLostConnectionTo", "LOST CONNECTION DEBUG OnHostLostConnection", "LOST CONNECTION DEBUG OnKickPlayer", "Incompatible game versions"];

    /// <summary>True: the run reached <c>CGameStateRun</c> or <c>CGameStatePause</c> and then closed on <c>WM_CLOSE</c>/<c>WM_DESTROY</c>, or ended on <c>CGame::m_ExitGameEvent</c>, with none of <see cref="Dropped"/> before the closing line; false: it did not; null: no folder, no log written since <paramref name="since"/>, or it cannot be read.</summary>
    public static bool? QuitCleanly(string folder, DateTimeOffset since)
    {
        if (Read(folder, since) is not { } text) return null;
        bool reached = false, closed = false, dropped = false;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            reached |= line.Contains("CGameStateRun::OnEnter", StringComparison.Ordinal) || line.Contains("CGameStatePause::OnEnter", StringComparison.Ordinal);
            closed |= (line.Contains("WM_CLOSE", StringComparison.Ordinal) || line.Contains("WM_DESTROY", StringComparison.Ordinal) || line.Contains(ExitEvent, StringComparison.Ordinal)) && !dropped;
            foreach (var d in Dropped) dropped |= line.Contains(d, StringComparison.Ordinal);
        }
        return reached && closed;
    }

    /// <summary>The run ended in <c>CGameStateNetworkStartup</c> (<see cref="InNetworkStartup(string)"/>) in the newest <c>*.netlog</c> written since <paramref name="since"/>; null: no such log, or it cannot be read.</summary>
    public static bool? InNetworkStartup(string folder, DateTimeOffset since) => Read(folder, since) is { } text ? InNetworkStartup(text) : null;

    /// <summary>
    /// A netlog's last state is <c>CGameStateNetworkStartup</c>: it logged <c>OnEnter()</c> and no <c>OnExit()</c> after it. The state looks for the router (UPnP, <c>UPNP_GetValidIGD</c>: up to ~30 s with the window not responding) and then
    /// waits for the punch-through server. The game logs the search's lines only when it is done, so a run closed during the search has none of them: the state is the evidence, not the UPnP lines. The game takes a close only when it answers again; when the search has just ended its log is already in <c>CGameStateLoad</c>, and that close is not recognised.
    /// </summary>
    public static bool InNetworkStartup(string text)
    {
        var inside = false;
        foreach (var line in text.AsSpan().EnumerateLines())
            if (line.Contains("CGameStateNetworkStartup::OnEnter", StringComparison.Ordinal)) inside = true;
            else if (line.Contains("CGameStateNetworkStartup::OnExit", StringComparison.Ordinal)) inside = false;
        return inside;
    }

    /// <summary>The game's connect call (<see cref="Connect(string)"/>) in the newest <c>*.netlog</c> written since <paramref name="since"/> (the file's write time, UTC); null: no such log, or it cannot be read. An older log never counts.</summary>
    public static (bool Asked, int? Status)? Connect(string folder, DateTimeOffset since) => Read(folder, since) is { } text ? Connect(text) : null;

    /// <summary>
    /// The game's connect call in a netlog's text: <c>V1 -&gt; POST https://&lt;host&gt;/…/connect</c>, answered by <c>V1 &lt;- &lt;status&gt;: https://&lt;host&gt;/…/connect | body: …</c> (status 0: no reply). The game's threads
    /// interleave their lines, so a request line may be lost, cut short or logged after its answer: an answer counts by itself. Asked: a connect request or answer is there. Status: 200 when any connect answer is 200, else the
    /// last connect answer's; null when there is none. <c>body_size=zu</c> in such a line is the game's own formatting bug, not a size.
    /// </summary>
    public static (bool Asked, int? Status) Connect(string text)
    {
        bool asked = false, ok = false;
        int? status = null;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            if (line.IndexOf("V1 -> POST ", StringComparison.Ordinal) is var q and >= 0 && IsCall(line[(q + 11)..], "/connect"))
                asked = true;
            else if (Answer(line, "/connect", out var s))
            {
                (asked, status) = (true, s);
                ok |= s == 200;
            }
        }
        return (asked, ok ? 200 : status);
    }

    /// <summary>The line is an answer to the game's call to <paramref name="path"/>, with its <paramref name="status"/>.</summary>
    static bool Answer(ReadOnlySpan<char> line, string path, out int status)
    {
        status = 0;
        return line.IndexOf("V1 <- ", StringComparison.Ordinal) is var a and >= 0 && line[(a + 6)..] is var answer && answer.IndexOf(": ", StringComparison.Ordinal) is var colon and > 0
            && int.TryParse(answer[..colon], out status) && IsCall(answer[(colon + 2)..], path);
    }

    /// <summary><see cref="HeartbeatLost(string)"/> of the newest netlog written since <paramref name="since"/>; false when there is none or it cannot be read.</summary>
    public static bool HeartbeatLost(string folder, DateTimeOffset since) => Read(folder, since) is { } text && HeartbeatLost(text);

    /// <summary>
    /// The hunt ended on the game's heartbeat failure as a network that cuts traffic ends it (issue #1662): the netlog has <c>STATUS_HEARTBEAT_FAILED</c> and every heartbeat that failed since the last good one (200 to 399)
    /// got no reply (status 0) for a time-out or a broken secure connection, the error the game logs after the answer (<c>ERROR_WINHTTP_TIMEOUT</c>, <c>ERROR_WINHTTP: 12175</c>). Any other error (a refused connection,
    /// a name not found: a router or Wi-Fi drop) or any other answer (a 5xx while the server restarts, a 401 or 403 that ends the session) means no, and so does a good answer later: the game carried on.
    /// After the failure the game does not exit: it shows its lost-connection page, keeps trying and can recover; a player who quits ends it with exit code 0.
    /// </summary>
    public static bool HeartbeatLost(string text)
    {
        bool unanswered = false, cut = false, other = false, lost = false;
        foreach (var line in text.AsSpan().EnumerateLines())
            if (Answer(line, "/heartbeat", out var status))
            {
                unanswered = status == 0;
                if (status is >= 200 and < 400) cut = other = lost = false;
                else if (status != 0) (other, lost) = (true, false);
            }
            else if (unanswered && line.Contains("ERROR_WINHTTP", StringComparison.Ordinal))
            {
                unanswered = false;
                if (line.EndsWith("ERROR_WINHTTP_TIMEOUT", StringComparison.Ordinal) || line.EndsWith("ERROR_WINHTTP: 12175", StringComparison.Ordinal)) cut = true;
                else (other, lost) = (true, false);
            }
            else if (line.Contains("STATUS_HEARTBEAT_FAILED", StringComparison.Ordinal))
                lost = cut && !other;
        return lost;
    }

    /// <summary><see cref="ConnectTimedOut(string)"/> of the newest netlog written since <paramref name="since"/>; false when there is none or it cannot be read.</summary>
    public static bool ConnectTimedOut(string folder, DateTimeOffset since) => Read(folder, since) is { } text && ConnectTimedOut(text);

    /// <summary>
    /// The game's connect got no reply (<c>V1 &lt;- 0</c>) 60 s or more after its request, by the netlog's own times: the game's receive time-out (#1118), for a start whose connect result was not read from its memory.
    /// Never when the connect also has a 401 or 500 to 599 answer (the server's own).
    /// </summary>
    public static bool ConnectTimedOut(string text)
    {
        TimeSpan? asked = null;
        var timedOut = false;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            if (line.IndexOf("V1 -> POST ", StringComparison.Ordinal) is var q and >= 0 && IsCall(line[(q + 11)..], "/connect"))
                asked = Time(line);
            else if (Answer(line, "/connect", out var status))
            {
                if (status is 401 or >= 500 and <= 599) return false;
                if (status == 0 && asked is { } from && Time(line) is { } to)
                    timedOut |= (to < from ? to + TimeSpan.FromDays(1) - from : to - from) >= TimeSpan.FromMilliseconds(ReceiveTimeoutMs); // the times have no date
            }
        }
        return timedOut;
    }

    /// <summary>The time a netlog line starts with (<c>HH:mm:ss.fff</c> and a tab); null when it has none. The times are UTC, without a date (the netlog's file name has the UTC date).</summary>
    static TimeSpan? Time(ReadOnlySpan<char> line) =>
        line.IndexOf('\t') is var tab and > 0 && TimeSpan.TryParseExact(line[..tab], @"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture, out var time) ? time : null;

    /// <summary>The address (up to <c> |</c> or the end of the line) is the game's call to <paramref name="path"/> (<c>/connect</c>, <c>/heartbeat</c>).</summary>
    static bool IsCall(ReadOnlySpan<char> rest, string path)
    {
        var end = rest.IndexOf(" |", StringComparison.Ordinal);
        return (end < 0 ? rest : rest[..end]).Trim().EndsWith(path, StringComparison.Ordinal);
    }

    /// <summary>The game's receive time-out: its <c>V1 WAITING</c> line for a request says <c>60000 ms elapsed</c> when the request has been waiting that long in all (not: with no byte for that long; a trickling reply that arrives late has the line too).</summary>
    const int ReceiveTimeoutMs = 60_000;

    /// <summary>The newest <c>*.netlog</c> written since <paramref name="since"/> has a <see cref="ReplyCut(string)"/>; false: no such log, or it cannot be read.</summary>
    public static bool ReplyCut(string folder, DateTimeOffset since) => Read(folder, since) is { } text && ReplyCut(text);

    /// <summary>
    /// The game's connect waited its whole 60 s receive time-out (<c>V1 WAITING: https://&lt;host&gt;/…/connect | 60000 ms elapsed...</c>) and nothing in the netlog shows that the reply was read: the game never left its first state
    /// (<c>CGameStateInit::OnExit()</c>), never parsed the reply (<c>read_from_json:</c>) and sent no other request (a hunt's heartbeat, a tutorial's <c>heartbeatScenario</c> or ping). The server answered 200 or not at all (#1118) and the reply did not get through,
    /// which is what a network that stops large transfers to the CDN does. A connect that took less than the time-out has no such line; one that answered 401 or 500 to 599 at any time is the server's own answer, never a cut.
    /// Not recognised: a reply cut before that time-out and followed by a quick quit, which leaves no such line.
    /// </summary>
    public static bool ReplyCut(string text)
    {
        bool waited = false;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            if (line.IndexOf("V1 WAITING: ", StringComparison.Ordinal) is var w and >= 0 && line[(w + 12)..] is var wait && IsCall(wait, "/connect")
                && wait.IndexOf(" | ", StringComparison.Ordinal) is var bar and >= 0 && wait[(bar + 3)..] is var tail && tail.IndexOf(' ') is var space and > 0
                && int.TryParse(tail[..space], out var ms))
                waited |= ms >= ReceiveTimeoutMs;
            else if (line.Contains("CGameStateInit::OnExit", StringComparison.Ordinal) || line.Contains("read_from_json:", StringComparison.Ordinal))
                return false;
            else if (line.IndexOf("V1 -> POST ", StringComparison.Ordinal) is var q and >= 0 && !IsCall(line[(q + 11)..], "/connect") && line[(q + 11)..].Contains("://", StringComparison.Ordinal))
                return false;
            else if (Answer(line, "/connect", out var status) && (status == 401 || status is >= 500 and <= 599))
                return false;
        }
        return waited;
    }

    /// <summary>Each game process writes this line first: a netlog that more than one start wrote has an earlier session's lines before the last one.</summary>
    const string SessionStart = "Log initialized";

    /// <summary>The game writes one <c>*.netlog</c> per start into the root of its exe's folder (#1725); <see cref="Tidy"/> moves them into this folder under it.</summary>
    public const string LogsFolder = "logs";

    /// <summary>How many netlogs <see cref="Tidy"/> keeps in <see cref="LogsFolder"/>.</summary>
    public const int Keep = 50;

    /// <summary>A netlog written within this time is left where it is: its game may still be writing it.</summary>
    public static readonly TimeSpan Settled = TimeSpan.FromMinutes(1);

    /// <summary>The <see cref="LogsFolder"/> of <paramref name="folder"/>; null when it is missing or is a junction or link: it is never followed, so nothing outside the game's folder is read, moved or deleted.</summary>
    static DirectoryInfo? Archive(string folder)
    {
        var logs = new DirectoryInfo(Path.Combine(folder, LogsFolder));
        return logs.Exists && !logs.Attributes.HasFlag(FileAttributes.ReparsePoint) ? logs : null;
    }

    static List<FileInfo> List(DirectoryInfo? dir)
    {
        try { return dir is null ? [] : [.. dir.EnumerateFiles("*.netlog")]; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; } // one place that cannot be listed never hides the other's
    }

    /// <summary>
    /// The <c>*.netlog</c> files of <paramref name="folder"/> (the exe's folder) and of its <see cref="LogsFolder"/>, newest write first; the current run's is still in the root. One name once (the newer file):
    /// a root file and an archived one of the same name never both count.
    /// </summary>
    public static List<FileInfo> NetLogs(string folder) =>
        [.. List(new DirectoryInfo(folder)).Concat(List(Archive(folder))).OrderByDescending(f => f.LastWriteTimeUtc).DistinctBy(f => f.Name, StringComparer.OrdinalIgnoreCase)];

    /// <summary>Where <paramref name="f"/> is when <see cref="Tidy"/> has moved it since it was listed: the other of the root and <see cref="LogsFolder"/>; null when that is a <see cref="LogsFolder"/> that is not there or is a junction or link (never read through).</summary>
    public static string? Alternate(string folder, FileInfo f) =>
        !string.Equals(f.DirectoryName, Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), StringComparison.OrdinalIgnoreCase) ? Path.Combine(folder, f.Name)
        : Archive(folder) is { } logs ? Path.Combine(logs.FullName, f.Name) : null;

    /// <summary>
    /// Moves the root's <c>*.netlog</c> files into <see cref="LogsFolder"/>, then deletes all but the newest <see cref="Keep"/> there (by write time). A file that is open (the game still runs, or another copy) or was written within
    /// <see cref="Settled"/> stays for the next pass: the age is read while the file is held, and it is moved still held. Nothing but <c>*.netlog</c> is touched; a <see cref="LogsFolder"/> that is a junction or link is left alone.
    /// A failure is logged, never thrown: it runs on the exit path and at the launcher's start. True: a netlog is still in the root (<see cref="TidyLater"/> looks again).
    /// The game never deletes them and writes a new one at each start, with session tokens in plain text.
    /// </summary>
    public static bool Tidy(string folder, ILogger? log = null)
    {
        try
        {
            if (!Directory.Exists(folder)) return false;
            var logs = new DirectoryInfo(Path.Combine(folder, LogsFolder));
            if (logs.Exists && logs.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*.netlog").ToList())
                try
                {
                    if (f.LastWriteTimeUtc > DateTime.UtcNow - Settled) continue; // fresh: not even opened, so no reader is ever refused by this pass
                    // held without sharing read or write (a rename needs only delete): refused when anyone has it open for either; its write time is read again under that hold
                    using var held = new FileStream(f.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete);
                    f.Refresh();
                    if (f.LastWriteTimeUtc > DateTime.UtcNow - Settled) continue;
                    logs.Create();
                    File.Move(f.FullName, Path.Combine(logs.FullName, f.Name));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // open, gone or in the way: the next pass
            foreach (var failed in Cleanup.Delete(List(Archive(folder)).OrderByDescending(f => f.LastWriteTimeUtc).Skip(Keep).Select(f => f.FullName), false))
                log?.LogWarning("An old netlog could not be deleted: {Message}", failed);
            return List(new DirectoryInfo(folder)).Count > 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { log?.LogWarning(e, "The game's netlogs could not be tidied"); return false; }
    }

    /// <summary><see cref="Tidy"/> now and, when a netlog is still in the root (the run's own is under <see cref="Settled"/> old when its game exits), once more after that time. A launcher closed before it, or started within it, leaves the file for its next pass.</summary>
    public static async Task TidyLater(string folder, ILogger? log = null)
    {
        if (!await Task.Run(() => Tidy(folder, log))) return;
        await Task.Delay(Settled + TimeSpan.FromSeconds(5));
        await Task.Run(() => Tidy(folder, log));
    }

    /// <summary>
    /// Follows the running game's netlog for the server's messages to the player. A mission or an objective the server has stored comes to the game as a message (<c>"update": 3</c>) in a heartbeat reply, which the game writes
    /// to its netlog as it reads it; community and daily missions and the server's other notices use the same message. The game logs only the first <see cref="LoggedBody"/> bytes of a reply, so a reply cut there
    /// that shows no message may still hold one: it counts too, at most one per <see cref="CutGap"/>.
    /// </summary>
    /// <param name="asked">When the game's start was asked for: the run's netlog is the newest one created since.</param>
    public sealed class Messages(string folder, DateTimeOffset asked, TimeProvider? clock = null)
    {
        /// <summary>The bytes of a reply's body the game writes to its netlog.</summary>
        public const int LoggedBody = 500;

        /// <summary>The least time between a report and the next one for a cut reply.</summary>
        public static readonly TimeSpan CutGap = TimeSpan.FromSeconds(10);

        readonly TimeProvider clock = clock ?? TimeProvider.System;
        string? path;
        long read, reported;
        bool cut;  // a cut reply not yet reported

        /// <summary>True when lines written since the last call hold a message, or a cut reply is due. False also when the netlog is not there yet or cannot be read.</summary>
        public bool Arrived()
        {
            if (!Scan() && !(cut && (reported == 0 || clock.GetElapsedTime(reported) >= CutGap))) return false;
            cut = false;
            reported = clock.GetTimestamp();
            return true;
        }

        bool Scan()
        {
            try
            {
                // the creation time: the write time a folder listing gives stays at the creation while the game holds the file. A second of slack for the file system's coarser clock
                path ??= new DirectoryInfo(folder).EnumerateFiles("*.netlog").Where(f => f.CreationTimeUtc >= asked.UtcDateTime.AddSeconds(-1)).MaxBy(f => f.CreationTimeUtc)?.FullName;
                if (path is null) return false;
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (file.Length <= read) return false;
                file.Position = read;
                var bytes = new byte[file.Length - read];
                file.ReadExactly(bytes);
                var found = false;
                ReadOnlySpan<byte> rest = bytes;
                // whole lines only: a line the game is still writing is read again with its end
                while (rest.IndexOf((byte)'\n') is var end and >= 0)
                {
                    var line = rest[..end];
                    rest = rest[(end + 1)..];
                    var marker = "/heartbeat | body: "u8;
                    var start = line.IndexOf(marker);
                    if (start < 0) continue;
                    var body = line[(start + marker.Length)..].TrimEnd((byte)'\r');
                    if (body.IndexOf("\"update\": 3,"u8) >= 0) found = true;
                    else cut |= body.Length >= LoggedBody;
                }
                read += bytes.Length - rest.Length;
                return found;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
        }
    }

    /// <summary>The text of the newest <c>*.netlog</c> (<see cref="NetLogs"/>) of <paramref name="folder"/> when it was written since <paramref name="since"/>, from its last <see cref="SessionStart"/> line (the last session's); null otherwise or when it cannot be read.</summary>
    static string? Read(string folder, DateTimeOffset since)
    {
        try
        {
            var newest = NetLogs(folder).FirstOrDefault();
            if (newest is null || newest.LastWriteTimeUtc < since.UtcDateTime) return null;
            // moved by the tidy since it was listed: the same file is in the other place
            // the other place is resolved only when the file is found gone: a tidy that creates logs\ meanwhile is seen then
            foreach (var place in new Func<string?>[] { () => newest.FullName, () => Alternate(folder, newest) })
            {
                var path = place();
                for (var tries = 0; path is not null && tries < 5; tries++)
                    try
                    {
                        using var r = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                        var text = r.ReadToEnd();
                        return text.LastIndexOf(SessionStart, StringComparison.Ordinal) is var start and > 0 ? text[start..] : text;
                    }
                    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { break; }
                    catch (IOException) { Thread.Sleep(100); } // a tidy pass holds the file for a moment (a sharing violation): again
                if (File.Exists(path)) return null; // still held: unknown, never an older file of the same name from the other place
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; } // an empty, missing or invalid folder: unknown, never a throw into the exit path
    }
}
