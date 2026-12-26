// The calls to the anti-cheat service, a separate program the operator runs beside the server (docs/server.md#anti-cheat-service): every limit and time of the calls, the three settings, the signed
// client, and the keyed values a call carries in place of a player, a launch or a hunt. The server passes bytes and a few facts and reads none of the bytes.
// Contract with the service: bytes are base64, and reply fields this server does not know are ignored, so probably the service may add fields first.
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

/// <summary>Every limit and time of the calls to the service and of what they serve.</summary>
public static class SeamLimits
{
    public static readonly TimeSpan StartWait = TimeSpan.FromSeconds(2), SyncWait = TimeSpan.FromSeconds(5), RelayWait = TimeSpan.FromSeconds(5), ForgetWait = TimeSpan.FromSeconds(10);
    /// <summary>After <see cref="StartFailures"/> failed `start` calls in a row, no `start` call for <see cref="StartPause"/>.</summary>
    public const int StartFailures = 3;
    public static readonly TimeSpan StartPause = TimeSpan.FromSeconds(10);
    /// <summary>The next `sync`: after <see cref="SyncSoon"/> while anything waits, else after <see cref="SyncIdle"/>; at an orderly stop one last one of at most <see cref="StopWait"/>. A `sync` that follows at once waits <see cref="PageGap"/>.</summary>
    public static readonly TimeSpan SyncSoon = TimeSpan.FromSeconds(2), SyncIdle = TimeSpan.FromSeconds(15), StopWait = TimeSpan.FromSeconds(5),
                                    PageGap = TimeSpan.FromMilliseconds(100);
    public const int StartReply = 8 << 10, RelayReply = 8 << 20, SyncReply = 12 << 20, ForgetReply = 4 << 20;

    /// <summary>The headers a call may carry: at most this many names and bytes (names and values), else none.</summary>
    public const int HeaderNames = 8, HeaderBytes = 4 << 10;
    /// <summary>The different event numbers of one heartbeat that are sent.</summary>
    public const int Events = 64;
    /// <summary>The queue: a player's entries are twice `write_limits.heartbeat.minute` (with that cap off: twice <see cref="Minute"/>), all entries together at most <see cref="QueueBytes"/>.</summary>
    public const int Minute = 300;
    public const long QueueBytes = 64 << 20;
    public const int BatchEntries = 500, BatchBytes = 8 << 20;
    /// <summary>After this many failed `sync` calls in a row the number of entries sent is halved.</summary>
    public const int SyncFailures = 3;
    /// <summary>The most entries of `lost`, `sent` and `missed` that wait for a `sync`; past it the oldest goes.</summary>
    public const int Notes = 10_000;
    public const int Changes = 50;
    public const int Prefixes = 64, PathLength = 200;

    /// <summary>The held files: this many stay; one that a launch reply named is not replaced for <see cref="Named"/>.</summary>
    public const int HeldFiles = 4;
    public static readonly TimeSpan Named = TimeSpan.FromMinutes(10);

    public const int AdmitPaths = 4, AdmitSeconds = 600;

    /// <summary>`relay`: the body's cap and the time to send it.</summary>
    public const int RelayBody = 64 << 10;
    public static readonly TimeSpan BodyWait = TimeSpan.FromSeconds(10), WriteWait = TimeSpan.FromSeconds(20);
    public const int AdmittedSlots = 32, CallsPerPath = 8, SharedSlots = 8, FromAtOnce = 2, FromPerMinute = 30;
    /// <summary>An admitted path's call that took longer than this is reported as missed.</summary>
    public static readonly TimeSpan MissedAfter = TimeSpan.FromSeconds(2.5);
    /// <summary>`Retry-After` of a request the server could not answer, and of an address past its limit.</summary>
    public const int RetryAfter = 5, AddressRetryAfter = 60;

    public const int SecretBytes = 32;
}

/// <summary>The settings `attestation`, `attestation_service`, `attestation_service_secret_file` and `attestation_keep_days`: their values take effect at the start only. <see cref="Parse"/> still runs, secret file included, at every reload of
/// the settings, so while `attestation` is on with an address a missing, unreadable or short secret file blocks every other settings edit too (the log names the key) and the next start fails.</summary>
public static class SeamSettings
{
    public const string Mode = "attestation", Service = "attestation_service", SecretFile = "attestation_service_secret_file";
    public const string Off = "off", Observe = "observe", Enforce = "enforce";

    /// <summary>Checks these keys of <paramref name="root"/> and puts them in <paramref name="cfg"/> (the file's path made absolute); InvalidDataException says what is wrong.</summary>
    public static void Parse(JsonObject root, JsonObject cfg, string baseDir)
    {
        var mode = root[Mode] switch
        {
            null => Off,
            JsonValue v when v.TryGetValue<string>(out var s) && s is Off or Observe or Enforce => s,
            _ => throw new InvalidDataException($"{Mode}: off, observe or enforce"),
        };
        var address = root[Service] switch
        {
            null => null,
            JsonValue v when v.TryGetValue<string>(out var s) && Address(s) => s,
            _ => throw new InvalidDataException($"{Service}: the service's base address, https (http only to this machine, a local network or a one-word name), without path, query or user"),
        };
        var file = root[SecretFile] switch
        {
            null => null,
            JsonValue v when v.TryGetValue<string>(out var s) && s.Length > 0 => Path.GetFullPath(s, baseDir),
            _ => throw new InvalidDataException($"{SecretFile}: a file's path"),
        };
        if (mode != Off && address is not null)
            Secrets(file);
        cfg[Mode] = mode;
        cfg[Service] = address;
        cfg[SecretFile] = file;
        cfg[Keep] = root[Keep] switch
        {
            null => DefaultKeepDays,
            JsonValue v when v.TryGetValue<int>(out var days) && days >= Decisions.HashDays && days <= 3650 => days,
            _ => throw new InvalidDataException($"{Keep}: a whole number of days from {Decisions.HashDays} to 3650"),
        };
    }

    /// <summary>`attestation_keep_days`: how long after an account's deletion the decisions still name it (Decisions.Purge).</summary>
    public const string Keep = "attestation_keep_days";
    public const int DefaultKeepDays = 180;

    public static int KeepDays(JsonObject cfg) => (int?)cfg[Keep] ?? DefaultKeepDays;

    /// <summary>Whether the settings turn the service on: a mode other than off and an address.</summary>
    public static bool Calls(JsonObject cfg) => ((string?)cfg[Mode] ?? Off) != Off && (string?)cfg[Service] is not null;

    static bool Address(string text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps || u.Host.Length == 0
            || u.AbsolutePath != "/" || u.Query.Length > 0 || u.Fragment.Length > 0 || text.Contains('@'))
            return false;
        return u.Scheme == Uri.UriSchemeHttps || u.IsLoopback
               || (IPAddress.TryParse(u.DnsSafeHost, out var ip) ? !Places.Public(ip) : !u.Host.Contains('.'));
    }

    /// <summary>The keys of the file's one or two lines (current, previous), each base64 of at least <see cref="SeamLimits.SecretBytes"/> bytes: the server signs with the first and takes a reply
    /// signed with either, so the two sides need not change their secret at the same moment.</summary>
    public static byte[][] Secrets(string? file)
    {
        if (file is null)
            throw new InvalidDataException($"{SecretFile}: missing");
        string[] lines;
        try { lines = [.. File.ReadAllLines(file).Select(l => l.Trim()).Where(l => l.Length > 0)]; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new InvalidDataException($"{SecretFile}: cannot be read ({e.GetType().Name})"); }
        var keys = new List<byte[]>();
        var buffer = new byte[1024];
        foreach (var line in lines)
            keys.Add(Convert.TryFromBase64String(line, buffer, out var length) && length >= SeamLimits.SecretBytes ? buffer[..length]
                     : throw new InvalidDataException($"{SecretFile}: each line is base64 of at least {SeamLimits.SecretBytes} random bytes"));
        return keys.Count is 1 or 2 ? [.. keys] : throw new InvalidDataException($"{SecretFile}: one or two lines");
    }
}

/// <summary>What a call carries instead of a Steam id, a launch id or a hunt: HMAC-SHA256 values under a key made from the server's key (`state.db.jwtkey`), so only this server can tell them.</summary>
public sealed class SeamRefs(byte[] serverKey)
{
    readonly byte[] key = HMACSHA256.HashData(serverKey, "service"u8);

    /// <summary>Eight hex digits that tell two keys apart.</summary>
    public string Fingerprint => Of("key", "", 4);

    public string Player(string steamId) => Of("player", steamId, 16);

    public string Run(string launch) => Of("run", launch, 16);

    /// <summary>A hunt's value is its id and its start: the database may give a deleted latest hunt's id again.</summary>
    public string Hunt(long id, double start) => Of("hunt", string.Create(CultureInfo.InvariantCulture, $"{id}:{start:R}"), 16);

    /// <summary>The account's creation time: it tells a deleted account from a later one of the same Steam id.</summary>
    public string Life(long created) => Of("life", created.ToString(CultureInfo.InvariantCulture), 4);

    string Of(string label, string value, int bytes) => Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{label}:{value}")).AsSpan(0, bytes));
}

/// <summary>One call's outcome: the reply's body, or why the call failed. Unreached: no connection was made or the time ran out, so nothing about what was sent made it fail.</summary>
public readonly record struct SeamSent(byte[]? Body, string? Failure, bool Unreached = false);

/// <summary>The signed `POST` calls to the service's `/v1/` paths. The secret never travels: a request carries its time, a nonce and a signature, and a reply without the right signature is a failed call.</summary>
public sealed class SeamClient(HttpClient http, Uri address, byte[][] secrets, Func<double> clock)
{
    public const string TimeHeader = "X-Seam-Time", NonceHeader = "X-Seam-Nonce", SignatureHeader = "X-Seam-Signature";

    /// <summary>No redirect (the admin API trusts a request from this machine), no proxy, no cookies, no decompression; each call has its own time.</summary>
    public static HttpClient DefaultHttp() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None, PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    public static string Sign(byte[] secret, string text) => Convert.ToHexStringLower(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(text)));

    static string Hash(byte[] body) => Convert.ToHexStringLower(SHA256.HashData(body));

    public async Task<SeamSent> PostAsync(string path, byte[] body, int cap, TimeSpan wait)
    {
        if (wait <= TimeSpan.Zero)
            return new(null, "timeout", Unreached: true);
        using var cut = new CancellationTokenSource(wait);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, path)) { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new("application/json");
            var time = ((long)clock()).ToString(CultureInfo.InvariantCulture);
            var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var signature = Sign(secrets[0], $"POST\n{path}\n{time}\n{nonce}\n{Hash(body)}");
            request.Headers.Add(TimeHeader, time);
            request.Headers.Add(NonceHeader, nonce);
            request.Headers.Add(SignatureHeader, signature);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cut.Token);
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
                return new(null, $"status {status}");
            if (response.Content.Headers.ContentLength > cap)
                return new(null, "too large");
            using var reply = await response.Content.ReadAsStreamAsync(cut.Token);
            if (await ReadAsync(reply, cap, (int?)response.Content.Headers.ContentLength, cut.Token) is not { } bytes)
                return new(null, "too large");
            var text = $"{signature}\n{status}\n{Hash(bytes)}";
            var got = response.Headers.TryGetValues(SignatureHeader, out var values) ? Encoding.ASCII.GetBytes(values.First()) : [];
            foreach (var secret in secrets)
                if (CryptographicOperations.FixedTimeEquals(got, Encoding.ASCII.GetBytes(Sign(secret, text))))
                    return new(bytes, null);
            return new(null, "wrong signature");
        }
        catch (OperationCanceledException) { return new(null, "timeout", Unreached: true); }
        catch (HttpRequestException e)
        {
            return new(null, "transport error", e.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError);
        }
        catch (IOException) { return new(null, "transport error"); }
    }

    /// <summary>The whole of <paramref name="from"/>, or null when it holds more than <paramref name="cap"/> bytes.</summary>
    internal static async Task<byte[]?> ReadAsync(Stream from, int cap, int? length, CancellationToken ct)
    {
        var all = new MemoryStream(Math.Min(length ?? 0, cap));
        var chunk = new byte[Math.Min(cap + 1, 16 << 10)];
        int read;
        while ((read = await from.ReadAsync(chunk, ct)) > 0)
        {
            if (all.Length + read > cap)
                return null;
            all.Write(chunk, 0, read);
        }
        return all.ToArray();
    }
}
