// The hunt report and the flags of held accounts (docs/server.md#operator-holds): the `Held account hunt` line after each hunt and `admin hold --report`.
// Everything is read from what a hunt stored, outside any transaction of the game's requests; the one write is the mark `expeditions.held_reported`.
using System.Globalization;
using System.Text.Json.Nodes;
using static System.FormattableString;

namespace Resurgence.Server;

public sealed partial class State
{
    // the flags' rules, each written down in docs/server.md#operator-holds
    const int FlagDays = 14, FlagMinSeconds = 20 * 60, FlagMinServerHunts = 20, FlagMinServerHarvests = 50, FlagMinTop = 3, FlagRegularKills = 6, FlagFarPairs = 2;
    const double TopRating = 0.9, FlagTopTimes = 3, FlagRegularGap = 60, FlagRegularSpread = 0.15, FlagFarSeconds = 120, FlagFarMetres = 600;

    /// <summary>Where the hunt line of a held account goes (the review channel); null: nothing is reported or marked.</summary>
    public Action<string>? HuntAlert { get; set; }

    /// <summary>One hunt of one account. <see cref="HarvestsBy"/> and <see cref="Shot"/> are filled only for the account that is reported on.</summary>
    sealed class HuntFigures
    {
        public long Id, FirstEvent, UntilEvent = long.MaxValue, BestSpecies;
        public long? Reserve;
        public double Start, Seconds, Gm;
        public double? End, Best, BestRating;
        public bool Heartbeat;
        public int Kills, Harvests, Top;
        public Dictionary<long, int>? HarvestsBy;
        public List<(object Individual, string Harvest)>? Shot;
    }

    /// <summary>The server's figures of one reserve: its hunts of at least 20 minutes of the last 14 days, without the account reported on and the banned ones.</summary>
    sealed record ReserveFigures(int Hunts, long Harvests, long Top, double RateP95, double Seconds, double Kills, double HarvestsPerHunt, double Rate, double Gm, double? BestRating);

    /// <summary>One line to the review channel for each hunt of a held account that ended under the hold and has none yet. The server's sweep, so also after a restart.
    /// The hunt is marked as its line is posted: one line a hunt, whatever closes or reopens it. A hunt with no heartbeat is empty and gets none (a late heartbeat reopens it, and then it gets one).</summary>
    public void ReportHeldHunts()
    {
        if (HuntAlert is not { } post) return;
        List<(long Account, long Since)> held;
        using (var con = Store.Open())
            held = [.. con.Rows("SELECT a.id, h.ts FROM held_accounts h JOIN accounts a ON a.steam_id64 = h.steam_id64").Select(r => ((long)r[0], (long)r[1]))];
        foreach (var (account, since) in held)
            try
            {
                using var con = Con(account);
                var due = con.Rows("SELECT id FROM expeditions WHERE account_id = $a AND end_ts >= ? AND last_seen IS NOT NULL AND held_reported IS NULL", since).Select(r => (long)r[0]).ToHashSet();
                if (due.Count == 0) continue;
                var hunts = HuntsFigures(con, detail: true).Where(h => due.Contains(h.Id)).ToList();
                var server = ServerFigures(account, hunts);
                var handle = Alerts.Handle(Store.HandleOf(account) ?? "");
                foreach (var h in hunts)
                {
                    var text = HuntLine(con, account, handle, h, h.Reserve is { } r ? server.GetValueOrDefault(r) : null);
                    if (con.Exec("UPDATE expeditions SET held_reported = 1 WHERE account_id = $a AND id = ? AND held_reported IS NULL", h.Id) > 0)
                        post(text);
                }
            }
            catch (Exception e)  // the hunt is stored already: nothing of it can be lost here, and the next sweep tries again
            {
                Console.Error.WriteLine($"held hunts: account {account}: {e.GetType().Name}: {e.Message}");
                ErrorReports.Capture(e, "held hunts");
            }
    }

    string HuntLine(Db con, long account, string handle, HuntFigures h, ReserveFigures? server)
    {
        var flags = Flags(h, server, Shots(con, h));
        return Alerts.Text("\U0001F441", "Held account hunt", $"admin hold --report {account}",
            ("handle", handle), ("account", account), ("reserve", HuntReserve(h)), ("hunt", Invariant($"{h.Id}, ended {HuntTime(h.End ?? h.Start)}")),
            ("duration", Invariant($"{h.Seconds / 60:0} min")), ("kills", SpeciesCounts(KillsBy(con, h))), ("harvests", SpeciesCounts(h.HarvestsBy!)),
            ("gm$", Invariant($"{h.Gm:0}")), ("best trophy", TrophyText(h)),
            ("\u26A0 flags (hints, not proof; nothing is done by itself)", flags.Count > 0 ? string.Join("; ", flags) : null));
    }

    /// <summary>`admin hold --report`: the account's hunts that started in the last <paramref name="days"/> days, oldest first, each figure with the server's median of the reserve next to it. Null: the account is not held.</summary>
    public List<string>? HeldHuntReport(long account, int days)
    {
        long since;
        string reason;
        string? note;
        using (var store = Store.Open())
        {
            if (store.Rows("SELECT h.ts, h.reason, (SELECT n.ts || ' ' || n.note FROM held_notes n WHERE n.steam_id64 = h.steam_id64 ORDER BY n.id DESC LIMIT 1)"
                           + " FROM held_accounts h JOIN accounts a ON a.steam_id64 = h.steam_id64 WHERE a.id = ?", account).FirstOrDefault() is not { } hold)
                return null;
            (since, reason, note) = ((long)hold[0], (string)hold[1], hold[2] as string);
        }
        var lines = new List<string> { Invariant($"held account {account} ({Store.HandleOf(account)}), held since {HuntTime(since)}: {reason}") };
        if (note?.Split(' ', 2) is [var at, var text]) lines.Add(Invariant($"newest note {HuntTime(long.Parse(at, CultureInfo.InvariantCulture))}: {text}"));
        using var con = Con(account);
        var from = Clock() - days * 86400.0;
        var hunts = HuntsFigures(con, detail: true).Where(h => h.Start >= from).ToList();
        if (hunts.Count == 0)
        {
            lines.Add(Invariant($"no hunt in the last {days} days"));
            return lines;
        }
        var server = ServerFigures(account, hunts);
        lines.Add(Invariant($"in brackets: the median of the server's hunts of at least {FlagMinSeconds / 60} minutes by other accounts on the same reserve in the last {FlagDays} days; \u26A0 flags are hints, not proof"));
        foreach (var h in hunts)
        {
            var s = h.Reserve is { } r ? server.GetValueOrDefault(r) : null;
            string Median(double? value, string format = "0.#") => value is { } v ? v.ToString(format, CultureInfo.InvariantCulture) : "-";
            var rate = h.Seconds > 0 ? h.Harvests * 3600 / h.Seconds : 0;
            var flags = Flags(h, s, Shots(con, h));
            lines.Add(Invariant($"hunt {h.Id}\t{HuntTime(h.Start)}\t{HuntReserve(h)}\t{(h.End is null ? "open" : h.End >= since ? "held" : "before the hold")}")
                      + Invariant($"\t{h.Seconds / 60:0} min ({Median(s?.Seconds / 60, "0")})\tkills {SpeciesCounts(KillsBy(con, h))} ({Median(s?.Kills)})")
                      + Invariant($"\tharvests {SpeciesCounts(h.HarvestsBy!)} ({Median(s?.HarvestsPerHunt)}), {rate:0.#}/h ({Median(s?.Rate)})")
                      + Invariant($"\tgm$ {h.Gm:0} ({Median(s?.Gm, "0")})\tbest {TrophyText(h)} ({Median(s?.BestRating * 100, "0")}% of range)")
                      + (flags.Count > 0 ? "\t\u26A0 " + string.Join("; ", flags) : ""));
        }
        foreach (var (reserve, s) in server.OrderBy(r => r.Key))
            lines.Add(Invariant($"server\t{ReserveName(JsonValue.Create(reserve))}\t{s.Hunts} hunts\t95th percentile {s.RateP95:0.#} harvests/h\ttop-score trophies {(s.Harvests > 0 ? 100.0 * s.Top / s.Harvests : 0):0.#}% of {s.Harvests} harvests"));
        return lines;
    }

    static string HuntTime(double ts) => DateTimeOffset.FromUnixTimeSeconds((long)ts).ToString("u", CultureInfo.InvariantCulture);
    string HuntReserve(HuntFigures h) => h.Reserve is { } r ? ReserveName(JsonValue.Create(r)) : "none";
    string HuntSpecies(long species) => species < 0 ? "unknown" : BoardName(JsonValue.Create(species));
    string SpeciesCounts(Dictionary<long, int> by) =>
        by.Count == 0 ? "none" : string.Join(", ", by.OrderByDescending(s => s.Value).ThenBy(s => s.Key).Select(s => Invariant($"{HuntSpecies(s.Key)} {s.Value}")));
    string TrophyText(HuntFigures h) => h.Best is not { } score ? "none"
        : Invariant($"{score:0.##} {HuntSpecies(h.BestSpecies)}") + (h.BestRating is { } rating ? Invariant($", {rating * 100:0}% of its range") : "");

    /// <summary>The account's hunts, oldest first, with what their harvests give (`con` is the account's). <paramref name="detail"/> keeps what only the reported account needs.</summary>
    List<HuntFigures> HuntsFigures(Db con, bool detail)
    {
        List<HuntFigures> hunts = [.. con.Rows("SELECT id, reserve, start_ts, end_ts, last_seen, first_event FROM expeditions WHERE account_id = $a ORDER BY id").Select(r =>
        {
            var start = Convert.ToDouble(r[2]);
            double? end = r[3] is DBNull ? null : Convert.ToDouble(r[3]);
            var seen = r[4] is not DBNull;
            return new HuntFigures
            {
                Id = (long)r[0], Reserve = r[1] as long?, Start = start, End = end, Heartbeat = seen,
                Seconds = seen ? Math.Max(0, (end ?? Convert.ToDouble(r[4])) - start) : 0,  // as the server's playtime counts it (HuntingStats)
                FirstEvent = r[5] is long first ? first : long.MaxValue,
                HarvestsBy = detail ? [] : null, Shot = detail ? [] : null,
            };
        })];
        var next = long.MaxValue;
        for (var i = hunts.Count - 1; i >= 0; i--)
            (hunts[i].UntilEvent, next) = (next, Math.Min(next, hunts[i].FirstEvent));
        var byId = hunts.ToDictionary(h => h.Id);
        var paid = new Dictionary<long, double>();  // gm$ paid by kill, bonuses included
        foreach (var w in con.Rows("SELECT summary, amount FROM wallet_log WHERE account_id = $a AND currency = 'gm' AND amount > 0"))
            if ((string)w[0] is var summary && summary.StartsWith(RewardPrefix, StringComparison.Ordinal) && summary.EndsWith(')')
                && long.TryParse(summary.AsSpan(RewardPrefix.Length, summary.Length - RewardPrefix.Length - 1), out var kill))
                paid[kill] = paid.GetValueOrDefault(kill) + Convert.ToDouble(w[1]);
        foreach (var r in con.Rows("SELECT json_extract(h.body, '$.expedition_id'), k.kill_id, k.species, json_extract(h.body, '$.score')" + (detail ? ", k.individual, k.harvest" : "")
                                   + $" FROM kills k JOIN harvests h ON h.account_id = $a AND h.kill_id = k.kill_id WHERE k.account_id = $a AND {Facts.NotCarcass("h.body")} ORDER BY k.kill_id"))
        {
            if (r[0] is not long id || !byId.TryGetValue(id, out var hunt)) continue;
            var species = r[2] is long sp ? sp : -1;
            hunt.Harvests++;
            hunt.Gm += paid.GetValueOrDefault((long)r[1]);
            if (detail)
            {
                hunt.HarvestsBy![species] = hunt.HarvestsBy.GetValueOrDefault(species) + 1;
                hunt.Shot!.Add((r[4], (string)r[5]));
            }
            var score = r[3] is long or double ? Convert.ToDouble(r[3]) : 0;
            if (!(score > 0)) continue;
            double? rating = species is >= 0 and <= int.MaxValue && facts.Variants.TryGetValue((int)species, out var v) && v.Hi > v.Lo ? (score - v.Lo) / (v.Hi - v.Lo) : null;
            if (rating >= TopRating) hunt.Top++;
            // the best of different species: by its place in its species' range, then by the number
            if (hunt.Best is null || (rating ?? -1, score).CompareTo((hunt.BestRating ?? -1, hunt.Best.Value)) > 0)
                (hunt.Best, hunt.BestRating, hunt.BestSpecies) = (score, rating, species);
        }
        return hunts;
    }

    /// <summary>The animals killed in the hunt (event 2), by the species of each one's sighting.</summary>
    Dictionary<long, int> KillsBy(Db con, HuntFigures h)
    {
        var by = new Dictionary<long, int>();
        foreach (var r in con.Rows("SELECT id, body FROM events WHERE account_id = $a AND id > ? AND id <= ? AND event = 2", h.FirstEvent, h.UntilEvent))
        {
            long species = -1;
            try
            {
                if (LatestSighting(con, Parse(r[1])["individual"], (long)r[0]) is { } sighting)
                {
                    if (Facts.IsCarcassSighting(sighting.Body)) continue;
                    if (Py.IsNum(sighting.Body["species"])) species = Py.L(sighting.Body["species"]);
                }
            }
            catch (Exception e) when (e is not Microsoft.Data.Sqlite.SqliteException) { }  // a value a player sent: the kill counts, its species is unknown
            by[species] = by.GetValueOrDefault(species) + 1;
        }
        return by;
    }

    /// <summary>When and where the hunter fired the shot that killed each harvested animal of the hunt (the last hit: its receive time and `player_x`/`player_z`), oldest first.</summary>
    static List<(double Ts, double X, double Z)> Shots(Db con, HuntFigures h)
    {
        var shots = new List<(double Ts, double X, double Z)>(h.Shot!.Count);
        foreach (var (individual, harvest) in h.Shot)
            try
            {
                if (KillHitRows(con, Py.FromSql(individual), harvest) is [.., var (row, hit)] && Py.IsNum(hit["player_x"]) && Py.IsNum(hit["player_z"])
                    && con.Scalar("SELECT ts FROM events WHERE account_id = $a AND id = ?", row) is double ts)
                    shots.Add((ts, Py.D(hit["player_x"]), Py.D(hit["player_z"])));
            }
            catch (Exception e) when (e is not Microsoft.Data.Sqlite.SqliteException) { }  // a value a player sent: that shot is left out
        shots.Sort((a, b) => a.Ts.CompareTo(b.Ts));
        return shots;
    }

    static List<string> Flags(HuntFigures h, ReserveFigures? server, List<(double Ts, double X, double Z)> shots)
    {
        var flags = new List<string>();
        if (server is { Hunts: >= FlagMinServerHunts } && h.Seconds >= FlagMinSeconds && h.Harvests * 3600 / h.Seconds > server.RateP95)
            flags.Add(Invariant($"harvests per hour {h.Harvests * 3600 / h.Seconds:0.#}, above the server's 95th percentile {server.RateP95:0.#}"));
        if (server is { Harvests: >= FlagMinServerHarvests } && h.Top >= FlagMinTop && (double)h.Top / h.Harvests > FlagTopTimes * server.Top / server.Harvests)
            flags.Add(Invariant($"top-score trophies {h.Top} of {h.Harvests} harvests, the server's share is {100.0 * server.Top / server.Harvests:0.#}%"));
        var far = 0;
        double sum = 0, squares = 0;
        for (var i = 1; i < shots.Count; i++)
        {
            var (a, b) = (shots[i - 1], shots[i]);
            var gap = b.Ts - a.Ts;
            sum += gap;
            squares += gap * gap;
            if (gap <= FlagFarSeconds && Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Z - a.Z) * (b.Z - a.Z)) >= FlagFarMetres) far++;
        }
        if (shots.Count >= FlagRegularKills)
        {
            var gaps = shots.Count - 1;
            var mean = sum / gaps;
            var spread = Math.Sqrt(Math.Max(0, squares / gaps - mean * mean));
            if (mean >= FlagRegularGap && spread <= FlagRegularSpread * mean)
                flags.Add(Invariant($"{shots.Count} kills spaced regularly: every {mean:0} s, \u00B1{spread:0} s"));
        }
        if (far >= FlagFarPairs)
            flags.Add(Invariant($"{far} kills within {FlagFarSeconds:0} s of the one before and {FlagFarMetres:0} m or more from it"));
        return flags;
    }

    /// <summary>The server's figures of the reserves of these hunts, from every other account that hunted there in the last 14 days.</summary>
    Dictionary<long, ReserveFigures> ServerFigures(long except, List<HuntFigures> of)
    {
        var reserves = of.Where(h => h.Reserve is not null).Select(h => h.Reserve!.Value).ToHashSet();
        var found = new Dictionary<long, ReserveFigures>();
        if (reserves.Count == 0) return found;
        var since = Clock() - FlagDays * 86400.0;
        List<long> accounts;
        using (var store = Store.Open())
            accounts = [.. store.UncheckedRows(Invariant($"SELECT DISTINCT e.account_id FROM expeditions e JOIN accounts a ON a.id = e.account_id WHERE a.banned = 0 AND e.account_id <> {except} AND e.end_ts >= {since:R} AND e.reserve IN ({string.Join(',', reserves)})"))
                .Select(r => (long)r[0])];
        var population = new List<HuntFigures>();
        foreach (var account in accounts)
        {
            if (account == LocalAccount) continue;
            using var con = Con(account);
            var hunts = HuntsFigures(con, detail: false);
            var counted = hunts.Where(h => h.End >= since && h.Start >= PlaytimeSince && h.Seconds >= FlagMinSeconds && h.Reserve is { } r && reserves.Contains(r)).ToList();
            if (counted.Count == 0) continue;
            // the kills of all of them in one read of the account's death rows (index events_individual), each put into its hunt by the row ids
            var i = 0;
            foreach (var death in con.Rows("SELECT id FROM events WHERE account_id = $a AND event = 2 AND id > ? ORDER BY id", counted[0].FirstEvent))
            {
                var id = (long)death[0];
                while (i < counted.Count && counted[i].UntilEvent < id) i++;
                if (i == counted.Count) break;
                if (id > counted[i].FirstEvent) counted[i].Kills++;
            }
            population.AddRange(counted);
        }
        foreach (var on in population.GroupBy(h => h.Reserve!.Value))
        {
            var rates = on.Select(h => h.Harvests * 3600 / h.Seconds).Order().ToList();
            var ratings = on.Where(h => h.BestRating is not null).Select(h => h.BestRating!.Value).Order().ToList();
            found[on.Key] = new ReserveFigures(rates.Count, on.Sum(h => (long)h.Harvests), on.Sum(h => (long)h.Top),
                rates[(int)Math.Ceiling(0.95 * rates.Count) - 1],  // nearest rank
                Median([.. on.Select(h => h.Seconds).Order()]), Median([.. on.Select(h => (double)h.Kills).Order()]), Median([.. on.Select(h => (double)h.Harvests).Order()]),
                Median(rates), Median([.. on.Select(h => h.Gm).Order()]), ratings.Count > 0 ? Median(ratings) : null);
        }
        return found;

        static double Median(List<double> sorted) => (sorted[(sorted.Count - 1) / 2] + sorted[sorted.Count / 2]) / 2;
    }
}
