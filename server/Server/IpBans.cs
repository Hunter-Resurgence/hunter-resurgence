// The addresses the players used (one row per account and address) and the bans of addresses and ranges, mirrored as Cloudflare IP Access Rules (docs/server.md#network-logs).
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace Resurgence.Server;

/// <summary>Addresses as the server keeps them (IPv4-mapped IPv6 as IPv4) and the ranges an operator bans.</summary>
public static class IpRange
{
    /// <summary>The address in <paramref name="text"/>, an IPv4-mapped one as IPv4; null when it is not an address (an IPv4 address has four parts).</summary>
    public static IPAddress? Address(string? text)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text) || !IPAddress.TryParse(text, out var ip) || ip.AddressFamily == AddressFamily.InterNetwork && text.Count(c => c == '.') != 3) return null;
        return ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
    }

    /// <summary>The range an operator means by `ip` or `ip/prefix`: a single IPv4 address is that address, a single IPv6 address is its /64 (a home connection's addresses change inside it), a range is exactly that
    /// range (host bits cleared). Null: not an address or a range.</summary>
    public static IPNetwork? Parse(string? text)
    {
        text = text?.Trim() ?? "";
        var slash = text.IndexOf('/');
        if (Address(slash < 0 ? text : text[..slash]) is not { } ip) return null;
        var v4 = ip.AddressFamily == AddressFamily.InterNetwork;
        if (slash < 0) return Of(ip, v4 ? 32 : 64);
        return int.TryParse(text[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var prefix) && prefix <= (v4 ? 32 : 128) ? Of(ip, prefix) : null;
    }

    static IPNetwork Of(IPAddress ip, int prefix)
    {
        var bytes = ip.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] &= (byte)(prefix >= (i + 1) * 8 ? 255 : prefix <= i * 8 ? 0 : 255 << (8 - (prefix - i * 8)));
        return new IPNetwork(new IPAddress(bytes), prefix);
    }

    static readonly IPNetwork[] NotPublic = [.. new[]
    {
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12", "192.168.0.0/16", "224.0.0.0/3",
        "::/128", "::1/128", "fc00::/7", "fe80::/10", "fec0::/10", "ff00::/8",
    }.Select(IPNetwork.Parse)];

    // Cloudflare's own addresses, from https://www.cloudflare.com/ips-v4 and https://www.cloudflare.com/ips-v6 (read 2026-12-13; Cloudflare changes them rarely): a ban that holds one would block its edge, the front of the whole site
    internal static readonly IPNetwork[] CloudflareEdge = [.. new[]
    {
        "173.245.48.0/20", "103.21.244.0/22", "103.22.200.0/22", "103.31.4.0/22", "141.101.64.0/18", "108.162.192.0/18", "190.93.240.0/20", "188.114.96.0/20",
        "197.234.240.0/22", "198.41.128.0/17", "162.158.0.0/15", "104.16.0.0/13", "104.24.0.0/14", "172.64.0.0/13", "131.0.72.0/22",
        "2400:cb00::/32", "2606:4700::/32", "2803:f800::/32", "2405:b500::/32", "2405:8100::/32", "2a06:98c0::/29", "2c0f:f248::/32",
    }.Select(IPNetwork.Parse)];

    static bool Overlap(IPNetwork a, IPNetwork b) => a.Contains(b.BaseAddress) || b.Contains(a.BaseAddress);  // ranges are nested or apart

    /// <summary>Why <paramref name="range"/> must not be banned, null when it may be: it is wider than an IPv4 /16 or an IPv6 /32 (a typo, and the widest Cloudflare takes), it holds a private, loopback, link-local, shared (CGNAT) or multicast address,
    /// one of Cloudflare's own addresses, or one of the trusted proxies (a ban would lock the server's own front out).</summary>
    public static string? Refusal(IPNetwork range, IReadOnlyList<IPNetwork> proxies) =>
        range.PrefixLength < (range.BaseAddress.AddressFamily == AddressFamily.InterNetwork ? 16 : 32) ? "is wider than an IPv4 /16 or an IPv6 /32"
        : NotPublic.Any(n => Overlap(range, n)) ? "holds a private, loopback, link-local or shared address"
        : CloudflareEdge.Any(n => Overlap(range, n)) ? "holds a Cloudflare address"
        : proxies.Any(p => Overlap(range, p)) ? "holds a trusted proxy" : null;
}

/// <summary>What a ban did: the range (as written in the list) and whether Cloudflare has its rule.</summary>
public sealed record IpBanResult(string Range, bool Mirrored, bool Pending = false, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error = null)
{
    /// <summary>The Cloudflare state in words, for the command line.</summary>
    public string Describe() => IpBans.Describe(Mirrored, Pending, Error, lifted: false);
}

/// <summary>A row of `ban-ip --list`: Lifted is a lifted ban whose Cloudflare rule is still there (<see cref="IpBans.SyncAsync"/> removes it); Accounts are the accounts seen on the range (<see cref="IpBans.List"/>).</summary>
public sealed record IpBanRow(string Range, long Ts, string Reason, bool Mirrored, bool Lifted, List<long> Accounts, bool Pending = false, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error = null)
{
    /// <summary>The Cloudflare state in words, for the command line.</summary>
    public string Describe() => IpBans.Describe(Mirrored, Pending, Error, Lifted);
}

/// <summary>The ban's addresses of an account (<see cref="IpBans.BanAccountAsync"/>): the ranges banned, and the addresses it did not ban with why.</summary>
public sealed record AccountIpBans(List<IpBanResult> Banned, List<string> Skipped);

/// <summary>What `ban-ip --list` with an address or range says before a ban: the range as a ban would hold it, the accounts with a stored address in it (<see cref="IpBans.List"/> reads them the same way) and why the ban would be refused (null: it may be made).</summary>
public sealed record IpBanPreview(string Range, List<long> Accounts, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Refusal = null);

/// <summary>The addresses of the accounts, the bans of addresses and their mirror at Cloudflare. A ban is a row of `banned_ips` (<paramref name="store"/>; the command line and the server share the database), and <see cref="Banned"/> reads
/// the active ones from a copy that is at most <see cref="Reload"/> seconds old by <paramref name="now"/> (a ban made in this process counts at once). <paramref name="proxies"/> are never banned.</summary>
public sealed class IpBans(Store store, IReadOnlyList<IPNetwork> proxies, CloudflareRules? cloudflare, Func<long> now, Action<string>? log = null)
{
    /// <summary>Seconds a row's `last_ts` may lag: an address already written for the account is not written again for this long, so a page load costs no write.</summary>
    public const int SeenEvery = 300;
    public const int Reload = 5;
    const long Stale = long.MinValue / 2;
    readonly Action<string> log = log ?? Console.WriteLine;
    // the two memories below hold keyed hashes (a key made at each start), never an address or a cookie, and forget an entry after SeenEvery seconds (Sweep)
    static readonly byte[] Salt = RandomNumberGenerator.GetBytes(16);
    readonly ConcurrentDictionary<(long, string), long> written = new();
    readonly ConcurrentDictionary<string, long> resolved = new();
    readonly object gate = new();
    long swept;
    int generation;
    IPNetwork[] active = [];
    long loaded = Stale;

    static string Key(string kind, string a, string? b) => Convert.ToHexStringLower(HMACSHA256.HashData(Salt, Encoding.UTF8.GetBytes($"{kind}\n{a}\n{b}")))[..32];

    const int SweepEvery = 60;
    /// <summary>How many entries each of the two memories may hold; a full one stops remembering until a sweep frees room (a test sets a small one).</summary>
    internal int Cap { get; init; } = 50_000;
    internal int Remembered => written.Count + resolved.Count;

    /// <summary>Forgets what is older than <see cref="SeenEvery"/> seconds: by one caller at a time and at most once in <see cref="SweepEvery"/> seconds, so that a flood of new pairs costs no scan each. What the two memories can hold is bounded by <see cref="Cap"/> (<see cref="Remember"/>).</summary>
    void Sweep(long at)
    {
        var last = Interlocked.Read(ref swept);
        if (at - last < SweepEvery || Interlocked.CompareExchange(ref swept, at, last) != last) return;
        foreach (var (k, v) in written) if (at - v >= SeenEvery) written.TryRemove(k, out _);
        foreach (var (k, v) in resolved) if (at - v >= SeenEvery) resolved.TryRemove(k, out _);
    }

    /// <summary>Remembers the key until <see cref="SeenEvery"/> has passed, unless the memory is full: then the pair is simply not remembered and the next request asks the database again.</summary>
    void Remember<K>(ConcurrentDictionary<K, long> memory, K key, long at) where K : notnull
    {
        if (memory.Count < Cap) memory[key] = at;
    }

    /// <summary>The bans of this server: a state's own, with the settings' trusted proxies and Cloudflare rule when the server or the command line has them.</summary>
    public static IpBans For(State state, IReadOnlyList<IPNetwork>? proxies, JsonObject cfg, HttpClient? http = null) =>
        state.Ips = new(state.Store, proxies ?? [], CloudflareRules.FromCfg(cfg, http), () => (long)state.Clock());

    // ---- the addresses

    static IPAddress? Recordable(string? text) => IpRange.Address(text) is { } ip && Places.Public(ip) ? ip : null;

    /// <summary>A request that carries the session cookie <paramref name="cookie"/>, from <paramref name="text"/>: from a banned address it ends the session, else the session's account used the address (<see cref="Seen"/>). True: the session is ended, and
    /// the caller takes the cookie off this request and clears it in the reply, whatever the memory says (a parallel request may still find the session in the database for a moment). A session read, found or not, and the end of a session cost the
    /// database once per <see cref="SeenEvery"/> seconds for a (session, address), remembered only once the work is done.</summary>
    public bool WebRequest(string cookie, string? text)
    {
        var banned = Banned(text);
        if (!banned && Recordable(text) is null) return false;
        var (key, at) = (Key(banned ? "ended" : "read", cookie, text), now());
        if (resolved.TryGetValue(key, out var last) && at - last < SeenEvery) return banned;  // a page's dozen requests are one read; a cookie nobody knows is not asked for again
        if (banned) store.DeleteWebSession(cookie);
        else if (store.ResolveWebSession(cookie) is { } account) Seen(account, text);
        Sweep(at);
        Remember(resolved, key, at);
        return banned;
    }

    /// <summary>The account used this address now: its row is made, or its `last_ts` moved (at most every <see cref="SeenEvery"/> seconds). Private, loopback and unknown addresses are not recorded.</summary>
    public void Seen(long account, string? text)
    {
        if (Recordable(text) is not { } ip) return;
        var (address, at) = (ip.ToString(), now());
        var key = Key("ip", "", address);
        if (written.TryGetValue((account, key), out var last) && at - last < SeenEvery) return;
        Sweep(at);
        using var con = store.Open();
        // only while the account exists, in the same statement: a request that read its session before the account was deleted cannot make a row for it afterwards
        con.Exec("INSERT INTO account_ips (account_id, ip, first_ts, last_ts, steam_id64) SELECT id, ?2, ?3, ?3, steam_id64 FROM accounts WHERE id = ?1 ON CONFLICT (account_id, ip) DO UPDATE SET last_ts = ?3, steam_id64 = excluded.steam_id64", account, address, at);
        Remember(written, (account, key), at);
    }

    // ---- the bans

    /// <summary>Is the address inside a ban now.</summary>
    public bool Banned(string? text)
    {
        if (IpRange.Address(text) is not { } ip) return false;
        if (now() - loaded >= Reload) Load();
        return Volatile.Read(ref active).Any(n => n.Contains(ip));
    }

    /// <summary>The next <see cref="Banned"/> reads the bans again; a read that began before this publishes nothing.</summary>
    void Invalidate()
    {
        lock (gate) { generation++; loaded = Stale; }
    }

    void Load()
    {
        int started;
        lock (gate) started = generation;
        using var con = store.Open();
        // a row that now overlaps a trusted proxy (added to the settings since) or is no longer a range that may be banned is not enforced; nor is one edited by hand into no range, which must not lock every player out
        var rows = con.Rows("SELECT cidr FROM banned_ips WHERE lifted_ts IS NULL").Select(r => IPNetwork.TryParse((string)r[0], out var n) ? n : (IPNetwork?)null).ToList();
        if (rows.Count(n => n is null) is > 0 and var bad) log($"ip ban: {bad} ban row(s) whose cidr is no range skipped, not enforced (ban-ip --list shows them)");
        var ranges = rows.OfType<IPNetwork>().Where(n => IpRange.Refusal(n, proxies) is null).ToArray();
        lock (gate)
        {
            if (started != generation) return;
            active = ranges;
            loaded = now();
        }
    }

    /// <summary>Bans the address or range (<see cref="IpRange.Parse"/>); a ban again replaces the time and the reason. The ban holds in the server at once; its Cloudflare rule is made by the running server (<see cref="StartLoop"/>): in the server's own process (the admin API) the reply waits for it,
    /// in a command line the row only says it is pending. Error says why Done is null: not an address, or a range that must stay open.</summary>
    public async Task<(IpBanResult? Done, string? Error)> BanAsync(string target, string reason)
    {
        if (IpRange.Parse(target) is not { } range) return (null, $"{target.Trim()} is not an IP address or a range");
        if (IpRange.Refusal(range, proxies) is { } refused) return (null, $"{range} {refused}: not banned");
        var cidr = range.ToString();
        reason = reason.Trim();
        using var con = store.Open();
        con.Exec("INSERT INTO banned_ips (cidr, ts, reason, lifted_ts) VALUES (?1, ?2, ?3, NULL) ON CONFLICT (cidr) DO UPDATE SET ts = ?2, reason = ?3, lifted_ts = NULL, rev = rev + 1", cidr, now(), reason.Length > 200 ? reason[..200] : reason);
        Invalidate();
        await SettleAfterWriteAsync(cidr);
        return (Result(con, cidr), null);
    }

    /// <summary>The state of a ban's mirror: Mirrored (a rule is known), Pending (the row was written since Cloudflare was settled and Cloudflare is set up here: the running server will do it) and the last error the server logged for it.</summary>
    IpBanResult Result(Db con, string cidr)
    {
        var r = con.Rows("SELECT rule_id, synced < rev, last_error FROM banned_ips WHERE cidr = ?", cidr).FirstOrDefault();
        return new(cidr, r?[0] is string, r is not null && (long)r[1]! != 0 && cloudflare is not null, r?[2] as string);
    }

    /// <summary>The state of a ban's mirror in words: mirrored, pending (the running server settles it), failed (and the last error; the server tries again), or not mirrored for lack of Cloudflare settings.</summary>
    public static string Describe(bool mirrored, bool pending, string? error, bool lifted) =>
        error is not null && pending ? $"Cloudflare: failed ({error}), the running server tries again"
        : error is not null && !mirrored ? $"not mirrored ({error})"
        : pending ? "Cloudflare: pending, the running server " + (lifted ? "removes the rule" : "mirrors it")
        : mirrored ? "mirrored at Cloudflare" : "not mirrored (no Cloudflare settings)";

    /// <summary>What a failed Cloudflare call says in the log and in the ban's row: our own text (a status and Cloudflare's numeric error code) or the kind of the failure; never a text a provider or the network wrote.</summary>
    static string Why(Exception e) => e is CloudflareError ? e.Message : e.GetType().Name;

    /// <summary>Lifts the ban of the address or range as <see cref="BanAsync"/> reads it. The row stays, lifted, until the running server has removed its Cloudflare rule. Done false (with Error): it was not banned. Pending: the rule is still there, the server will remove it (see <see cref="List"/>).
    /// Not everything is undone: website sessions the ban ended stay ended (the players sign in again), while game tokens work again.</summary>
    public async Task<(bool Done, bool Pending, string? Error)> UnbanAsync(string target)
    {
        if (IpRange.Parse(target) is not { } range) return (false, false, $"{target.Trim()} is not an IP address or a range");
        var cidr = range.ToString();
        using var con = store.Open();
        if (con.Exec("UPDATE banned_ips SET lifted_ts = ?, rev = rev + 1 WHERE cidr = ? AND lifted_ts IS NULL", now(), cidr) == 0) return (false, false, $"{cidr} is not banned");
        Invalidate();
        await SettleAfterWriteAsync(cidr);
        return (true, con.Scalar("SELECT 1 FROM banned_ips WHERE cidr = ?", cidr) is not null, null);
    }

    // ---- Cloudflare: one owner

    /// <summary>What the loop does next: settle one range (Only), or a pass over the rows waiting (and the whole zone when it is due, or Force). Done gets the counts.</summary>
    sealed record Work(string? Only, bool Force, TaskCompletionSource<(int Created, int Removed, int Failed)> Done, bool Timed = false);

    /// <summary>A full reconcile (the zone's rules of ours against the rows, the unmatched ones deleted) at least this often, and after `--sync`; and how long a pass that failed waits before the next one that nobody asked for (so a wrong token is tried once a minute, not every 5 seconds).</summary>
    public const int ReconcileEverySeconds = 1800, BackoffSeconds = 60;
    Channel<Work>? work;
    long lastFull, nextTry, skippedTicks;
    int tickQueued;

    /// <summary>The timer's ticks that found one still waiting or running and were dropped (a tick is only a question whether something waits: one at a time is enough).</summary>
    internal long SkippedTicks => Interlocked.Read(ref skippedTicks);

    /// <summary>True once <see cref="StartLoop"/> runs in this process: this process talks to Cloudflare.</summary>
    public bool Mirrors => work is not null;
    internal bool HasCloudflare => cloudflare is not null;

    /// <summary>The one owner of the mirror: the running server calls this once. A single task takes every piece of work in turn (the admin API's ban and unban, a timer's pass over the rows that wait, a forced one), so nothing else needs a lock; the command lines only write the rows
    /// (`rev` goes up with each write; `synced` is the one the last settle read) and never call Cloudflare. A pass runs every <paramref name="every"/> (default 5 seconds, like the reload of the bans); when it fails the next one nobody asked for waits <see cref="BackoffSeconds"/>.
    /// A lease row in the database that let any process take the work was tried: it raced at the lease's expiry and was given up.</summary>
    public Task StartLoop(CancellationToken stop, TimeSpan? every = null)
    {
        var channel = work = Channel.CreateUnbounded<Work>(new UnboundedChannelOptions { SingleReader = true });
        return Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(every ?? TimeSpan.FromSeconds(Reload));
            _ = Task.Run(async () =>
            {
                try
                {
                    while (await timer.WaitForNextTickAsync(stop)) Tick();
                }
                catch (OperationCanceledException) { }
            }, CancellationToken.None);
            try
            {
                await foreach (var w in channel.Reader.ReadAllAsync(stop))
                {
                    var result = (0, 0, 1);
                    try { result = await PassAsync(w); }
                    catch (Exception e)  // whatever a pass throws (the database, an answer that could not be read): the type only, the loop is the only owner and goes on, and the request waiting for it is answered
                    {
                        log($"ip ban: a pass failed: {e.GetType().Name}");
                        ErrorReports.Capture($"ip ban: a pass failed: {e.GetType().Name}", "ip ban");  // the type only to the service too: the message can hold Cloudflare's answer
                    }
                    finally
                    {
                        if (w.Timed) Volatile.Write(ref tickQueued, 0);
                        w.Done.TrySetResult(result);
                    }
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                channel.Writer.TryComplete();
                while (channel.Reader.TryRead(out var w)) w.Done.TrySetResult(default);
            }
        }, CancellationToken.None);
    }

    /// <summary>The timer's tick: queues a pass over the rows that wait unless a timed one is still queued or running, in which case the tick is dropped (<see cref="SkippedTicks"/>) and null comes back. Else the pass's result, once it ran.</summary>
    internal Task<(int Created, int Removed, int Failed)>? Tick()
    {
        if (Interlocked.Exchange(ref tickQueued, 1) != 0) { Interlocked.Increment(ref skippedTicks); return null; }
        var w = new Work(null, false, new(), Timed: true);
        if (work is { } channel && channel.Writer.TryWrite(w)) return w.Done.Task;
        Volatile.Write(ref tickQueued, 0);  // no loop, or it stopped
        return null;
    }

    /// <summary>Asks the loop for a pass and waits for it: over the rows that wait (and the whole zone when it is due), or with <paramref name="force"/> over everything. (0, 0, 0) without a loop in this process.</summary>
    public async Task<(int Created, int Removed, int Failed)> TickAsync(bool force = false) => await Ask(new(null, force, new()));

    async Task<(int Created, int Removed, int Failed)> Ask(Work w)
    {
        if (work is not { } channel || !channel.Writer.TryWrite(w)) return default;
        return await w.Done.Task;
    }

    async Task SettleAfterWriteAsync(string cidr)
    {
        if (cloudflare is null) SettleLocally();
        else await Ask(new(cidr, false, new()));
    }

    /// <summary>Without Cloudflare settings there is nothing to wait for: a lifted ban goes, an active one is as settled as it will be.</summary>
    void SettleLocally()
    {
        using var con = store.Open();
        con.Exec("DELETE FROM banned_ips WHERE lifted_ts IS NOT NULL");
        con.Exec("UPDATE banned_ips SET synced = rev WHERE synced < rev");
    }

    async Task<(int Created, int Removed, int Failed)> PassAsync(Work w)
    {
        if (cloudflare is null) { SettleLocally(); return default; }
        if (w.Only is not null) return await SettleAsync(w.Only, false);
        var t = now();
        if (!w.Force && t < nextTry) return default;
        using var con = store.Open();
        var full = w.Force || lastFull == 0 || t - lastFull >= ReconcileEverySeconds || con.Scalar("SELECT 1 FROM ip_ban_meta WHERE k = 'reconcile'") is not null;
        var result = await SettleAsync(null, full);
        if (full && result.Failed == 0)
        {
            lastFull = t;
            con.Exec("DELETE FROM ip_ban_meta WHERE k = 'reconcile'");
        }
        nextTry = result.Failed > 0 ? t + BackoffSeconds : 0;
        return result;
    }

    /// <summary>Makes Cloudflare match the ban rows of <paramref name="only"/>, or those that wait (`synced` below `rev`), or with <paramref name="full"/> every row and, after them, every rule of ours that no row names. Run by the loop only. One list of the zone's rules of ours (by their notes, by
    /// <see cref="CloudflareRules.ListAsync"/>) is read first and nothing is deleted on an incomplete read; each row is then decided by what the database says and what Cloudflare has, by range, never by a stored id: an active ban gets its rule (one found is the ban's, a second is deleted, a missing one is
    /// made, after the stored id is cleared), a lifted ban's rules are deleted and its row with them. A row written meanwhile (`rev` changed) stays waiting. A failure is logged, kept on the row (`last_error`) and counted.
    /// So on a restored database the first full pass makes Cloudflare match the old bans both ways (newer bans' rules go, a ban lifted since gets its rule again): check the bans before a server starts on a copy.</summary>
    async Task<(int Created, int Removed, int Failed)> SettleAsync(string? only, bool full)
    {
        using var con = store.Open();
        var rows = (only is not null ? con.Rows("SELECT cidr, lifted_ts, rev, synced < rev FROM banned_ips WHERE cidr = ?", only)
            : full ? con.Rows("SELECT cidr, lifted_ts, rev, synced < rev FROM banned_ips")
            : con.Rows("SELECT cidr, lifted_ts, rev, 1 FROM banned_ips WHERE synced < rev"))
            .Select(r => (Cidr: (string)r[0], Lifted: r[1] is long, Rev: (long)r[2]!, Waiting: (long)r[3]! != 0)).ToList();
        if (rows.Count == 0 && !full) return default;
        (int created, int removed, int failed) = (0, 0, 0);
        void Fail(string cidr, Exception e)
        {
            log($"ip ban {cidr}: not settled at Cloudflare: {Why(e)}");
            con.Exec("UPDATE banned_ips SET last_error = ? WHERE cidr = ?", Why(e), cidr);
            failed++;
        }
        List<(string Id, IPNetwork Range)> ours;
        try { ours = await cloudflare!.ListAsync(); }
        catch (Exception e)
        {
            foreach (var row in rows) con.Exec("UPDATE banned_ips SET last_error = ? WHERE cidr = ?", Why(e), row.Cidr);
            log($"ip ban {only ?? "sync"}: Cloudflare was not read: {Why(e)}");
            return (0, 0, Math.Max(1, rows.Count));
        }
        foreach (var (cidr, lifted, rev, waiting) in rows)
        {
            var mine = ours.Where(o => o.Range.ToString() == cidr).ToList();
            try
            {
                var range = IPNetwork.Parse(cidr);  // a row edited by hand into no range fails alone, the other rows settle
                // a lifted ban; a range Cloudflare has no rule for (IPv4 /17 to /23 and /25 to /31, IPv6 other than /32, /48, /64 and /128); a range that may not be banned any more (a proxy was added to the settings): no rule, and the rules found by range go
                var unmirrorable = lifted ? null : !CloudflareRules.Takes(range) ? "Cloudflare has no rule for this range (it takes an address, IPv4 /16 and /24, IPv6 /32, /48 and /64)" : IpRange.Refusal(range, proxies) is { } refused ? $"the range {refused}: no rule" : null;
                if (lifted || unmirrorable is not null)
                {
                    foreach (var rule in mine) { await cloudflare.DeleteAsync(rule.Id); removed++; }
                    con.Exec("UPDATE banned_ips SET rule_id = NULL WHERE cidr = ?", cidr);
                    if (lifted) con.Exec("DELETE FROM banned_ips WHERE cidr = ? AND lifted_ts IS NOT NULL AND rev = ?", cidr, rev);  // written again meanwhile: it waits
                    else
                    {
                        // settled, not failed: nothing to retry, so no waiting row, no backoff and no full pass kept up; the reason is the row's and is logged once, when the row was waiting
                        con.Exec("UPDATE banned_ips SET synced = ?, last_error = ? WHERE cidr = ?", rev, unmirrorable, cidr);
                        if (waiting) log($"ip ban {cidr}: not mirrored at Cloudflare, {unmirrorable}");
                    }
                    continue;
                }
                string id;
                if (mine.Count > 0)
                {
                    id = mine[0].Id;
                    foreach (var extra in mine.Skip(1)) { await cloudflare.DeleteAsync(extra.Id); removed++; }
                }
                else
                {
                    con.Exec("UPDATE banned_ips SET rule_id = NULL WHERE cidr = ?", cidr);  // Cloudflare was read and has no rule: a stored id is stale, and stays gone if the create fails
                    (id, _) = (await cloudflare.CreateAsync(range), created++);
                }
                con.Exec("UPDATE banned_ips SET rule_id = ?, synced = ?, last_error = NULL WHERE cidr = ?", id, rev, cidr);
            }
            catch (Exception e) { Fail(cidr, e); }
        }
        if (full)  // a rule of ours that no ban row names (a create that was lost before its row said so, an unban that was forgotten) goes
            foreach (var rule in ours.Where(o => rows.All(r => r.Cidr != o.Range.ToString())))
                try { await cloudflare.DeleteAsync(rule.Id); removed++; }
                catch (Exception e)
                {
                    log($"ip ban {rule.Range}: the rule nobody wants is still there: {Why(e)}");
                    failed++;
                }
        return (created, removed, failed);
    }

    /// <summary>Bans every address the account used in the stored window (its connects' too), an IPv6 address as its /64. An address that may not be banned (a private one a hunt of a LAN host recorded) is listed in Skipped.</summary>
    public async Task<AccountIpBans> BanAccountAsync(long? account, string steam, string reason)
    {
        // the rows carry the Steam id of the account when they were written, so those kept for a deleted account (no account any more) are reached by it too
        List<string> seen;
        using (var con = store.Open())
            seen = [.. con.Rows("SELECT ip FROM account_ips WHERE steam_id64 = ?", steam).Select(r => (string)r[0])];
        if (account is { } id)
            using (var con = store.Open(id))
                seen = [.. seen.Union(con.Rows("SELECT ip FROM account_ips WHERE account_id = $a UNION SELECT ip FROM expeditions WHERE account_id = $a AND ip IS NOT NULL").Select(r => (string)r[0]))];
        var done = new AccountIpBans([], []);
        foreach (var range in seen.Select(IpRange.Parse).Where(r => r is not null).Select(r => r!.Value.ToString()).Distinct())
        {
            var (ban, error) = await BanAsync(range, reason);
            if (ban is not null) done.Banned.Add(ban);
            else done.Skipped.Add(error!);
        }
        foreach (var bad in seen.Where(s => IpRange.Parse(s) is null)) done.Skipped.Add($"{bad} is not an address");
        return done;
    }

    /// <summary>Every ban, newest first, with the accounts stored for an address in its range.</summary>
    public List<IpBanRow> List()
    {
        using var con = store.Open();
        var seen = Used(con);
        return [.. con.Rows("SELECT cidr, ts, reason, rule_id, lifted_ts, synced < rev, last_error FROM banned_ips ORDER BY ts DESC, cidr").Select(r =>
        {
            var accounts = IPNetwork.TryParse((string)r[0], out var range) ? AccountsIn(seen, range) : [];  // a cidr edited by hand into no range is listed, with no accounts
            return new IpBanRow((string)r[0], (long)r[1], (string)r[2], r[3] is string, r[4] is long, accounts,
                cloudflare is not null && (long)r[5]! != 0, r[6] as string);
        })];
    }

    /// <summary>The accounts that exist (a deleted account's rows have a negative id) with each address stored for them and for their hunts, as --with-ips reads them.</summary>
    static List<(long Account, IPAddress Ip)> Used(Db con) =>
        [.. con.UncheckedRows("SELECT account_id, ip FROM account_ips WHERE account_id > 0 UNION SELECT account_id, ip FROM expeditions WHERE ip IS NOT NULL").Select(r => ((long)r[0], IpRange.Address((string)r[1]))).Where(s => s.Item2 is not null).Select(s => (s.Item1, s.Item2!))];

    static List<long> AccountsIn(List<(long Account, IPAddress Ip)> used, IPNetwork range) => [.. used.Where(s => range.Contains(s.Ip)).Select(s => s.Account).Distinct().Order()];

    /// <summary>Read only: the accounts a ban of the address or range (<see cref="IpRange.Parse"/>) would reach, and why it would be refused, before anything is written. Error: not an address or range.</summary>
    public (IpBanPreview? Done, string? Error) Preview(string target)
    {
        if (IpRange.Parse(target) is not { } range) return (null, $"{target.Trim()} is not an IP address or a range");
        using var con = store.Open();
        return (new(range.ToString(), AccountsIn(Used(con), range), IpRange.Refusal(range, proxies)), null);
    }

    /// <summary>Asks for the whole zone to be reconciled with the bans: every row is marked as written again and the reconcile is asked for (`ip_ban_meta`), and the running server does it at its next pass (the admin API's sync is that pass, awaited): a rule for every active ban that has none (also one deleted
    /// by hand), the removal of the rules of lifted bans and of every rule of ours that no ban names. The counts are of the pass that ran (0, 0, 0 from a command line: <see cref="Mirrors"/> is false there). Throws when the settings have no token and zone.</summary>
    public async Task<(int Created, int Removed, int Failed)> SyncAsync()
    {
        if (cloudflare is null) throw new InvalidOperationException("cloudflare_api_token and cloudflare_zone_id are not set");
        using (var con = store.Open())
        {
            con.Exec("UPDATE banned_ips SET rev = rev + 1");
            con.Exec("INSERT OR REPLACE INTO ip_ban_meta (k, v) VALUES ('reconcile', 1)");
        }
        return await TickAsync(force: true);
    }
}

/// <summary>The Cloudflare IP Access Rules of the zone (`/zones/{zone}/firewall/access_rules/rules`, token scope Zone: Firewall Services Edit): one `block` rule per ban. The token is only ever in the request's header: it is in no log line, error or reply.
/// The tests use a fake, so the real API is untested: the code follows Cloudflare's documentation (`result_info`, target types, range sizes); check a change against the real zone.</summary>
public sealed class CloudflareRules(HttpClient http, string token, string zone)
{
    const string Api = "https://api.cloudflare.com/client/v4/zones/";

    /// <summary>On when both `cloudflare_api_token` and `cloudflare_zone_id` are set (<see cref="Settings"/>), else null: Cloudflare is never called.</summary>
    public static CloudflareRules? FromCfg(JsonObject cfg, HttpClient? http = null) =>
        (string?)cfg["cloudflare_api_token"] is { } token && (string?)cfg["cloudflare_zone_id"] is { } zone ? new(http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 1 << 20 }, token, zone) : null;

    /// <summary>Whether Cloudflare has a rule for the range at all.</summary>
    internal static bool Takes(IPNetwork range) => Configuration(range) is not null;

    /// <summary>The rule's target and value for a range, null when Cloudflare has no rule for it: it takes an address, IPv4 /24 and /16 and IPv6 /64, /48 and /32 ranges.</summary>
    static (string Target, string Value)? Configuration(IPNetwork range) => (range.BaseAddress.AddressFamily, range.PrefixLength) switch
    {
        (AddressFamily.InterNetwork, 32) => ("ip", range.BaseAddress.ToString()),
        (AddressFamily.InterNetworkV6, 128) => ("ip6", range.BaseAddress.ToString()),
        (AddressFamily.InterNetwork, 16 or 24) or (AddressFamily.InterNetworkV6, 32 or 48 or 64) => ("ip_range", range.ToString()),
        _ => null,
    };

    const string Notes = "server ban";
    const int MaxPages = 100;
    internal int PerPage { get; init; } = 100;

    /// <summary>Every block rule of this server (its notes are `server ban`), as the id and the range, read page by page. The list is searched by the notes only (Cloudflare's list takes only an address or an IPv4 /16 or /24 range as a value search, no IPv6 target): the ranges are read and compared here.
    /// A rule whose value is no address or range is left out.</summary>
    public async Task<List<(string Id, IPNetwork Range)>> ListAsync()
    {
        var rules = new List<(string, IPNetwork)>();
        var read = 0;
        for (var page = 1; ; page++)
        {
            // an incomplete read is no proof that a rule is absent: more pages than this server reads is an error, never a short list
            if (page > MaxPages) throw new CloudflareError("Cloudflare's list is longer than this server reads");
            var reply = await SendAsync(HttpMethod.Get, $"firewall/access_rules/rules?mode=block&match=all&notes={Uri.EscapeDataString(Notes)}&per_page={PerPage}&page={page}", null);
            // an answer that is no list (a missing or odd `result`) is no empty list: nothing is concluded from it
            var items = Get(reply, "result") as JsonArray ?? throw new CloudflareError("Cloudflare's list could not be read");
            foreach (var rule in items)
            {
                if (Str(Get(rule, "id")) is not { Length: > 0 } id || Str(Get(rule, "notes")) is not { } notes) throw new CloudflareError("Cloudflare's list could not be read");
                if (notes != Notes) continue;  // the notes filter is a match of a part of the text
                if (Get(rule, "configuration") is not JsonObject cfg || Str(cfg["value"]) is not { } value || Str(cfg["target"]) is not { } target) throw new CloudflareError("Cloudflare's list could not be read");
                var range = target switch
                {
                    "ip" or "ip6" => IPAddress.TryParse(value, out var a) ? new IPNetwork(a, a.AddressFamily == AddressFamily.InterNetwork ? 32 : 128) : (IPNetwork?)null,
                    "ip_range" => IPNetwork.TryParse(value, out var n) ? n : null,
                    _ => null,
                };
                if (range is { } known) rules.Add((id, known));  // a rule of ours with a target or value this server does not make is left alone
            }
            // the documented result_info: page, per_page (the size Cloudflare used, else the one asked), count, and total_count, which counts the zone's rules WITHOUT the notes filter, so it is
            // only an upper bound: the list ends at an empty page, a page shorter than per_page, or once total_count rules were read
            read += items.Count;
            var info = Get(reply, "result_info");
            var size = Get(info, "per_page") is JsonValue p && p.TryGetValue<int>(out var used) && used > 0 ? used : PerPage;
            var total = Get(info, "total_count") is JsonValue all && all.TryGetValue<int>(out var count) && count >= 0 ? count : int.MaxValue;
            if (items.Count < size || read >= total) break;
        }
        return rules;
    }

    /// <summary>Creates the block rule of the range and returns its id. <see cref="CloudflareError"/> (a status and Cloudflare's numeric error code, never a text of the provider or the token)
    /// for a refusal or a range Cloudflare has no rule for.</summary>
    public async Task<string> CreateAsync(IPNetwork range)
    {
        if (Configuration(range) is not var (target, value)) throw new CloudflareError($"Cloudflare has no rule for {range}");
        var body = new JsonObject { ["mode"] = "block", ["configuration"] = new JsonObject { ["target"] = target, ["value"] = value }, ["notes"] = Notes };
        var reply = await SendAsync(HttpMethod.Post, "firewall/access_rules/rules", body);
        return Str(Get(Get(reply, "result"), "id")) is { Length: > 0 } id ? id : throw new CloudflareError("Cloudflare answered without a rule id");
    }

    /// <summary>Deletes the rule; one that is already gone (404) counts as deleted.</summary>
    public async Task DeleteAsync(string rule)
    {
        if (rule.Any(c => !char.IsAsciiLetterOrDigit(c))) throw new CloudflareError("not a Cloudflare rule id");
        await SendAsync(HttpMethod.Delete, "firewall/access_rules/rules/" + rule, null, missingIsFine: true);
    }

    /// <summary>A member of an object, null when the node is none or no object: Cloudflare's answer is never trusted to have its documented shape.</summary>
    static JsonNode? Get(JsonNode? node, string key) => (node as JsonObject)?[key];

    static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, bool missingIsFine = false)
    {
        using var request = new HttpRequestMessage(method, Api + zone + "/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request);
        if (missingIsFine && response.StatusCode == HttpStatusCode.NotFound) return null;
        var text = await response.Content.ReadAsStringAsync();
        JsonNode? reply = null;
        try { reply = JsonNode.Parse(text); }
        catch (JsonException) { }
        if (response.IsSuccessStatusCode && Get(reply, "success") is JsonValue ok && ok.TryGetValue<bool>(out var success) && success) return reply;
        var why = Get(reply, "errors") is JsonArray { Count: > 0 } errors && Get(errors[0], "code") is JsonValue c && c.TryGetValue<long>(out var code) ? $" (code {code})" : "";
        throw new CloudflareError($"Cloudflare answered {(int)response.StatusCode}{why}");
    }
}

/// <summary>A failed Cloudflare call, in words of ours only: the HTTP status and Cloudflare's numeric error code. What the provider wrote is not kept, so an answer that echoes the Authorization header cannot reach a log.</summary>
public sealed class CloudflareError(string message) : Exception(message);
