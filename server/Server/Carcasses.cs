using System.Text.Json.Nodes;

namespace Resurgence.Server;

/// <summary>`admin carcasses` (#2175): what was stored of elk carcass pick-ups (<see cref="Facts.IsCarcass"/>) before the server knew them.
/// The doe carcass (#2224) needs no correction: the server knew it before its content package was published, so none was ever stored.</summary>
public sealed partial class State
{
    /// <summary>The kinds of row <see cref="CorrectCarcasses"/> changes: each line's `change`.</summary>
    public static readonly string[] CarcassChanges = ["kill", "harvestEvent", "harvestPage", "sighting", "flag", "huntStatistics", "achievement", "hunterscore"];

    /// <summary>Give every stored carcass pick-up and carcass sighting the carcass's species, flag the pick-up's event (a rolled-back server leaves flagged events out of its missions), and take what the pick-up
    /// itself added off the hunt statistics, the achievement counters that came from them (never an earned time) and the hunterscore; nothing else is counted again. gm$, missions, boards and competitions never
    /// had one: a carcass has no score and no mission accepts it. One line per value that changes, account by account, each account's after its own transaction; without <paramref name="apply"/> the same lines,
    /// read in a deferred transaction (#1199). A second run changes nothing.</summary>
    // Known limit, on purpose: skill points given for a carcass are not taken back; only statistics, achievement counters and the hunterscore are corrected.
    public IEnumerable<JsonObject> CorrectCarcasses(bool apply)
    {
        List<long> ids;
        using (var all = Store.Open())
            ids = all.Rows("SELECT id FROM accounts ORDER BY id").Select(r => (long)r[0]).ToList();
        foreach (var id in ids)
        {
            // only an account with a carcass row is read further, and takes the write lock
            using (var look = Con(id))
                if (look.Scalar("SELECT 1 FROM kills WHERE account_id = $a AND json_extract(harvest, '$.base_texture') = ? UNION ALL SELECT 1 FROM events"
                                + " WHERE account_id = $a AND event = 7 AND json_extract(body, '$.texture') = ? AND json_extract(body, '$.population') = 0 LIMIT 1", Facts.CarcassTexture, Facts.CarcassCoat) is null)
                    continue;
            var lines = new List<JsonObject>();
            void Pass(bool write) => StartPasses.Retry(() =>
            {
                lines.Clear();
                using var con = Con(id);  // closing it ends a transaction left open
                con.Begin(writes: write);
                CorrectCarcasses(con, id, write, lines);
                if (!write)
                    return;
                if (lines.Count > 0)
                {
                    Aggregates.Rebuild(con, id);
                    Recount(con);  // a carcass's event leaves the counts of unfinished objectives
                    Store.RotateCardToken(con);
                }
                con.Commit();
            });
            Pass(write: false);  // the write lock only for an account with something to change
            if (apply && lines.Count > 0)
                Pass(write: true);
            if (apply && lines.Count > 0 && TrySweepCards(id) is { } sweepFailure)
                Console.Error.WriteLine(sweepFailure);
            foreach (var line in lines)
                yield return line;
        }
    }

    void CorrectCarcasses(Db con, long account, bool apply, List<JsonObject> lines)
    {
        void Line(string change, string key, JsonNode? row, JsonNode? from, JsonNode? to) =>
            lines.Add(new JsonObject { ["account"] = account, ["change"] = change, [key] = row, ["from"] = from, ["to"] = to });
        void Write(string sql, params object?[] args)
        {
            if (apply)
                con.Exec(sql, args);
        }

        // by hunt, each counter a carcass added one to, and where in the statistics' data it is. Corrected ones too: a rolled-back server counts them again when it counts a hunt
        var hunts = new SortedDictionary<long, List<(string[] Path, string Counter)>>();
        void Counted(long hunt, string[] path, string counter)
        {
            if (!hunts.TryGetValue(hunt, out var counted))
                hunts[hunt] = counted = [];
            counted.Add((path, counter));
        }
        void Flag(long id, long? kill)
        {
            var had = con.Scalar("SELECT state FROM harvest_flags WHERE account_id = $a AND event_id = ?", id) as string;
            if (had == "carcass")
                return;  // a harvest check's row becomes a carcass's too: it is not listed, cleared or voided any more
            if (apply)
                FlagCarcass(con, id, kill, Clock());
            Line("flag", "event", id, had, "carcass");
        }
        var seen = new HashSet<long>();  // two kills with one harvest text share its events: one each, in order
        var kills = con.Rows("SELECT k.kill_id, k.species, k.harvest, h.body, k.individual FROM kills k LEFT JOIN harvests h ON h.account_id = $a AND h.kill_id = k.kill_id"
                             + " WHERE k.account_id = $a AND json_extract(k.harvest, '$.base_texture') = ? ORDER BY k.kill_id", Facts.CarcassTexture).ToList();
        var left = kills.GroupBy(k => (string)k[2]).ToDictionary(g => g.Key, g => g.Count());
        foreach (var k in kills)
        {
            var kill = (long)k[0];
            var page = k[3] is string ? Parse(k[3]) as JsonObject : null;
            var old = (string)k[2];
            var harvest = (JsonObject)Parse(old)!;
            var was = C(harvest["extended_species"]);
            var uncorrected = !Is(was, Facts.CarcassSpecies) || !Is(Py.FromSql(k[1]), Facts.CarcassSpecies);
            if (page is not null && Py.IsNum(page["expedition_id"]))
            {
                // what the server before the carcasses were known counted, by its own lookup: the hits since the latest sighting of any kind
                var hits = con.Rows(HitsSince("(SELECT MAX(id) FROM events WHERE account_id = $a AND event = 7 AND individual = ?1 AND id < k.id)") + " ORDER BY events.id",
                                    Py.FromSql(k[4]), old).Select(r => Parse(r[1])).ToList();
                var ethical = Ethical(was, page["texture_id"], hits, HarvestEvent(con, old));
                string[][] paths = hits.Count > 0 ? [["animal", Py.Str(was)], ["weapon", Py.Str(hits[^1]["weapon_id"]), Py.Str(hits[^1]["ammunition_id"])]] : [["animal", Py.Str(was)]];
                foreach (var path in paths)
                {
                    Counted(Py.L(page["expedition_id"]), path, "kills");
                    if (ethical)
                        Counted(Py.L(page["expedition_id"]), path, "ethical_kills");
                }
            }
            var events = con.Rows("SELECT id FROM events WHERE account_id = $a AND event = 3 AND body = ? ORDER BY id", old).Select(r => (long)r[0]).Where(id => !seen.Contains(id)).ToList();
            if (--left[old] > 0 && events.Count > 1)
                events.RemoveRange(1, events.Count - 1);  // the last kill of the text takes what is left
            seen.UnionWith(events);
            var body = old;
            if (uncorrected)
            {
                harvest["extended_species"] = Facts.CarcassSpecies;
                body = Py.Dumps(harvest);
                Write("UPDATE kills SET species = ?, harvest = ? WHERE account_id = $a AND kill_id = ?", Facts.CarcassSpecies, body, kill);
                Line("kill", "kill", kill, C(was), Facts.CarcassSpecies);
            }
            foreach (var id in events)
            {
                if (body != old)  // the kill's harvest event is the same text: its hits are found by it, so it is rewritten with it
                {
                    Write("UPDATE events SET body = ? WHERE account_id = $a AND id = ?", body, id);
                    Line("harvestEvent", "event", id, C(was), Facts.CarcassSpecies);
                }
                Flag(id, kill);
            }
            if (page is not null && !Is(page["species"], Facts.CarcassSpecies))
            {
                var shown = C(page["species"]);
                page["species"] = Facts.CarcassSpecies;
                page["species_define"] = C(Lookup(species, (JsonNode)Facts.CarcassSpecies)?["define"]);
                Write("UPDATE harvests SET body = ? WHERE account_id = $a AND kill_id = ?", Py.Dumps(page), kill);
                Line("harvestPage", "kill", kill, shown, Facts.CarcassSpecies);
            }
        }
        var spotted = new HashSet<(long, long, string)>();  // statistics count one spot and one track of an individual a hunt
        foreach (var r in con.Rows("SELECT id, body, individual FROM events WHERE account_id = $a AND event = 7 AND json_extract(body, '$.texture') = ? AND json_extract(body, '$.population') = 0 ORDER BY id", Facts.CarcassCoat))
        {
            if (Parse(r[1]) is not JsonObject sighting || !Facts.IsCarcassSighting(sighting))
                continue;
            var was = C(sighting["species"]);
            var uncorrected = !Is(was, Facts.CarcassSpecies);
            // its spots and clues: those of its individual in its hunt, until the individual is seen again (numbers are reused by the next hunt)
            foreach (var c in con.Rows("SELECT id, event, COALESCE((SELECT id FROM expeditions WHERE account_id = $a AND COALESCE(first_event, 0) < c.id ORDER BY id DESC LIMIT 1), 0) FROM events c"
                                       + " WHERE account_id = $a AND event IN (11, 12) AND individual = ?1 AND id > ?2 AND id < COALESCE((SELECT MIN(id) FROM events WHERE account_id = $a AND event = 7"
                                       + " AND individual = ?1 AND id > ?2), 9223372036854775807) AND id <= COALESCE((SELECT MIN(first_event) FROM expeditions WHERE account_id = $a AND first_event >= ?2), 9223372036854775807)"
                                       + " ORDER BY id", Py.FromSql(r[2]), r[0]))
            {
                if (SpawnBefore(con, sighting["individual"], (long)r[0]) is { Count: > 0 } earlier && !Facts.IsCarcassSighting(earlier))
                    break;  // a living animal had the number first: they are its
                Flag((long)c[0], null);
                var counter = (long)c[1] == 11 ? "spots" : "tracks";
                if (spotted.Add(((long)c[2], (long)c[1], Convert.ToString(r[2], System.Globalization.CultureInfo.InvariantCulture)!)))
                    Counted((long)c[2], ["animal", Py.Str(was)], counter);
            }
            if (!uncorrected)
                continue;
            sighting["species"] = Facts.CarcassSpecies;
            Write("UPDATE events SET body = ? WHERE account_id = $a AND id = ?", Py.Dumps(sighting), r[0]);
            Line("sighting", "event", (long)r[0], was, Facts.CarcassSpecies);
        }

        var recounted = new Dictionary<long, string>();
        foreach (var (hunt, counted) in hunts)
            foreach (var e in con.Rows("SELECT id, start_ts, end_ts, first_event, distance, (SELECT MIN(n.first_event) FROM expeditions n WHERE n.account_id = $a AND n.id > e.id), stats FROM expeditions e"
                                       + " WHERE account_id = $a AND id = ? AND end_ts IS NOT NULL AND stats IS NOT NULL AND json_extract(stats, '$.open') IS NOT 1"
                                       + $" AND json_extract(stats, '$.{CarcassesLeftOut}') IS NULL", hunt))
            {
                var stored = (JsonObject)Parse(e[6])!;
                var (from, to) = TakeCarcasses(stored["data"] as JsonObject, HuntStatsOf(con, account, e)["data"], counted);
                if (from.Count == 0)
                    continue;
                stored[CarcassesLeftOut] = true;
                recounted[hunt] = Py.Dumps(stored);
                Line("huntStatistics", "hunt", hunt, from, to);
            }
        if (recounted.Count == 0)
            return;

        // a counter these statistics gave is lowered with them; a larger one (a restore's) and every earned time stay
        var (before, after) = (StoredStats(con, account, withOpen: false), StoredStats(con, account, withOpen: false, recounted));
        foreach (var def in Arr(G(connect, "achievements", null)).OfType<JsonObject>())
        {
            if (!TryKey(def["id"], out var id) || !Py.IsStr(def["value"]))
                continue;
            double was = AchievementValue(before, (string)def["value"]!), now = AchievementValue(after, (string)def["value"]!);
            if (now >= was)
                continue;
            foreach (var r in con.Rows("SELECT value FROM achievements WHERE account_id = $a AND id = ?", id))
                if (JsonNode.Parse((string)r[0]) is var stored && Py.IsNum(stored) && Py.D(stored) <= was && Py.D(stored) > now)
                {
                    Write("UPDATE achievements SET value = ? WHERE account_id = $a AND id = ?", Py.Dumps((long)now), id);
                    Line("achievement", "id", id, stored, (long)now);
                }
        }

        // the score loses what these counts gave it, and nothing else is scored again
        if (Online && account != LocalAccount && con.Scalar("SELECT json_extract(account, '$.hunterscore') FROM accounts WHERE id = ?", account) is long score)
        {
            var archived = ArchivedRanks(con, account);
            var lost = Score(facts, (JsonObject)StoredStats(con, account)["data"]!, archived)
                       - Score(facts, (JsonObject)StoredStats(con, account, withOpen: true, recounted)["data"]!, archived);
            if (lost > 0)
            {
                if (apply)
                    StoreScore(con, account, Math.Max(0, score - lost));
                Line("hunterscore", "id", account, score, Math.Max(0, score - lost));
            }
        }
        foreach (var (hunt, stats) in recounted)
            Write("UPDATE expeditions SET stats = ? WHERE account_id = $a AND id = ?", stats, hunt);
    }

    /// <summary>Take off a hunt's stored statistics `data` what its carcasses added (`counted`: one entry, one count), never more than `data` holds above `without`, the hunt's counts with the carcasses
    /// left out (so statistics that already leave them out lose nothing). Returns each counter that changed, before and after.</summary>
    static (JsonObject From, JsonObject To) TakeCarcasses(JsonObject? data, JsonNode? without, List<(string[] Path, string Counter)> counted)
    {
        var (from, to) = (new JsonObject(), new JsonObject());
        static long Number(JsonNode? n) => Py.IsNum(n) ? Py.L(n) : 0;
        // the ethical kills after the kills: no more of them go than kills went (today's rules may judge a real animal otherwise than the stored count did), and they never end above them
        var gone = new Dictionary<string, long>();
        foreach (var group in counted.GroupBy(c => (Name: string.Join('.', c.Path), c.Counter)).OrderBy(g => g.Key.Counter == "ethical_kills"))
        {
            var (path, counter) = (group.First().Path, group.Key.Counter);
            var parents = new List<JsonObject>();
            var (entry, reference) = (data, without as JsonObject);
            foreach (var key in path)
            {
                if (entry?[key] is not JsonObject next) { entry = null; break; }
                parents.Add(entry);
                (entry, reference) = (next, reference?[key] as JsonObject);
            }
            if (entry is null)
                continue;
            var had = Number(entry[counter]);
            var most = counter == "ethical_kills" ? Math.Min(group.Count(), gone.GetValueOrDefault(group.Key.Name)) : group.Count();
            var left = had - Math.Clamp(had - Number(reference?[counter]), 0, most);
            if (counter == "kills")
                gone[group.Key.Name] = had - left;
            if (counter == "ethical_kills")
                left = Math.Min(left, Number(entry["kills"]));
            if (left == had)
                continue;
            (from[$"{group.Key.Name}.{counter}"], to[$"{group.Key.Name}.{counter}"]) = (had, left);
            if (left == 0)
                entry.Remove(counter);  // statistics hold no zero counter, and no empty entry
            else
                entry[counter] = left;
            for (var i = path.Length - 1; i >= 0 && entry.Count == 0; i--)
            {
                parents[i].Remove(path[i]);
                entry = parents[i];
            }
        }
        return (from, to);
    }
}
