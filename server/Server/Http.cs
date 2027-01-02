// HTTP glue for the game hosts: the request as handlers see it (Req), the reply they build (Reply, written byte for
// byte) and the request log (one console line per request, the miss log).
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;

namespace Resurgence.Server;

/// <summary>A game request: method, lowercase host without port, raw path and query (not percent-decoded: recorded
/// replies are keyed by the raw URL), headers and body. Ip: the address it came from (a trusted proxy's `X-Forwarded-For` counts), null if unknown.
/// DirectHost: the name the client used when it was `game_direct_host` (Host is then `game_web_host`'s, or the host the path mapping moved it to; <see cref="Server.DirectHost"/>), else null.
/// Country: the `CF-IPCountry` of a trusted proxy's request (two letters or digits, `XX` unknown, `T1` Tor), null from any other peer and when it is not that shape.
/// Asn: the autonomous system number in <see cref="AsnHeader"/> (a Cloudflare Transform Rule sets it from `ip.src.asnum`), as a whole number from 1 to 4294967295 (leading zeros dropped); null from any other peer and when it is not that.</summary>
public sealed record Req(string Method, string Host, string Path, string Query, Func<string, string?> Header, byte[] Body, bool IsHttps, string? Ip = null, string? DirectHost = null, string? Country = null, string? Asn = null)
{
    public const string IpKey = "client_ip", CountryKey = "client_country", AsnKey = "client_asn";

    /// <summary>The request header that carries the network number. Not `CF-Connecting-ASN`: Cloudflare lets no rule set a header that starts with `cf-` or `x-cf-`.
    /// The Cloudflare Transform Rule that sets it must exist before a server that reads it runs: the proxy passes the header on, so without the rule a visitor could write any network number into his own hunts.</summary>
    public const string AsnHeader = "X-Client-ASN";
    const string StartKey = "started";

    /// <summary>The request's headers, as sent: the request's own collection, so reading it costs only whoever does.</summary>
    public IEnumerable<KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues>> Headers { get; init; } = [];

    /// <summary>The time since the request's handler started reading it (null: not read yet).</summary>
    public static TimeSpan? Elapsed(HttpContext ctx) => ctx.Items[StartKey] is long t ? Stopwatch.GetElapsedTime(t) : null;

    /// <summary>The request of this context, read once (the body is buffered).</summary>
    public static async Task<Req> ReadAsync(HttpContext ctx)
    {
        if (ctx.Items[typeof(Req)] is Req read)
            return read;
        ctx.Items[StartKey] = Stopwatch.GetTimestamp();
        using var body = new MemoryStream();
        await ctx.Request.Body.CopyToAsync(body);
        var host = ctx.Request.Headers.Host.ToString().ToLowerInvariant();
        var colon = host.LastIndexOf(':');
        if (colon >= 0) host = host[..colon];
        var target = ctx.Features.Get<IHttpRequestFeature>()!.RawTarget;
        var hash = target.IndexOf('#');
        if (hash >= 0) target = target[..hash];
        var q = target.IndexOf('?');
        var headers = ctx.Request.Headers;
        var req = new Req(ctx.Request.Method, host, q < 0 ? target : target[..q], q < 0 ? "" : target[(q + 1)..],
                          k => headers.TryGetValue(k, out var v) && v.Count > 0 ? v[0] : null, body.ToArray(), ctx.Request.IsHttps, ctx.Items[IpKey] as string,
                          (ctx.Items[Server.DirectHost.Key] as Server.DirectHost)?.Name, ctx.Items[CountryKey] as string, ctx.Items[AsnKey] as string)
        { Headers = headers };
        ctx.Items[typeof(Req)] = req;
        return req;
    }

    /// <summary>The tokens this request carries, in the order to try them: the game server's `X-Hun-Session` header, the
    /// `Authorization: Bearer` JWT of the game API v2, and the `oauth_access_token` of a web API call (form body or
    /// query). Which one a call has depends on the host; the state resolves the first one it knows.</summary>
    public IEnumerable<string> Tokens()
    {
        if (Header("X-Hun-Session") is { Length: > 0 } session)
            yield return session;
        if (Header("Authorization") is { } auth && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && auth.Length > 7)
            yield return auth[7..].Trim();
        var form = Py.ParseQs(Query);
        if ((Header("Content-Type") ?? "").Contains("x-www-form-urlencoded"))
            foreach (var (k, v) in Py.ParseQs(Encoding.UTF8.GetString(Body)))
                if (!form.TryAdd(k, v))
                    form[k].AddRange(v);
        if (form.TryGetValue("oauth_access_token", out var tokens))
            foreach (var token in tokens)
                if (token.Length > 0)
                    yield return token;
    }
}

/// <summary>A game reply: status, headers in order, body, and where it came from (state, stub, har, patch, archive,
/// mirror, weak, sink, denied, miss, direct: the direct host's own) for the log, and a `Note` the log line ends with (null: none). 204 and 304 have no Content-Length; HEAD gets the headers only.</summary>
public sealed record Reply(int Status, List<(string Name, string Value)> Headers, byte[] Body, string Source, string? Note = null) : IResult
{
    /// <summary>Writes the body as it is made, instead of <see cref="Body"/>: no length is announced, and a failure after its first byte closes the connection.</summary>
    public Func<HttpContext, Task>? Streamed { get; init; }
    /// <summary>The account whose photo upload this `429` refuses, when the route may hold the request instead.</summary>
    public long? HeldFor { get; init; }

    public async Task ExecuteAsync(HttpContext ctx)
    {
        var req = await Req.ReadAsync(ctx);
        var reply = ctx.Items[DirectHost.Key] is DirectHost direct ? direct.Rewrite(this) : this;  // a reply to the direct host names it, never the canonical one
        var log = ctx.RequestServices.GetRequiredService<RequestLog>();
        log.Write(req, reply, Req.Elapsed(ctx));
        string? cut = null;
        try
        {
            var response = ctx.Response;
            response.StatusCode = reply.Status;
            foreach (var (name, value) in reply.Headers)
                response.Headers.Append(name, value);
            // Swagger UI on localhost calls the game hosts cross-origin; the client never sends a localhost origin
            if (ServerApp.IsLocalOrigin(req.Header("Origin")) && !response.Headers.ContainsKey("Access-Control-Allow-Origin"))
                response.Headers.AccessControlAllowOrigin = req.Header("Origin");
            if (reply.Status is 204 or 304)
                return;
            if (reply.Streamed is { } stream)
            {
                if (!HttpMethods.IsHead(req.Method))
                    await stream(ctx);
                return;
            }
            response.ContentLength = reply.Body.Length;
            if (!HttpMethods.IsHead(req.Method))
                await response.Body.WriteAsync(reply.Body);
        }
        catch (Exception e) when (req.Path == Replay.CONNECT)
        {
            cut = "write failed: " + e.GetType().Name;
            throw;
        }
        finally
        {
            if (req.Path == Replay.CONNECT)  // Kestrel does not throw when the client closed the connection: it drops the bytes, so the abort token says it
                log.ConnectSent(req, reply, ctx.Response, Req.Elapsed(ctx), cut ?? (ctx.RequestAborted.IsCancellationRequested ? "client gone" : null));
        }
    }
}

/// <summary>"source status method host+path" per game request on the console, and per miss one miss-log line
/// (keys only, never values). Telemetry (the "sink" replies of the telemetry host) is kept whole, bodies cut at 64 KB, in
/// telemetry.jsonl: trackPlayerDeath's death_type and trackShoot's organ data are only there. crashHost: the one sink whose requests
/// are not kept there (they are the crash reports, kept per account by <see cref="CrashReports"/>); null: it is kept like the others.</summary>
public sealed class RequestLog(bool console, string? missesPath, string? telemetryPath = null, string? crashHost = null, Store? store = null, string? webHost = null)
{
    readonly Lock gate = new();
    readonly PageBursts bursts = new();

    /// <summary>Every reply as it is written: as the handlers built it, named for the direct host when the request was (coverage and tests read these).</summary>
    public event Action<Req, Reply>? Replied;

    public void Write(Req r, Reply reply, TimeSpan? elapsed = null)
    {
        Replied?.Invoke(r, reply);
        // the start page polls a pending sign-in every 2 s: no console line (the poll that completes, and errors, still get one)
        // successful polls of the launcher and the website were most of the journal (#1895): no line for those either
        var show = console && !IsQuietPoll(r, reply.Status) && !(r.Path.StartsWith("/auth/link/", StringComparison.Ordinal) && reply.Status == 200 && Encoding.UTF8.GetString(reply.Body).Contains("pending"));
        JsonObject? line = null;
        if (reply.Source == "miss" && missesPath != null && !ServerApp.IsLocalOrigin(r.Header("Origin")))  // Swagger UI is not the client
            line = new JsonObject
            {
                ["t"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'+00:00'"),
                ["scheme"] = r.IsHttps ? "https" : "http",
                ["method"] = r.Method,
                ["host"] = r.Host,
                ["path"] = r.Path,
                ["query_keys"] = new JsonArray(Py.ParseQs(r.Query).Keys.Order(StringComparer.Ordinal).Select(k => (JsonNode?)k).ToArray()),
                ["body_keys"] = new JsonArray(Replay.BodyKeys(r.Header("Content-Type") ?? "", r.Body).Select(k => (JsonNode?)k).ToArray()),
                ["bytes"] = r.Body.Length,
                ["content_type"] = r.Header("Content-Type"),
            };
        JsonObject? tele = reply.Source == "sink" && telemetryPath != null && r.Host != crashHost
            ? new JsonObject
            {
                ["ts"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'+00:00'"),
                ["host"] = r.Host,
                ["method"] = r.Method,
                ["path"] = r.Path,
                ["body"] = Encoding.UTF8.GetString(r.Body, 0, Math.Min(r.Body.Length, 64 * 1024)),
            }
            : null;
        if (console)  // #1333: a game that reopens its in-game page many times a second
        {
            List<string>? warnings;
            lock (gate)
                warnings = bursts.Count(r, DateTime.UtcNow);
            foreach (var warning in warnings ?? [])
                Console.Error.WriteLine(warning);
        }
        if (!show && line is null && tele is null)
            return;
        var text = show && r.Path != Replay.CONNECT ? Line(r, reply, PageTail(r, elapsed)) : null;  // a connect's line is written after its reply was sent (ConnectSent); built outside the lock: it reads the database
        lock (gate)
        {
            if (text is not null)
                Console.WriteLine(text);
            if (line != null)  // text mode: OS line ending
                File.AppendAllText(missesPath!, Py.Dumps(line) + Environment.NewLine, new UTF8Encoding(false));
            if (tele != null)
                File.AppendAllText(telemetryPath!, Py.Dumps(tele) + Environment.NewLine, new UTF8Encoding(false));
        }
    }

    bool IsQuietPoll(Req r, int status) => status is 200 or 304 && r.Method is "GET" or "HEAD" && r.Host == webHost
        && r.Path is "/auth/me" or "/account/friends" or "/account/messages" or "/account/events" or "/account/donate" or "/stats/online";

    /// <summary>The one console line of a connect (#1052: the game that cannot read its reply says only "parse failed" and not what it got): the status, the size, the content type, the content encoding and transfer
    /// as the response actually carries them (the reverse proxy in front is not seen here), the time since the request was read (the wait for the database included), the direct host (`via` and its name) when the game used it,
    /// <paramref name="cut"/> when the reply did not get through (a write that threw, or a client that was gone when the write ended: Kestrel then drops the bytes without an error; a cut after the bytes reached the socket stays invisible),
    /// and the shape of the body (<see cref="Shape"/>), never its content. Written after the body was written.</summary>
    public void ConnectSent(Req r, Reply reply, HttpResponse sent, TimeSpan? elapsed, string? cut)
    {
        if (!console)
            return;
        var headers = sent.Headers;
        var transfer = headers.TransferEncoding.Count > 0 ? headers.TransferEncoding.ToString() : sent.ContentLength is { } n ? $"content-length {n}" : "none";
        var tail = $" {reply.Body.Length} bytes, type {sent.ContentType ?? "none"}, encoding {(headers.ContentEncoding.Count > 0 ? headers.ContentEncoding.ToString() : "none")}, transfer {transfer}, {elapsed?.TotalMilliseconds:0} ms";
        var line = Line(r, reply, tail, (cut is null ? "" : ", " + cut) + ", " + Shape(reply.Body));  // the JSON parse of the whole body stays outside the lock
        lock (gate)
            Console.WriteLine(line);
    }

    /// <summary>A connect that threw before it had a reply: the game gets Kestrel's empty 500, a status it ends its start on (16002). Kestrel prints the exception on the same console; this line adds the host, the path and the duration.</summary>
    public void ConnectFailed(Req r, Exception e, TimeSpan? elapsed)
    {
        if (!console)
            return;
        lock (gate)
            Console.WriteLine($"error  500 {r.Method} {r.Host}{r.Path} 0 bytes, no reply, {elapsed?.TotalMilliseconds:0} ms" + (r.DirectHost is { } direct ? " via " + direct : "") + $", {e.GetType().Name}: {State.Printable(e.Message, int.MaxValue, '?')}");
    }

    /// <summary>The longest a console line is (#1613): what is over is cut from the middle of the line, never the account and country that end it.</summary>
    public const int MaxLine = 512;

    /// <summary>A request's console line. The path, never the query or the form as they came: the sign-in's carry one-time codes and states.</summary>
    string Line(Req r, Reply reply, string tail = "", string after = "")
    {
        var text = $"{reply.Source,-6} {reply.Status} {r.Method} {r.Host}{r.Path}" + tail
            + (r.DirectHost is { } direct ? " via " + direct : "") + after + (reply.Note is { } note ? " " + note : "");  // the game that reached the direct host, told apart from the forwarded one; the note: a route's own figure (the event panel's time)
        var who = Who(r);
        return (text.Length + who.Length > MaxLine ? text[..(MaxLine - who.Length)] : text) + who;
    }

    /// <summary>` [account 12, DE]`: the account of the first game token the request carries (`X-Hun-Session`, bearer or `oauth_access_token`) or, when that is none or does not resolve, of the website's session cookie (none: left out) and the country Cloudflare gave; empty when there is neither. Never the address: the console goes to the host's journal and the proxy's logs, which keep lines for their own time, not the 14 days.</summary>
    string Who(Req r)
    {
        var token = r.Tokens().FirstOrDefault();  // the first token only: the cost of a line stays one lookup, or two with the cookie
        var account = store is null ? null : (token is null ? null : store.ResolveToken(token)) ?? SignIn.Session(store, r.Header("Cookie"));
        return account is null && r.Country is null ? "" : " [" + string.Join(", ", new[] { account is null ? null : "account " + account, r.Country }.OfType<string>()) + "]";
    }

    /// <summary>The in-game page's request (`/client`, #1324): the game's `cb` (a new value for every page it opens, so a line can be matched to the page in the player's game log) and the time the server took to build the reply; empty for any other path.
    /// The `cb` is printed only as 1 to 20 digits (the game's own form), anything else as `other`, so a crafted query cannot write into the log.</summary>
    public static string PageTail(Req r, TimeSpan? elapsed) => r.Path != "/client" ? ""
        : (Py.ParseQs(r.Query).TryGetValue("cb", out var cb) ? cb[0] is { Length: <= 20 } v && Py.IsDigit(v) ? " cb " + v : " cb other" : " cb none")
          + (elapsed is { } t ? $", {t.TotalMilliseconds:0} ms" : "");

    /// <summary>What a body looks like, never what it says (the connect reply opens with the account's own data): `empty`, or its first byte (printable ASCII as it is, a backslash, CR, LF and tab as <c>\\ \r \n \t</c>, any other byte as <c>\xNN</c>),
    /// whether the whole body parses as JSON and, for a JSON object, its numeric `err` (the game ends its start with 16002 on an `err` other than 0 and 3).</summary>
    public static string Shape(byte[] body)
    {
        if (body.Length == 0)
            return "empty";
        var first = body[0] switch { (byte)'\\' => @"\\", (byte)'\r' => @"\r", (byte)'\n' => @"\n", (byte)'\t' => @"\t", >= 0x20 and < 0x7F and var b => ((char)b).ToString(), var b => $@"\x{b:x2}" };
        try
        {
            using var json = JsonDocument.Parse(body);
            var err = json.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("err", out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var code) ? $", err {code}" : "";
            return $"first byte {first}, json{err}";
        }
        catch (JsonException)
        {
            return $"first byte {first}, not json";
        }
    }

    /// <summary>A connect or heartbeat of <paramref name="account"/>: the account a page burst from the same address is put to (<see cref="PageBursts"/>).</summary>
    public void Seen(Req r, long account)
    {
        if (console)
            lock (gate)
                bursts.Seen(r.Ip, account, DateTime.UtcNow);
    }

    /// <summary>The logged misses, oldest first; read under the log's lock so a miss being appended can't collide.</summary>
    public string[] Misses()
    {
        lock (gate)
            return missesPath is not null && File.Exists(missesPath) ? File.ReadAllLines(missesPath) : [];
    }
}

/// <summary>The in-game page's documents (`GET /client` with a `cb`: the game's own navigations, #1333) per source and UTC minute. A source with more than <see cref="Limit"/> in one minute gets one warning line for that minute with its count,
/// returned by the first call after the minute ended. The page's request carries no account, so the line names the account whose last connect or heartbeat from the same address came in the hour before its pages
/// (<see cref="Seen"/>, taken when the pages are counted), and a hash of the address, keyed anew at each server start; never the address. A request without an address is not counted.</summary>
public sealed class PageBursts
{
    public const int Limit = 120;  // a normal game opens its page a handful of times a minute
    const int Sources = 10_000;  // ponytail: addresses past this many in a minute (an hour for Seen) are not tracked; a flood of distinct addresses is the firewall's job
    static readonly TimeSpan Remembered = TimeSpan.FromHours(1);
    static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);
    DateTime minute;
    readonly Dictionary<string, (int N, long? Account)> counts = [];
    readonly Dictionary<string, (long Account, DateTime At)> seen = [];

    public static string Hash(string ip) => Convert.ToHexStringLower(HMACSHA256.HashData(Key, Encoding.UTF8.GetBytes(ip)), 0, 8);

    /// <summary>A game request of <paramref name="account"/> from <paramref name="ip"/> (connect, heartbeat). Not thread-safe: the caller locks.</summary>
    public void Seen(string? ip, long account, DateTime now)
    {
        if (ip is null)
            return;
        var source = Hash(ip);
        if (seen.Count < Sources || seen.ContainsKey(source))
            seen[source] = (account, now);
    }

    /// <summary>Counts <paramref name="r"/> when it is an in-game page document; the warning lines of the minute that ended before <paramref name="now"/> (null: none). Not thread-safe: the caller locks.</summary>
    // ponytail: the lines of a minute wait for the next request of any kind; a server with no traffic at all writes them late
    public List<string>? Count(Req r, DateTime now)
    {
        List<string>? lines = null;
        var at = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);
        if (at != minute)
        {
            foreach (var (source, c) in counts)
                if (c.N > Limit)
                    (lines ??= []).Add($"warning: in-game page opened {c.N} times in the minute {minute:yyyy-MM-dd HH:mm} UTC by "
                                       + (c.Account is { } account ? $"account {account} (address {source})" : $"address {source}"));
            counts.Clear();
            foreach (var (source, s) in seen)
                if (s.At <= at - Remembered)
                    seen.Remove(source);
            minute = at;
        }
        if (r.Ip is not null && r.Method == "GET" && r.Path == "/client" && Py.ParseQs(r.Query).ContainsKey("cb"))
        {
            var source = Hash(r.Ip);
            if (counts.TryGetValue(source, out var c) || counts.Count < Sources)
                counts[source] = (c.N + 1, seen.TryGetValue(source, out var s) && s.At > now - Remembered ? s.Account : c.Account);
        }
        return lines;
    }
}
