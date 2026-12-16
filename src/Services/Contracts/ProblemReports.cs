namespace Resurgence.Services;

/// <summary>One game start the launcher watched.</summary>
/// <param name="WindowSeen">A visible top-level window of the game was seen while it ran.</param>
/// <param name="QuitCleanly">The game's log shows it reached a hunt and quit (WM_CLOSE, or the game's own exit event with no lost connection before it); null when the log could not be read (or the run was not short).</param>
/// <param name="Mode">"steam" or "nosteam": how the launcher started it; null when it did not say (older records).</param>
/// <param name="Connection">"direct" (the game pointed at the server's public name); null for a game the launcher did not start, and "kit" (the player kit of older launchers) in older records.</param>
/// <param name="HostPatch">The host patch's result: "applied", "refused: &lt;why&gt;" (the start failed), or null when none was tried.</param>
/// <param name="CrashRedirected">A direct start (its crash reporter is off on its command line): whether the launcher retargeted the call that starts the reporter at its redirect routine (true: written and read back; false: not, the log has why); null in older records and for any other run. What the routine's own checks then do in the game is not recorded.</param>
/// <param name="Connected">A direct session connected: "true", "false" or "unknown" (counted as connected); null for any other run.</param>
/// <param name="ConnectEvidence">What <paramref name="Connected"/> was decided from: "game memory status 200", "game memory status 0, Windows error &lt;n&gt; (&lt;name&gt;)", "netlog status &lt;n&gt;", "reply cut (netlog status 200 or 0): …" (the connect waited the game's 60 s receive time-out and nothing followed it: no <c>CGameStateInit::OnExit()</c>, no <c>read_from_json:</c>, no other request, #1118), "netlog connect without answer" (", over 5 minutes" when unknown), "exit code 16002" (" (game memory status 200)" added when the read said 200), "exit code &lt;n&gt;, the game did not start" or "none".</param>
/// <param name="Preflight">The start's pre-flight of the announced name: "reachable: HTTP &lt;n&gt;" or "unreachable: &lt;exception types and the Windows socket or TLS error&gt;"; null when none was asked.</param>
/// <param name="ConnectStatus">A direct session: the HTTP status of the game's connect request as read from the game's memory (0: no reply); null when nothing was read, and for any other run.</param>
/// <param name="ConnectError">With it, the Windows error code of that request and its WinHTTP name when known ("12175 secure failure"); null without an error.</param>
/// <param name="WinHttp">A direct session that did not connect: the PC's WinHTTP proxy state and default protocols in both registry views ("proxy 64-bit none, 32-bit set; DefaultSecureProtocols 64-bit 2720, 32-bit not set"); null otherwise.</param>
/// <param name="Renderer">The Vulkan renderer (DXVK, #1637) of this start: "on, DXVK 3.2.1, &lt;device&gt;, Vulkan 1.3.x", "native: &lt;why not&gt;" (the PC cannot run it, or the game folder has another d3d9.dll), "off, the setting is off" or "off, fallback: &lt;why&gt;"; null in older records and for a game the launcher did not start with it decided.</param>
/// <param name="Pid">The process id of the game this launcher started (#1812): the problem report attaches only crash dumps of this process; null in older records.</param>
/// <param name="Created">When that process was created and <paramref name="Exited"/> when it exited (UTC, from the process's own handle; the moment the exit was seen when Windows does not tell): a reopened launcher takes the copies that started in between with that parent as the game's leftovers (#1829). Null in older records and when Windows did not tell the creation.</param>
public sealed record GameRun(DateTimeOffset Start, TimeSpan Ran, int? ExitCode, bool WindowSeen, string? Mode = null, bool? QuitCleanly = null, string? Connection = null, string? HostPatch = null,
    string? Connected = null, string? ConnectEvidence = null, string? Preflight = null, int? ConnectStatus = null, string? ConnectError = null, string? WinHttp = null, bool? CrashRedirected = null, string? Renderer = null, int? Pid = null, DateTimeOffset? Created = null, DateTimeOffset? Exited = null)
{
    /// <summary>short, exitcode or nowindow when this run looks failed; null for a normal run.</summary>
    public string? Trigger => !WindowSeen ? "nowindow" : ExitCode is { } c && c != 0 ? "exitcode" : Ran < TimeSpan.FromSeconds(60) && QuitCleanly != true ? "short" : null;
}

/// <summary>A built problem report: the zip at <paramref name="Path"/>, the entries in it, what could not be read, its size and why it was made (manual, short, exitcode, nowindow or patch: a start the host patch refused, or of a copy of the game it does not know).</summary>
public sealed record ProblemReport(string Path, IReadOnlyList<string> Files, IReadOnlyList<string> Missing, long Bytes, string Trigger);

/// <param name="Error">A Strings text key; null when sent.</param>
public sealed record ReportSent(string? Reference, string? Error);
