// What players' requests reach of the anti-cheat service (docs/server.md#anti-cheat-service): `relay`, the lowest-priority route under /auth/, which passes a request's bytes on and the reply's back
// without reading either; `GET /auth/payload/<sha256>`, which serves a file the service sent with a `sync`; and what the service named for them, the prefixes and the admitted paths.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Template;

namespace Resurgence.Server;

/// <summary>On a route of the service that reads the session cookie: whether this request is one for data, which the session guard treats as on every other data route.</summary>
sealed record SeamData(Func<HttpContext, bool> Is);

public sealed partial class Seam
{
    readonly SeamFiles? files;
    readonly string? folder;
    const string PrefixFile = "prefixes.json";

    /// <summary>The path prefixes the service named (kept on disk); null: none stored yet.</summary>
    string[]? prefixes;

    /// <summary>The paths named prefixes, as `sync` last brought them; null: none stored yet.</summary>
    public IReadOnlyList<string>? Prefixes => Volatile.Read(ref prefixes);

    static string[]? LoadPrefixes(string? folder)
    {
        if (folder is null || !File.Exists(Path.Combine(folder, PrefixFile))) return null;
        try { return PrefixesOf(JsonNode.Parse(File.ReadAllBytes(Path.Combine(folder, PrefixFile))) as JsonArray ?? []); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    static string[] PrefixesOf(JsonArray named) =>
        [.. named.Select(Str).OfType<string>().Where(p => IsPath(p) && p.EndsWith('/') && p.Length > "/auth/".Length).Take(SeamLimits.Prefixes)];

    void SetPrefixes(JsonArray named)
    {
        var next = PrefixesOf(named);
        if (prefixes is { } now && now.SequenceEqual(next)) return;
        Volatile.Write(ref prefixes, next);
        if (folder is null) return;
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, PrefixFile), new JsonArray([.. next.Select(p => (JsonNode)p)]).ToJsonString());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log("seam: cannot store the prefixes: " + e.GetType().Name); }
    }

    // ---- admitted paths

    sealed class Admission(string player, double until)
    {
        public string Player { get; } = player;
        public double Until { get; } = until;
        public int Calls;
    }

    readonly Dictionary<string, Admission> admitted = null!;

    /// <summary>The paths a `start` reply admits for this player's launch: at most <see cref="SeamLimits.AdmitPaths"/>, each under /auth/ for at most <see cref="SeamLimits.AdmitSeconds"/>.</summary>
    void Admit(JsonNode? node, string player)
    {
        if (node is not JsonArray named) return;
        var now = state.Clock();
        var taken = 0;
        lock (admitted)
        {
            foreach (var path in admitted.Where(a => a.Value.Until <= now).Select(a => a.Key).ToList())
                admitted.Remove(path);
            foreach (var entry in named.OfType<JsonObject>())
                if (taken < SeamLimits.AdmitPaths && Str(entry["path"]) is { } path && IsPath(path)
                    && entry["seconds"] is JsonValue v && v.TryGetValue<int>(out var seconds) && seconds is > 0 and <= SeamLimits.AdmitSeconds)
                {
                    admitted[path] = new(player, now + seconds);
                    taken++;
                }
        }
    }

    Admission? Admitted(string path)
    {
        lock (admitted)
            return admitted.GetValueOrDefault(path) is { } a && a.Until > state.Clock() ? a : null;
    }

    // ---- the routes

    /// <summary>The two routes, mapped only when <see cref="On"/>.</summary>
    public void Map(WebApplication app, Replay.Game game)
    {
        var group = app.MapGroup("/auth").RequireHost(game.Web, game.Signup, game.GameWeb).WithGroupName("game").WithTags("Anti-cheat service");
        group.MapGet("/payload/{sha256}", AuthApi.Do(game, Payload)).WithMetadata(new SeamData(_ => true)).WithName("AuthPayload").WithSummary("A file the anti-cheat service sent, by its SHA-256, for a signed-in player");
        Func<HttpContext, Task<IResult>> relay = ctx => RelayAsync(ctx, game);
        group.MapMethods("/{**path}", ["GET", "POST"], relay).WithMetadata(new SeamData(Passes)).ExcludeFromDescription();
    }

    /// <summary>The request's path as it was sent, without the query: what a prefix is matched against and what `relay` names.</summary>
    static string PathSent(HttpContext ctx)
    {
        var target = ctx.Features.Get<IHttpRequestFeature>()!.RawTarget;
        var end = target.IndexOfAny(['?', '#']);
        return end < 0 ? target : target[..end];
    }

    /// <summary>Whether a request of the catch-all route is passed to the service: a path under a named prefix that no other route has.</summary>
    bool Passes(HttpContext ctx)
    {
        if (Prefixes is not { } named || Routed(ctx)) return false;
        var path = PathSent(ctx);
        return named.Any(p => path.StartsWith(p, StringComparison.Ordinal));
    }

    /// <summary>The headers of a reply that carries the service's bytes: a browser saves it and runs nothing of it.</summary>
    static List<(string, string)> Sealed() =>
        [("Content-Type", "application/octet-stream"), ("X-Content-Type-Options", "nosniff"), ("Cache-Control", "no-store"), ("Content-Security-Policy", "sandbox"), ("Content-Disposition", "attachment")];

    static Reply Refusal(int status, int retryAfter = 0)
    {
        var headers = Sealed();
        if (retryAfter > 0) headers.Add(("Retry-After", retryAfter.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return new(status, headers, [], "service");
    }

    static Reply Error(int status, string error) =>
        new(status, [("Content-Type", "application/json"), ("Cache-Control", "no-store"), ("X-Content-Type-Options", "nosniff")], Py.DumpBytes(new JsonObject { ["error"] = error }), "service");

    Reply Payload(Req r)
    {
        if (state.Ips.Banned(r.Ip)) return Error(403, "banned");
        if (SignIn.Session(state.Store, r.Header("Cookie")) is null) return Error(401, "signed out");
        return files!.Get(r.Path[(r.Path.LastIndexOf('/') + 1)..]) is { } bytes ? new(200, Sealed(), bytes, "service") : Error(404, "not_found");
    }

    TemplateMatcher[]? routes;

    /// <summary>Whether another route of the server has this path, whatever its method: then it answers as without the relay.</summary>
    bool Routed(HttpContext ctx)
    {
        routes ??= [.. ctx.RequestServices.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.TrimStart('/').StartsWith("auth/", StringComparison.OrdinalIgnoreCase) == true && !e.RoutePattern.Parameters.Any(p => p.IsCatchAll))
            .Select(e => new TemplateMatcher(TemplateParser.Parse(e.RoutePattern.RawText!.TrimStart('/')), []))];
        var path = ctx.Request.Path;
        return routes.Any(m => m.TryMatch(path, []));
    }

    readonly SemaphoreSlim admittedSlots = null!, sharedSlots = null!;
    readonly KeyedGate pathTurns = null!, launchTurns = null!, writeTurns = null!;
    readonly AddressLimit addresses = null!;
    readonly byte[] addressKey = null!;

    /// <summary>How long a relayed request's body may take, and how long a reply may wait for its turn and be written.</summary>
    internal TimeSpan BodyWait = SeamLimits.BodyWait, WriteWait = SeamLimits.WriteWait;

    /// <summary>A GET or POST under /auth/ that no route knows. Under a named prefix (before the first ones are stored: any) it is passed to the service; else it is answered as without this route.</summary>
    async Task<IResult> RelayAsync(HttpContext ctx, Replay.Game game)
    {
        var path = PathSent(ctx);
        if (!Passes(ctx))  // before the first prefixes are stored, a path no other route has is not answered yet; anything else is answered as without this route
            return Prefixes is null && !Routed(ctx) ? Refusal(503, SeamLimits.RetryAfter) : game.Fallback(await Req.ReadAsync(ctx));
        if (state.Ips.Banned(ctx.Items[Req.IpKey] as string))
            return Error(403, "banned");

        // the body first, outside any slot, so a slow sender holds none
        var (body, refused) = await BodyAsync(ctx);
        ctx.Request.Body = new MemoryStream(body ?? [], writable: false);
        var r = await Req.ReadAsync(ctx);
        if (body is null)
            return Refusal(refused);

        var player = SignIn.Session(state.Store, r.Header("Cookie")) is { } account ? PlayerOf(account) : null;
        var from = FromOf(r.Ip);
        var request = Bytes(new JsonObject
        {
            ["method"] = r.Method, ["path"] = path, ["headers"] = HeadersOf(r), ["body"] = Convert.ToBase64String(r.Body), ["player"] = player, ["from"] = from,
        });
        var (reply, relayed) = Admitted(path) is { } admission
            ? await AdmittedAsync(admission, path, request, ctx.RequestAborted)
            : await SharedAsync(from ?? "", request);
        // writing holds no slot: one reply at a time per player
        return relayed ? new InTurn(reply, writeTurns, player ?? from ?? "", WriteWait) : reply;
    }

    string? PlayerOf(long account)
    {
        using var con = state.Store.Open();
        return con.Scalar("SELECT steam_id64 FROM accounts WHERE id = ?", account) is string steam ? refs.Player(steam) : null;
    }

    /// <summary>The client's address as `relay` names it: an IPv6 one by its /64, hashed under a key of this process. Null: unknown.</summary>
    string? FromOf(string? ip)
    {
        if (!IPAddress.TryParse(ip, out var address)) return null;
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6) bytes.AsSpan(8).Clear();
        return Convert.ToHexStringLower(HMACSHA256.HashData(addressKey, bytes).AsSpan(0, 16));
    }

    /// <summary>All `X-Hun-*` headers but the session's, by name; none when there are more names or bytes than a call may carry.</summary>
    internal static JsonObject HeadersOf(Req r)
    {
        var headers = new JsonObject();
        var bytes = 0;
        foreach (var (name, _) in r.Headers)
        {
            if (!name.StartsWith("X-Hun-", StringComparison.OrdinalIgnoreCase) || name.Equals("X-Hun-Session", StringComparison.OrdinalIgnoreCase) || r.Header(name) is not { } value)
                continue;
            bytes += name.Length + value.Length;
            if (headers.Count == SeamLimits.HeaderNames || bytes > SeamLimits.HeaderBytes)
                return [];
            headers[name] = value;
        }
        return headers;
    }

    async Task<(byte[]? Body, int Refused)> BodyAsync(HttpContext ctx)
    {
        if (ctx.Request.ContentLength > SeamLimits.RelayBody) return (null, 413);
        using var cut = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        cut.CancelAfter(BodyWait);
        try
        {
            return await SeamClient.ReadAsync(ctx.Request.Body, SeamLimits.RelayBody, (int?)ctx.Request.ContentLength, cut.Token) is { } body ? (body, 0) : (null, 413);
        }
        catch (OperationCanceledException) { return (null, 408); }
        catch (IOException) { return (null, 408); }
    }

    /// <summary>An admitted path: one call at a time per path and per player of the launch, the others wait; its time runs from when both turns are free. A call that failed or was slow is
    /// reported as missed; a refusal of the server is not. The call runs to its end without the client.</summary>
    async Task<(Reply Reply, bool Relayed)> AdmittedAsync(Admission admission, string path, byte[] request, CancellationToken gone)
    {
        // a place among the path's calls is taken on arrival, so no more requests wait with their bodies than the path takes calls; one that makes no call gives it back
        if (Interlocked.Increment(ref admission.Calls) > SeamLimits.CallsPerPath)
        {
            Interlocked.Decrement(ref admission.Calls);
            return (Refusal(429, SeamLimits.RetryAfter), false);
        }
        var called = false;
        try
        {
            using var ofPath = await pathTurns.EnterAsync(path, Timeout.InfiniteTimeSpan, gone);
            if (ofPath is null) return (Refusal(503), false);  // the client is gone
            using var ofPlayer = await launchTurns.EnterAsync(admission.Player, Timeout.InfiniteTimeSpan, gone);
            if (ofPlayer is null) return (Refusal(503), false);
            var (at, started) = (state.Clock(), Stopwatch.GetTimestamp());
            try
            {
                if (!await admittedSlots.WaitAsync(SeamLimits.RelayWait, gone)) return (Refusal(503, SeamLimits.RetryAfter), false);
            }
            catch (OperationCanceledException) { return (Refusal(503), false); }
            try
            {
                called = true;
                var (reply, failed) = await CallRelayAsync(request, SeamLimits.RelayWait - Stopwatch.GetElapsedTime(started));
                if (failed || state.Clock() - at > SeamLimits.MissedAfter.TotalSeconds)
                    queue.Missed(path);
                return (reply, true);
            }
            finally { admittedSlots.Release(); }
        }
        finally
        {
            if (!called) Interlocked.Decrement(ref admission.Calls);
        }
    }

    /// <summary>Any other path under a prefix: the address's own limit, then one of the shared slots, without waiting.</summary>
    async Task<(Reply Reply, bool Relayed)> SharedAsync(string from, byte[] request)
    {
        Reply Busy(int status, int retryAfter)
        {
            queue.Busy();
            Interlocked.Increment(ref busy);
            return Refusal(status, retryAfter);
        }
        if (!addresses.Enter(from, state.Clock())) return (Busy(429, SeamLimits.AddressRetryAfter), false);
        try
        {
            if (!sharedSlots.Wait(0)) return (Busy(503, SeamLimits.RetryAfter), false);
            try { return ((await CallRelayAsync(request, SeamLimits.RelayWait)).Reply, true); }
            finally { sharedSlots.Release(); }
        }
        finally { addresses.Leave(from); }
    }

    /// <summary>The service's status, `Retry-After` and body; a call without a usable reply is answered 503, never a 4xx.</summary>
    async Task<(Reply Reply, bool Failed)> CallRelayAsync(byte[] request, TimeSpan wait)
    {
        if (Answer("relay", await CallAsync("relay", request, SeamLimits.RelayReply, wait)) is { } answer)
        {
            try
            {
                if (answer["status"] is JsonValue s && s.TryGetValue<int>(out var status) && status is >= 200 and < 300 or >= 400 and < 600
                    && (answer["body"] is null || Str(answer["body"]) is not null))
                {
                    var headers = Sealed();
                    if (answer["retryAfter"] is JsonValue a && a.TryGetValue<int>(out var seconds) && seconds > 0)
                        headers.Add(("Retry-After", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                    var reply = new Reply(status, headers, Str(answer["body"]) is { } body ? Convert.FromBase64String(body) : [], "service");
                    Succeeded("relay");
                    return (reply, false);
                }
            }
            catch (FormatException) { }
            Failed("relay", "bad reply");
        }
        return (Refusal(503, SeamLimits.RetryAfter), true);
    }

    /// <summary>Written after the turn of its key, and cut off <paramref name="wait"/> after it was ready, the wait for the turn included: a slow reader holds only its own turn, and no reply
    /// waits for longer than that.</summary>
    sealed class InTurn(Reply reply, KeyedGate turns, string key, TimeSpan wait) : IResult
    {
        public async Task ExecuteAsync(HttpContext ctx)
        {
            using var cut = new CancellationTokenSource(wait);
            using var abort = cut.Token.Register(ctx.Abort);
            using var turn = await turns.EnterAsync(key, wait, ctx.RequestAborted);
            if (turn is null)
            {
                ctx.Abort();
                return;
            }
            try
            {
                await reply.ExecuteAsync(ctx);
                await ctx.Response.CompleteAsync();
            }
            catch (Exception e) when (e is OperationCanceledException or IOException) { }  // the client is gone or was cut off
        }
    }
}

/// <summary>Per address (unknown ones as one): <see cref="SeamLimits.FromAtOnce"/> calls at once and <see cref="SeamLimits.FromPerMinute"/> a minute.</summary>
sealed class AddressLimit
{
    sealed class Use
    {
        public int AtOnce;
        public readonly Queue<double> Times = new();
    }

    readonly Dictionary<string, Use> uses = [];

    public bool Enter(string from, double now)
    {
        lock (uses)
        {
            if (!uses.TryGetValue(from, out var use))
                uses[from] = use = new();
            while (use.Times.Count > 0 && now - use.Times.Peek() >= 60) use.Times.Dequeue();
            if (use.AtOnce >= SeamLimits.FromAtOnce || use.Times.Count >= SeamLimits.FromPerMinute) return false;
            use.AtOnce++;
            use.Times.Enqueue(now);
            return true;
        }
    }

    public void Leave(string from)
    {
        lock (uses) uses[from].AtOnce--;
    }

    /// <summary>Forgets the addresses with nothing in the last minute.</summary>
    public void Prune(double now)
    {
        lock (uses)
            foreach (var from in uses.Where(u => u.Value.AtOnce == 0 && u.Value.Times.All(t => now - t >= 60)).Select(u => u.Key).ToList())
                uses.Remove(from);
    }
}

/// <summary>The files the service sent: the last <see cref="SeamLimits.HeldFiles"/>, on disk in <c>folder</c> (none: in memory only), each checked against its SHA-256 when loaded. One a launch reply
/// named is not replaced for <see cref="SeamLimits.Named"/>; with no free place a new one is refused.</summary>
sealed class SeamFiles
{
    sealed class Held
    {
        public required string Sha;
        public required byte[] Bytes;
        public double NamedUntil;
    }

    readonly string? folder;
    readonly Func<double> clock;
    readonly Action<string> log;
    /// <summary>Oldest first.</summary>
    readonly List<Held> held = [];

    public SeamFiles(string? folder, Func<double> clock, Action<string> log)
    {
        (this.folder, this.clock, this.log) = (folder, clock, log);
        if (folder is null || !Directory.Exists(folder)) return;
        foreach (var file in new DirectoryInfo(folder).GetFiles("*.bin").OrderByDescending(f => f.LastWriteTimeUtc))
        {
            try
            {
                var sha = Path.GetFileNameWithoutExtension(file.Name);
                var bytes = held.Count < SeamLimits.HeldFiles ? File.ReadAllBytes(file.FullName) : null;
                if (bytes is not null && Sha(bytes) == sha) held.Insert(0, new() { Sha = sha, Bytes = bytes });
                else file.Delete();  // past the last ones kept, or not what its name says
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log("seam: cannot load a file: " + e.GetType().Name); }
        }
    }

    static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    string PathOf(string sha) => Path.Combine(folder!, sha + ".bin");

    public string[] Shas()
    {
        lock (held) return [.. held.Select(h => h.Sha)];
    }

    public byte[]? Get(string sha)
    {
        lock (held) return held.Find(h => h.Sha == sha)?.Bytes;
    }

    /// <summary>A launch reply names this file: it stays for <see cref="SeamLimits.Named"/>. False: it is not held.</summary>
    public bool Name(string sha)
    {
        lock (held)
        {
            if (held.Find(h => h.Sha == sha) is not { } named) return false;
            named.NamedUntil = clock() + SeamLimits.Named.TotalSeconds;
            return true;
        }
    }

    /// <summary>Holds a new file. The disk is written outside the lock, which a launch takes too; only one `sync` at a time offers.</summary>
    public void Offer(byte[] bytes)
    {
        var sha = Sha(bytes);
        lock (held)
            if (held.Any(h => h.Sha == sha) || held.Count >= SeamLimits.HeldFiles && !held.Any(h => h.NamedUntil <= clock())) return;
        string? drop = null;
        try
        {
            if (folder is not null)
            {
                Directory.CreateDirectory(folder);
                var part = PathOf(sha) + ".part";
                File.WriteAllBytes(part, bytes);
                File.Move(part, PathOf(sha), overwrite: true);
            }
            lock (held)
            {
                var replaced = held.Count < SeamLimits.HeldFiles ? null : held.Find(h => h.NamedUntil <= clock());
                if (held.Count >= SeamLimits.HeldFiles && replaced is null)
                    drop = sha;  // every place was named while the file was written
                else
                {
                    if (replaced is not null) held.Remove(replaced);
                    drop = replaced?.Sha;
                    held.Add(new() { Sha = sha, Bytes = bytes });
                }
            }
            if (folder is not null && drop is not null) File.Delete(PathOf(drop));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log("seam: cannot store a file: " + e.GetType().Name); }  // not held: the next sync brings it again
    }
}
