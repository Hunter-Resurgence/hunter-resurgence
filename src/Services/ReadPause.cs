using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;

namespace Resurgence.Services;

/// <summary>Reads of player data (<c>/hunters/…</c>) a signed-in session may not repeat for a while: the server refused one with 429 and <c>Retry-After</c>, so the client waits instead of asking again (#1761, docs/server/sign-in.md#session-guard).
/// Keyed by the session, held by the process: every tab of the website and every page of the launcher stops together, and a script that ignores the 429 is the one the server's rule A sees.</summary>
public sealed class ReadPause(TimeProvider? clock = null)
{
    /// <summary>The longest a refusal pauses the reads (the day's cap asks for the time to midnight).</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromDays(1);

    readonly TimeProvider clock = clock ?? TimeProvider.System;
    readonly ConcurrentDictionary<string, DateTimeOffset> until = new();

    /// <summary>How long the session's reads are paused still; zero when they are not.</summary>
    public TimeSpan Remaining(string? session)
    {
        if (session is null || !until.TryGetValue(session, out var end)) return TimeSpan.Zero;
        var left = end - clock.GetUtcNow();
        if (left > TimeSpan.Zero) return left;
        until.TryRemove(KeyValuePair.Create(session, end));
        return TimeSpan.Zero;
    }

    public void Start(string session, TimeSpan wait)
    {
        var now = clock.GetUtcNow();
        foreach (var (k, end) in until) if (end <= now) until.TryRemove(KeyValuePair.Create(k, end));  // the sessions that have waited long enough are forgotten
        until[session] = now + (wait > Longest ? Longest : wait);
    }
}

/// <summary>The client's side of the read limit: while the session's reads are paused a <c>/hunters</c> request (the hunterscore board's <c>/hunters?page=</c>, a profile's <c>/hunters/…</c>) is answered with the 429 at once, without a call; a 429 with <c>Retry-After</c> from the server starts the pause.
/// The pictures of the organs (<c>/hunters/_organs/</c>) and every other route are not read limit calls.</summary>
public sealed class ReadPauseHandler(ReadPause pause) : DelegatingHandler
{
    static bool IsRead(Uri? uri) => uri is { IsAbsoluteUri: true } && uri.AbsolutePath.TrimEnd('/') is var path
        && (path.Equals(ServerSessionApi.Hunters, StringComparison.OrdinalIgnoreCase) || path.StartsWith(ServerSessionApi.Hunters + "/", StringComparison.OrdinalIgnoreCase))
        && !path.StartsWith(ServerSessionApi.Hunters + "/_organs/", StringComparison.OrdinalIgnoreCase);

    static string? SessionOf(HttpRequestMessage request)
    {
        if (!request.Headers.TryGetValues("Cookie", out var values)) return null;
        var prefix = ServerSessionApi.Cookie + "=";
        return values.SelectMany(v => v.Split(';')).Select(p => p.Trim()).FirstOrDefault(p => p.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        if (!IsRead(request.RequestUri)) return await base.SendAsync(request, cancel);
        var session = SessionOf(request);
        if (pause.Remaining(session) is var left && left > TimeSpan.Zero) return Refusal(request, left);
        var response = await base.SendAsync(request, cancel);
        if (session is not null && response.StatusCode == HttpStatusCode.TooManyRequests && response.Headers.RetryAfter?.Delta is { } wait && wait > TimeSpan.Zero)
            pause.Start(session, wait);
        return response;
    }

    static HttpResponseMessage Refusal(HttpRequestMessage request, TimeSpan left) => new(HttpStatusCode.TooManyRequests)
    {
        RequestMessage = request,
        Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(Math.Ceiling(left.TotalSeconds))) },
        Content = new StringContent("""{"status":"rate_limited","message":"Too many reads: wait a minute."}""", System.Text.Encoding.UTF8, "application/json"),
    };
}
