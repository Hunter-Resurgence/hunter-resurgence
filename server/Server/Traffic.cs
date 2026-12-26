// `admin traffic` (docs/server.md#network-logs): how the hunts of each country went, so that a provider that cuts the connection to the server shows up as numbers (#1613).
using System.Globalization;

namespace Resurgence.Server;

public static class Traffic
{
    /// <summary>A hunt this young (seconds) with no end may still be on its way to its connect or first heartbeat: it is no failure yet.</summary>
    public const int GraceSeconds = 600;

    public const int DefaultDays = 7;

    /// <summary>A silence between two heartbeats of a hunt longer than this (seconds) is a gap: three of the client's usual intervals.</summary>
    // Reading `heartbeat gaps`: a hunt silent for 120 s is closed by a check every 30 s, so `max_gap` mostly shows silences of about 60 to 150 s the game recovered from. A longer cut shows
    // under `no disconnect`, and in `max_gap` only when a later heartbeat reopens the hunt: few gaps do not mean no cuts.
    public const int DefaultGapSeconds = 3 * State.HEARTBEAT_INTERVAL;

    public const string Usage = """
        Usage: admin traffic [--country <XX>] [--since <ISO time>] [--gap <seconds>]
        Per country of the hunts since --since (an ISO time, no zone means UTC; default: 7 days ago; `-` is a hunt with no country recorded): hunts; never connected (the launch came, no connect and no heartbeat did);
        no heartbeat (the connect was answered, no heartbeat came); under 60 s (a connected hunt that ended within a minute); no disconnect (a hunt that ended by silence after its last heartbeat); heartbeat gaps (a hunt with a silence between two heartbeats over --gap seconds, default 60: three of the client's 20 s; only hunts that heartbeat after the server that records it started);
        failed % (never connected and no heartbeat, of the hunts). A hunt younger than 10 minutes with no end is not counted as failed. --country shows one country (two letters, `XX` unknown, `T1` Tor).
        """;

    /// <summary>One country's counts (<see cref="Count"/>).</summary>
    public sealed record Row(string Country, long Hunts, long NeverConnected, long NoHeartbeat, long Short, long NoDisconnect, long Gaps)
    {
        public double FailedPercent => Hunts == 0 ? 0 : (NeverConnected + NoHeartbeat) * 100.0 / Hunts;
    }

    /// <summary>The counts of the hunts that started at or after <paramref name="since"/>, one row per country (`-` for none), in country order. <paramref name="country"/>: only that one.
    /// ponytail: expeditions is a per-player table, so each account is read on its own connection (as <see cref="Store.GameBoard"/>); a SQL aggregate when the accounts grow into the tens of thousands.</summary>
    // Measured: 19,351 hunts read in 0.25 s on a copy of the live database.
    public static List<Row> Count(Store store, long since, long now, string? country = null, int gapSeconds = DefaultGapSeconds)
    {
        var by = new SortedDictionary<string, long[]>(StringComparer.Ordinal);
        foreach (var id in store.AccountIds())
        {
            using var con = store.Open(id);
            foreach (var r in con.Rows("SELECT country, start_ts, end_ts, last_seen, connection, max_gap FROM expeditions WHERE account_id = $a AND start_ts >= ?1 AND (?2 IS NULL OR country = ?2)", since, country))
            {
                var (start, end, seen) = (Convert.ToDouble(r[1]), r[2] is DBNull ? (double?)null : Convert.ToDouble(r[2]), r[3] is DBNull ? (double?)null : Convert.ToDouble(r[3]));
                var connected = r[4] is not DBNull || seen is not null;  // a heartbeat proves the connect: the hunts before `connection` was kept (#1489) have no other sign
                var settled = end is not null || start < now - GraceSeconds;
                var n = by.TryGetValue(r[0] as string ?? "-", out var counts) ? counts : by[r[0] as string ?? "-"] = new long[6];
                n[0]++;
                if (settled && !connected) n[1]++;
                if (settled && r[4] is not DBNull && seen is null) n[2]++;
                if (connected && end is { } e && e - start < Diagnostics.ShortSeconds) n[3]++;
                if (seen is not null && end == seen) n[4]++;
                if (r[5] is not DBNull && Convert.ToDouble(r[5]) > gapSeconds) n[5]++;
            }
        }
        return [.. by.Select(c => new Row(c.Key, c.Value[0], c.Value[1], c.Value[2], c.Value[3], c.Value[4], c.Value[5]))];
    }

    /// <summary>Runs the command (the words after `admin traffic`) at <paramref name="now"/>; 0 when it did what was asked. <paramref name="open"/> is called only once the words are accepted, so a usage error never opens the database.</summary>
    public static int Run(string[] a, Func<Store> open, long now, TextWriter output, TextWriter error)
    {
        string? country = null;
        var gap = DefaultGapSeconds;
        var since = now - DefaultDays * 86400L;
        for (var i = 0; i < a.Length; i++)
            switch (a[i])
            {
                case "--country" when i + 1 < a.Length && a[i + 1].Length == 2 && a[i + 1].All(char.IsAsciiLetterOrDigit): country = a[++i].ToUpperInvariant(); break;
                case "--since" when i + 1 < a.Length && DateTimeOffset.TryParse(a[i + 1], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed): since = parsed.ToUnixTimeSeconds(); i++; break;
                case "--gap" when i + 1 < a.Length && int.TryParse(a[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out gap) && gap > 0: i++; break;
                default: error.WriteLine(Usage); return 1;
            }
        var store = open();
        output.WriteLine($"hunts since {DateTimeOffset.FromUnixTimeSeconds(since).ToString("u", CultureInfo.InvariantCulture)}" + (country is null ? "" : $", country {country}") + $", gap over {gap} s");
        output.WriteLine("country\thunts\tnever connected\tno heartbeat\tunder 60 s\tno disconnect\theartbeat gaps\tfailed %");
        var rows = Count(store, since, now, country, gap);
        foreach (var r in rows.Append(new("all", rows.Sum(r => r.Hunts), rows.Sum(r => r.NeverConnected), rows.Sum(r => r.NoHeartbeat), rows.Sum(r => r.Short), rows.Sum(r => r.NoDisconnect), rows.Sum(r => r.Gaps))))
            output.WriteLine(string.Join('\t', r.Country, r.Hunts, r.NeverConnected, r.NoHeartbeat, r.Short, r.NoDisconnect, r.Gaps, r.FailedPercent.ToString("0.0", CultureInfo.InvariantCulture)));
        return 0;
    }
}
