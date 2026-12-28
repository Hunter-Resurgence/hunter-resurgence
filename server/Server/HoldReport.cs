// The hunt report and the flags of held accounts (docs/server.md#operator-holds): the `Held account hunt` line after each hunt and `admin hold --report`.
// Everything is read from what a hunt stored, outside any transaction of the game's requests; the one write is the mark `expeditions.held_reported`.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using static System.FormattableString;

namespace Resurgence.Server;

public sealed partial class State
{
    // The flags' rules (a flag is a hint for the operator, not proof; nothing is done by itself). Server hunts: on the same reserve, at least 20 minutes long, of accounts not held, banned or locked,
    // of the last FlagDays days as of now and not of the hunt's time, so the flags of an old hunt in `hold --report` can probably differ from those of its own line.
    // `harvests per hour`: the hunt lasted 20 minutes or more, there are 20 server hunts or more on the reserve, and its harvests per hour are above their 95th percentile (nearest rank).
    // `top-score trophies`: 3 harvests or more of the hunt score in the top tenth of their species' score range (`variants` of the facts file), their share more than 3 times the share in the
    //   server's hunts, which have 50 harvests or more.
    // `regular spacing`: 6 kills or more, on average 60 s or more apart, with a standard deviation of the gaps of at most 15 % of the average.
    // `far apart`: 2 kills or more came 120 s or less after the one before, 600 m or more from it and faster than 30 m/s (MaxSpeed with a margin), the shots taken one heartbeat (20 s) further apart than the times say.
    // For the spacing rules a kill is its last hit at the time the server received it: heartbeats come about every 20 s, so a gap is that rough. A fast travel to a tent or lodge looks like `far apart`.
    // The review channel is outside the 14-day clearing of addresses and the 30-day clearing of logs: a message with a held account's address stays until the operator deletes it. The players are told so
    // in general, in `Data.Keep.Text` and `Data.Delete.Records` (src/Ui/Strings.resx and its translations); an alert that holds something new about a player may need that text changed too.
    const int FlagDays = 14, FlagMinSeconds = 20 * 60, FlagMinServerHunts = 20, FlagMinServerHarvests = 50, FlagMinTop = 3, FlagRegularKills = 6, FlagFarPairs = 2;
    const double TopRating = 0.9, FlagTopTimes = 3, FlagRegularGap = 60, FlagRegularSpread = 0.15, FlagFarSeconds = 120, FlagFarMetres = 600,
        FlagFarSpeed = 1.2 * MaxSpeed;  // faster than anyone drives, with a margin

    // the hunt lines: at most these a sweep (a Discord webhook takes 30 messages a minute, and the other alerts share it), so many tries for one that fails, and how long one line may be (Discord takes 2,000 characters)
    // Known: a line can be posted more than once: after a crash or stop between the post and the mark, and each time the channel takes it but answers only after the 10 s timeout (up to HuntLineTries, about half an hour; a restart starts the count again).
    const int HuntLinesPerSweep = 5, HuntLineTries = 60, HuntLineMax = 1900, HuntLineSpecies = 8;
    const int HuntLineSilence = 10 * 60;  // a hunt closed for silence is reported after this many seconds of it: until then a late heartbeat may well reopen it

    /// <summary>Posts the hunt line of a held account and says why it was not accepted (null: it was); unset: nothing is reported.</summary>
    public Func<string, Task<string?>>? HuntPost { get; set; }

    readonly Dictionary<(long Account, long Hunt), int> huntTries = [];  // the lines that failed; the sweep's alone, which never runs twice at once, as the next
    readonly Dictionary<(long Account, long Hunt), double> huntUnmarked = [];  // the lines that are out (or given up) whose mark could not be written yet: the end each had

    /// <summary>A closed hunt whose line is due: it ended at <c>End</c>; <c>Posted</c> is the end an earlier line of it had, 0 without one.</summary>
    readonly record struct DueHunt(long Account, long Hunt, double End, double Posted, long? Reserve);

    /// <summary>One hunt of one account. <see cref="HarvestsBy"/> and <see cref="Shot"/> are filled only for the account that is reported on.</summary>
    sealed class HuntFigures
    {
        public long Id, BestSpecies;
        public long? Reserve;
        public double Start, Seconds, Gm;
        public double? End, Best, BestRating;
        public int Kills, Harvests, Top;
        public Dictionary<long, int>? HarvestsBy;
        public List<(object Individual, string Harvest)>? Shot;
        public Dictionary<object, long>? SpeciesOf;  // of the harvested animals, by individual: the kills' stored species
    }

    /// <summary>The server's figures of one reserve: its hunts of at least 20 minutes of the last 14 days, without the held and the banned accounts.</summary>
    sealed record ReserveFigures(int Hunts, long Harvests, long Top, double RateP95, double Seconds, double Kills, double HarvestsPerHunt, double Rate, double Gm, double? BestRating);

    /// <summary>One line to the review channel for each hunt of a held account that ended under the hold and has none yet, and one more when a late heartbeat reopened it after its line. The server's sweep, a few lines at a time,
    /// so also after a restart. A hunt is marked once its line was accepted; one that keeps failing is given up with a line in the log. A hunt with no heartbeat is empty and gets none (a late heartbeat reopens it, and then it gets one).</summary>
    public async Task ReportHeldHunts()
    {
        if (HuntPost is not { } post) return;
        foreach (var (hunt, end) in huntUnmarked.ToList()) MarkHunt(hunt, end);
        var due = DueHunts().Select(d => huntUnmarked.TryGetValue((d.Account, d.Hunt), out var sent) ? d with { Posted = sent } : d).Where(d => d.End != d.Posted)  // never the same line again for want of its mark
            .OrderBy(d => huntTries.GetValueOrDefault((d.Account, d.Hunt))).ThenBy(d => d.End).Take(HuntLinesPerSweep).ToList();  // a failing one never holds up the others
        if (due.Count == 0) return;
        var server = ServerFigures([.. due.Where(d => d.Reserve is not null).Select(d => d.Reserve!.Value)], medians: false);
        foreach (var d in due)
        {
            var key = (d.Account, d.Hunt);
            string? why;
            try
            {
                if (HuntLine(d, server) is not { } text) continue;  // reopened since it was read
                why = await post(text);
            }
            catch (Exception e)
            {
                why = $"{e.GetType().Name}: {e.Message}";
                if (!huntTries.ContainsKey(key)) ErrorReports.Capture(e, "held hunts");
            }
            if (why is not null)
            {
                var tries = huntTries[key] = huntTries.GetValueOrDefault(key) + 1;
                if (tries < HuntLineTries) continue;
                Console.Error.WriteLine($"held hunts: account {d.Account} hunt {d.Hunt}: its line was not posted in {tries} tries and is given up ({why}); `admin hold --report {d.Account}` shows the hunt");
            }
            huntTries.Remove(key);
            MarkHunt(key, d.End);
        }
    }

    /// <summary>Store the end the hunt's line had: a hunt that goes on after it differs, and gets the corrected line. A mark that cannot be written is logged once, kept and tried again at each sweep.</summary>
    void MarkHunt((long Account, long Hunt) key, double end)
    {
        try
        {
            using var con = Con(key.Account);
            con.Exec("UPDATE expeditions SET held_reported = ? WHERE account_id = $a AND id = ?", end, key.Hunt);
            huntUnmarked.Remove(key);
        }
        catch (Exception e)
        {
            if (!huntUnmarked.ContainsKey(key))
            {
                Console.Error.WriteLine($"held hunts: account {key.Account} hunt {key.Hunt}: its mark could not be written, tried again at each sweep: {e.GetType().Name}: {e.Message}");
                ErrorReports.Capture(e, "held hunts");
            }
            huntUnmarked[key] = end;
        }
    }

    /// <summary>The hunts of held accounts whose line is due. `held_reported` is NULL for a hunt that ended before this server first ran, or that an older one made: never reported.</summary>
    List<DueHunt> DueHunts()
    {
        List<(long Account, long Since)> held;
        using (var con = Store.Open())
            held = [.. con.Rows("SELECT a.id, h.ts FROM held_accounts h JOIN accounts a ON a.steam_id64 = h.steam_id64").Select(r => ((long)r[0], (long)r[1]))];
        var due = new List<DueHunt>();
        var silent = SilenceCut(Clock(), HuntLineSilence);
        foreach (var (account, since) in held)
            try
            {
                using var con = Con(account);
                // closed for silence (it ended at its last heartbeat and is the latest one): held back, as a late heartbeat reopens it
                due.AddRange(con.Rows("SELECT e.id, e.end_ts, e.held_reported, e.reserve FROM expeditions e WHERE e.account_id = $a AND e.end_ts >= ? AND e.last_seen IS NOT NULL AND e.held_reported <> e.end_ts"
                                      + " AND (e.end_ts <> e.last_seen OR e.last_seen < ? OR EXISTS (SELECT 1 FROM expeditions n WHERE n.account_id = $a AND n.id > e.id))", since, silent)
                    .Select(r => new DueHunt(account, (long)r[0], Convert.ToDouble(r[1]), Convert.ToDouble(r[2]), r[3] as long?)));
            }
            catch (Exception e)  // the next sweep tries again
            {
                Console.Error.WriteLine($"held hunts: account {account}: {e.GetType().Name}: {e.Message}");
                ErrorReports.Capture(e, "held hunts");
            }
        return due;
    }

    /// <summary>The line of a due hunt; null when it is not closed at that end any more. The lists are cut and the flags come before them, so no hunt makes a line the channel refuses.</summary>
    string? HuntLine(DueHunt d, Dictionary<long, ReserveFigures> server)
    {
        using var con = Con(d.Account);
        if (HuntsWhere(con, "id = ? AND end_ts = ?", d.Hunt, d.End) is not [var h]) return null;
        AddHarvests(con, [h], detail: true, pay: true);
        var flags = Flags(h, h.Reserve is { } r ? server.GetValueOrDefault(r) : null, Shots(con, h));
        var text = Alerts.Text("\U0001F441", "Held account hunt", $"admin hold --report {d.Account}",
            ("handle", Alerts.Handle(Store.HandleOf(d.Account) ?? "")), ("account", d.Account), ("reserve", HuntReserve(h)), ("hunt", Invariant($"{h.Id}, ended {HuntTime(d.End)}")),
            ("corrected", d.Posted > 0 ? $"the hunt went on after an earlier end, {HuntTime(d.Posted)}" : null), ("duration", Invariant($"{h.Seconds / 60:0} min")),
            ("\u26A0 flags (hints, not proof; nothing is done by itself)", flags.Count > 0 ? string.Join("; ", flags) : null),
            ("kills", SpeciesCounts(KillsBy(con, h), HuntLineSpecies)), ("harvests", SpeciesCounts(h.HarvestsBy!, HuntLineSpecies)),
            ("gm$", Invariant($"{h.Gm:0}")), ("best trophy", TrophyText(h)));
        return text.Length > HuntLineMax ? text[..HuntLineMax] : text;
    }

    /// <summary>`admin hold --report`: the account's hunts that started in the last <paramref name="days"/> days, oldest first, each figure with the server's median of the reserve next to it. Null: the account is not held.</summary>
    public List<string>? HeldHuntReport(long account, int days)
    {
        long since;
        string reason;
        string? note;
        using (var store = Store.Open())
        {
            if (store.Rows("SELECT h.ts, h.reason, (SELECT n.ts || ' ' || n.note FROM held_notes n WHERE n.steam_id64 = h.steam_id64 AND n.hold = h.note_hold ORDER BY n.id DESC LIMIT 1)"
                           + " FROM held_accounts h JOIN accounts a ON a.steam_id64 = h.steam_id64 WHERE a.id = ?", account).FirstOrDefault() is not { } hold)
                return null;
            (since, reason, note) = ((long)hold[0], (string)hold[1], hold[2] as string);
        }
        var lines = new List<string> { Invariant($"held account {account} ({Store.HandleOf(account)}), held since {HuntTime(since)}: {reason}") };
        if (note?.Split(' ', 2) is [var at, var text]) lines.Add(Invariant($"newest note {HuntTime(long.Parse(at, CultureInfo.InvariantCulture))}: {text}"));
        using var con = Con(account);
        var hunts = HuntsWhere(con, "start_ts >= ?", Clock() - days * 86400.0);
        if (hunts.Count == 0)
        {
            lines.Add(Invariant($"no hunt in the last {days} days"));
            return lines;
        }
        AddHarvests(con, hunts, detail: true, pay: true);
        var server = ServerFigures([.. hunts.Where(h => h.Reserve is not null).Select(h => h.Reserve!.Value)], medians: true);
        lines.Add(Invariant($"in brackets: the median of the server's hunts of at least {FlagMinSeconds / 60} minutes by accounts that are not held, on the same reserve in the last {FlagDays} days; \u26A0 flags are hints, not proof"));
        foreach (var h in hunts)
        {
            var s = h.Reserve is { } r ? server.GetValueOrDefault(r) : null;
            string Median(double? value, string format = "0.#") => value is { } v ? v.ToString(format, CultureInfo.InvariantCulture) : "-";
            var rate = h.Seconds > 0 ? h.Harvests * 3600 / h.Seconds : 0;
            var flags = Flags(h, s, Shots(con, h));
            lines.Add(Invariant($"hunt {h.Id}\t{HuntTime(h.Start)}\t{HuntReserve(h)}\t{(h.End is null ? "open" : h.End >= since ? "held" : "before the hold")}")
                      + Invariant($"\t{h.Seconds / 60:0} min ({Median(s?.Seconds / 60, "0")})\tkills {SpeciesCounts(KillsBy(con, h))} ({Median(s?.Kills)})")
                      + Invariant($"\tharvests {SpeciesCounts(h.HarvestsBy!)} ({Median(s?.HarvestsPerHunt)}), {rate:0.#}/h ({Median(s?.Rate)})")
                      + Invariant($"\tgm$ {h.Gm:0} ({Median(s?.Gm, "0")})\tbest {TrophyText(h)} ({Median(s?.BestRating * 100, "0")}%)")
                      + (flags.Count > 0 ? "\t\u26A0 " + string.Join("; ", flags) : ""));
        }
        foreach (var (reserve, s) in server.OrderBy(r => r.Key))
            lines.Add(Invariant($"server\t{ReserveName(JsonValue.Create(reserve))}\t{s.Hunts} hunts\t95th percentile {s.RateP95:0.#} harvests/h\ttop-score trophies {(s.Harvests > 0 ? 100.0 * s.Top / s.Harvests : 0):0.#}% of {s.Harvests} harvests"));
        return lines;
    }

    static string HuntTime(double ts) => DateTimeOffset.FromUnixTimeSeconds((long)ts).ToString("u", CultureInfo.InvariantCulture);
    string HuntReserve(HuntFigures h) => h.Reserve is { } r ? ReserveName(JsonValue.Create(r)) : "none";
    string HuntSpecies(long species) => species < 0 ? "unknown" : BoardName(JsonValue.Create(species));
    string TrophyText(HuntFigures h) => h.Best is not { } score ? "none"
        : Invariant($"{score:0.##} {HuntSpecies(h.BestSpecies)}") + (h.BestRating is { } rating ? Invariant($", {rating * 100:0}% of its range") : "");

    /// <summary>The counts by species, the most first; past <paramref name="most"/> species only how many more there are (a game can report species of its own making).</summary>
    string SpeciesCounts(Dictionary<long, int> by, int most = int.MaxValue)
    {
        if (by.Count == 0) return "none";
        var listed = string.Join(", ", by.OrderByDescending(s => s.Value).ThenBy(s => s.Key).Take(most).Select(s => Invariant($"{HuntSpecies(s.Key)} {s.Value}")));
        return by.Count > most ? Invariant($"{listed} and {by.Count - most} more species") : listed;
    }

    /// <summary>The account's hunts that match <paramref name="where"/>, oldest first (`con` is the account's).</summary>
    static List<HuntFigures> HuntsWhere(Db con, string where, params object[] args) =>
        [.. con.Rows($"SELECT id, reserve, start_ts, end_ts, last_seen FROM expeditions WHERE account_id = $a AND {where} ORDER BY id", args).Select(r =>
        {
            var start = Convert.ToDouble(r[2]);
            double? end = r[3] is DBNull ? null : Convert.ToDouble(r[3]);
            return new HuntFigures
            {
                Id = (long)r[0], Reserve = r[1] as long?, Start = start, End = end,
                Seconds = r[4] is DBNull ? 0 : Math.Max(0, (end ?? Convert.ToDouble(r[4])) - start),  // as the server's playtime counts it (HuntingStats)
            };
        })];

    /// <summary>What the harvests of these hunts of the account give, read through `harvests_expedition`: never the account's other harvests. <paramref name="detail"/> keeps what only the reported account needs, <paramref name="pay"/> reads their gm$.</summary>
    void AddHarvests(Db con, List<HuntFigures> hunts, bool detail, bool pay)
    {
        var byId = hunts.ToDictionary(h => h.Id);
        var rewards = new Dictionary<string, HuntFigures>();  // the wallet row's summary of each kill
        if (detail)
            foreach (var h in hunts)
                (h.HarvestsBy, h.Shot, h.SpeciesOf) = ([], [], []);
        // CROSS JOIN keeps the harvests the outer loop, as in HuntKills
        foreach (var r in con.Rows("SELECT json_extract(h.body, '$.expedition_id'), k.kill_id, k.species, json_extract(h.body, '$.score')" + (detail ? ", k.individual, k.harvest" : "")
                                   + " FROM harvests h CROSS JOIN kills k ON k.account_id = $a AND k.kill_id = h.kill_id WHERE h.account_id = $a"
                                   + $" AND json_extract(h.body, '$.expedition_id') IN (SELECT value FROM json_each(?)) AND {Facts.NotCarcass("h.body")} ORDER BY k.kill_id", JsonSerializer.Serialize(byId.Keys)))
        {
            if (r[0] is not long id || !byId.TryGetValue(id, out var hunt)) continue;
            var species = r[2] is long sp ? sp : -1;
            hunt.Harvests++;
            if (pay) rewards[Invariant($"{RewardPrefix}{(long)r[1]})")] = hunt;
            if (detail)
            {
                hunt.HarvestsBy![species] = hunt.HarvestsBy.GetValueOrDefault(species) + 1;
                hunt.Shot!.Add((r[4], (string)r[5]));
                if (species >= 0) hunt.SpeciesOf![r[4]] = species;
            }
            var score = r[3] is long or double ? Convert.ToDouble(r[3]) : 0;
            if (!(score > 0)) continue;
            double? rating = species is >= 0 and <= int.MaxValue && facts.Variants.TryGetValue((int)species, out var v) && v.Hi > v.Lo ? (score - v.Lo) / (v.Hi - v.Lo) : null;
            if (rating >= TopRating) hunt.Top++;
            // the best of different species: by its place in its species' range, then by the number
            if (hunt.Best is null || (rating ?? -1, score).CompareTo((hunt.BestRating ?? -1, hunt.Best.Value)) > 0)
                (hunt.Best, hunt.BestRating, hunt.BestSpecies) = (score, rating, species);
        }
        if (rewards.Count > 0)  // gm$ paid for these kills, bonuses included
            foreach (var w in con.Rows("SELECT summary, amount FROM wallet_log WHERE account_id = $a AND currency = 'gm' AND amount > 0 AND summary IN (SELECT value FROM json_each(?))", JsonSerializer.Serialize(rewards.Keys)))
                rewards[(string)w[0]].Gm += Convert.ToDouble(w[1]);
    }

    /// <summary>The rows of the hunt's events: after `First` and up to `Until`, where the next hunt's begin, as its statistics take them (HuntStatsOf) — also those a late heartbeat brought after the close.</summary>
    static (long First, long Until) HuntEventRows(Db con, HuntFigures h) =>
        con.Rows("SELECT first_event, (SELECT MIN(n.first_event) FROM expeditions n WHERE n.account_id = $a AND n.id > e.id) FROM expeditions e WHERE e.account_id = $a AND e.id = ?", h.Id) is [var r] && r[0] is long first
            ? (first, r[1] as long? ?? long.MaxValue) : (long.MaxValue, long.MaxValue);

    /// <summary>The animals killed in the hunt (event 2), by species: of its harvest in this hunt, else of its sighting in this hunt (individual ids are reused across hunts).</summary>
    Dictionary<long, int> KillsBy(Db con, HuntFigures h)
    {
        var by = new Dictionary<long, int>();
        var (first, until) = HuntEventRows(con, h);
        foreach (var r in con.Rows("SELECT id, body FROM events WHERE account_id = $a AND event = 2 AND id > ? AND id <= ?", first, until))
        {
            long species = -1;
            try
            {
                var individual = Parse(r[1])["individual"];
                if (individual is not null && h.SpeciesOf!.TryGetValue(Py.Sql(individual), out var harvested))
                    species = harvested;
                else if (LatestSighting(con, individual, (long)r[0]) is { } sighting && sighting.Id > first)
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
            var metres = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Z - a.Z) * (b.Z - a.Z));
            // a time is its heartbeat's receipt: the shots may lie up to one beat further apart than that says (two kills of one beat are not 0 s apart)
            if (gap <= FlagFarSeconds && metres >= FlagFarMetres && metres > FlagFarSpeed * (gap + HEARTBEAT_INTERVAL)) far++;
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
            flags.Add(Invariant($"{far} kills within {FlagFarSeconds:0} s of the one before, {FlagFarMetres:0} m or more away and faster than {FlagFarSpeed:0} m/s"));
        return flags;
    }

    /// <summary>The server's figures of these reserves, from the hunts there of every account that is neither held nor banned. <paramref name="medians"/> reads what only `hold --report` prints (kills and gm$ of every hunt).</summary>
    Dictionary<long, ReserveFigures> ServerFigures(HashSet<long> reserves, bool medians)
    {
        var found = new Dictionary<long, ReserveFigures>();
        if (reserves.Count == 0) return found;
        var since = Clock() - FlagDays * 86400.0;
        var among = JsonSerializer.Serialize(reserves);
        List<long> accounts;
        using (var store = Store.Open())
            accounts = [.. store.UncheckedRows(Invariant($"SELECT DISTINCT e.account_id FROM expeditions e JOIN accounts a ON a.id = e.account_id WHERE a.banned = 0 AND e.end_ts >= {since:R} AND e.reserve IN ({string.Join(',', reserves)})")
                                               + " AND NOT EXISTS (SELECT 1 FROM held_accounts h WHERE h.steam_id64 = a.steam_id64)").Select(r => (long)r[0])];
        var population = new List<HuntFigures>();
        foreach (var account in accounts)
        {
            if (account == LocalAccount) continue;
            using var con = Con(account);
            var counted = HuntsWhere(con, "end_ts >= ? AND start_ts >= ? AND last_seen IS NOT NULL AND end_ts - start_ts >= ? AND reserve IN (SELECT value FROM json_each(?))", since, PlaytimeSince, FlagMinSeconds, among);
            if (counted.Count == 0) continue;
            AddHarvests(con, counted, detail: false, pay: medians);
            if (medians)
                foreach (var h in counted)
                {
                    var (first, until) = HuntEventRows(con, h);
                    h.Kills = (int)(long)con.Scalar("SELECT COUNT(*) FROM events WHERE account_id = $a AND event = 2 AND id > ? AND id <= ?", first, until)!;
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
