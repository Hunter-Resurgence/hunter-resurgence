using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;

namespace Resurgence.Launcher;

/// <summary>
/// The direct connection (#654, docs/launcher.md#direct-connection): every start points the game at the public name the server announces (the host patch hr_core applies, docs/hr-core.md). Decided at each start; one instance per launcher
/// (<see cref="LauncherEnv.Direct"/>), the announced name in launcher.json.
/// </summary>
/// <param name="canonical">The name the game has built in (<c>game_web_host</c> of settings.json); null: no start.</param>
/// <param name="sha">The SHA-256 of an exe (lowercase hex, null when unreadable); default <see cref="KnownExe.Sha256Of"/>, remembered by path, size and write time.</param>
/// <param name="log">Where a malformed announced name is logged (once per name).</param>
/// <param name="read">Asks the server now (<c>GET /stats/game</c>, a short time-out) and announces its <c>direct_host</c> (<see cref="Announce"/>); true when it answered. Null: nothing is asked, the saved name is used.</param>
/// <param name="probe">The pre-flight: asks the announced name itself (<see cref="ProbeAsync"/>), for the problem report. Null: none.</param>
/// <param name="preflightWithin">How long a start waits for the pre-flight's ask (3 s); a later answer counts as unreachable.</param>
public sealed class DirectMode(Prefs prefs, Action save, string? canonical, Func<string, string?>? sha = null, ILogger? log = null, Func<Task<bool>>? read = null, Func<string, Task<Preflight>>? probe = null, TimeSpan? preflightWithin = null)
{
    /// <summary>The exit code of a game that could not connect to its server.</summary>
    public const int CouldNotConnect = 16002;
    /// <summary>A direct session longer than this proves the direct connection works on this PC (the removal of the old connection setup follows it).</summary>
    public static readonly TimeSpan Lasting = TimeSpan.FromMinutes(5);
    /// <summary>The game's own connect time-out: a connect request without an answer in a session shorter than this is no failure yet.</summary>
    public static readonly TimeSpan ConnectWait = TimeSpan.FromSeconds(30);
    /// <summary>The name the server announced last (kept in launcher.json, so a server that does not answer leaves it as it was) when it is a name the game can be pointed at (<see cref="HostName.Valid"/>); null: off, or malformed.</summary>
    public string? Announced => prefs.DirectHost is { } h && HostName.Valid(h) ? h : null;

    /// <summary>The malformed name last logged: each is logged once.</summary>
    string? warned;

    /// <summary>The server's answer to <c>GET /stats/game</c>: its <c>direct_host</c>, null when the answer has none (the switch is off), and its <c>compression</c>, false only when the answer turns the decompression patch off.</summary>
    public void Announce(string? host, bool compression = true)
    {
        if (host == prefs.DirectHost && compression == prefs.Compression) return;
        (prefs.DirectHost, prefs.Compression) = (host, compression);
        save();
    }

    /// <summary>
    /// The plan of one start of <paramref name="exe"/>: the switch is read from the server once, now (<c>read</c>; when it does not answer the saved name is used), and the result holds for the whole start,
    /// whatever a later read says. With <paramref name="preflight"/> the pre-flight (<c>probe</c>) asks the saved name at the same time; the start never waits for it beyond the read (the game may get through where the launcher did not):
    /// its result is kept for the problem report only when it is already there. The dashboard's view asks no pre-flight. Off the calling thread: the read and the exe's hash may take seconds.
    /// </summary>
    public Task<DirectPlan> PlanAsync(string exe, bool preflight = true) => Task.Run(async () =>
    {
        var asked = Announced;
        var probing = asked is null || !preflight ? null : PreflightAsync(asked);
        await ReachAsync();
        if (Refusal(exe) is { } no) return new DirectPlan(null, no.Why, no.Key);
        var host = Announced!;
        return new DirectPlan(host, "the server announces it", null, asked == host && probing is { IsCompleted: true } done ? (await done)?.Text : null);
    });

    /// <summary>The pre-flight of <paramref name="host"/> within <c>preflightWithin</c> (3 s); null without a probe. Never throws: a failure or a late answer is unreachable.</summary>
    async Task<Preflight?> PreflightAsync(string host)
    {
        if (probe is null) return null;
        return await AskAsync(host, preflightWithin ?? TimeSpan.FromSeconds(3));
    }

    async Task<Preflight> AskAsync(string host, TimeSpan within)
    {
        try { return await probe!(host).WaitAsync(within); }
        catch (TimeoutException e) { return new(false, Failure(e), true); }
        catch (Exception e) when (e is not OutOfMemoryException) { return new(false, Failure(e)); }
    }

    static readonly HttpClient Head = new(ProbeHandler()) { Timeout = TimeSpan.FromSeconds(5) };

    internal static readonly HttpRequestOptionsKey<string> ChainKey = new("tls-chain");

    /// <summary>The pre-flight's handler: no redirect followed, and a certificate that fails validation is described on the request (<see cref="Validate"/>).</summary>
    internal static HttpClientHandler ProbeHandler() => new() { AllowAutoRedirect = false, ServerCertificateCustomValidationCallback = Validate };

    /// <summary>
    /// The default validation (it passes only with no policy errors), exactly as strict as without a callback. A failed one is first written to the request (<paramref name="request"/>) for the report:
    /// the <see cref="SslPolicyErrors"/> and, for each element of the chain the PC built, the common name and organization of its subject and issuer (never the rest of the names), thumbprint (with colons: a bare hash would pass for a
    /// credential in the report's scrub), validity and status flags. Nothing else. The names are the server's, or whoever answered's: free text, so line breaks and other control characters become spaces and the text is cut short
    /// (a name <see cref="NameMax"/> characters, an element <see cref="ElementMax"/>, the whole <see cref="ChainMax"/>).
    /// Reading a failed chain: an untrusted root or partial chain with the server's own issuers is a PC that lacks the server's roots; another issuer is a security product that intercepts HTTPS; NotTimeValid is a wrong PC clock.
    /// </summary>
    internal static bool Validate(HttpRequestMessage request, X509Certificate2? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors != SslPolicyErrors.None)
            request.Options.Set(ChainKey, Cut($"TLS {errors}; chain: " + (chain is null ? "none" : string.Join("; ", chain.ChainElements.Select((e, i) => Cut(
                $"[{i}] subject {Name(e.Certificate.SubjectName)} | issuer {Name(e.Certificate.IssuerName)} | thumbprint {BitConverter.ToString(e.Certificate.GetCertHash()).Replace('-', ':')}"
                + $" | valid {e.Certificate.NotBefore.ToUniversalTime():yyyy-MM-dd} to {e.Certificate.NotAfter.ToUniversalTime():yyyy-MM-dd} | status "
                + (e.ChainElementStatus.Length == 0 ? "none" : string.Join(",", e.ChainElementStatus.Select(s => s.Status))), ElementMax)))), ChainMax));
        return errors == SslPolicyErrors.None;
    }

    internal const int NameMax = 100, ElementMax = 600, ChainMax = 2000;

    /// <summary>A name as <c>CN=…, O=…</c> (the parts it has), control, line-break and format characters replaced by spaces, each part cut at <see cref="NameMax"/>; <c>none</c> without either.</summary>
    static string Name(X500DistinguishedName name)
    {
        string? Part(string oid) => name.EnumerateRelativeDistinguishedNames().Where(r => !r.HasMultipleElements && r.GetSingleElementType().Value == oid).Select(r => r.GetSingleElementValue()).FirstOrDefault();
        var parts = new[] { ("CN", Part("2.5.4.3")), ("O", Part("2.5.4.10")) }.Where(p => p.Item2 is not null).Select(p => $"{p.Item1}={Cut(p.Item2!, NameMax)}").ToList();
        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }

    /// <summary><paramref name="text"/> with every control, line-separator and format character a space, and at most <paramref name="max"/> characters (a cut one ends in <c>...</c>).</summary>
    static string Cut(string text, int max)
    {
        var clean = string.Create(text.Length, text, (span, t) =>
        {
            for (var i = 0; i < t.Length; i++)
                span[i] = char.GetUnicodeCategory(t[i]) is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator or System.Globalization.UnicodeCategory.Format ? ' ' : t[i];
        });
        return clean.Length > max ? clean[..max] + "..." : clean;
    }

    /// <summary>The real pre-flight: <c>HEAD https://&lt;host&gt;/client</c>, no redirect followed. Any HTTP status is reachable; a name, connect or TLS failure (or no answer within the time-out) is not; a failed certificate comes with the chain the PC received (<see cref="Validate"/>).</summary>
    public static Task<Preflight> ProbeAsync(string host) => ProbeAsync(Head, host);

    internal static async Task<Preflight> ProbeAsync(HttpClient http, string host)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, $"https://{host}/client");
        try
        {
            using var reply = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            return new(true, $"HTTP {(int)reply.StatusCode}");
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            return new(false, Failure(e) + (request.Options.TryGetValue(ChainKey, out var tls) ? "; " + tls : ""), e is OperationCanceledException);
        }
    }

    /// <summary>
    /// What failed, for the report: the exception types from the outside in, the <see cref="HttpRequestError"/>, the Windows socket error (10061: refused, 11001: no such name) or the TLS error, unsigned as the exit codes are (2148074277: untrusted root).
    /// Never the messages: they hold host names and addresses.
    /// </summary>
    internal static string Failure(Exception e)
    {
        var parts = new List<string>();
        for (var x = e; x is not null; x = x.InnerException)
            parts.Add(x switch
            {
                HttpRequestException { HttpRequestError: not HttpRequestError.Unknown } h => $"{nameof(HttpRequestException)}({h.HttpRequestError})",
                System.Net.Sockets.SocketException s => $"{nameof(System.Net.Sockets.SocketException)} {s.ErrorCode}",
                System.ComponentModel.Win32Exception w => $"{x.GetType().Name} {(uint)w.NativeErrorCode}",
                _ => x.GetType().Name,
            });
        return string.Join("/", parts);
    }

    /// <summary>Asks the server now (<c>read</c>); true when it answered, or when there is nothing to ask. Never throws.</summary>
    public async Task<bool> ReachAsync()
    {
        if (read is null) return true;
        try { return await read(); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            log?.LogWarning(e, "The server's switch for direct starts could not be read");
            return false;
        }
    }

    /// <summary>A name the game cannot be pointed at is no announcement: the start fails, and the log says so once.</summary>
    string Malformed(string name)
    {
        if (warned != name) log?.LogWarning("The server announces a name for direct starts that is not a plain host name, the starts fail: {Name}", name);
        warned = name;
        return "the announced name is not a plain host name";
    }

    /// <summary>Why the next start of <paramref name="exe"/> cannot be made, and the Strings key it fails with: the server announces no name for this launcher (<c>Launch.NoDirect</c>) or the exe is not the known one (<c>Launch.UnknownGame</c>); null: it starts.</summary>
    public (string Why, string Key)? Refusal(string exe) =>
        canonical is null ? ("game_web_host is not set", "Launch.NoDirect")
        : prefs.DirectHost is null ? ("the server does not announce it", "Launch.NoDirect")
        : Announced is null ? (Malformed(prefs.DirectHost), "Launch.NoDirect")
        : Sha(exe) != KnownExe.Sha256 ? ("not the known exe", "Launch.UnknownGame")
        : null;

    /// <summary>
    /// Whether a direct session connected. Not connected needs evidence that the game tried. The game's connect answer in the netlog of this start (<see cref="GameLog.Connect(string, DateTimeOffset)"/>) decides first: 200 is connected;
    /// the server's own answers, 401 (a launch token expired, unknown or banned) and 500 to 599 (the server is down or deploying), prove the direct connection works: unknown; another status (0: no reply) is not connected.
    /// Without an answer line, the game's connect result read from its memory (<see cref="GameConnect"/>) with status 0 and an error is not connected; so is the could-not-connect exit (<see cref="CouldNotConnect"/>) of a session
    /// under <see cref="Lasting"/> (the game's own connect and receive time-outs are 30 and 60 s), even when the read says 200: something on the PC (a security program that scans HTTPS) can answer the game in the server's
    /// place with a reply it cannot use. Then a read of 200 is connected, also with a connect request without an answer (the game's threads can lose the answer line); without a read, that request is not connected in a
    /// session from <see cref="ConnectWait"/> (the game's connect time-out) to <see cref="Lasting"/>: a shorter one may be a game that was closed or quit while it waited. An exit of a game that could not start (<see cref="StartUp"/>) is never not connected, and anything else (no netlog, no connect line, a long session whose answer line was lost)
    /// is unknown (null): counted as connected, the exit's own cause decides what the player is told.
    /// A connect that waited the game's whole receive time-out and led to nothing (<paramref name="replyCut"/>, <see cref="GameLog.ReplyCut(string)"/>) is not connected when the netlog has an answer line: 200 (the reply started and did not arrive) or 0: <see cref="DirectVerdict.Cut"/>, #1118. A connect with no answer line keeps its own verdict below (a wait of 60 s or more with no answer may be a closed game or a dead server).
    /// With 0 the game's memory read must be missing, 200 or 12002 (timed out): a connect-phase error (12029, 12007, 12175) keeps its own verdict below.
    /// A connect that is not connected, is no cut and whose game memory read is status 0 with 12002, at whatever time (seen after about 22 s, 45 s and 60 s), is <see cref="DirectVerdict.TimedOut"/>: nothing says the server answered.
    /// So is one with no read and the netlog's answer 0 after the whole 60 s (<paramref name="netlogTimedOut"/>, <see cref="GameLog.ConnectTimedOut(string)"/>).
    /// A connected session, by the netlog or the memory read, that exited with code 0 after its heartbeats timed out or lost their secure connection (<paramref name="heartbeatLost"/>, <see cref="GameLog.HeartbeatLost(string)"/>) is <see cref="DirectVerdict.Lost"/>.
    /// </summary>
    public static DirectVerdict Verdict((bool Asked, int? Status)? netlog, int? code, TimeSpan ran, ConnectResult? read = null, bool replyCut = false, bool netlogTimedOut = false, bool heartbeatLost = false)
    {
        var verdict = Connection(netlog, code, ran, read, replyCut, netlogTimedOut);
        return heartbeatLost && code == 0 && verdict.Connected == true ? verdict with { Evidence = verdict.Evidence + ", then STATUS_HEARTBEAT_FAILED after heartbeats without an answer", Lost = true } : verdict;
    }

    static DirectVerdict Connection((bool Asked, int? Status)? netlog, int? code, TimeSpan ran, ConnectResult? read, bool replyCut, bool netlogTimedOut) =>
        code is { } c && StartUp(c) ? new(null, $"exit code {(uint)c}, the game did not start")
        : replyCut && netlog is (true, 0 or 200) && (netlog?.Status == 200 || read is null or { Status: 200 } or { Error: 12002 })
            ? new(false, $"reply cut (netlog status {netlog!.Value.Status}): the connect waited the game's 60 s receive time-out and nothing followed it", true)
        : netlog is (true, 200) ? new(true, "netlog status 200")
        : netlog is (true, { } answer) && answer is 401 or (>= 500 and <= 599) ? new(null, $"netlog status {answer}, the server's own answer")
        : netlog is (true, { } s) ? new(false, $"netlog status {s}", TimedOut: s == 0 && (read is { Status: 0, Error: 12002 } || read is null && netlogTimedOut))
        : read is { Status: 0, Error: not 0 } r ? new(false, "game memory " + r.Text, TimedOut: r.Error == 12002)
        : code == CouldNotConnect && ran <= Lasting ? new(false, $"exit code {CouldNotConnect}" + (read is { Status: 200 } ? " (game memory status 200)" : ""))
        : read is { Status: 200 } ? new(true, "game memory status 200")
        : netlog is (true, null) ? (ran < ConnectWait ? new(null, "netlog connect without answer, under 30 seconds") : ran <= Lasting ? new(false, "netlog connect without answer") : new(null, "netlog connect without answer, over 5 minutes"))
        : new(null, "none");

    /// <summary>The exit of a game that never reached the network: Windows app control blocked it, a DLL or a DLL's function is missing, or Steam is missing.</summary>
    static bool StartUp(int code) => code is LauncherBridge.Blocked or LauncherBridge.AccessDenied or LauncherBridge.DllNotFound or LauncherBridge.BadImage or LauncherBridge.InvalidImage or LauncherBridge.EntryPointNotFound or LauncherBridge.SteamMissing;

    /// <summary>What the problem report says of the next start of <paramref name="exe"/>: the mode (direct, or none when it cannot start), why, the announced name and the exe's SHA-256.</summary>
    public Connection Describe(string exe) => Refusal(exe) is { } no ? new("none", no.Why, prefs.DirectHost, Sha(exe)) : new("direct", "the server announces it", Announced, Sha(exe));

    sealed record Hashed(string Exe, long Length, DateTime Written, string? Sha);
    Hashed? hashed;

    string? Sha(string exe)
    {
        if (sha is not null) return sha(exe);
        var f = new FileInfo(exe);
        if (!f.Exists) return null;
        if (hashed is { } h && h.Exe == exe && h.Length == f.Length && h.Written == f.LastWriteTimeUtc) return h.Sha;
        var s = KnownExe.Sha256Of(exe);
        hashed = new(exe, f.Length, f.LastWriteTimeUtc, s);
        return s;
    }
}

/// <summary>The connection of the next start as the problem report tells it: <paramref name="Mode"/> direct, or none when the start cannot be made, <paramref name="Why"/>, the name the server announced last and the exe's SHA-256.</summary>
public sealed record Connection(string Mode, string Why, string? Host, string? ExeSha256);

/// <summary>The plan of one start (<see cref="DirectMode.PlanAsync"/>): <paramref name="Host"/> the name the game is pointed at, or null when it cannot start: then <paramref name="Error"/> is the Strings key the start fails with; <paramref name="Why"/> the reason;
/// <paramref name="Preflight"/> the pre-flight's result (<see cref="Preflight.Text"/>), null when none was asked.</summary>
public sealed record DirectPlan(string? Host, string Why, string? Error, string? Preflight = null);

/// <summary>The pre-flight's answer: the announced name is <paramref name="Reachable"/> from this PC; <paramref name="Detail"/> the HTTP status, or what failed (<see cref="DirectMode.Failure"/>); <paramref name="TimedOut"/> it failed by the time-out.</summary>
public sealed record Preflight(bool Reachable, string Detail, bool TimedOut = false)
{
    /// <summary>As runs.json records it: <c>reachable: HTTP 404</c>, <c>unreachable: HttpRequestException(NameResolutionError)/SocketException 11001</c>.</summary>
    public string Text => (Reachable ? "reachable: " : "unreachable: ") + Detail;
}

/// <summary>Whether a direct session connected (<see cref="DirectMode.Verdict"/>): true, false or null (unknown, counted as connected), and the <paramref name="Evidence"/> used; <paramref name="Cut"/> the reply was cut on its way to the game, <paramref name="TimedOut"/> the connect ended with the network time-out (#1118), <paramref name="Lost"/> it connected and the hunt then ended because no heartbeat got an answer (#1662).</summary>
public sealed record DirectVerdict(bool? Connected, string Evidence, bool Cut = false, bool TimedOut = false, bool Lost = false)
{
    /// <summary>As runs.json records it: true, false or unknown.</summary>
    public string Text => Connected switch { true => "true", false => "false", null => "unknown" };
}
