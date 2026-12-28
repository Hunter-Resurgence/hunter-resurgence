using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace Resurgence.Services;

/// <summary>The browser's session cookie, the cookie of a sign-in in progress and host of the request that started the circuit; the website fills it from the root component's parameters (the documented way to carry request state into a circuit), never from HttpContext later.</summary>
public sealed class ServerCookie
{
    string? session;
    /// <summary>The session; a missing or empty cookie is no session.</summary>
    public string? Value { get => session; set => session = string.IsNullOrEmpty(value) ? null : value; }
    /// <summary>The sign-in in progress (<see cref="ServerSessionApi.LoginCookie"/>), while there is one.</summary>
    public string? Login { get; set; }
    /// <summary>The session the server named an account for (<see cref="ServerSessionApi.Me"/>) in this scope: the one cookie the website may set again in its answer (<c>SessionRenewal</c>).</summary>
    public string? Confirmed { get; set; }
    public string? Host { get; set; }
    /// <summary>The visitor's address as the website saw it (the website only; the launcher has none): every request to the server carries it as <c>X-Forwarded-For</c>, which the server believes from the website's address in its <c>trusted_proxies</c> only, to keep it for the signed-in account (docs/server.md#network-logs).</summary>
    public string? ClientIp { get; set; }

    /// <summary>What the page request said about the visitor's browser (the website only): every request to the server carries it in <c>X-Web-*</c> headers, which the server believes from the website's address in its <c>website_peers</c> only,
    /// to tell a browser that changes under one session, or a page fetched by a script, from the player's own (docs/server/sign-in.md#session-guard).</summary>
    public BrowserHeaders? Browser { get; set; }

    /// <summary>How long a session read is remembered (#1290): a page asks for it from a dozen components at once, and the answer does not change in a few seconds. What changes it (a sign-out, a choice of avatar, units, zone or name) calls <see cref="ForgetSession"/>.</summary>
    public static readonly TimeSpan SessionMemo = TimeSpan.FromSeconds(3);

    /// <summary>The clock of the memo; the tests set theirs.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    readonly object memoGate = new();
    (string Of, DateTimeOffset At, Task<Session?> Read, object Token)? memo;

    /// <summary>The session read for the cookie <paramref name="sent"/> within <see cref="SessionMemo"/>, or the one in flight, else <paramref name="read"/>. A read that failed or found no session is not kept.</summary>
    public Task<Session?> RememberSession(string sent, Func<Task<Session?>> read)
    {
        lock (memoGate)
        {
            var now = Clock.GetUtcNow();
            if (memo is { } m && m.Of == sent && now - m.At < SessionMemo) return m.Read;
            var (token, done) = (new object(), new TaskCompletionSource<Session?>(TaskCreationOptions.RunContinuationsAsynchronously));
            memo = (sent, now, done.Task, token);  // before the read starts: one that ends at once must find its own entry to drop
            _ = Kept(read, token, done);
            return done.Task;
        }
    }

    async Task Kept(Func<Task<Session?>> read, object token, TaskCompletionSource<Session?> done)
    {
        Session? session = null;
        try { session = await read(); }
        catch (Exception e) { done.SetException(e); }
        finally { if (session is null) lock (memoGate) { if (memo?.Token == token) memo = null; } }
        if (!done.Task.IsFaulted) done.SetResult(session);
    }

    /// <summary>The next session read asks the server again.</summary>
    public void ForgetSession() { lock (memoGate) memo = null; }

    /// <summary>The server refused the session <paramref name="sent"/> (401: expired or revoked): it is dropped from this holder (the website's circuit, the launcher's run; the launcher's
    /// <c>session.dat</c> keeps it until the next sign-in or sign-out), so the services stop asking; see <see cref="Drop"/>.</summary>
    public void Refused(HttpResponseMessage response, string? sent)
    {
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized) Drop(sent, "the server refused it (401)");
    }

    /// <summary>The session <paramref name="sent"/> ended (refused, or the account deleted): it is dropped from this holder and <see cref="Dropped"/> says so once with
    /// <paramref name="why"/>. A newer session, signed in while the request was in flight, stays: <paramref name="sent"/> is the very instance the request carried
    /// (<see cref="Request(HttpMethod, string, string?)"/>), compared by reference.</summary>
    public void Drop(string? sent, string why)
    {
        if (sent == Confirmed) Confirmed = null;  // refused later in the same page: not set again
        if (sent is not null && ReferenceEquals(Interlocked.CompareExchange(ref session, null, sent), sent)) Dropped?.Invoke(why);
    }

    /// <summary><see cref="Refused"/> or <see cref="Drop"/> dropped the session, with why (the launcher logs it; never the value).</summary>
    public event Action<string>? Dropped;

    /// <summary>A request to the server as this browser with the session it holds now; see <see cref="Request(HttpMethod, string, string?)"/>.</summary>
    public HttpRequestMessage Request(HttpMethod method, string path) => Request(method, path, Value);

    /// <summary>A request to the server as this browser: the session cookie <paramref name="session"/> (the caller's snapshot of <see cref="Value"/>, the one it hands to
    /// <see cref="Refused"/>), the cookie of its sign-in when it has one, and the host it used.</summary>
    public HttpRequestMessage Request(HttpMethod method, string path, string? session)
    {
        var request = new HttpRequestMessage(method, path);
        var cookies = new List<string>(2);
        if (session is not null) cookies.Add($"{ServerSessionApi.Cookie}={session}");
        if (Login is not null) cookies.Add($"{ServerSessionApi.LoginCookie}={Login}");
        if (cookies.Count > 0) request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies));
        if (Host is not null) request.Headers.Host = Host;
        if (ClientIp is not null) request.Headers.TryAddWithoutValidation("X-Forwarded-For", ClientIp);
        if (Browser is { } b)
        {
            if (b.Agent is not null) request.Headers.TryAddWithoutValidation("X-Web-Agent", b.Agent);
            if (b.Platform is not null) request.Headers.TryAddWithoutValidation("X-Web-CH-Platform", b.Platform);
            if (b.Mobile is not null) request.Headers.TryAddWithoutValidation("X-Web-CH-Mobile", b.Mobile);
            if (b.Lang is not null) request.Headers.TryAddWithoutValidation("X-Web-Lang", b.Lang);
            request.Headers.TryAddWithoutValidation("X-Web-Fetch", b.Fetch ? "1" : "0");
        }
        return request;
    }
}

/// <summary>The browser of a page request as the website passes it on (<see cref="ServerCookie.Browser"/>): the User-Agent, the <c>Sec-CH-UA-Platform</c> and <c>Sec-CH-UA-Mobile</c> hints and the first language of <c>Accept-Language</c> (each null when the
/// request had none), and whether the request had the <c>Sec-Fetch-Mode</c>, <c>Sec-Fetch-Dest</c> and <c>Sec-Fetch-Site</c> headers that every current browser sends on a page load and a script does not by default. Nothing is collected by script.</summary>
public sealed record BrowserHeaders(string? Agent, string? Platform, string? Mobile, string? Lang, bool Fetch)
{
    /// <summary>Printable ASCII only (a header value that a client puts back on the wire), cut to <paramref name="max"/>; null for nothing left.</summary>
    static string? Clean(string? text, int max) => new string((text ?? "").Where(c => c is >= ' ' and < '\u007f').Take(max).ToArray()) is { Length: > 0 } s ? s.Trim() : null;

    /// <summary>The page request's headers, as <paramref name="header"/> reads them (null or empty for a header it did not carry).</summary>
    public static BrowserHeaders Of(Func<string, string?> header) => new(
        Clean(header("User-Agent"), 300), Clean(header("Sec-CH-UA-Platform"), 20), Clean(header("Sec-CH-UA-Mobile"), 4),
        Clean(header("Accept-Language")?.Split(',')[0].Split(';')[0], 20),
        new[] { "Sec-Fetch-Mode", "Sec-Fetch-Dest", "Sec-Fetch-Site" }.All(h => !string.IsNullOrEmpty(header(h))));
}

/// <summary>The session of the community server behind the same domain: the player is whoever the browser's cookie names at <see cref="ServerSessionApi.Me"/>.
/// Sign-in is a page load of <see cref="SignInUrl"/>, so the handle and license methods have nothing to do here: they fail with a key every language has.</summary>
/// <param name="http">Base address is the server, <c>UseCookies</c> off (the cookie is the player's, sent by hand); every failure of the network counts as signed out, unless <see cref="KeepsLast"/>.</param>
public sealed class ServerSessionService(HttpClient http, ServerCookie cookie, ILogger log) : ISessionService
{
    public event Action? Changed;
    public event Action? ReachChanged;

    /// <summary>The launcher's: a read that gets no answer keeps the last known session of the same cookie and sets <see cref="Reach"/>. Only 401, 403 and a 200 without a handle sign out. The website does not: it has nothing to show while the server is down.</summary>
    public bool KeepsLast { get; init; }

    public ServerReach Reach { get; private set; }

    /// <summary>The last session the server named, and the cookie it named it for; in memory only.</summary>
    (string Of, Session Session)? last;

    public string? DiscordLinkUrl => "/discord/link";

    public string? SignInUrl(string next) => $"{ServerSessionApi.SteamLogin}?next={Uri.EscapeDataString(next)}";

    public Task<Session?> CurrentAsync()
    {
        if (cookie.Value is { } sent) return cookie.RememberSession(sent, () => ReadAsync(sent));
        last = null;
        Set(ServerReach.Answers);  // no session to ask about
        return Task.FromResult<Session?>(null);
    }

    /// <summary>Numbers the requests, so that one that ends late never overrides what a newer one was told.</summary>
    int reads, answered;
    readonly object gate = new();

    /// <summary>One request's end: the session it named, or, for the launcher, why there was no answer (<see cref="Failure"/>).</summary>
    readonly record struct Answer(Session? Session, ServerReach How = ServerReach.Answers, string? Failure = null, bool Refused = false);

    async Task<Session?> ReadAsync(string sent)
    {
        var read = Interlocked.Increment(ref reads);
        var answer = await AskAsync(sent);
        // the launcher asks once more at once: one lost reply is no outage
        if (answer.Failure is not null && KeepsLast && Reach == ServerReach.Answers && ReferenceEquals(cookie.Value, sent))
        {
            read = Interlocked.Increment(ref reads);
            answer = await AskAsync(sent);
        }
        if (answer.Failure is { } why) return Missed(sent, read, answer.How, why);
        var session = Heard(sent, read, answer.Session);
        if (answer.Refused) cookie.Drop(sent, "the server refused it (401)");
        return session;
    }

    async Task<Answer> AskAsync(string sent)
    {
        try
        {
            using var request = cookie.Request(HttpMethod.Get, ServerSessionApi.Me, sent);
            using var response = await http.SendAsync(request);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return new(null, Refused: response.StatusCode == HttpStatusCode.Unauthorized);
            if (!response.IsSuccessStatusCode) return KeepsLast ? new(null, ServerReach.Down, $"HTTP {(int)response.StatusCode}") : default;
            var me = await response.Content.ReadFromJsonAsync<ServerAccount>();
            var session = me is { Handle.Length: > 0 } ? new Session(me.Handle, me.Hunterscore, Avatar: Avatars.Slot(me.Avatar), Imperial: me.Imperial, DiscordLinked: me.DiscordLinked, DiscordVeteranAt: me.DiscordVeteranAt, SteamLicence: me.SteamLicence, TimeZone: me.TimeZone is { Length: > 0 } zone ? zone : null, DateFormat: me.DateFormat, TimeFormat: me.TimeFormat, UserId: me.UserId) : null;
            if (session is not null) cookie.Confirmed = sent;
            return new(session);
        }
        // InvalidOperationException: a reply in a charset .NET does not know cannot be read either
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return new(null, LooksCut(e) ? ServerReach.Cut : ServerReach.Down, e.Message);
        }
    }

    /// <summary>A real answer to the request <paramref name="read"/> of <paramref name="sent"/>: the session it named, or none.</summary>
    Session? Heard(string sent, int read, Session? session)
    {
        bool changed;
        lock (gate)
        {
            if (!ReferenceEquals(cookie.Value, sent) || read < answered) return session;  // signed out or in again, or a newer request was answered first
            answered = read;
            last = session is null ? null : (sent, session);
            changed = Reach != ServerReach.Answers;
        }
        if (changed) log.LogInformation("The server answers {Path} again", ServerSessionApi.Me);
        Set(ServerReach.Answers);
        return session;
    }

    /// <summary>The request <paramref name="read"/> of <paramref name="sent"/> got no answer: the last known session of that cookie (<see cref="KeepsLast"/>), else none.</summary>
    Session? Missed(string sent, int read, ServerReach how, string reason)
    {
        if (!KeepsLast)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): signed out", ServerSessionApi.Me, reason);
            return null;
        }
        Session? known;
        bool newer;
        lock (gate)
        {
            if (!ReferenceEquals(cookie.Value, sent)) return null;
            known = last is { } l && l.Of == sent ? l.Session : null;
            newer = read < answered;  // answered meanwhile: this failure says nothing about now
        }
        if (newer) return known;
        if (Reach == ServerReach.Answers) log.LogWarning("The server did not answer {Path} ({Reason}): not reachable", ServerSessionApi.Me, reason);
        cookie.ForgetSession();  // the next read asks again, not the memo
        Set(how);
        return known;
    }

    void Set(ServerReach reach)
    {
        if (reach == Reach) return;
        Reach = reach;
        ReachChanged?.Invoke();
    }

    /// <summary>A failed TLS handshake, a reply that broke off or a reset connection: what providers that cut our host's connections cause, not a server that restarts (refused, timed out or an error page).</summary>
    static bool LooksCut(Exception e) =>
        e is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError or HttpRequestError.ResponseEnded }
        || e.GetBaseException() is SocketException { SocketErrorCode: SocketError.ConnectionReset };

    // With the server unreachable only this tab is signed out; probably the session lives on there and the browser keeps its cookie, so a reload is signed in again.
    public async Task SignOutAsync()
    {
        if (cookie.Value is not null)
        {
            try
            {
                using var request = cookie.Request(HttpMethod.Post, ServerSessionApi.SignOut);
                request.Headers.Add("X-Requested-With", "XMLHttpRequest");
                (await http.SendAsync(request)).Dispose();
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
            {
                log.LogWarning("The server did not answer {Path} ({Reason}): signed out here only", ServerSessionApi.SignOut, e.Message);
            }
        }
        cookie.Value = null;
        cookie.ForgetSession();
        Changed?.Invoke();
    }

    public Task<Result> SetHandleAsync(string handle) => Task.FromResult(Result.Fail("Signup.P1.Taken"));
    public async Task<StartOutcome> StartAsync()
    {
        var session = await CurrentAsync();
        return Reach != ServerReach.Answers ? StartOutcome.Unreachable : session is null ? StartOutcome.LoggedOut : StartOutcome.LoggedIn;
    }
    /// <summary>The agreements are not asked on the website for now.</summary>
    public Task<bool> LicenseAcceptedAsync() => Task.FromResult(true);
    public Task AcceptLicenseAsync() => Task.CompletedTask;
}
