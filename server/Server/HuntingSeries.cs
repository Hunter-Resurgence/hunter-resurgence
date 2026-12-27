// The hunting statistics over time: `GET /stats/hunting/daily`, `/now` and `/more`, the operator's `GET /admin/hunting/daily` and the CSV export (docs/server.md#server-playtime-and-hunting-statistics).
// The same hunts, harvests and payments as HuntingStats.cs, cut into UTC days. The records below are sent as they are; the launcher's copies are src/Services/Contracts/HuntingSeries.cs.
using System.Globalization;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed record StatsDay(DateOnly Day, bool Hidden, bool Partial, double? Hours = null, int? Hunters = null, int? Hunts = null, int? Harvests = null,
    double? BasePerHour = null, double? PaidPerHour = null, double? BasePerHarvest = null, double? PaidPerHarvest = null,
    double? MedianBasePerHour = null, double? MedianPaidPerHour = null, double? HarvestsPerHour = null, double? Base = null, double? Paid = null);
public sealed record StatsMarker(DateTimeOffset At, DateTimeOffset? End, string Kind, string Title, double? Multiplier = null, long? Species = null, long? Reserve = null, long? Issue = null, long? Id = null);
public sealed record StatsDaily(DateOnly From, DateOnly To, DateOnly Since, IReadOnlyList<StatsDay> Days, IReadOnlyList<StatsMarker> Markers);
public sealed record StatsTotal(double? BasePerHour, double? BasePerHarvest, double? HarvestsPerHour, double Hours, int Hunters);
public sealed record StatsNowRow(long Id, string Name, bool Hidden, double? BasePerHour, double? Before, IReadOnlyList<double?> Line, StatsTotal? Since = null);
public sealed record StatsPair(long Species, long Reserve, double BasePerHour);
public sealed record StatsNow(DateOnly From, DateOnly To, StatsNowRow Server, IReadOnlyList<StatsNowRow> Reserves, IReadOnlyList<StatsNowRow> Species, IReadOnlyList<StatsPair> Pairs);
public sealed record StatsShare(long Species, IReadOnlyList<double?> Share);
public sealed record StatsRareWeek(DateOnly Monday, long Species, int Furs, int Trophies, bool Partial);
public sealed record StatsHunterDay(DateOnly Day, int? New, int? Returning, bool Partial);
public sealed record StatsMore(IReadOnlyList<double> HoursByWeekHour, IReadOnlyList<int> HiddenWeekHours, IReadOnlyList<StatsShare> Shares, IReadOnlyList<StatsRareWeek> Rare, IReadOnlyList<StatsHunterDay> Hunters);

/// <summary>What a daily series is asked for; null: the default (the last 30 days up to today, every reserve and species).</summary>
public sealed record StatsQuery(DateOnly? From = null, DateOnly? To = null, long? Reserve = null, long? Species = null)
{
    /// <summary>The query of the texts `from`, `to` (yyyy-MM-dd), `reserve` and `species` (ids), each optional; null when one is not what it says, with <paramref name="problem"/>.</summary>
    public static StatsQuery? Parse(string? from, string? to, string? reserve, string? species, out string problem)
    {
        var wrong = "";
        DateOnly? Date(string? text, string name)
        {
            if (string.IsNullOrEmpty(text)) return null;
            if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) return day;
            wrong = $"{name}: a date as yyyy-MM-dd";
            return null;
        }
        long? Id(string? text, string name)
        {
            if (string.IsNullOrEmpty(text)) return null;
            if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id)) return id;
            wrong = $"{name}: a whole number";
            return null;
        }
        var query = new StatsQuery(Date(from, "from"), Date(to, "to"), Id(reserve, "reserve"), Id(species, "species"));
        problem = wrong;
        return wrong.Length == 0 ? query : null;
    }
}

/// <summary>`admin hunting daily --csv`: the series with the operator's figures (no floor) as a file for spreadsheets, `-` for the standard output; without `--from`, from the server's first day.</summary>
public sealed record HuntingExport(string Target, StatsQuery Query)
{
    public const string Usage = "Usage: admin hunting daily --csv <file, or - for the output> [--from <date>] [--to <date>] [--reserve <id>] [--species <id>]";

    /// <summary>The words after `admin hunting daily`; null when they are not that, with what is wrong.</summary>
    public static HuntingExport? Parse(string[] a, out string problem)
    {
        problem = Usage;
        var options = new Dictionary<string, string>();
        for (var i = 0; i < a.Length; i += 2)
            if (i + 1 >= a.Length || a[i] is not ("--csv" or "--from" or "--to" or "--reserve" or "--species") || !options.TryAdd(a[i], a[i + 1])) return null;
        if (!options.TryGetValue("--csv", out var target)) return null;
        var query = StatsQuery.Parse(options.GetValueOrDefault("--from"), options.GetValueOrDefault("--to"), options.GetValueOrDefault("--reserve"), options.GetValueOrDefault("--species"), out var wrong);
        if (query is null) problem = "--" + wrong;
        return query is null ? null : new(target, query);
    }

    /// <summary>Writes the file; 0, or 1 when it cannot be written.</summary>
    public int Write(State state, TextWriter output, TextWriter error)
    {
        var days = state.HuntingDays(Query with { From = Query.From ?? DateOnly.MinValue }, operatorView: true).Days;
        var lines = days.Select(d => string.Join(',', new IFormattable?[]
        {
            d.Hours, d.Hunters, d.Hunts, d.Harvests, d.Base, d.Paid, d.BasePerHour, d.PaidPerHour, d.BasePerHarvest, d.PaidPerHarvest, d.MedianBasePerHour, d.MedianPaidPerHour, d.HarvestsPerHour,
        }.Select(v => v?.ToString(null, CultureInfo.InvariantCulture)).Prepend(d.Partial ? "true" : "false").Prepend(d.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))))
            .Prepend("day,partial,hours,hunters,hunts,harvests,base,paid,basePerHour,paidPerHour,basePerHarvest,paidPerHarvest,medianBasePerHour,medianPaidPerHour,harvestsPerHour");
        if (Target == "-")
        {
            foreach (var line in lines) output.WriteLine(line);
            return 0;
        }
        try { File.WriteAllLines(Target, lines); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"{Target}: not written: {e.Message}");
            return 1;
        }
        output.WriteLine($"{days.Count} days written to {Path.GetFullPath(Target)}");
        return 0;
    }
}

public sealed partial class State
{
    const int DaySeconds = 86400;

    /// <summary>The days of the last week, of the week before and of the line of <see cref="HuntingLastWeek"/>, of <see cref="HuntingMoreViews"/>, and of its hours of the week (whole weeks, so every weekday counts as often).</summary>
    const int WeekDays = 7, LineDays = 30, HeatDays = 4 * WeekDays;

    static readonly DateOnly Epoch = new(1970, 1, 1);

    static long UtcDayOf(double unix) => (long)Math.Floor(unix / DaySeconds);
    static DateOnly DateOf(long day) => Epoch.AddDays((int)day);

    /// <summary>The harvests of one account, reserve and species on a day.</summary>
    sealed class SeriesHarvests
    {
        public int Harvests, Furs, Trophies;
        public double Paid, Base;
    }

    /// <summary>One day's hunting, account by account: the playtime and the hunts on each reserve, the harvests by reserve and species, and the playtime in each UTC hour (only on the <see cref="HeatDays"/> full days before today).
    /// Not changed after <see cref="KeptSeries"/> hands it out.</summary>
    sealed class DayFacts
    {
        public Dictionary<(long Account, long Reserve), (double Seconds, int Hunts)> Time { get; init; } = [];
        public Dictionary<(long Account, long Reserve, long Species), SeriesHarvests> Kills { get; init; } = [];
        public Dictionary<long, double[]> Clock { get; init; } = [];
    }

    /// <summary>What one hunter has in a group (a day, a filter): the figures of a group are the sums, its hunters the count.</summary>
    sealed class Tallied
    {
        public double Seconds, Paid, Base;
        public int Hunts, Harvests;
    }

    sealed record Series(double At, long Today, long FinalBefore, double Since, HashSet<long> Accounts, HashSet<long> Banned, Dictionary<long, DayFacts> Days)
    {
        /// <summary>The answers of <see cref="HuntingLastWeek"/> and <see cref="HuntingMoreViews"/> over these days, each worked out once, when first asked for.</summary>
        public Lazy<StatsNow> LastWeek = null!;
        public Lazy<StatsMore> More = null!;
    }

    readonly object seriesGate = new();
    Series? series;

    /// <summary>The days since <see cref="PlaytimeSince"/>. A day that ended more than <see cref="HuntingTtl"/> before a computation is computed once; the rest (today) at most once in <see cref="HuntingTtl"/>, or when the UTC day changes.
    /// Everything is computed again when `playtime_since` changes, or an account is banned, unbanned or gone (its days must go). A payment made later for an old harvest (`admin rescore`) shows after a restart.
    /// ponytail: in memory, one connection per account like <see cref="KeptHunting"/>; a `stats_daily` table if a start's first request gets slow.</summary>
    Series KeptSeries()
    {
        lock (seriesGate)
        {
            var now = Clock();
            var today = UtcDayOf(now);
            if (series is { } kept && kept.Since == PlaytimeSince && kept.Today == today && now >= kept.At && now - kept.At < HuntingTtl.TotalSeconds) return kept;
            var since = PlaytimeSince;
            HashSet<long> accounts, banned;
            using (var con = Store.Open())
            {
                accounts = [.. con.Rows("SELECT id FROM accounts WHERE banned = 0 AND id IS NOT ?", LocalAccount).Select(r => (long)r[0])];
                banned = [.. con.Rows("SELECT id FROM accounts WHERE banned <> 0").Select(r => (long)r[0])];
            }
            var full = series is null || series.Since != since || series.Today > today || !series.Banned.SetEquals(banned) || !series.Accounts.IsSubsetOf(accounts);
            var from = full ? UtcDayOf(since) : series!.FinalBefore;
            var clockFrom = today - HeatDays;
            var days = full ? [] : series!.Days.Where(d => d.Key < from).ToDictionary(d => d.Key,
                d => d.Key >= clockFrom || d.Value.Clock.Count == 0 ? d.Value : new DayFacts { Time = d.Value.Time, Kills = d.Value.Kills });
            foreach (var account in accounts)
            {
                using var con = Con(account);
                CollectDays(con, account, from, today, days);
            }
            var computed = new Series(now, today, UtcDayOf(now - HuntingTtl.TotalSeconds), since, accounts, banned, days);
            computed.LastWeek = new(() => LastWeek(computed));
            computed.More = new(() => MoreViews(computed));
            return series = computed;
        }
    }

    /// <summary>Adds the account's hunting of the days from <paramref name="from"/> on: a hunt's seconds are split over the UTC days (and hours) it covered, a harvest counts on the day of its kill.</summary>
    void CollectDays(Db con, long account, long from, long today, Dictionary<long, DayFacts> days)
    {
        // a day of slack: a harvest the heartbeat brought after its hunt had closed
        var hunts = ServerHunts(con, endingFrom: (from - 1) * DaySeconds).Where(h => h.Reserve is not null).ToDictionary(h => h.Id);
        if (hunts.Count == 0) return;
        DayFacts On(long day) => days.TryGetValue(day, out var found) ? found : days[day] = new DayFacts();

        foreach (var hunt in hunts.Values)
        {
            var at = Math.Max(hunt.Start, from * DaySeconds);
            var end = hunt.Start + hunt.Seconds;
            var counted = -1L;
            while (at < end)
            {
                var day = UtcDayOf(at);
                var hour = (int)(at - day * DaySeconds) / 3600;
                var next = Math.Min(end, day * DaySeconds + (hour + 1) * 3600.0);
                var on = On(day);
                var key = (account, hunt.Reserve!.Value);
                var (seconds, count) = on.Time.GetValueOrDefault(key);
                on.Time[key] = (seconds + next - at, counted == day ? count : count + 1);
                counted = day;
                if (day >= today - HeatDays && day < today)
                {
                    if (!on.Clock.TryGetValue(account, out var clock)) on.Clock[account] = clock = new double[24];
                    clock[hour] += next - at;
                }
                at = next;
            }
        }

        var takes = new Dictionary<long, SeriesHarvests>();  // by kill, for its payments
        foreach (var r in con.Rows("SELECT k.kill_id, k.species, json_extract(h.body, '$.expedition_id'), json_extract(h.body, '$.timestamp'), json_extract(h.body, '$.texture_id'), json_extract(h.body, '$.score')"
                                   + " FROM harvests h CROSS JOIN kills k ON k.account_id = $a AND k.kill_id = h.kill_id WHERE h.account_id = $a"
                                   + $" AND json_extract(h.body, '$.expedition_id') IN (SELECT value FROM json_each(?)) AND {Facts.NotCarcass("h.body")}", System.Text.Json.JsonSerializer.Serialize(hunts.Keys)))
        {
            if (r[1] is not long species || r[2] is not long id || !hunts.TryGetValue(id, out var hunt) || r[3] is not string { Length: >= 10 } stamp
                || !DateOnly.TryParseExact(stamp.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) continue;
            var day = (long)(date.DayNumber - Epoch.DayNumber);
            if (day < from) continue;
            var on = On(day);
            var key = (account, hunt.Reserve!.Value, species);
            if (!on.Kills.TryGetValue(key, out var take)) on.Kills[key] = take = new SeriesHarvests();
            take.Harvests++;
            if (r[4] is long coat && facts.IsRareCoat(species, coat)) take.Furs++;
            var score = r[5] is long or double ? Convert.ToDouble(r[5]) : 0;
            if (score > 0 && species is >= 0 and <= int.MaxValue && facts.Variants.TryGetValue((int)species, out var v) && v.Hi > v.Lo && (score - v.Lo) / (v.Hi - v.Lo) >= TopRating) take.Trophies++;
            takes[(long)r[0]] = take;
        }
        if (takes.Count == 0) return;
        foreach (var w in con.Rows("SELECT summary, amount, COALESCE(base, amount) FROM wallet_log WHERE account_id = $a AND currency = 'gm' AND amount > 0 AND summary IN (SELECT value FROM json_each(?))",
                                   System.Text.Json.JsonSerializer.Serialize(takes.Keys.Select(k => $"{RewardPrefix}{k})"))))
        {
            var summary = (string)w[0];
            var take = takes[long.Parse(summary.AsSpan(RewardPrefix.Length, summary.Length - RewardPrefix.Length - 1), CultureInfo.InvariantCulture)];
            take.Paid += Convert.ToDouble(w[1]);
            take.Base += Convert.ToDouble(w[2]);
        }
    }

    /// <summary>Adds a day to the groups <paramref name="of"/> picks for (species, reserve), -1 for all of them; null: not asked for. A species' playtime is that day's on the reserves where the hunter harvested it.</summary>
    static void Tally(DayFacts day, Func<long, long, Dictionary<long, Tallied>?> of)
    {
        foreach (var ((account, reserve), (seconds, hunts)) in day.Time)
        {
            Add(of(-1, -1), account, seconds, hunts, null);
            Add(of(-1, reserve), account, seconds, hunts, null);
        }
        foreach (var ((account, reserve, species), take) in day.Kills)
        {
            var (seconds, hunts) = day.Time.GetValueOrDefault((account, reserve));
            Add(of(-1, -1), account, 0, 0, take);
            Add(of(-1, reserve), account, 0, 0, take);
            Add(of(species, -1), account, seconds, hunts, take);
            Add(of(species, reserve), account, seconds, hunts, take);
        }

        static void Add(Dictionary<long, Tallied>? group, long account, double seconds, int hunts, SeriesHarvests? take)
        {
            if (group is null) return;
            if (!group.TryGetValue(account, out var own)) group[account] = own = new Tallied();
            own.Seconds += seconds;
            own.Hunts += hunts;
            if (take is null) return;
            own.Harvests += take.Harvests;
            own.Paid += take.Paid;
            own.Base += take.Base;
        }
    }

    static double? Rate(double amount, double by) => by > 0 ? Math.Round(amount / by, 2) : null;

    static double? BasePerHour(Dictionary<long, Tallied>? group) =>
        group is null || group.Count < HuntingMinPlayers ? null : Rate(group.Values.Sum(o => o.Base) * 3600, group.Values.Sum(o => o.Seconds));

    /// <summary>The median of the hunters' own figures; null with fewer than <paramref name="min"/> (or none).</summary>
    static double? Median(IEnumerable<double> values, int min)
    {
        double[] sorted = [.. values.Order()];
        return sorted.Length == 0 || sorted.Length < min ? null : Math.Round((sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2, 2);
    }

    static StatsDay DayRow(DateOnly date, bool partial, Dictionary<long, Tallied> group, int min)
    {
        if (group.Count < min) return new(date, true, partial);
        var (seconds, paid, baseGm, hunts, harvests) = (0.0, 0.0, 0.0, 0, 0);
        foreach (var o in group.Values) (seconds, paid, baseGm, hunts, harvests) = (seconds + o.Seconds, paid + o.Paid, baseGm + o.Base, hunts + o.Hunts, harvests + o.Harvests);
        var timed = group.Values.Where(o => o.Seconds > 0);
        return new(date, false, partial, Math.Round(seconds / 3600, 2), group.Count, hunts, harvests,
            Rate(baseGm * 3600, seconds), Rate(paid * 3600, seconds), Rate(baseGm, harvests), Rate(paid, harvests),
            Median(timed.Select(o => o.Base * 3600 / o.Seconds), min), Median(timed.Select(o => o.Paid * 3600 / o.Seconds), min),
            Rate(harvests * 3600.0, seconds), Math.Round(baseGm, 2), Math.Round(paid, 2));
    }

    /// <summary>One row per UTC day of the query's range, never before `playtime_since` and never after today, oldest first, with the markers of that range. A day with fewer than <see cref="HuntingMinPlayers"/> hunters
    /// (under the query's reserve and species) is hidden; <paramref name="operatorView"/>: no floor.</summary>
    public StatsDaily HuntingDays(StatsQuery query, bool operatorView = false, string? lang = null)
    {
        var kept = KeptSeries();
        var since = UtcDayOf(kept.Since);
        var to = query.To is { } t ? Math.Min(t.DayNumber - Epoch.DayNumber, kept.Today) : kept.Today;
        var from = Math.Max(query.From is { } f ? f.DayNumber - Epoch.DayNumber : to - (LineDays - 1), since);
        var min = operatorView ? 0 : HuntingMinPlayers;
        var (species, reserve) = (query.Species ?? -1, query.Reserve ?? -1);
        var days = new List<StatsDay>();
        for (var day = from; day <= to; day++)
        {
            var group = new Dictionary<long, Tallied>();
            if (kept.Days.TryGetValue(day, out var facts)) Tally(facts, (s, r) => s == species && r == reserve ? group : null);
            days.Add(DayRow(DateOf(day), day == kept.Today, group, min));
        }
        return new(DateOf(from), DateOf(to), DateOf(since), days, StatsMarkersIn(from, to, query.Reserve, query.Species, MissionTexts.Code(lang)));
    }

    /// <summary>The markers of the days <paramref name="from"/> to <paramref name="to"/>, up to now: the operator's (the settings' `stats_markers`; with a filter, those for everyone or for that species or reserve),
    /// every harvest bonus period and event (`events_log`) and every store sale of the settings that overlaps them.</summary>
    List<StatsMarker> StatsMarkersIn(long from, long to, long? reserve, long? species, string? language)
    {
        long start = from * DaySeconds, end = Math.Min((to + 1) * DaySeconds, (long)Clock() + 1);
        if (end <= start) return [];
        static DateTimeOffset At(long unix) => DateTimeOffset.FromUnixTimeSeconds(unix);
        var markers = new List<StatsMarker>(statsMarkers.Where(m => m.At >= start && m.At < end && (species is null || m.Species is null || m.Species == species) && (reserve is null || m.Reserve is null || m.Reserve == reserve))
            .Select(m => new StatsMarker(At(m.At), null, m.Kind, m.TitleIn(language), null, m.Species, m.Reserve, m.Issue, m.Id)));
        using (var con = Store.Open())
        {
            // a mission reward bonus is no marker: the figures count no mission reward, and the bonus band would draw it as what harvests paid
            markers.AddRange(con.Rows("SELECT name, start_ts, end_ts, multiplier FROM events_log WHERE end_ts > ? AND start_ts < ? AND (multiplier IS NULL OR applies_to = ?)", start, end, RewardEvents.HarvestGm)
                .Select(r => new StatsMarker(At((long)r[1]), At((long)r[2]), "bonus", (string)r[0], r[3] as double?)));
        }
        markers.AddRange(sales.Sales.SelectMany(sale => sale.Runs(EventWindows).Where(run => run.Start < end && run.End > start)
            .Select(run => new StatsMarker(At(run.Start), At(run.End), "sale", sale.Name))));
        // the page numbers them in this order: the id before the title, which differs per language
        return [.. markers.OrderBy(m => m.At).ThenBy(m => m.Id).ThenBy(m => m.Title, StringComparer.Ordinal)];
    }

    /// <summary>Base gm$ per hour of the last <see cref="WeekDays"/> full days against the <see cref="WeekDays"/> before, for the server, each reserve and each species, with a line of the last <see cref="LineDays"/> full days;
    /// each species in a reserve over the last week; and each species' figures since the server opened. A row for every reserve and species with hunts or a marker, so ids resolve to names; a figure with fewer than
    /// <see cref="HuntingMinPlayers"/> hunters is null.</summary>
    public StatsNow HuntingLastWeek()
    {
        var answer = KeptSeries().LastWeek.Value;
        // not part of the kept answer: the species or reserve of a marker set since then resolves to its name at once
        var now = (long)Clock() + 1;
        var marked = statsMarkers.Where(m => m.At < now).ToList();
        var reserveRows = WithMarked(answer.Reserves, marked.Select(m => m.Reserve), id => ReserveName(JsonValue.Create(id)));
        var speciesRows = WithMarked(answer.Species, marked.Select(m => m.Species), id => BoardName(JsonValue.Create(id)));
        return reserveRows == answer.Reserves && speciesRows == answer.Species ? answer : answer with { Reserves = reserveRows, Species = speciesRows };
    }

    /// <summary>The rows, with an empty one for each marked id that has no hunts.</summary>
    static IReadOnlyList<StatsNowRow> WithMarked(IReadOnlyList<StatsNowRow> rows, IEnumerable<long?> marked, Func<long, string> name)
    {
        var missing = marked.OfType<long>().Distinct().Where(id => rows.All(r => r.Id != id)).ToList();
        return missing.Count == 0 ? rows : [.. rows.Concat(missing.Select(id => new StatsNowRow(id, name(id), true, null, null, new double?[LineDays]))).OrderBy(r => r.Name, StringComparer.Ordinal)];
    }

    StatsNow LastWeek(Series kept)
    {
        var first = kept.Today - LineDays;
        var lines = new Dictionary<(long, long), double?[]>();
        var week = new Dictionary<(long, long), Dictionary<long, Tallied>>();
        var before = new Dictionary<(long, long), Dictionary<long, Tallied>>();
        var opened = new Dictionary<(long, long), Dictionary<long, Tallied>>();  // the species, over every day, today included
        foreach (var (number, facts) in kept.Days)
        {
            var i = (int)(number - first);  // on the line: 0 to LineDays - 1
            var day = new Dictionary<(long Species, long Reserve), Dictionary<long, Tallied>>();
            Tally(facts, (s, r) => day.TryGetValue((s, r), out var group) ? group : day[(s, r)] = []);
            foreach (var (key, group) in day)
            {
                if (key.Species >= 0 && key.Reserve < 0) AddUp(opened, key, group);
                if (i is < 0 or >= LineDays) continue;
                if (key.Species < 0 || key.Reserve < 0)
                    (lines.TryGetValue(key, out var line) ? line : lines[key] = new double?[LineDays])[i] = BasePerHour(group);
                if (i >= LineDays - 2 * WeekDays) AddUp(i >= LineDays - WeekDays ? week : before, key, group);
            }
        }

        static void AddUp(Dictionary<(long, long), Dictionary<long, Tallied>> into, (long, long) key, Dictionary<long, Tallied> group)
        {
            if (!into.TryGetValue(key, out var sum)) into[key] = sum = [];
            foreach (var (account, own) in group)
            {
                if (!sum.TryGetValue(account, out var total)) sum[account] = total = new Tallied();
                total.Seconds += own.Seconds;
                total.Base += own.Base;
                total.Harvests += own.Harvests;
            }
        }

        // the same hours as the week's and the line's: those of the days the hunter harvested the species
        static StatsTotal? SinceOpening(Dictionary<long, Tallied>? group)
        {
            if (group is null || group.Count < HuntingMinPlayers) return null;
            var (seconds, baseGm, harvests) = (0.0, 0.0, 0);
            foreach (var o in group.Values) (seconds, baseGm, harvests) = (seconds + o.Seconds, baseGm + o.Base, harvests + o.Harvests);
            return new(Rate(baseGm * 3600, seconds), Rate(baseGm, harvests), Rate(harvests * 3600.0, seconds), Math.Round(seconds / 3600, 2), group.Count);
        }

        StatsNowRow Row(long id, string name, (long, long) key)
        {
            var group = week.GetValueOrDefault(key);
            var hidden = group is null || group.Count < HuntingMinPlayers;
            return new(id, name, hidden, BasePerHour(group), hidden ? null : BasePerHour(before.GetValueOrDefault(key)), lines.GetValueOrDefault(key) ?? new double?[LineDays],
                SinceOpening(opened.GetValueOrDefault(key)));
        }

        var reserveIds = kept.Days.Values.SelectMany(d => d.Time.Keys.Select(k => k.Reserve).Concat(d.Kills.Keys.Select(k => k.Reserve))).ToHashSet();
        var speciesIds = kept.Days.Values.SelectMany(d => d.Kills.Keys.Select(k => k.Species)).ToHashSet();
        var pairs = week.Where(g => g.Key.Item1 >= 0 && g.Key.Item2 >= 0)
            .Select(g => (g.Key, Rate: BasePerHour(g.Value))).Where(p => p.Rate is not null)
            .Select(p => new StatsPair(p.Key.Item1, p.Key.Item2, p.Rate!.Value)).OrderBy(p => p.Species).ThenBy(p => p.Reserve);
        return new(DateOf(kept.Today - WeekDays), DateOf(kept.Today - 1), Row(0, "", (-1, -1)),
            [.. reserveIds.Select(id => Row(id, ReserveName(JsonValue.Create(id)), (-1, id))).OrderBy(r => r.Name, StringComparer.Ordinal)],
            [.. speciesIds.Select(id => Row(id, BoardName(JsonValue.Create(id)), (id, -1))).OrderBy(r => r.Name, StringComparer.Ordinal)],
            [.. pairs]);
    }

    /// <summary>The other views: playtime by hour of the week over the last <see cref="HeatDays"/> full days; over the last <see cref="LineDays"/> days with today, the share of the six most harvested species per day, rare fur coats
    /// and top-score trophies per week (the weeks that touch those days, each whole) and new and returning hunters per day. A cell of hours, a species' share of a day, a week's row and a day's hunters each need
    /// <see cref="HuntingMinPlayers"/> hunters.</summary>
    public StatsMore HuntingMoreViews() => KeptSeries().More.Value;

    StatsMore MoreViews(Series kept)
    {
        var first = kept.Today - (LineDays - 1);
        IEnumerable<(long Day, DayFacts Facts)> Days(long from)
        {
            for (var day = from; day <= kept.Today; day++)
                if (kept.Days.TryGetValue(day, out var facts)) yield return (day, facts);
        }
        static long Monday(long day) => day - ((int)DateOf(day).DayOfWeek + 6) % 7;

        var hours = new double[7 * 24];
        var inCell = Enumerable.Range(0, hours.Length).Select(_ => new HashSet<long>()).ToArray();
        foreach (var (day, facts) in kept.Days)  // only the days of the hours of the week have a clock
        {
            var offset = (int)(day - Monday(day)) * 24;
            foreach (var (account, clock) in facts.Clock)
                for (var h = 0; h < 24; h++)
                    if (clock[h] > 0)
                    {
                        hours[offset + h] += clock[h] / 3600;
                        inCell[offset + h].Add(account);
                    }
        }
        var hidden = Enumerable.Range(0, hours.Length).Where(i => inCell[i].Count < HuntingMinPlayers).ToList();
        foreach (var i in hidden) hours[i] = 0;
        for (var i = 0; i < hours.Length; i++) hours[i] = Math.Round(hours[i], 2);

        // species -> (harvests, who harvested it) of each day, and over all of them
        var perDay = new Dictionary<long, (int Harvests, HashSet<long> Hunters, Dictionary<long, (int Harvests, HashSet<long> Hunters)> Species)>();
        var overall = new Dictionary<long, (int Harvests, HashSet<long> Hunters)>();
        static void Count(Dictionary<long, (int Harvests, HashSet<long> Hunters)> by, long species, long account, int harvests)
        {
            var (n, who) = by.TryGetValue(species, out var found) ? found : (0, []);
            who.Add(account);
            by[species] = (n + harvests, who);
        }
        foreach (var (day, facts) in Days(first))
        {
            var (total, hunters, by) = (0, new HashSet<long>(), new Dictionary<long, (int, HashSet<long>)>());
            foreach (var ((account, _, species), take) in facts.Kills)
            {
                total += take.Harvests;
                hunters.Add(account);
                Count(by, species, account, take.Harvests);
                Count(overall, species, account, take.Harvests);
            }
            perDay[day] = (total, hunters, by);
        }
        var shares = overall.Where(s => s.Value.Hunters.Count >= HuntingMinPlayers).OrderByDescending(s => s.Value.Harvests).ThenBy(s => s.Key).Take(6)
            .Select(s => new StatsShare(s.Key, [.. Enumerable.Range(0, LineDays).Select(i =>
            {
                if (!perDay.TryGetValue(first + i, out var day) || day.Hunters.Count < HuntingMinPlayers) return (double?)null;
                if (!day.Species.TryGetValue(s.Key, out var of)) return 0;
                return of.Hunters.Count < HuntingMinPlayers ? null : Math.Round(100.0 * of.Harvests / day.Harvests, 1);
            })])).ToList();

        var weeks = new Dictionary<(long Monday, long Species), (int Furs, int Trophies, HashSet<long> Hunters)>();
        foreach (var (day, facts) in Days(Monday(first)))
            foreach (var ((account, _, species), take) in facts.Kills)
            {
                var key = (Monday(day), species);
                var (furs, trophies, who) = weeks.TryGetValue(key, out var found) ? found : (0, 0, []);
                who.Add(account);
                weeks[key] = (furs + take.Furs, trophies + take.Trophies, who);
            }
        var rare = weeks.Where(w => w.Value.Hunters.Count >= HuntingMinPlayers && w.Value.Furs + w.Value.Trophies > 0).OrderBy(w => w.Key.Monday).ThenBy(w => w.Key.Species)
            .Select(w => new StatsRareWeek(DateOf(w.Key.Monday), w.Key.Species, w.Value.Furs, w.Value.Trophies, w.Key.Monday + 6 >= kept.Today)).ToList();

        static IEnumerable<long> HuntersOf(DayFacts facts) => facts.Time.Keys.Select(k => k.Account).Concat(facts.Kills.Keys.Select(k => k.Account)).Distinct();
        var firstDay = new Dictionary<long, long>();
        foreach (var (day, facts) in kept.Days.OrderBy(d => d.Key))
            foreach (var account in HuntersOf(facts))
                firstDay.TryAdd(account, day);
        var people = Enumerable.Range(0, LineDays).Select(i =>
        {
            var day = first + i;
            long[] on = kept.Days.TryGetValue(day, out var facts) ? [.. HuntersOf(facts)] : [];
            var fresh = on.Count(a => firstDay[a] == day);
            return on.Length < HuntingMinPlayers ? new StatsHunterDay(DateOf(day), null, null, day == kept.Today) : new(DateOf(day), fresh, on.Length - fresh, day == kept.Today);
        }).ToList();

        return new(hours, hidden, shares, rare, people);
    }
}
