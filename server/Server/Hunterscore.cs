// The hunterscore and achievements of a community server's account (docs/server.md#the-hunterscore): the rank rows of the facts
// file and the achievement definitions over the account's statistics (the restored ones plus this server's hunts: a closed hunt's
// stored when it closes, the open hunt's so far, stored again with each heartbeat that brings events of it).
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>The hunterscore of these counts: per rank row, min(cap, value), summed (<see cref="RankValues"/>).</summary>
    // A promise to players: only what docs/server.md's hunterscore section lists counts. Missions, competitions, challenges, achievements and trophy scores add nothing.
    public static long Score(Facts facts, JsonObject userStats, Dictionary<long, long>? archived = null) =>
        RankValues(facts, userStats, archived).Sum(v => Math.Min(facts.RankCap, v));

    /// <summary>The value of every rank row of the facts file, in its order: the ethical kills of its species (the variants, 100 and up, count for
    /// theirs) or of its weapons (all ammo), or the pickups of its collectable types. userStats is the Statistics/total `data`
    /// (`animal.<species>.ethical_kills`, `weapon.<item>.<ammo>.ethical_kills`, `collectables.<type>.collected`). `archived` (<see cref="ArchivedRanks"/>) is added to
    /// the row of the same id.</summary>
    public static long[] RankValues(Facts facts, JsonObject userStats, Dictionary<long, long>? archived = null)
    {
        // a backup's user_stats is stored verbatim: a key that is no id or a counter that is no number counts 0, and a counter
        // counts at most a billion (far above any real count), so no sum below can overflow
        static long Count(JsonNode? n) => Py.IsNum(n) ? (long)Math.Clamp(Py.D(n), 0, 1e9) : 0;
        static IEnumerable<(long Id, JsonObject Entry)> Entries(JsonObject stats, string kind) =>
            (stats[kind] as JsonObject ?? []).Where(kv => kv.Value is JsonObject && long.TryParse(kv.Key, out _))
                .Select(kv => (long.Parse(kv.Key), (JsonObject)kv.Value!));
        static void Add(Dictionary<long, long> d, long id, long n) => d[id] = d.GetValueOrDefault(id) + n;

        Dictionary<long, long> animal = [], weapon = [], collectables = [];
        foreach (var (id, e) in Entries(userStats, "animal"))
            Add(animal, ((id % 100) + 100) % 100, Count(e["ethical_kills"]));  // variants (100+) count for their species
        foreach (var (id, e) in Entries(userStats, "weapon"))
            Add(weapon, id, e.Sum(ammo => ammo.Value is JsonObject a ? Count(a["ethical_kills"]) : 0));
        foreach (var (id, e) in Entries(userStats, "collectables"))
            Add(collectables, id, Count(e["collected"]));
        return [.. facts.Ranks.Select(r => (r.Category switch
        {
            "animal" => animal.GetValueOrDefault(r.Ids[0]),
            "weapon" => r.Ids.Sum(weapon.GetValueOrDefault),
            _ => r.Ids.Sum(collectables.GetValueOrDefault),
        }) + (archived?.GetValueOrDefault(r.Id) ?? 0))];
    }

    /// <summary>The counts of an account's archived ranks reply (`game_user_<uid>_ranks.json` of its extras: `[{category_id, id, value}]`) by row `id`, as the base of the rank rows
    /// when the account has no statistics row (a claim whose archive held only the public pages); null otherwise. An account with a statistics row never uses it (the statistics hold the same counts):
    /// a claim or a zip with statistics, and one whose only statistics are a minigame score, which gets an empty row; an own-mode zip with no statistics at all does use it. A row whose id is no long or the facts file lacks is ignored when
    /// the counts are read; a value that is no number counts 0 and at most a billion; a reply that cannot be read counts no base (logged for `logFor`, the account whose score is written).</summary>
    static Dictionary<long, long>? ArchivedRanks(Db con, long? logFor = null)
    {
        if (con.Scalar("SELECT body FROM extras WHERE account_id = $a AND path GLOB 'game_user_[0-9]*_ranks.json' AND NOT EXISTS (SELECT 1 FROM statistics WHERE account_id = $a) ORDER BY path LIMIT 1") is not string body)
            return null;
        Dictionary<long, long> counts = [];
        try
        {
            foreach (var row in JsonNode.Parse(body) as JsonArray ?? [])
                if (row is JsonObject && TryKey(row["id"], out var id))
                    counts[id] = Py.IsNum(row["value"]) ? (long)Math.Clamp(Py.D(row["value"]), 0, 1e9) : 0;
        }
        catch (Exception e) when (e is JsonException or InvalidCastException or InvalidOperationException)
        {
            if (logFor is { } account)
                Console.WriteLine($"hunterscore of account {account}: the archived ranks reply is not counted: {e.Message}");
            return null;
        }
        return counts;
    }

    /// <summary>Where an account's referral entry has the archived ranks base counted (<see cref="HunterscoreIn"/>).</summary>
    const string RanksBaseCounted = "hunterscore_ranks_base_counted";

    /// <summary><see cref="RankValues"/> of the account's counts: the single place the hunterscore, the ranks replies and the website's ranks read the rows from, so the archived base reaches all of them.</summary>
    long[] RankValuesOf(Db con, JsonObject stats) => RankValues(facts, (JsonObject)stats["data"]!, ArchivedRanks(con));

    /// <summary>The expeditions whose statistics are (re)computed: the open one (its counts so far, flagged `open`, so the profile's statistics, the ranks and the hunterscore include it), a closed one that has none, and a closed one that
    /// still holds its open counts.</summary>
    const string Unstored = "(end_ts IS NULL OR stats IS NULL OR json_extract(stats, '$.open') = 1)";

    /// <summary>The key of a hunt's stored statistics that says they were counted without carcasses (#2175). A server from before counts them in and writes no such key, so `admin carcasses` takes
    /// them off exactly the statistics without it: nothing else can make it take a real animal off.</summary>
    const string CarcassesLeftOut = "noCarcasses";

    /// <summary>The statistics (<see cref="HuntStatsOf"/>) every expedition of the account <see cref="Unstored"/> is to be stored with, by expedition id. An open expedition's are flagged `open` and made again every time.</summary>
    Dictionary<long, string> HuntStatsToStore(Db con, long account)
    {
        Dictionary<long, string> hunts = [];
        foreach (var e in con.Rows("SELECT id, start_ts, end_ts, first_event, distance, (SELECT MIN(n.first_event) FROM expeditions n"
                                   + " WHERE n.account_id = $a AND n.id > e.id) FROM expeditions e"
                                   + " WHERE account_id = $a AND " + Unstored))
        {
            var stats = HuntStatsOf(con, account, e);
            if (e[2] is DBNull)
                stats["open"] = true;
            hunts[(long)e[0]] = Py.Dumps(stats);
        }
        return hunts;
    }

    /// <summary>The kills of the hunt <paramref name="hunt"/> (its harvests' pages name it; a carcass pick-up is none), newest first: (individual, harvest, the coat the page holds). Read through `harvests_expedition`, not every harvest
    /// of the account, under the write lock of each heartbeat with hunt events (#1159); CROSS JOIN keeps the harvests the outer loop (the planner would rather read the account's kills in order than sort).</summary>
    internal static List<object[]> HuntKills(Db con, object hunt, bool others = false) =>
        con.Rows("SELECT k.individual, k.harvest, json_extract(h.body, '$.texture_id') FROM harvests h CROSS JOIN kills k ON k.account_id = $a AND k.kill_id = h.kill_id"
                 + $" WHERE h.account_id = $a AND json_extract(h.body, '$.expedition_id') = ? AND {Facts.NotCarcass("h.body")}"
                 + (others ? " AND NOT EXISTS (SELECT 1 FROM brought_harvests b WHERE b.account_id = $a AND b.kill_id = h.kill_id AND b.hidden = 1)" : "") + " ORDER BY k.kill_id DESC", hunt);

    /// <summary>The statistics (<see cref="HuntStats"/>) of the expedition row `e` (id, start_ts, end_ts, first_event, distance, the next expedition's first_event). Its events end where the next expedition's begin; its kills are its
    /// harvests (event 3): each counts for its species and for the ammo of its last hit, ethical when no hit used an ammo not permitted on its species. An open expedition (no end_ts) lasts until now and has no distance
    /// (the game reports it at the end). A kill whose rows cannot be read back (a number that is not finite) is skipped and logged; a hunt with such an event counts nothing (logged).</summary>
    JsonObject HuntStatsOf(Db con, long account, object[] e, bool others = false)
    {
        var kills = new List<(JsonNode?, List<JsonObject>, bool)>();
        foreach (var k in HuntKills(con, e[0], others))
            try
            {
                var sp = Parse(k[1])["extended_species"];
                var hits = KillHits(con, Py.FromSql(k[0]), (string)k[1]);
                kills.Add((sp, hits, Ethical(sp, Py.FromSql(k[2]), hits, HarvestEvent(con, (string)k[1]))));  // judged by its animal, its coat as its page holds it (State.KindOf)
            }
            catch (Exception ex) when (ex is not SqliteException)  // a value a player sent, of any kind; a database error stays an error
            {
                Console.WriteLine($"statistics of account {account}: a kill is not counted: {ex.Message}");
            }
        var distance = Py.FromSql(e[4]);
        try
        {
            var counted = HuntStats(con, Py.FromSql(e[3]), e[5] is long until ? until : long.MaxValue, kills,
                                    Math.Max(0, (long)((e[2] is DBNull ? Clock() : Convert.ToDouble(e[2])) - Convert.ToDouble(e[1]))), Py.Truthy(distance) ? distance : 0);
            counted[CarcassesLeftOut] = true;
            return counted;
        }
        catch (Exception ex) when (ex is not SqliteException)
        {
            Console.WriteLine($"statistics of account {account}: a hunt is not counted: {ex.Message}");
            return new JsonObject { ["duration"] = 0, ["distance"] = 0, ["data"] = new JsonObject { ["achievements"] = new JsonArray() } };
        }
    }

    /// <summary>The account's statistics (Statistics/total: `duration`, `distance`, `data`); only its hunts when the
    /// restored ones cannot be read back (logged).</summary>
    static JsonObject StoredStats(Db con, long account, bool withOpen = true, IReadOnlyDictionary<long, string>? recounted = null)
    {
        try
        {
            return (JsonObject)RestoredReads.StatisticsTotal(con, withOpen, recounted: recounted);
        }
        catch (Exception e) when (e is JsonException or InvalidCastException or InvalidOperationException)
        {
            Console.WriteLine($"hunterscore of account {account}: the restored statistics are not counted: {e.Message}");
            var hunts = new JsonObject();
            var (distance, duration) = RestoredReads.AddHunts(con, hunts, withOpen, recounted);
            return new JsonObject { ["duration"] = duration, ["distance"] = distance, ["data"] = hunts };
        }
    }

    /// <summary>The daily mission kinds of an achievement path by name, as the statistics key them.</summary>
    static readonly Dictionary<string, long> DailyMissions = new() { ["EASY"] = 1, ["MEDIUM"] = 2, ["HARD"] = 3 };

    /// <summary>The counter an achievement's `value` path names in the statistics (Statistics/total): segments split on `.`; the
    /// root `animal`, `weapon`, `collectable` or `daily_missions` is that object of `data`, `distance` the metres / 1000 (km) and
    /// `duration` the seconds / 3600 (hours); the segment after the root is a name (a species or item define, a daily mission kind) or an
    /// id; `*` sums every child, `[a,b]` the ones listed; the last segment is the counter. What is missing or no number counts 0.</summary>
    // A species variant (id 100 and up) is an entry of its own here, while the hunterscore counts it for its base species. On purpose: making them alike would change earned achievements.
    double AchievementValue(JsonObject stats, string path)
    {
        var segments = path.Split('.');
        if (segments[0] is "distance" or "duration")
            return Py.IsNum(stats[segments[0]]) ? Py.D(stats[segments[0]]) / (segments[0] == "distance" ? 1000 : 3600) : 0;
        var names = segments[0] switch { "animal" => speciesIds, "weapon" or "collectable" => itemIds, _ => DailyMissions };
        double Sum(JsonNode? n, int i)
        {
            if (i == segments.Length)
                return Py.IsNum(n) ? Py.D(n) : 0;
            if (n is not JsonObject o)
                return 0;
            var s = segments[i];
            if (s == "*")
                return o.Sum(kv => Sum(kv.Value, i + 1));
            return (s.StartsWith('[') && s.EndsWith(']') ? s[1..^1].Split(',') : [s]).Select(k => k.Trim())
                .Sum(k => Sum(o[i == 1 && names.TryGetValue(k, out var key) ? key.ToString() : k], i + 1));
        }
        return Sum((stats["data"] as JsonObject)?[segments[0] == "collectable" ? "collectables" : segments[0]], 1);
    }

    /// <summary>The achievement rows <see cref="ReadHunterscore"/> writes for these statistics, each with how many thresholds it newly earns and whether the row is new or its counter or times change: for every definition of the connect reply's
    /// `achievements` (`value` path, `triggers` thresholds), `now` for each threshold at most its value (<see cref="AchievementValue"/>) that has no time yet (a stored 0 is none), and that value
    /// (a stored larger one stays); a row is planned when the account has one or the value is above 0. Reads only.</summary>
    List<(long Id, long Category, long Group, JsonNode Value, JsonObject Triggers, int Earned, bool Changed)> AchievementPlan(Db con, JsonObject stats, long now)
    {
        var plan = new List<(long, long, long, JsonNode, JsonObject, int, bool)>();
        var rows = con.Rows("SELECT id, triggers, value FROM achievements WHERE account_id = $a").Where(r => r[0] is long).ToDictionary(r => (long)r[0]);
        foreach (var def in Arr(G(connect, "achievements", null)).OfType<JsonObject>())
        {
            if (!TryKey(def["id"], out var id) || !Py.IsStr(def["value"]))
                continue;
            var value = AchievementValue(stats, (string)def["value"]!);
            var row = rows.GetValueOrDefault(id);
            if (row is null && value <= 0)
                continue;
            var triggers = row is null ? new JsonObject() : Parse(row[1]);
            var earned = 0;
            foreach (var t in Arr(def["triggers"]))
                if (Py.IsNum(t) && Py.D(t) <= value && !(triggers[Py.Str(t)] is { } had && Py.IsNum(had) && Py.D(had) > 0))
                {
                    triggers[Py.Str(t)] = now;
                    earned++;
                }
            var stored = row is null ? null : JsonNode.Parse((string)row[2]);
            JsonNode written = Py.IsNum(stored) && Py.D(stored) > value ? stored! : (long)Math.Clamp(Math.Floor(value), 0, 1e15);
            plan.Add((id, TryKey(def["category"], out var c) ? c : 0, TryKey(def["group"], out var g) ? g : 0, written, triggers,
                      earned, row is null || earned > 0 || !(Py.IsNum(stored) && Py.D(stored) == Py.D(written))));
        }
        return plan;
    }

    /// <summary>A closed expedition whose statistics are not final: none yet, or the counts it had while it was open.</summary>
    public const string ClosedUnstored = "end_ts IS NOT NULL AND (stats IS NULL OR json_extract(stats, '$.open') = 1)";

    /// <summary>Store the statistics of the account's hunts that need them (<see cref="HuntStatsToStore"/>: the newly closed ones and the open one), then recompute its
    /// hunterscore and store it in its connect `account` and, for a restored account, its Me/me profile, and, when <paramref name="closing"/>, award the
    /// achievements its closed hunts reach (<see cref="ReadHunterscore"/>; the open hunt's counts so far earn none). Every close path, a restore and the start passes (the recount of a start whose stamp differs, `StartPasses`) call it with `closing`, outside a transaction; a heartbeat that brings
    /// events of the open hunt calls it without, so the hunterscore counts the hunt so far but an achievement is earned, and its time set, only when the hunt closes (the hunt's page lists the ones earned at its close).
    /// The hunterscore and achievements are computed on a community server only; the recorded account
    /// (LocalAccount) keeps the recorded player's values. Always the computed value: what cannot be read counts 0, so a close, a
    /// restore or the start never fails and a backup's own value never stays.
    /// ponytail: sums every stored hunt of the account at every close and every heartbeat with hunt events; a running total was measured as not needed (#2080).</summary>
    public void UpdateHunterscore(Db con, long account, bool closing = true)
    {
        con.Begin();
        HunterscoreIn(con, account, closing);
        con.Commit();
    }

    /// <summary><see cref="UpdateHunterscore"/> inside the caller's transaction (a view of another account's, <see cref="Db.Sharing"/>, works too). A restore or claim passes `scoreBefore`, the account's hunterscore before it: what the
    /// backup added moves the score a referral entry counts from (<see cref="RebaseReferral"/>), so it is never "gained"; the archived ranks base moves it the first time it is counted, whenever that is.</summary>
    internal void HunterscoreIn(Db con, long account, bool closing, double? scoreBefore = null) => ReadHunterscore(con, account, closing, scoreBefore)(con);

    /// <summary>The reading half of <see cref="HunterscoreIn"/>: everything it writes, worked out without writing, and returned as the writing half. The start's recount (<see cref="RecountHunterscores"/>) runs this half
    /// without the write lock, so it must only read, and only through <paramref name="con"/> (<see cref="Db.Note"/>).</summary>
    // Each of the hunt statistics not stored yet is counted below as if it were (`recounted`). Achievements are awarded here, when a hunt closes: `now` (that close, else the current time) is stored for each
    // threshold reached that has no time yet; times already stored, a restore's too, are kept. The game works out an unlock by itself and never tells the server, and it would announce a changed earn time again.
    Action<Db> ReadHunterscore(Db con, long account, bool closing, double? scoreBefore = null)
    {
        // the hunts closed since the last time carry their close as the earn time, so a hunt's page lists what it earned (several closed at once share the latest)
        var closedAt = closing ? con.Scalar("SELECT MAX(end_ts) FROM expeditions WHERE account_id = $a AND " + ClosedUnstored) : null;
        var hunts = HuntStatsToStore(con, account);
        void StoreHunts(Db to)
        {
            foreach (var (id, text) in hunts)
                to.Exec("UPDATE expeditions SET stats = ? WHERE account_id = $a AND id = ?", text, id);
        }
        if (!Online || account == LocalAccount)
            return StoreHunts;
        var stats = StoredStats(con, account, recounted: hunts);
        var data = (JsonObject)stats["data"]!;
        var archived = ArchivedRanks(con, account);
        var score = Score(facts, data, archived);
        var shown = con.Filtering ? ShownScore(con, hunts) : null;
        var unarchived = archived is null ? 0 : Score(facts, data);
        List<(long Id, long Category, long Group, JsonNode Value, JsonObject Triggers, int Earned, bool Changed)> achievements = [];
        if (closing)
        {
            var closed = con.Scalar("SELECT 1 FROM expeditions WHERE account_id = $a AND end_ts IS NULL") is null ? stats : StoredStats(con, account, withOpen: false, recounted: hunts);
            achievements = AchievementPlan(con, closed, closedAt is null or DBNull ? (long)Clock() : (long)Convert.ToDouble(closedAt));
        }
        return to =>
        {
            StoreHunts(to);
            StoreScore(to, account, score);
            if (to.Filtering) StoreShown(to, shown);
            if (scoreBefore is { } before) RebaseReferral(to, account, before, score);
            // the first time the archived base is counted (a start recount, a heartbeat or a close, whichever comes first: a claim made before this was counted) moves the entry by it: it is never "gained"
            if (archived is not null && PlayerRows.AddExtra(to, RanksBaseCounted, JsonValue.Create(true)) && scoreBefore is null)
                RebaseReferral(to, account, unarchived, score);
            SettleReferralOf(to, account);  // a recruit's hours and score gained may qualify him (Referrals.cs)
            foreach (var (id, category, group, value, triggers, _, _) in achievements)
                PlayerRows.AddAchievement(to, id, category, group, value, triggers);
        };
    }

    /// <summary>The hunterscore in the account's connect `account` and, for a restored account, its Me/me profile.</summary>
    // The game shows a new score only at its next connect: an old value in a running game is no lost score.
    static void StoreScore(Db con, long account, long score)
    {
        con.Exec("UPDATE accounts SET account = json_set(account, '$.hunterscore', ?) WHERE id = ?", score, account);
        con.Exec("UPDATE profile SET body = json_set(body, '$.hunterscore', ?) WHERE account_id = $a", score);
    }

    /// <summary>The game's category ids of the rank rows, and the names the website's tabs give them (index = category id - 1).</summary>
    static readonly string[] RankKinds = ["animals", "weapons", "collectables"];

    static int RankCategory(Facts.Rank r) => r.Category switch { "animal" => 1, "weapon" => 2, _ => 3 };

    /// <summary>The website's milestone rows by the achievement category they come from.</summary>
    static readonly Dictionary<long, string> MilestoneKinds = new() { [0] = "animals", [1] = "weapons", [2] = "exploration", [4] = "day-mission" };

    (JsonObject Stats, long[] Ranks) CountsOf(long account, bool own)
    {
        using var con = Con(account);
        var stats = (own ? null : PublicStatistics(con, account)) ?? StoredStats(con, account);
        return (stats, RankValuesOf(con, stats));
    }

    /// <summary>`/game/user/&lt;id&gt;/ranks` of an account: `[{id, category_id, value}]`, one per rank row of the facts file (<see cref="RankValues"/>
    /// over the account's statistics, the restored ones plus the server hunts (the open one so far), or the archived ranks reply plus the server hunts when the account has no restored statistics): the same counts the hunterscore adds up, here before its cap).</summary>
    public byte[] RanksReply(long account, bool own = true) => Py.DumpBytes(new JsonArray([.. ShownRanks(CountsOf(account, own).Ranks)
        .Select(x => (JsonNode?)new JsonObject { ["id"] = x.Rank.Id, ["category_id"] = RankCategory(x.Rank), ["value"] = x.Value })]));

    /// <summary>An account's rank counts, each with its row, without the animal rank of an add-on that is not on offer (the hunterscore counts it as any other).</summary>
    IEnumerable<(Facts.Rank Rank, long Value)> ShownRanks(long[] counts) =>
        facts.Ranks.Zip(counts).Where(x => x.First.Category != "animal" || facts.HasSpecies(x.First.Ids[0], OfferedAddons));

    /// <summary>The picture of an achievement definition, its `icon_url` without the extension (the website's slot `ach-icon-&lt;icon&gt;`); null without one.</summary>
    static string? AchievementIcon(JsonNode? def) =>
        Py.IsStr(def?["icon_url"]) && (string)def!["icon_url"]! is { Length: > 0 } icon ? System.IO.Path.ChangeExtension(icon, null) : null;

    /// <summary>What a profile page's ranks tab and milestones show of an account, `GET /hunters/&lt;handle&gt;/ranks`: `cap` (what a rank row adds to the
    /// hunterscore at most), `ranks` [{id, category: animals|weapons|collectables, name, value}] (the rows of <see cref="RanksReply"/> with their titles) and
    /// `milestones` [{category: animals|weapons|exploration|day-mission, title, stepTitle, stepText, icon, steps, value}], one per connect `achievements` definition: its
    /// group's title, its own `title` and `description` as `stepTitle` and `stepText` (format strings with "%d" for a step's threshold, "" without one), its `icon_url` without the extension (null without one), its `triggers` thresholds and the counter its `value` path names (<see cref="AchievementValue"/>, whole).</summary>
    public JsonObject PublicRanks(long account, bool own = true)
    {
        var (stats, counts) = CountsOf(account, own);
        var ranks = ShownRanks(counts).Select(x => (JsonNode?)new JsonObject
        {
            ["id"] = x.Rank.Id, ["category"] = RankKinds[RankCategory(x.Rank) - 1], ["name"] = x.Rank.Title, ["value"] = x.Value,
        });
        var milestones = new JsonArray();
        foreach (var def in Arr(G(connect, "achievements", null)).OfType<JsonObject>())
            if (TryKey(def["category"], out var category) && MilestoneKinds.TryGetValue(category, out var kind) && Py.IsStr(def["value"]))
                milestones.Add(new JsonObject
                {
                    ["category"] = kind, ["title"] = C(def["group_title"]) ?? "", ["stepTitle"] = C(def["title"]) ?? "", ["stepText"] = C(def["description"]) ?? "",
                    ["icon"] = AchievementIcon(def),
                    ["steps"] = new JsonArray([.. Arr(def["triggers"]).Where(Py.IsNum).Select(t => (JsonNode?)Py.L(t))]),
                    ["value"] = (long)Math.Clamp(Math.Floor(AchievementValue(stats, (string)def["value"]!)), 0, 1e15),
                });
        return new JsonObject { ["cap"] = facts.RankCap, ["ranks"] = new JsonArray([.. ranks]), ["milestones"] = milestones };
    }
}
