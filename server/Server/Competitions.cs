// The operator's competitions (docs/server.md#competitions): settings.json `competitions`, read again within 5 s of a change of the file (GmBonusWatch). Every harvest that the species boards count and that fits a
// competition's rule and window counts for its hunter, with no sign-up: the rows are kept in `competition_entries` by the aggregate mechanism (Aggregates.cs), so a rescore, a disqualification, hiding a harvest, a ban, a
// multiplayer credit, a restore or a claim keep them right. The board, the reads and the event panel are queries over that table; `admin competition-prizes` pays the places after the end.
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

/// <summary>What a place wins: em$, gm$ and the name of its trophy picture (null: no trophy).</summary>
// A prize with a trophy needs two pictures from the operator: `<name>.png` on the trophy picture route and the website slot `trophy-<name with - for _>`. The definition is accepted without them.
public sealed record CompetitionPrize(int Place, long Em, long Gm, string? Trophy);

/// <summary>One weapon of a rule's `weapons` list: a category (<see cref="Competition.Categories"/>) or an item id.</summary>
public sealed record WeaponPick(string? Category, long? Item);

/// <summary>What counts: the base species (a non-typical rack, species + 100, counts for it), the client-side species of the harvest's content record (null: any, none included), the coats, the gender (0 male, 1 female),
/// the reserves (empty: any), the weapons of the killing hit to include (empty: any) and to exclude, the metric (`score`, `weight` in kg, `distance` in m), the order (lowest first or highest first) and how many of a hunter's
/// best kills are summed (1: the best one). `Typical` keeps only the base species (true), only the non-typical rack (false), or both (null).</summary>
// Trap: the reserves here are the catalogue's ids, as a harvest page's `reserve_id` (Hemmeldal 6, Whiterime Ridge 10): the game's own number + 1. `events.<name>.reserves` uses the game's (5 and 9).
// The other numbering is a valid number of another reserve, so nothing is refused and nobody's harvest counts.
public sealed record CompetitionRule(long Species, long? ClientSpecies, long[] Coats, long? Gender, long[] Reserves, WeaponPick[] Include, WeaponPick[] Exclude, string Metric, bool Lowest, int Take, bool Sum, bool? Typical = null);

/// <summary>Another process's refill took a refill over and left the table unmarked or marked with other definitions.</summary>
sealed class RefillTakenOverException(string message) : InvalidOperationException(message);

/// <summary>A competition of settings.json `competitions`: `From` and `Until` are Unix seconds (`Until` excluded), `RuleJson` the rule as it is in the file. <see cref="Included"/> and <see cref="Excluded"/> are the weapon
/// item ids the rule's weapons stand for, set by <see cref="State.LoadCompetitions"/> (Included null: any weapon). <see cref="VisibleFrom"/> (Unix seconds, null: always) hides it from every read, the event panel and the game's notice
/// until that time; it does not shape the rows, so it is not in the <see cref="Fingerprint"/>.</summary>
public sealed record Competition(long Id, string Name, long From, long Until, CompetitionRule Rule, CompetitionPrize[] Prizes, string RuleJson)
{
    // Lower ids belong to the original's competitions, which restored data still names.
    public const long MinId = 1_000_000;

    public static readonly string[] Categories = ["bow", "crossbow", "rifle", "shotgun", "handgun", "muzzleloader"];

    public long? VisibleFrom { get; init; }
    public HashSet<long>? Included { get; init; }
    public HashSet<long> Excluded { get; init; } = [];

    internal static readonly Regex TrophyName = new("^[a-z0-9_]{1,64}$", RegexOptions.CultureInvariant);

    /// <summary>`competitions` of settings.json: none for null; InvalidDataException says what is wrong, naming the competition.</summary>
    public static Competition[] Parse(JsonNode? node)
    {
        if (node is null) return [];
        var rows = node as JsonArray ?? throw new InvalidDataException("competitions: a list of competitions");
        var list = new List<Competition>();
        for (var n = 0; n < rows.Count; n++)
        {
            var where = $"competitions[{n}]";
            var o = rows[n] as JsonObject ?? throw new InvalidDataException($"{where}: an object");
            Keys(o, where, "id", "name", "from", "until", "visible_from", "rule", "prizes");
            var id = Whole(o["id"]) is { } i && i >= MinId ? i : throw new InvalidDataException($"{where}.id: a whole number, at least {MinId}");
            where = $"competitions[{n}] (id {id})";
            if (list.Any(c => c.Id == id)) throw new InvalidDataException($"{where}.id: used by another competition");
            var name = o["name"] is JsonValue nv && nv.TryGetValue<string>(out var text) && text.Trim().Length is > 0 and <= 80 ? text.Trim() : throw new InvalidDataException($"{where}.name: a text of 1 to 80 characters");
            if (list.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException($"{where}.name: used by another competition");
            var from = Time(o, "from", where);
            var until = Time(o, "until", where);
            if (until <= from) throw new InvalidDataException($"{where}.until: must be after from");
            var visibleFrom = o["visible_from"] is null ? (long?)null : VisibleFromTime(o["visible_from"], where, from);
            if (visibleFrom > until) throw new InvalidDataException($"{where}.visible_from: must not be after until");
            var r = o["rule"] as JsonObject ?? throw new InvalidDataException($"{where}.rule: an object");
            var rw = $"{where}.rule";
            Keys(r, rw, "species", "client_species", "coats", "gender", "reserves", "weapons", "metric", "order", "pick", "antlers");
            var species = Whole(r["species"]) is { } s && s is >= 0 and < 100 ? s : throw new InvalidDataException($"{rw}.species: a base species id (0 to 99)");
            long? client = r["client_species"] is null ? null : Whole(r["client_species"]) is { } cs && cs is >= 0 and < 100 ? cs : throw new InvalidDataException($"{rw}.client_species: a species id (0 to 99)");
            long? gender = r["gender"] switch
            {
                null => null,
                JsonValue g when g.TryGetValue<string>(out var gt) && gt is "male" or "female" => gt == "male" ? 0 : 1,
                _ => throw new InvalidDataException($"{rw}.gender: \"male\" or \"female\""),
            };
            WeaponPick[] include = [], exclude = [];
            if (r["weapons"] is { } wn)
            {
                var w = wn as JsonObject ?? throw new InvalidDataException($"{rw}.weapons: an object {{\"include\": [...], \"exclude\": [...]}}");
                Keys(w, $"{rw}.weapons", "include", "exclude");
                include = Weapons(w["include"], $"{rw}.weapons.include");
                exclude = Weapons(w["exclude"], $"{rw}.weapons.exclude");
            }
            bool? typical = r["antlers"] switch
            {
                null => null,
                JsonValue av when av.TryGetValue<string>(out var at) && at is "typical" or "non_typical" && species is 0 or 1 or 6 => at == "typical",
                _ => throw new InvalidDataException($"{rw}.antlers: \"typical\" or \"non_typical\", for whitetail (0), mule deer (1) or blacktail (6)"),
            };
            var metric = r["metric"] is JsonValue mv && mv.TryGetValue<string>(out var m) && m is "score" or "weight" or "distance" ? m : throw new InvalidDataException($"{rw}.metric: \"score\", \"weight\" or \"distance\"");
            var lowest = r["order"] switch
            {
                null => false,
                JsonValue ov when ov.TryGetValue<string>(out var ot) && ot is "highest" or "lowest" => ot == "lowest",
                _ => throw new InvalidDataException($"{rw}.order: \"highest\" or \"lowest\""),
            };
            var (take, sum) = r["pick"] switch
            {
                null => (1, false),
                JsonObject { Count: 1 } p when Whole(p["best"]) == 1 => (1, false),
                JsonObject { Count: 1 } p when Whole(p["sum"]) is { } k && k is >= 1 and <= 50 => ((int)k, true),
                _ => throw new InvalidDataException($"{rw}.pick: {{\"best\": 1}} or {{\"sum\": N}} (N from 1 to 50)"),
            };
            var prizes = new List<CompetitionPrize>();
            if (o["prizes"] is { } pn)
            {
                var pa = pn as JsonArray ?? throw new InvalidDataException($"{where}.prizes: a list of places");
                foreach (var (p, k) in pa.Select((p, k) => (p, k)))
                {
                    var pw = $"{where}.prizes[{k}]";
                    var po = p as JsonObject ?? throw new InvalidDataException($"{pw}: an object");
                    Keys(po, pw, "place", "em", "gm", "trophy");
                    var place = Whole(po["place"]) is { } pl && pl is >= 1 and <= 3 ? (int)pl : throw new InvalidDataException($"{pw}.place: 1, 2 or 3");
                    if (prizes.Any(x => x.Place == place)) throw new InvalidDataException($"{pw}.place: given twice");
                    long Amount(string key) => po[key] is null ? 0 : Whole(po[key]) is { } a && a >= 0 ? a : throw new InvalidDataException($"{pw}.{key}: a whole number, 0 or more");
                    string? trophy = po["trophy"] is null ? null
                        : po["trophy"] is JsonValue tv && tv.TryGetValue<string>(out var t) && TrophyName.IsMatch(t) ? t : throw new InvalidDataException($"{pw}.trophy: a picture name of lower-case letters, digits and _");
                    prizes.Add(new(place, Amount("em"), Amount("gm"), trophy));
                }
            }
            list.Add(new(id, name, from, until,
                new(species, client, r["coats"] is null ? [] : Ids(r["coats"], $"{rw}.coats"), gender, r["reserves"] is null ? [] : Ids(r["reserves"], $"{rw}.reserves"), include, exclude, metric, lowest, take, sum, typical),
                [.. prizes.OrderBy(p => p.Place)], r.ToJsonString())
            { VisibleFrom = visibleFrom });
        }
        return [.. list];
    }

    static void Keys(JsonObject o, string where, params string[] known)
    {
        if (o.Select(kv => kv.Key).FirstOrDefault(k => !known.Contains(k)) is { } unknown) throw new InvalidDataException($"{where}.{unknown}: not a key of it ({string.Join(", ", known)})");
    }

    static long? Whole(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var l) ? l : n is JsonValue d && d.TryGetValue<double>(out var x) && x == Math.Floor(x) && Math.Abs(x) < 1e15 ? (long)x : null;

    static readonly Regex Before = new("^(0|([0-9]{1,6})([dhm]))\\z", RegexOptions.CultureInvariant);

    /// <summary>`visible_from`: an ISO time, or how long before `from` it shows: "2d", "36h", "90m" (whole numbers), "0" for the start.</summary>
    static long VisibleFromTime(JsonNode? n, string where, long from)
    {
        if (n is JsonValue v && v.TryGetValue<string>(out var t))
        {
            if (Before.Match(t) is { Success: true } m)
                return from - (m.Groups[3].Value switch { "d" => 86400L, "h" => 3600L, "m" => 60L, _ => 0L }) * (m.Groups[2].Success ? long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0);
            if (DateTimeOffset.TryParseExact(t, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)) return at.ToUnixTimeSeconds();
        }
        throw new InvalidDataException($"{where}.visible_from: an ISO time such as \"2026-12-20T13:00:00Z\", or how long before from it shows: \"2d\", \"36h\", \"90m\", \"0\" for the start");
    }

    static long Time(JsonObject o, string key, string where) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var t) && RewardEvents.ParseTime(t) is { } at ? at : throw new InvalidDataException($"{where}.{key}: an ISO time such as \"2026-12-20T13:00:00Z\"");

    static long[] Ids(JsonNode? n, string where) =>
        n is JsonArray a && a.All(x => Whole(x) is >= 0) ? [.. a.Select(x => Whole(x)!.Value)] : throw new InvalidDataException($"{where}: a list of ids");

    static WeaponPick[] Weapons(JsonNode? n, string where)
    {
        if (n is null) return [];
        if (n is not JsonArray a) throw new InvalidDataException($"{where}: a list of categories ({string.Join(", ", Categories)}) and item ids");
        return [.. a.Select(x => x is JsonValue v && v.TryGetValue<string>(out var c) && Categories.Contains(c) ? new WeaponPick(c, null)
                                : Whole(x) is >= 0 and var id ? new WeaponPick(null, id)
                                : throw new InvalidDataException($"{where}: a list of categories ({string.Join(", ", Categories)}) and item ids"))];
    }

    /// <summary>False before <see cref="VisibleFrom"/>: the competition counts its harvests but no player sees it.</summary>
    public bool VisibleAt(double now) => VisibleFrom is not { } v || now >= v;

    /// <summary>upcoming, running or ended at <paramref name="now"/>.</summary>
    public string StateAt(double now) => now < From ? "upcoming" : now < Until ? "running" : "ended";

    /// <summary>The value the harvest <paramref name="h"/> scores in this competition, or null when it does not count: its time is in the window, its species, client-side species, coat, gender, reserve and weapon fit the rule,
    /// and the metric has a value above 0 (a missing or 0 value is no value, in either order).</summary>
    // A missing value counting would let an animal without one lead a `lowest` board.
    internal double? Value(State.CompetitionHarvest h)
    {
        if (!FitsPage(h)) return null;
        var rule = Rule;
        if ((Included is not null || Excluded.Count > 0) && (h.Weapon is not { } weapon || Included is not null && !Included.Contains(weapon) || Excluded.Contains(weapon)))
            return null;
        var value = rule.Metric switch { "score" => h.Score, "weight" => h.Grams / 1000, _ => h.Cm / 100 };
        return value > 0 && double.IsFinite(value) ? value : null;
    }

    /// <summary>The part of the rule the harvest page alone decides (the hits are read only for a harvest that passes it).</summary>
    internal bool FitsPage(State.CompetitionHarvest h) =>
        h.Ts >= From && h.Ts < Until && h.Species >= 0 && h.Species % 100 == Rule.Species && (Rule.Typical is not { } typ || (h.Species < 100) == typ)
        && (Rule.ClientSpecies is not { } client || h.ClientSpecies is { } hc && hc % 100 == client)
        && (Rule.Coats.Length == 0 || Rule.Coats.Contains(h.Coat))
        && (Rule.Gender is not { } gender || h.Gender == gender)
        && (Rule.Reserves.Length == 0 || h.Reserve is { } reserve && Rule.Reserves.Contains(reserve));

    /// <summary>The fingerprint of a list of competitions (<see cref="IAggregate.Fingerprint"/>): what shapes the rows, so a new, changed or removed definition refills `competition_entries`. Raise the version when what counts changes.</summary>
    public static string Fingerprint(IEnumerable<Competition> list) =>
        "competitions-1;" + string.Join('|', list.OrderBy(c => c.Id).Select(c => string.Join(';', c.Id, c.From, c.Until, c.RuleJson,
            c.Included is null ? "any" : string.Join(',', c.Included.Order()), string.Join(',', c.Excluded.Order()))));

    /// <summary>One hunter on a board: his value (the best, or the sum of his best N), the kill shown (the best) and the time the value was reached (the latest of the kills summed).</summary>
    public sealed record Standing(long Account, string Handle, double Value, long Kill, long Ts)
    {
        /// <summary>The place on the board: equal values share it and a tie uses one place (1, 1, 2, 2, 3). Every reader takes it from here, never from the row's position.</summary>
        public int Place { get; init; }

        /// <summary>For a sum of kills, the exact sum (<see cref="Decimal"/>), of which <see cref="Value"/> is the nearest double; 0 for a single kill, whose value is exact.</summary>
        public BigInteger Sum { get; init; }
    }

    /// <summary>A stored value as a whole number of 1e-324, the finest step of a double's shortest decimal form: what the value says (619.6, not the nearest binary fraction), so that sums of them compare exactly and
    /// never overflow. The values are the client's and can be any finite number.</summary>
    static BigInteger Decimal(double value)
    {
        var text = value.ToString("R", CultureInfo.InvariantCulture);  // "619.6", "1E+34"
        var e = text.IndexOf('E');
        var exponent = e < 0 ? 0 : int.Parse(text.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var digits = e < 0 ? text : text[..e];
        if (digits.IndexOf('.') is >= 0 and var dot)
        {
            exponent -= digits.Length - dot - 1;
            digits = digits.Remove(dot, 1);
        }
        return BigInteger.Parse(digits, CultureInfo.InvariantCulture) * BigInteger.Pow(10, exponent + 324);
    }

    /// <summary>`competition_prizes` holds one hunter a row under (competition, place): the first hunter of place n under n, each further one (i = 1, 2, …) under n + i * this. A reader takes the place as `place % this`.</summary>
    public const long SharedPlaceStep = 1L << 32;

    /// <summary>The board of the rows (account, handle, kill, value, ts): per hunter the best kill, or the sum of the best N, by the rule's order (a tie of two kills goes to the earlier); then the hunters by value, within one
    /// value (one shared place, <see cref="Standing.Place"/>) the earlier time first, then the lower account id.</summary>
    public List<Standing> Board(IEnumerable<(long Account, string Handle, long Kill, double Value, long Ts)> rows)
    {
        var standings = rows.GroupBy(r => r.Account).Select(g =>
        {
            var picked = (Rule.Lowest ? g.OrderBy(r => r.Value) : g.OrderByDescending(r => r.Value)).ThenBy(r => r.Ts).ThenBy(r => r.Kill).Take(Rule.Take).ToList();
            // a double sum is not exact (equal sums of different kills differ in its last bits); capped, as infinity is no JSON number
            var sum = Rule.Take > 1 ? picked.Aggregate(BigInteger.Zero, (total, r) => total + Decimal(r.Value)) : default;
            var value = Rule.Take > 1 ? Math.Min(double.Parse($"{sum}E-324", CultureInfo.InvariantCulture), double.MaxValue) : picked[0].Value;
            return new Standing(g.Key, picked[0].Handle, value, picked[0].Kill, picked.Max(r => r.Ts)) { Sum = sum };
        });
        // the value first, then the exact sum, which tells apart sums that round to one double
        List<Standing> board = [.. (Rule.Lowest ? standings.OrderBy(s => s.Value).ThenBy(s => s.Sum) : standings.OrderByDescending(s => s.Value).ThenByDescending(s => s.Sum)).ThenBy(s => s.Ts).ThenBy(s => s.Account)];
        for (var (i, place) = (0, 0); i < board.Count; i++)
        {
            if (i == 0 || board[i].Value != board[i - 1].Value || board[i].Sum != board[i - 1].Sum) place++;
            board[i] = board[i] with { Place = place };
        }
        return board;
    }
}

/// <summary>`competition_entries` (#1976): one row per (competition, account, kill) for every harvest that counts for a competition, with its value and time; the board ranks them (<see cref="Competition.Board"/>). A banned account
/// has no rows, and neither has a kill or an account the operator voided (`competition_voids`, kill 0: the whole account). The rule is <see cref="Competition.Value"/>, through the definitions the running server gives every
/// connection (<see cref="ICampaignCount.Competitions"/>). A store opened before the definitions were read (or without a server state) has no fingerprint: the table is left alone, and a rebuild of a live account then removes
/// the table's mark (`aggregate_marks`), so the next read of the definitions fills it again.</summary>
sealed class CompetitionEntriesTable : IAggregate
{
    public static readonly CompetitionEntriesTable Instance = new();

    public string Table => "competition_entries";

    public string Own => "competition_entries_own";

    public string Schema => """
        CREATE TABLE IF NOT EXISTS competition_entries (
            account_id INTEGER NOT NULL, competition INTEGER NOT NULL, kill INTEGER NOT NULL, value REAL NOT NULL, ts INTEGER NOT NULL,
            PRIMARY KEY (competition, account_id, kill)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS competition_entries_account ON competition_entries (account_id);
        CREATE TABLE IF NOT EXISTS competition_entries_own (
            account_id INTEGER NOT NULL, competition INTEGER NOT NULL, kill INTEGER NOT NULL, value REAL NOT NULL, ts INTEGER NOT NULL,
            PRIMARY KEY (competition, account_id, kill)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS competition_entries_own_account ON competition_entries_own (account_id);
        """;

    public string? Fingerprint(Db con) => con.Campaign?.Competitions is { } list ? Competition.Fingerprint(list) + (con.Filtering ? ";counted" : "") : null;

    /// <summary>Adds the kill to each competition it counts for and queues the `update 3` notice of each for the account's next heartbeat (with the new place when it changed).</summary>
    public void OnHarvest(Db con, long kill)
    {
        if (con.Campaign is not { Competitions: { Count: > 0 } list } server) return;
        // the owner's view: a harvest left out for others still counts for him, and his notices are of the board as he sees it
        if (State.CompetitionHarvests(con, h => list.Any(c => c.FitsPage(h)), kill, own: true).FirstOrDefault() is not { } h) return;  // a harvest outside every rule's page: its hits are not read
        var voided = Voided(con);
        var hits = new List<(Competition C, double Value, bool Shown, long? Before)>();
        foreach (var c in list)
            if (!voided.Contains((c.Id, 0)) && !voided.Contains((c.Id, kill)) && c.Value(h) is { } value)
            {
                var shown = c.VisibleAt(server.Now);
                hits.Add((c, value, shown, shown ? server.CompetitionPlace(con, c) : null));  // every place is read before any row is written
            }
        if (hits.Count == 0) return;
        if (State.Withholds(con)) Rebuild(con);  // two views: one rebuild writes every competition's rows
        else
            foreach (var (c, value, _, _) in hits)
                con.Exec("INSERT OR REPLACE INTO competition_entries (account_id, competition, kill, value, ts) VALUES (?, ?, ?, ?, ?)", con.Account, c.Id, kill, value, h.Ts);
        foreach (var (c, _, shown, before) in hits)
        {
            if (!shown) continue;  // hidden: counted, not told
            var after = server.CompetitionPlace(con, c);
            var text = server.CountedToast(con, c, after is { } place && place != before ? place : null);
            con.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)", Py.Dumps(server.Toast(text)));
        }
    }

    public void Rebuild(Db con)
    {
        var account = con.Account!.Value;
        con.Exec("DELETE FROM competition_entries WHERE account_id = ?", account);
        con.Exec("DELETE FROM competition_entries_own WHERE account_id = ?", account);
        if (con.Scalar("SELECT banned FROM accounts WHERE id = ?", account) is not 0L) return;  // deleted or banned: no rows
        if (con.Campaign?.Competitions is not { } list)
        {
            con.Exec("DELETE FROM aggregate_marks WHERE name = ?", Table);  // the rows cannot be made here: the next read of the definitions fills the table again
            return;
        }
        var rows = Entries(con, list);
        Insert("competition_entries", rows);
        if (State.Withholds(con) && Entries(con, list, own: true) is var own && own.Count != rows.Count)
            Insert("competition_entries_own", own);

        void Insert(string table, List<(long Competition, long Kill, double Value, long Ts)> entries)
        {
            foreach (var (competition, kill, value, ts) in entries)
                con.Exec($"INSERT INTO {table} (account_id, competition, kill, value, ts) VALUES (?, ?, ?, ?, ?)", account, competition, kill, value, ts);
        }
    }

    /// <summary>The rows of the account of <paramref name="con"/>, made from its harvests: what <see cref="Rebuild"/> writes and `admin competition-check` compares the table with.</summary>
    internal static List<(long Competition, long Kill, double Value, long Ts)> Entries(Db con, IReadOnlyList<Competition> list, bool own = false)
    {
        var rows = new List<(long, long, double, long)>();
        if (list.Count == 0) return rows;
        var voided = Voided(con);
        foreach (var h in State.CompetitionHarvests(con, h => list.Any(c => c.FitsPage(h)), own: own))
            foreach (var c in list)
                if (!voided.Contains((c.Id, 0)) && !voided.Contains((c.Id, h.Kill)) && c.Value(h) is { } value)
                    rows.Add((c.Id, h.Kill, value, h.Ts));
        return rows;
    }

    /// <summary>The (competition, kill) pairs the operator voided for the account of <paramref name="con"/>; kill 0 is the whole account.</summary>
    static HashSet<(long, long)> Voided(Db con) =>
        [.. con.Rows("SELECT competition, kill FROM competition_voids WHERE account_id = ?", con.Account).Select(r => ((long)r[0], (long)r[1]))];
}

public sealed partial class State
{
    /// <summary>What a competition reads of one harvest: the kill, the page's species (a non-typical rack's 100 and up kept), the content record's client-side species, coat, gender, reserve, time (Unix seconds), score and
    /// weight in grams, and of the killing (last) hit its distance in cm, weapon and ammunition, and the number of hits.</summary>
    internal sealed record CompetitionHarvest(long Kill, long Species, long? ClientSpecies, long Coat, long? Gender, long? Reserve, long Ts, double Score, double Grams, double Cm, long? Weapon, long? Ammo, int Hits);

    const string CompetitionHarvestSql = "SELECT k.individual, k.harvest, h.body, k.kill_id FROM kills k JOIN harvests h ON h.account_id = $a AND h.kill_id = k.kill_id WHERE k.account_id = $a AND h.hidden = 0 AND ";

    /// <summary>The account's harvests a species board would count (not hidden, with a score) whose page passes <paramref name="page"/>, with their hits read; the one source of the rows.</summary>
    internal static IEnumerable<CompetitionHarvest> CompetitionHarvests(Db con, Func<CompetitionHarvest, bool> page, long? kill = null, bool own = false)
    {
        var sql = CompetitionHarvestSql + Counted(con, own);
        foreach (var r in kill is { } k ? con.Rows(sql + " AND k.kill_id = ?", k) : con.Rows(sql + " ORDER BY k.kill_id"))
            if (CompetitionHarvestOf(con, r, page) is { } h)
                yield return h;
    }

    /// <summary>One harvest of the account of <paramref name="con"/> as <see cref="CompetitionHarvests"/> reads it; null when it does not count on a board.</summary>
    internal static CompetitionHarvest? CompetitionHarvestOf(Db con, long kill, bool own = false) => CompetitionHarvests(con, _ => true, kill, own).FirstOrDefault();

    static CompetitionHarvest? CompetitionHarvestOf(Db con, object[] r, Func<CompetitionHarvest, bool> page)
    {
        try
        {
            var p = Parse(r[2]);
            if (Num(p["score"]) <= 0 || !Py.IsNum(p["species"])) return null;  // hidden ones are not read; a harvest without a score (refused or disqualified) is on no board
            long? Opt(JsonNode? n) => Py.IsNum(n) ? Py.L(n) : null;
            var ts = new DateTimeOffset(DateTime.ParseExact((string)p["timestamp"]!, "yyyy-MM-dd'T'HH:mm:ss'Z'", null, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)).ToUnixTimeSeconds();
            var h = new CompetitionHarvest((long)r[3], Py.L(p["species"]), Opt((p[ContentKey] as JsonObject)?["species"]), Opt(p["texture_id"]) ?? 0, Opt(p["gender"]), Opt(p["reserve_id"]), ts, Num(p["score"]), Num(p["weight"]), 0, null, null, 0);
            if (!page(h)) return null;
            var hits = KillHits(con, Py.FromSql(r[0]), (string)r[1]);
            var last = hits.Count > 0 ? hits[^1] : null;
            return h with { Cm = Num(last?["distance_cms"]), Weapon = Opt(last?["weapon_id"]), Ammo = Opt(last?["ammunition_id"]), Hits = hits.Count };
        }
        catch (Exception ex) when (ex is not Microsoft.Data.Sqlite.SqliteException)  // a value a player sent, of any kind: the kill is not counted
        {
            Console.WriteLine($"competitions: a kill of account {con.Account} is not counted: {ex.Message}");
            return null;
        }
    }
}

public sealed partial class State
{
    /// <summary>A board page's rows (`GET /account/competitions/<id>`).</summary>
    public const int CompetitionPageSize = 20;

    volatile Competition[]? competitions;

    /// <summary>The `competitions` setting in force as it is in the file (what <see cref="GmBonusWatch"/> compares the next read with), null for none.</summary>
    public string? CompetitionsJson { get; private set; }

    /// <summary>The competitions in force, none before <see cref="LoadCompetitions"/>.</summary>
    public IReadOnlyList<Competition> Competitions => competitions ?? [];

    IReadOnlyList<Competition>? ICampaignCount.Competitions => competitions;

    double ICampaignCount.Now => Clock();

    long? ICampaignCount.CompetitionPlace(Db con, Competition c) => CompetitionBoard(con, c, con.Account).Find(s => s.Account == con.Account)?.Place;

    string ICampaignCount.CountedToast(Db con, Competition c, long? place) => MissionTexts.ForToast(lang =>
        Texts.Say(lang, "toast.comp", "Harvest counted for competition {0}", MissionTexts.ToastName(CompetitionName(lang, c), c.Name)) + (place is { } p ? Texts.Say(lang, "toast.comp.place", ": you are now in place {0}", $"{p}") : ""), LanguageOf(con));

    JsonObject ICampaignCount.Toast(string text) => new()
    {
        ["text"] = MissionTexts.ToastLetters(text), ["colour"] = COLOUR, ["destination"] = iconUrl, ["update"] = 3, ["timer"] = -1, ["type"] = 100,
    };

    bool entriesStale;

    /// <summary>Sets the competitions from settings.json `competitions` (Settings.cs checked their shape): a species that is not in the catalogue, a client-side species that is not one of the rule's species (facts `client_species`), a coat
    /// or reserve the server does not know, an item id that is no weapon or a category no weapon of the catalogue is in is refused (InvalidDataException, naming the competition) and what is in force stays. Then, with
    /// <paramref name="fill"/>, `competition_entries` is filled again from every account's harvests when the definitions changed what counts (<see cref="FillCompetitions"/>), so a kill made before a definition counts.
    /// <paramref name="again"/> (the server's start, which has no next look): a refill that another process's refill took over is tried once more.</summary>
    // Only competitions can stop a start over a taken-over refill (`event_counts` is filled inside the migration's transaction there). If the second try is taken over too, the server stops and the
    // container's next start fills the table by itself: no repair needed. An admin command that stops for this can just be run again.
    public void LoadCompetitions(JsonNode? cfg, bool fill = true, bool again = false)
    {
        var previous = competitions;
        competitions = [.. Competition.Parse(cfg).Select(Resolve)];
        try
        {
            if (fill) FillCompetitions(false);  // fills under the new list (the hook points read it from this state)
            entriesStale = false;
        }
        catch (RefillTakenOverException) when (again)
        {
            competitions = previous;
            entriesStale = true;
            LoadCompetitions(cfg, fill);
            return;
        }
        catch
        {
            competitions = previous;  // the list in force stays the previous one, as the watcher's log says
            entriesStale = true;  // a harvest stored while the refill ran was counted by the other list: the next read of the definitions fills again, even when the mark is still there
            try  // and so does the next start, when the database lets the mark go
            {
                using var con = Store.Open();
                con.Exec("DELETE FROM aggregate_marks WHERE name = ?", CompetitionEntriesTable.Instance.Table);
            }
            catch (Microsoft.Data.Sqlite.SqliteException) { }
            throw;
        }
        CompetitionsJson = cfg?.ToJsonString();
    }

    Competition Resolve(Competition c)
    {
        var where = $"competitions: {c.Name} (id {c.Id})";
        var r = c.Rule;
        if (!species.ContainsKey(r.Species)) throw new InvalidDataException($"{where}: species {r.Species} is not in the catalogue");
        if (r.ClientSpecies is { } cs && !(facts.ClientSpecies.TryGetValue(cs, out var variant) && variant.Base == r.Species))
            throw new InvalidDataException($"{where}: client species {cs} is no client-side species of species {r.Species} (facts client_species)");
        if (r.Coats.Where(x => !textures.ContainsKey(x)).ToList() is { Count: > 0 } coats) throw new InvalidDataException($"{where}: coat {string.Join(", ", coats)} is not known to the server (facts textures)");
        if (r.Reserves.Where(x => !facts.Reserves.Contains((int)x)).ToList() is { Count: > 0 } reserves) throw new InvalidDataException($"{where}: reserve {string.Join(", ", reserves)} is not known to the server (facts reserves)");
        HashSet<long> Weapons(WeaponPick[] picks, bool include)
        {
            var ids = new HashSet<long>();
            foreach (var p in picks)
                if (p.Item is { } id)
                    ids.Add(items.TryGetValue(id, out var item) && Py.IsNum(item["cat"]) && Py.L(item["cat"]) == WeaponCategory ? id : throw new InvalidDataException($"{where}: item {id} is no weapon of the catalogue"));
                else
                {
                    var of = items.Where(i => CompetitionWeapon(i.Value) == p.Category).Select(i => i.Key).ToList();
                    if (of.Count == 0 && include) throw new InvalidDataException($"{where}: no weapon of the catalogue is a {p.Category}");
                    ids.UnionWith(of);
                }
            return ids;
        }
        return c with { Included = r.Include.Length == 0 ? null : Weapons(r.Include, true), Excluded = Weapons(r.Exclude, false) };
    }

    /// <summary>The category of a weapon of the catalogue (<see cref="Competition.Categories"/>) by its sub-category, a weapon of `Bows & Crossbows` being a crossbow when its name says so and a bow otherwise; null for any other item.
    /// ponytail: a weapon filed under an event's sub-category is in no category; a rule names it by its item id.</summary>
    static string? CompetitionWeapon(JsonObject item) =>
        !(Py.IsNum(item["cat"]) && Py.L(item["cat"]) == WeaponCategory) ? null
        : Py.Str((item["subcat"] as JsonObject)?["name"]) switch
        {
            "Rifles" => "rifle",
            "Shotguns" => "shotgun",
            "Handguns" => "handgun",
            "Muzzleloaders" => "muzzleloader",
            "Bows & Crossbows" => Py.Str(item["name"]).Contains("crossbow", StringComparison.OrdinalIgnoreCase) ? "crossbow" : "bow",
            _ => null,
        };

    /// <summary>`competition_entries` filled again from every account's harvests under the definitions in force, outside the write lock and swapped in by one short transaction (<see cref="Aggregates.FillSwapped"/>), when its fingerprint differs from the one it was filled
    /// under, after a refill that failed, or always with <paramref name="force"/>. Returns the milliseconds it took, null when nothing changed or another refill of the same definitions took over; logs it. Throws InvalidOperationException
    /// when another refill took over and the table is not marked with these definitions.</summary>
    public long? FillCompetitions(bool force)
    {
        using var con = Store.Open();
        var fingerprint = CompetitionEntriesTable.Instance.Fingerprint(con)!;
        bool Marked() => con.Scalar("SELECT fingerprint FROM aggregate_marks WHERE name = ?", CompetitionEntriesTable.Instance.Table) is string mark && mark == fingerprint;
        if (!force && !entriesStale && Marked())
            return null;
        var timer = Stopwatch.StartNew();
        if (Aggregates.FillSwapped(Store, CompetitionEntriesTable.Instance, fingerprint, log: Competitions.Count > 0) is null)  // emptying the table of a server without competitions is not worth a line
            return Marked() ? null : throw new RefillTakenOverException("competition_entries: another refill took over");  // taken over by a fill of the same definitions: the table is what this one would have written
        if (Competitions.Count > 0)  // emptying the table of a server without competitions is not worth a line
            Console.WriteLine($"competition_entries: filled from every account's harvests in {timer.ElapsedMilliseconds} ms ({Competitions.Count} competitions)");
        return timer.ElapsedMilliseconds;
    }

    /// <summary>The board of <paramref name="c"/> from `competition_entries` (<see cref="Competition.Board"/>), banned accounts and the recorded player's account left out.
    /// ponytail: ranks every row of the competition in memory on each read; a table of standings if a board grows past some thousands of hunters.</summary>
    List<Competition.Standing> CompetitionBoard(Db con, Competition c, long? viewer = null)
    {
        // a viewer with harvests left out for others has his own rows in place of the public ones (`competition_entries_own`)
        var from = viewer is { } v && con.Filtering && con.Scalar("SELECT 1 FROM competition_entries_own WHERE account_id = ? LIMIT 1", v) is not null
            ? $"(SELECT * FROM competition_entries WHERE account_id IS NOT {v} UNION ALL SELECT * FROM competition_entries_own WHERE account_id = {v})" : "competition_entries";
        return c.Board(con.Rows($"SELECT e.account_id, a.handle, e.kill, e.value, e.ts FROM {from} e JOIN accounts a ON a.id = e.account_id WHERE e.competition = ? AND a.banned = 0 AND a.id IS NOT ?", c.Id, LocalAccount)
            .Select(r => ((long)r[0], (string)r[1], (long)r[2], Convert.ToDouble(r[3], CultureInfo.InvariantCulture), (long)r[4])));
    }

    internal List<Competition.Standing> CompetitionBoard(Competition c)
    {
        using var con = Store.Open();
        return CompetitionBoard(con, c);
    }

    /// <summary>A value as the reads send it: a score to 4 decimals, kg to 3, metres to 2.</summary>
    static double ShownValue(Competition c, double value) => Math.Round(value, c.Rule.Metric switch { "score" => 4, "weight" => 3, _ => 2 });

    /// <summary>The player's own place: `rank` it, `row` his position among the board's rows (from 1), which says on which page he is.</summary>
    static JsonObject? Own(Competition c, List<Competition.Standing> board, long account) =>
        board.FindIndex(s => s.Account == account) is >= 0 and var i ? new JsonObject { ["rank"] = board[i].Place, ["value"] = ShownValue(c, board[i].Value), ["row"] = i + 1 } : null;

    /// <summary>The value the podium starts at, the one of place 3; null while nobody has that place. Sent, as with shared places its row may be any row or on a later page.</summary>
    static double? Podium(Competition c, List<Competition.Standing> board) => board.Find(s => s.Place == 3) is { } third ? ShownValue(c, third.Value) : null;

    static string Title(string name) => string.Join(' ', name.Split('_').Select(w => w.Length == 0 ? w : char.ToUpperInvariant(w[0]) + w[1..]));

    /// <summary>The competition's name in the language (key `k<id>.name` of the mission texts), else the operator's.</summary>
    string CompetitionName(string? lang, Competition c) => Texts.Text(lang, $"k{c.Id}.name", c.Name);

    /// <summary>A competition as the reads send it: `{id, name, from, until, state, rule, prizes, own}` (times Unix seconds); `lang` the language of the name.</summary>
    JsonObject CompetitionJson(Competition c, JsonObject? own, string? lang = null)
    {
        var r = c.Rule;
        JsonArray Picks(WeaponPick[] picks) => new([.. picks.Select(p => (JsonNode?)(p.Item is { } id
            ? new JsonObject { ["id"] = id, ["name"] = items.TryGetValue(id, out var item) ? ItemTexts.ShownName(item) ?? Py.Str(item["name"]) : "" }
            : new JsonObject { ["category"] = p.Category }))]);
        var reserveNames = facts.ReserveSpecies.ToDictionary(x => x.Id, x => x.Name);
        return new()
        {
            ["id"] = c.Id, ["name"] = CompetitionName(lang, c), ["from"] = c.From, ["until"] = c.Until, ["state"] = c.StateAt(Clock()),
            ["rule"] = new JsonObject
            {
                ["species"] = r.Species, ["species_name"] = SpeciesName(JsonValue.Create(r.Species)) ?? "", ["client_species"] = r.ClientSpecies,
                ["coats"] = new JsonArray([.. r.Coats.Select(x => (JsonNode?)new JsonObject { ["id"] = x, ["name"] = Texts.Text(lang, $"coat.{x}", textures.TryGetValue(x, out var t) ? Title(t) : "") })]),
                ["gender"] = r.Gender switch { 0 => "male", 1 => "female", _ => null },
                ["reserves"] = new JsonArray([.. r.Reserves.Select(x => (JsonNode?)new JsonObject { ["id"] = x, ["name"] = reserveNames.GetValueOrDefault(x, "") })]),
                ["weapons"] = new JsonObject { ["include"] = Picks(r.Include), ["exclude"] = Picks(r.Exclude) },
                ["metric"] = r.Metric, ["order"] = r.Lowest ? "lowest" : "highest",
                ["pick"] = r.Sum ? new JsonObject { ["sum"] = r.Take } : new JsonObject { ["best"] = 1 },
            },
            ["prizes"] = new JsonArray([.. c.Prizes.Select(p => (JsonNode?)new JsonObject
            {
                ["place"] = p.Place, ["em"] = p.Em, ["gm"] = p.Gm, ["trophy"] = p.Trophy is { } t ? $"trophy-{t.Replace('_', '-')}" : null,
            })]),
            ["own"] = own,
        };
    }

    /// <summary>`GET /account/competitions`: `{competitions: [competition]}`, the latest start first, each with the player's own place (<see cref="CompetitionJson"/>).</summary>
    public JsonObject CompetitionsList(long account, string? lang = null)
    {
        using var con = Store.Open();
        return new() { ["competitions"] = new JsonArray([.. Competitions.Where(c => c.VisibleAt(Clock())).OrderByDescending(c => c.From).ThenBy(c => c.Id).Select(c => (JsonNode?)CompetitionJson(c, Own(c, CompetitionBoard(con, c, account), account), lang))]) };
    }

    /// <summary>`GET /account/competitions/<id>?page=`: the competition and `{page, pages, total, podium, rows: [{rank, handle, avatar, value, kill, ts}]}`, <see cref="CompetitionPageSize"/> a page; null for no such competition.</summary>
    public JsonObject? CompetitionDetails(long id, long account, int page, string site, string? lang = null)
    {
        if (Competitions.FirstOrDefault(c => c.Id == id && c.VisibleAt(Clock())) is not { } c) return null;
        List<Competition.Standing> board;
        using (var con = Store.Open())
            board = CompetitionBoard(con, c, account);
        var pages = Math.Max(1, (board.Count + CompetitionPageSize - 1) / CompetitionPageSize);
        page = Math.Clamp(page, 1, pages);
        var o = CompetitionJson(c, Own(c, board, account), lang);
        o["page"] = page;
        o["pages"] = pages;
        o["total"] = board.Count;
        o["podium"] = Podium(c, board);
        o["rows"] = new JsonArray([.. board.Skip((page - 1) * CompetitionPageSize).Take(CompetitionPageSize).Select(s => (JsonNode?)new JsonObject
        {
            ["rank"] = s.Place, ["handle"] = s.Handle, ["avatar"] = AvatarUrl(s.Account, site), ["value"] = ShownValue(c, s.Value), ["kill"] = s.Kill, ["ts"] = s.Ts,
        })]);
        return o;
    }

    /// <summary>The event panel's `competitions`: the running and upcoming ones, the earliest start first (with <paramref name="endedSince"/>: only those that ended after it, `state` `ended` with their final `top`, for the panel's `ended_competitions`; an older launcher reads any other state as upcoming, so they never mix; a board is read for each one, a cache is the upgrade path), `{id, name, state, from, until, metric, order, prizes, animal, own, top, podium}`, `top` the first 3 rows of a running or ended one (`{rank, handle, avatar, value}`),
    /// `prizes` as in <see cref="CompetitionJson"/>, `animal` the key of the event's animal (facts `animals`) the rule is about (its client species and coats), null when none is.</summary>
    JsonArray CompetitionsPanel(long account, string site, JsonNode? animals, double? endedSince = null, string? lang = null)
    {
        string? AnimalOf(CompetitionRule r) => (animals as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(a => Py.L(a["species"]) == (r.ClientSpecies ?? r.Species) && (a["coat"] is { } coat ? r.Coats.Contains(Py.L(coat)) : r.Coats.Length == 0))?["key"]?.GetValue<string>();
        var now = Clock();
        using var con = Store.Open();
        return new([.. Competitions.Where(c => (endedSince is { } since ? c.Until <= now && c.Until > since : now < c.Until) && c.VisibleAt(now)).OrderBy(c => c.From).ThenBy(c => c.Id).Select(c =>
        {
            var board = now >= c.From ? CompetitionBoard(con, c, account) : [];
            return (JsonNode?)new JsonObject
            {
                ["id"] = c.Id, ["name"] = CompetitionName(lang, c), ["state"] = c.StateAt(now), ["from"] = c.From, ["until"] = c.Until, ["metric"] = c.Rule.Metric, ["order"] = c.Rule.Lowest ? "lowest" : "highest",
                ["prizes"] = new JsonArray([.. c.Prizes.Select(p => (JsonNode?)new JsonObject { ["place"] = p.Place, ["em"] = p.Em, ["gm"] = p.Gm, ["trophy"] = p.Trophy is { } t ? $"trophy-{t.Replace('_', '-')}" : null })]),
                ["animal"] = AnimalOf(c.Rule),
                ["own"] = Own(c, board, account),
                ["top"] = new JsonArray([.. board.Take(3).Select(s => (JsonNode?)new JsonObject { ["rank"] = s.Place, ["handle"] = s.Handle, ["avatar"] = AvatarUrl(s.Account, site), ["value"] = ShownValue(c, s.Value) })]),
                ["podium"] = Podium(c, board),
            };
        })]);
    }
}
