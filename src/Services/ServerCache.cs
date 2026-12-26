using System.Net.Http.Json;
using Microsoft.Extensions.Logging;

namespace Resurgence.Services;

/// <summary>A public reply of the community server (the store, the news), shared by every visitor: the website asks again only after <see cref="Lifetime"/>, and after a
/// failure of the server not before <see cref="Pause"/> (a page reads it several times, and a server that hangs would cost a time-out each).</summary>
public sealed class ServerCache<T> where T : class
{
    // the store list is about 0.7 MB for a catalogue of about a thousand items, so it is not asked at each page; a price change or sale can show this much later on the website
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(10);

    sealed record Held(DateTime Expires, T Value);

    readonly System.Collections.Concurrent.ConcurrentDictionary<string, ServerCache<T>> languages = [];
    volatile Held? held;
    long failedAt;  // ticks of the last failure, 0 for none

    /// <summary>The cache of the reply in one language (a page with texts the server translates is not the same for everyone): this cache for none, so a reply with no language is kept as before.</summary>
    public ServerCache<T> In(string? language) => string.IsNullOrEmpty(language) ? this : languages.GetOrAdd(language, _ => new());

    public T? Get(DateTime now) => held is { } h && now < h.Expires ? h.Value : null;

    public bool Paused(DateTime now) => Volatile.Read(ref failedAt) is var t && t != 0 && now - new DateTime(t, DateTimeKind.Utc) < Pause;

    /// <summary>Keeps <paramref name="value"/> for <see cref="Lifetime"/>, or until <paramref name="until"/> when that is sooner (the end of a sale the reply shows: after it the server charges the full price), but at least <see cref="Pause"/>.</summary>
    public void Set(DateTime now, T value, DateTimeOffset? until = null)
    {
        var expires = now + Lifetime;
        if (until is { } u) expires = new[] { expires, new[] { u.UtcDateTime, now + Pause }.Max() }.Min();
        held = new Held(expires, value);
        Volatile.Write(ref failedAt, 0);
    }

    public void Fail(DateTime now) => Volatile.Write(ref failedAt, now.Ticks);

    /// <summary>The held reply, else GET <paramref name="path"/> with the browser's <c>Host</c> (the server picks its site by it) and its session <paramref name="cookie"/> when given (a reply for
    /// signed-in players: the caller asks only with one). Null when the server does not
    /// answer, answers an error, or sends a reply that is not <paramref name="complete"/> (it would break every page until it expires): the caller shows nothing, never the mock.
    /// <paramref name="force"/> reads again at once, whatever is held and without waiting out the <see cref="Pause"/> (a player's "Try again").
    /// <see cref="Status"/> is the answer's HTTP status of a failed read (0: no answer or no complete reply, or nothing was asked): for a read with a <c>Host</c> or a cookie, a 4xx (a 401 of the asking player's own session, a 404 of a Host the server does not know) is that request's own, so it never pauses this shared cache: only no answer, a 5xx, a 429 and an incomplete reply do. A read with neither (a third party's fixed address, Discord's) is the same for everyone, so every failure pauses it.</summary>
    public async Task<(T? Value, int Status)> ReadAsync(HttpClient http, string? host, string path, Func<T, bool> complete, ILogger log, string? cookie = null, Func<T, DateTimeOffset?>? until = null, bool force = false, string? clientIp = null)
    {
        var now = DateTime.UtcNow;
        if (!force && Get(now) is { } value) return (value, 0);
        if (!force && Paused(now)) return (null, 0);
        var status = 0;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (host is not null) request.Headers.Host = host;
            if (cookie is not null) request.Headers.TryAddWithoutValidation("Cookie", $"{ServerSessionApi.Cookie}={cookie}");
            if (cookie is not null && clientIp is not null) request.Headers.TryAddWithoutValidation("X-Forwarded-For", clientIp);  // the visitor the cookie is of (docs/server.md#network-logs)
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                if (await response.Content.ReadFromJsonAsync<T>() is { } reply && complete(reply))
                {
                    Set(now, reply, until?.Invoke(reply));
                    return (reply, 0);
                }
                log.LogWarning("The server answered {Path} with an incomplete reply: nothing is shown", path);
            }
            else
            {
                status = (int)response.StatusCode;
                log.LogWarning("The server answered {Path} with {Status}: nothing is shown", path, status);
            }
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): nothing is shown", path, e.Message);
        }
        if (status is 0 or 429 or >= 500 || (host is null && cookie is null)) Fail(now);  // a 4xx to a read with a Host or cookie (a 401, a 404) is that request's own: it must not pause the readers of everyone else
        return (null, status);
    }

    /// <summary><see cref="ReadAsync" /> without the status.</summary>
    public async Task<T?> LoadAsync(HttpClient http, string? host, string path, Func<T, bool> complete, ILogger log, string? cookie = null, Func<T, DateTimeOffset?>? until = null) =>
        (await ReadAsync(http, host, path, complete, log, cookie, until)).Value;
}
