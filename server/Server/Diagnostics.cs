// What the operator looks at when a player says the game fails: the last 30 days of one account (docs/server.md#crash-reports), and the networks of its hunts of the last 14 (#1613).
using System.Globalization;

namespace Resurgence.Server;

/// <summary>NoDisconnect: hunts that ended without the game's disconnect call (no heartbeat for a while, or a new start replaced them);
/// Short: closed hunts under 60 s; Event30: how many times the game said the connection to the host failed; Networks: where the hunts of the last <see cref="Store.IpDays"/> days came from;
/// Addresses: the addresses the account used at a sign-in, a launch, a connect or a signed-in request (<see cref="IpBans.Seen"/>), newest first (null: not asked).</summary>
public sealed record Diagnostics(List<CrashReports.Row> Crashes, List<Diagnostics.Hunt> NoDisconnect, List<Diagnostics.Hunt> Short, long Event30, List<Diagnostics.Network> Networks, List<Diagnostics.Address>? Addresses = null)
{
    public const int Days = 30, ShortSeconds = 60, MaxHunts = 100;

    /// <summary>`Launcher`: the launcher version that started the hunt (null: unknown). `Connection`: `direct` or `kit`, how its game reached the server; `Why`: the launcher's reason for its connection (#1489; both null: unknown).</summary>
    public sealed record Hunt(long Id, long Start, long Seconds, string? Launcher = null, string? Connection = null, string? Why = null);

    /// <summary>The hunts that started from one address: `Country`, `Asn` and `Ip` as `expeditions` keeps them (null: not known, or the address cleared), how many hunts, and the latest start.</summary>
    public sealed record Network(string? Country, string? Asn, string? Ip, long Hunts, long Last);

    /// <summary>An address of the account with the first and the last time it was seen.</summary>
    public sealed record Address(string Ip, long First, long Last);

    public static Diagnostics Of(Store store, long account, long now)
    {
        var since = now - Days * 86400L;
        using var con = store.Open(account);
        List<Hunt> Hunts(string where) =>
            [.. con.Rows("SELECT id, start_ts, end_ts - start_ts, launcher, connection, connection_why FROM expeditions WHERE account_id = $a AND end_ts IS NOT NULL AND start_ts >= ? AND " + where
                         + " ORDER BY start_ts DESC LIMIT ?", since, MaxHunts)
                .Select(r => new Hunt((long)r[0], (long)Convert.ToDouble(r[1]), (long)Convert.ToDouble(r[2]), r[3] as string, r[4] as string, r[5] as string))];
        // Known limit: a hunt that never got a heartbeat is not in the list of hunts without a disconnect (the disconnect call and the next start's replacement look alike), so an empty
        // list does not mean that every hunt ended well; the `no heartbeat` column of `admin traffic` probably shows the rest.
        return new(CrashReports.Recent(store, account, since), Hunts("end_ts = last_seen"), Hunts($"end_ts - start_ts < {ShortSeconds}"),
                   (long)con.Scalar("SELECT COUNT(*) FROM events WHERE account_id = $a AND event = 30 AND ts >= ?", since)!,
                   [.. con.Rows("SELECT country, asn, ip, COUNT(*), MAX(start_ts) FROM expeditions WHERE account_id = $a AND start_ts >= ? AND (country IS NOT NULL OR asn IS NOT NULL OR ip IS NOT NULL)"
                                + " GROUP BY country, asn, ip ORDER BY MAX(start_ts) DESC LIMIT ?", now - Store.IpDays * 86400L, MaxHunts)
                       .Select(r => new Network(r[0] as string, r[1] as string, r[2] as string, (long)r[3], (long)Convert.ToDouble(r[4])))],
                   [.. store.AddressesOf(account).Select(a => new Address(a.Ip, a.First, a.Last))]);
    }

    static string At(long ts) => DateTimeOffset.FromUnixTimeSeconds(ts).ToString("u", CultureInfo.InvariantCulture);

    /// <summary>A client's text in a column of a line: no control or direction character of it reaches the operator's terminal.</summary>
    static string Shown(string s) => State.Printable(s, int.MaxValue, '?');

    static string Line(Hunt h) => $"  hunt {h.Id}\t{At(h.Start)}\t{h.Seconds} s" + (h.Launcher is null ? "" : $"\tlauncher {Shown(h.Launcher)}")
        + (h.Connection is null && h.Why is null ? "" : $"\tconnection {Shown(h.Connection ?? "none")}" + (h.Why is null ? "" : $" ({Shown(h.Why)})"));

    /// <summary>The text of the `review diagnostics` command.</summary>
    public IEnumerable<string> Lines()
    {
        yield return $"crash reports, last {Days} days: {Crashes.Count}";
        foreach (var c in Crashes)
            yield return $"  {At(c.Ts)}\t{Shown(c.Kind)}\t{Shown(c.Module ?? "-")}\t{string.Join(" < ", c.Frames.Take(3).Select(Shown))}\t{Shown(c.Message)}";
        yield return $"hunts that ended without a disconnect: {NoDisconnect.Count}";
        foreach (var h in NoDisconnect)
            yield return Line(h);
        yield return $"hunts under {ShortSeconds} s: {Short.Count}";
        foreach (var h in Short)
            yield return Line(h);
        yield return $"event 30 (the connection to the host failed): {Event30}";
        yield return $"networks of the hunts, last {Store.IpDays} days (country, ASN, address; an address is cleared after {Store.IpDays} days): {Networks.Count}";
        foreach (var n in Networks)
            yield return $"  {n.Country ?? "-"}\t{n.Asn ?? "-"}\t{n.Ip ?? "-"}\t{n.Hunts} hunts\tlast {At(n.Last)}";
        if (Addresses is null) yield break;
        yield return $"addresses of the account (sign-in, launch, connect, website; cleared after {Store.IpDays} days, kept while a ban lasts): {Addresses.Count}";
        foreach (var a in Addresses)
            yield return $"  {a.Ip}\tfirst {At(a.First)}\tlast {At(a.Last)}";
    }
}
