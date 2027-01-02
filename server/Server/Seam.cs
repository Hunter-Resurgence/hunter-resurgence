// The server's side of the anti-cheat service (docs/server.md#anti-cheat-service): `start` at a launch, `sync` in a background loop with the heartbeats' facts, `forget` once an hour, and the status
// line of the server log; `relay` and the held files are in SeamRelay.cs, the `changes` of a `sync` reply in SeamChanges.cs. With `attestation` off, or without an address, there is no client, no queue, no route and no loop. A player never waits
// for the service at a heartbeat, and at a launch at most SeamLimits.StartWait.
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace Resurgence.Server;

/// <summary>What <c>GET /admin/player-ref</c> and <c>admin player-ref</c> answer. Ref: the account's value in the calls (null: an account without a Steam id causes no call); Hunt: the hunt's, when one was asked for.</summary>
public sealed record PlayerRef(string? Ref, long Account, string Handle, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Hunt = null)
{
    /// <summary>The account of exactly one of: its value in the calls, its user id, its handle, or one of its hunts. Null: none. No table holds the values, so for one the accounts are read and compared.</summary>
    public static PlayerRef? Find(Store store, string? hash, long? account, string? handle, long? hunt)
    {
        var refs = new SeamRefs(store.JwtKey);
        using var con = store.Open();
        string? huntRef = null;
        if (hunt is { } id)
        {
            if (con.UncheckedRows($"SELECT account_id, start_ts FROM expeditions WHERE id = {id}").FirstOrDefault() is not { } row)
                return null;
            (account, huntRef) = (Convert.ToInt64(row[0]), refs.Hunt(id, Convert.ToDouble(row[1])));
        }
        const string Select = "SELECT id, handle, steam_id64 FROM accounts";
        var rows = hash is not null ? con.Rows(Select + " WHERE steam_id64 IS NOT NULL")
            : handle is not null ? con.Rows(Select + " WHERE handle = ?", handle)
            : con.Rows(Select + " WHERE id = ?", account);
        foreach (var row in rows)
        {
            var player = row[2] is string steam ? refs.Player(steam) : null;
            if (hash is null || hash == player)
                return new(player, (long)row[0], (string)row[1], huntRef);
        }
        return null;
    }
}

/// <summary>The facts of one heartbeat, gathered around its transaction: the digest and the headers before the body is parsed, the event numbers after, the hunt and the launch inside the
/// transaction. Queued once it committed (<see cref="Seam.Queue"/>). The body itself is never kept.</summary>
public sealed class SeamBeat
{
    internal readonly byte[] Digest;
    internal readonly JsonObject Headers;
    internal readonly List<long?> Events = [];
    internal string? Steam, Launch, Part;
    internal long Created;
    internal (long Id, double Start)? Hunt;

    public SeamBeat(byte[] body, Req from) => (Digest, Headers) = (SHA256.HashData(body), Seam.HeadersOf(from));

    /// <summary>The different event numbers, at most <see cref="SeamLimits.Events"/>; one null more for an event without a whole number, or when there were more.</summary>
    public void Note(JsonArray events)
    {
        var seen = new HashSet<long>();
        var other = false;
        foreach (var node in events)
        {
            if (node is JsonObject e && e["event"] is JsonValue v && v.TryGetValue<long>(out var number))
            {
                if (seen.Contains(number)) continue;
                if (seen.Count < SeamLimits.Events) { seen.Add(number); Events.Add(number); }
                else other = true;
            }
            else other = true;
        }
        if (other) Events.Add(null);
    }

    /// <summary>Read on the heartbeat's connection, inside its transaction.</summary>
    public void Read(Db con, long account, Store.Credential? under)
    {
        if (con.Rows("SELECT steam_id64, created_ts FROM accounts WHERE id = ?", account).FirstOrDefault() is not { } row || row[0] is not string steam) return;
        (Steam, Created) = (steam, Convert.ToInt64(row[1]));
        if (under is { WebSession: false } token && con.Rows("SELECT t.launch, p.part FROM tokens t LEFT JOIN start_parts p ON p.account_id = ?2 AND p.launch = t.launch WHERE t.hash = ?1", token.Hash, account).FirstOrDefault() is { } begun)
            (Launch, Part) = (begun[0] as string, begun[1] as string);
        if (con.Rows("SELECT id, start_ts FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1").FirstOrDefault() is { } hunt)
            Hunt = (Convert.ToInt64(hunt[0]), Convert.ToDouble(hunt[1]));
    }
}

public sealed partial class Seam : IHostedService
{
    readonly State state;
    readonly string? address;
    readonly Action<string> log;
    readonly SeamClient client = null!;  // only when On, as everything below that uses it
    readonly SeamRefs refs = null!;
    readonly SeamQueue queue = null!;
    readonly string boot = null!;
    long calls, failed, busy;
    /// <summary>The call names whose latest call failed: one log line per run of failures.</summary>
    readonly ConcurrentDictionary<string, bool> failing = null!;

    public Seam(State state, JsonObject cfg, HttpClient? http = null, string? folder = null, Action<string>? log = null)
    {
        this.state = state;
        this.log = log ?? Console.WriteLine;
        Mode = (string?)cfg[SeamSettings.Mode] ?? SeamSettings.Off;
        address = (string?)cfg[SeamSettings.Service];
        On = SeamSettings.Calls(cfg) && state.Online;
        state.Store.Filter(On && Mode == SeamSettings.Enforce);  // stored decisions count in `enforce` alone (Withheld.cs)
        if (!On) return;
        client = new(http ?? SeamClient.DefaultHttp(), new Uri(address!), SeamSettings.Secrets((string?)cfg[SeamSettings.SecretFile]), () => state.Clock());
        refs = new(state.Store.JwtKey);
        state.DecisionRefs = refs;
        files = new(folder, () => state.Clock(), this.log);
        prefixes = LoadPrefixes(folder);
        this.folder = folder;
        queue = new();
        boot = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        failing = new();
        (startTurns, syncTurn, stopping) = (new(), new(1), new());
        (admitted, admittedSlots, sharedSlots) = (new(), new(SeamLimits.AdmittedSlots), new(SeamLimits.SharedSlots));
        (pathTurns, launchTurns, writeTurns, addresses) = (new(), new(), new(), new());
        addressKey = RandomNumberGenerator.GetBytes(32);
        ReadSolo();
    }

    /// <summary>The configured mode.</summary>
    public string Mode { get; }

    /// <summary>Whether the service is called: a mode other than off, an address and an online server.</summary>
    public bool On { get; }

    /// <summary>The status line, written at the start and once an hour; the counts are those since the line before.</summary>
    public void Report() => log($"seam: configured {Mode}, effective {(On ? Mode : SeamSettings.Off)}, address {(address is null ? "unset" : "set")}, client {(On ? "yes" : "none")}, "
                                + $"calls {Interlocked.Exchange(ref calls, 0)}, failed {Interlocked.Exchange(ref failed, 0)}, busy {Interlocked.Exchange(ref busy, 0)}");

    /// <summary>Once an hour (the server's purge loop): the status line, then `forget`.</summary>
    public async Task HourlyAsync()
    {
        Report();
        if (!On) return;
        addresses.Prune(state.Clock());
        try { await ForgetAsync(); }
        catch (Exception e) { Threw("forget", e); }  // whatever it is: the purge loop goes on, and the next hour tries again
    }

    // ---- the calls

    async Task<SeamSent> CallAsync(string name, byte[] body, int cap, TimeSpan wait)
    {
        Interlocked.Increment(ref calls);
        var sent = await client.PostAsync("/v1/" + name, body, cap, wait);
        if (sent.Failure is { } why) Failed(name, why);
        return sent;
    }

    void Failed(string name, string why)
    {
        Interlocked.Increment(ref failed);
        if (failing.TryAdd(name, true)) log($"seam: {name} failed: {why}");
    }

    void Succeeded(string name) => failing.TryRemove(name, out _);

    /// <summary>A call's work ended in an exception nothing expects: a failed call, reported.</summary>
    void Threw(string name, Exception e)
    {
        Failed(name, e.GetType().Name);
        ErrorReports.Capture(e, "seam " + name);
    }

    /// <summary>The reply's object; a failed call gives null, and so does a reply that is no JSON object or holds a name or a string that is no text. The caller says
    /// <see cref="Succeeded"/> once it could use the reply.</summary>
    JsonObject? Answer(string name, SeamSent sent)
    {
        if (sent.Body is null) return null;
        try
        {
            if (Readable(sent.Body) && JsonNode.Parse(sent.Body, documentOptions: new() { AllowDuplicateProperties = false }) is JsonObject reply)
                return reply;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { }
        Failed(name, "bad reply");
        return null;
    }

    /// <summary>Whether every name and string of the JSON is text. The parser takes bytes that are no UTF-8 and lone surrogates, and throws only when one is read.</summary>
    static bool Readable(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json);
        while (reader.Read())
        {
            if (reader.TokenType is not (JsonTokenType.String or JsonTokenType.PropertyName)) continue;
            if (reader.ValueIsEscaped) _ = reader.GetString();  // throws on a lone surrogate
            else if (!Utf8.IsValid(reader.ValueSpan)) return false;
        }
        return true;
    }

    static byte[] Bytes(JsonObject body) => Encoding.UTF8.GetBytes(body.ToJsonString());

    static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>A path as a call names it: printable, without a query.</summary>
    static bool IsPath(string path) => path.Length <= SeamLimits.PathLength && path.StartsWith("/auth/", StringComparison.Ordinal) && path.All(c => c is > ' ' and <= '~' and not '?' and not '#');

    // ---- start

    readonly KeyedGate startTurns = null!;
    int startFailures;
    double pausedUntil;

    /// <summary>Tells the service of a launch whose reply is built and returns the fields it adds to that reply, or null. It never fails the launch. A player's calls run one after the other; the
    /// caller's hang-up does not cancel them.</summary>
    public async Task<JsonObject?> StartAsync(long account, string? launch, string kind, string? launcher)
    {
        try { return await TellStartAsync(account, launch, kind, launcher); }
        catch (Exception e)
        {
            Threw("start", e);
            StartFailed();
            return null;
        }
    }

    void StartFailed()
    {
        if (Interlocked.Increment(ref startFailures) >= SeamLimits.StartFailures)
            pausedUntil = state.Clock() + SeamLimits.StartPause.TotalSeconds;
    }

    async Task<JsonObject?> TellStartAsync(long account, string? launch, string kind, string? launcher)
    {
        string player, life;
        using (var con = state.Store.Open())
        {
            if (con.Rows("SELECT steam_id64, created_ts FROM accounts WHERE id = ?", account).FirstOrDefault() is not { } row || row[0] is not string steam)
                return null;
            (player, life) = (refs.Player(steam), refs.Life(Convert.ToInt64(row[1])));
        }
        var started = Stopwatch.GetTimestamp();
        using var turn = await startTurns.EnterAsync(player, SeamLimits.StartWait, CancellationToken.None);
        if (turn is null || state.Clock() < pausedUntil)
            return null;
        var run = launch is null ? null : refs.Run(launch);
        var body = new JsonObject
        {
            ["run"] = run, ["player"] = player, ["life"] = life, ["key"] = refs.Fingerprint, ["boot"] = boot, ["at"] = NowMs(), ["kind"] = kind, ["launcher"] = launcher, ["mode"] = Mode,
            ["have"] = new JsonArray([.. files!.Shas().Select(s => (JsonNode)s)]),
        };
        if (Answer("start", await CallAsync("start", Bytes(body), SeamLimits.StartReply, SeamLimits.StartWait - Stopwatch.GetElapsedTime(started))) is not { } reply)
        {
            StartFailed();
            return null;
        }
        Admit(reply["admit"], player);
        var extra = Extra(reply["extra"]);
        if (extra is not null && run is not null)
            queue.Sent(run);
        startFailures = 0;
        Succeeded("start");
        return extra;
    }

    long NowMs() => (long)(state.Clock() * 1000);

    /// <summary>The launch reply's extra fields, written anew from the values that pass the launcher's own checks; anything else, another name, or a file the server does not hold drops them all.</summary>
    JsonObject? Extra(JsonNode? node)
    {
        if (node is not JsonObject { Count: 3 } extra || extra["payload"] is not JsonObject { Count: 2 } payload
            || Str(extra["seed"]) is not { Length: 32 } seed || !seed.All(char.IsAsciiHexDigit)
            || Str(extra["launchId"]) is not { Length: > 0 and <= 63 } id || !id.All(c => c is >= ' ' and <= '~')
            || Str(payload["sha256"]) is not { Length: 64 } sha || !sha.All(char.IsAsciiHexDigitLower)
            || payload["version"] is not JsonValue v || !v.TryGetValue<int>(out var version) || version < 0
            || !files!.Name(sha))
            return null;
        return new JsonObject { ["seed"] = seed, ["launchId"] = id, ["payload"] = new JsonObject { ["version"] = version, ["sha256"] = sha } };
    }

    // ---- sync

    readonly SemaphoreSlim syncTurn = null!;
    readonly CancellationTokenSource stopping = null!;
    int syncLimit = SeamLimits.BatchEntries, syncFailures;

    /// <summary>A player's entries in the queue: twice the heartbeats a minute that `write_limits` lets through.</summary>
    int PerPlayer => 2 * (state.WriteLimits["heartbeat"]!["minute"]!.GetValue<int>() is > 0 and var minute ? minute : SeamLimits.Minute);

    /// <summary>Entries waiting for a `sync`.</summary>
    public int Queued => queue?.Count ?? 0;

    /// <summary>A heartbeat's facts, after its transaction committed. An account without a Steam id causes no call.</summary>
    public void Queue(SeamBeat beat)
    {
        if (beat.Steam is null) return;
        var (player, life) = (refs.Player(beat.Steam), refs.Life(beat.Created));
        var run = beat.Launch is null ? null : refs.Run(beat.Launch);
        var hunt = beat.Hunt is var (id, start) ? refs.Hunt(id, start) : null;
        queue.Add(player, life, run, hunt, beat.Events.Count == 0, NowMs(), at =>
        {
            var entry = new JsonObject
            {
                ["run"] = run, ["player"] = player, ["life"] = life, ["hunt"] = hunt, ["mode"] = Mode, ["at"] = at, ["headers"] = beat.Headers, ["digest"] = Convert.ToHexStringLower(beat.Digest),
                ["events"] = new JsonArray([.. beat.Events.Select(e => (JsonNode?)e)]),
            };
            if (beat.Part is { } part) entry["part"] = part;  // left out while the start has not said
            return Bytes(entry);
        }, PerPlayer);
    }

    /// <summary>One `sync` call, at most <paramref name="wait"/> with the turn: true when it succeeded and the next follows 100 ms later, because more entries wait or because more changes do and this page wrote
    /// nothing. A failed one keeps what it held; changes that could not be stored are asked for again, with the cursor as before.</summary>
    public async Task<bool> SyncAsync(TimeSpan? wait = null)
    {
        var limit = wait ?? SeamLimits.SyncWait;
        var started = Stopwatch.GetTimestamp();
        if (!await syncTurn.WaitAsync(limit))
            return false;
        try
        {
            var batch = queue.Take(syncLimit);
            SeamSent? sent = null;
            try
            {
                SeamSent answered = await CallAsync("sync", SyncBody(batch), SeamLimits.SyncReply, limit - Stopwatch.GetElapsedTime(started));
                sent = answered;
                if (Answer("sync", answered) is { } reply && Apply(reply))
                {
                    (syncFailures, syncLimit) = (0, SeamLimits.BatchEntries);
                    try
                    {
                        var again = TakeChanges(reply);
                        Succeeded("sync");
                        return again || batch.More;
                    }
                    catch (Exception e)  // the entries arrived, so they are not sent again
                    {
                        Threw("sync", e);
                        return false;
                    }
                }
            }
            catch (Exception e) { Threw("sync", e); }  // the batch goes back below, as for any failed call
            // a call that was answered wrongly may have choked on an entry: fewer are sent after some such failures in a row, and one that fails alone leaves the queue
            var drop = false;
            if (sent is not { Unreached: true } && batch.Entries.Count > 0)
            {
                syncFailures++;
                if (batch.Entries.Count == 1 && syncLimit == 1)
                    drop = true;
                else if (syncFailures % SeamLimits.SyncFailures == 0)
                    syncLimit = Math.Max(1, batch.Entries.Count / 2);
            }
            if (drop) queue.Lose(batch.Entries[0]);
            queue.Restore(batch, PerPlayer, without: drop);
            return false;
        }
        finally { syncTurn.Release(); }
    }

    byte[] SyncBody(SeamBatch batch)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            void Strings(string name, IEnumerable<string> values)
            {
                json.WriteStartArray(name);
                foreach (var value in values) json.WriteStringValue(value);
                json.WriteEndArray();
            }
            json.WriteStartObject();
            json.WriteString("boot", boot);
            json.WriteNumber("now", NowMs());
            json.WriteString("key", refs.Fingerprint);
            json.WriteString("mode", Mode);
            json.WritePropertyName("cursor");
            if (cursor is null) json.WriteNullValue();
            else cursor.WriteTo(json);
            Strings("have", files!.Shas());
            json.WriteStartArray("beats");
            foreach (var entry in batch.Entries) json.WriteRawValue(entry.Json, skipInputValidation: true);
            json.WriteEndArray();
            json.WriteStartArray("lost");
            foreach (var (of, beats, withEvents) in batch.Lost)
            {
                json.WriteStartObject();
                json.WriteString("run", of.Run);
                json.WriteString("player", of.Player);
                json.WriteString("life", of.Life);
                json.WriteString("hunt", of.Hunt);
                json.WriteNumber("beats", beats);
                json.WriteNumber("withEvents", withEvents);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            Strings("sent", batch.Sent);
            Strings("missed", batch.Missed);
            json.WriteNumber("busy", batch.Busy);
            json.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>The reply's prefixes and file. More changes than a call may bring, or a field of the wrong kind, make it a failed call of which nothing is used.</summary>
    bool Apply(JsonObject reply)
    {
        var (changes, prefixes, file) = (reply["changes"], reply["prefixes"], reply["file"]);
        if (changes is JsonArray { Count: > SeamLimits.Changes })
        {
            Failed("sync", "too many changes");
            return false;
        }
        byte[]? bytes = null;
        try
        {
            if (changes is not (null or JsonArray) || prefixes is not (null or JsonArray)
                || file is not null && (file is not JsonObject o || Str(o["body"]) is not { } body || (bytes = Convert.FromBase64String(body)) is null))
            {
                Failed("sync", "bad reply");
                return false;
            }
        }
        catch (FormatException)
        {
            Failed("sync", "bad reply");
            return false;
        }
        if (prefixes is JsonArray named)
            SetPrefixes(named);
        if (bytes is not null)
            files!.Offer(bytes);
        return true;
    }

    async Task LoopAsync()
    {
        var last = long.MinValue / 2;
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                if (queue.Waiting || morePages || Environment.TickCount64 - last >= SeamLimits.SyncIdle.TotalMilliseconds)
                {
                    try { while (await SyncAsync() && !stopping.IsCancellationRequested) await Task.Delay(SeamLimits.PageGap, stopping.Token); }
                    catch (Exception e) when (e is not OperationCanceledException || !stopping.IsCancellationRequested)  // logged, and tried again at the next turn; a stop ends the loop
                    {
                        log("seam: sync failed: " + e.GetType().Name);
                        ErrorReports.Capture(e, "seam sync");
                    }
                    last = Environment.TickCount64;
                }
                await Task.Delay(SeamLimits.SyncSoon, stopping.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    Task IHostedService.StartAsync(CancellationToken ct)
    {
        Report();
        if (On) loop = Task.Run(LoopAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>The background loop's task, once started.</summary>
    Task loop = Task.CompletedTask;

    /// <summary>After the server stopped serving: one last `sync`, once the loop's call in flight has ended, so it has its whole time.</summary>
    async Task IHostedService.StopAsync(CancellationToken ct)
    {
        if (!On) return;
        await stopping.CancelAsync();
        await loop;
        await SyncAsync(SeamLimits.StopWait);
    }

    // ---- forget

    /// <summary>Asks the service which accounts it holds and tells it which of them no account has any more. A renumbered account keeps its Steam id and creation time, so it is not named.</summary>
    public async Task ForgetAsync()
    {
        var key = refs.Fingerprint;
        if (Answer("forget", await CallAsync("forget", Bytes(new JsonObject { ["key"] = key }), SeamLimits.ForgetReply, SeamLimits.ForgetWait)) is not { } reply)
            return;
        if (reply["list"] is not JsonValue l || !l.TryGetValue<long>(out var list) || reply["players"] is not JsonArray players)
        {
            Failed("forget", "bad reply");
            return;
        }
        HashSet<(string, string)> accounts;
        using (var con = state.Store.Open())
            accounts = [.. con.Rows("SELECT steam_id64, created_ts FROM accounts WHERE steam_id64 IS NOT NULL").Select(r => (refs.Player((string)r[0]), refs.Life(Convert.ToInt64(r[1]))))];
        // an entry that is no pair of strings names no account: it is left alone
        var gone = new JsonArray([.. players.OfType<JsonObject>().Select(p => (Player: Str(p["player"]), Life: Str(p["life"])))
            .Where(p => p is { Player: not null, Life: not null } && !accounts.Contains((p.Player, p.Life)))
            .Select(p => (JsonNode)new JsonObject { ["player"] = p.Player, ["life"] = p.Life })]);
        if ((await CallAsync("forget", Bytes(new JsonObject { ["key"] = key, ["list"] = list, ["gone"] = gone }), SeamLimits.ForgetReply, SeamLimits.ForgetWait)).Failure is null)
            Succeeded("forget");
    }
}

/// <summary>One turn at a time per key; a key nobody waits for is dropped.</summary>
sealed class KeyedGate
{
    sealed class Turn
    {
        public readonly SemaphoreSlim One = new(1);
        public int Users;
    }

    readonly Dictionary<string, Turn> turns = [];

    /// <summary>The turn of <paramref name="key"/>, disposed to leave it; null when it did not come within <paramref name="wait"/> or <paramref name="ct"/> was cancelled.</summary>
    public async Task<IDisposable?> EnterAsync(string key, TimeSpan wait, CancellationToken ct)
    {
        Turn? turn;
        lock (turns)
        {
            if (!turns.TryGetValue(key, out turn))
                turns[key] = turn = new();
            turn.Users++;
        }
        try
        {
            if (await turn.One.WaitAsync(wait, ct))
                return new Held(this, key, turn);
        }
        catch (OperationCanceledException) { }
        Leave(key, turn);
        return null;
    }

    void Leave(string key, Turn turn)
    {
        lock (turns)
            if (--turn.Users == 0)
                turns.Remove(key);
    }

    sealed class Held(KeyedGate gate, string key, Turn turn) : IDisposable
    {
        public void Dispose()
        {
            turn.One.Release();
            gate.Leave(key, turn);
        }
    }
}
