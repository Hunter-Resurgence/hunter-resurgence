using System.Text.Json.Nodes;

namespace Resurgence.Server;

/// <summary>`admin carcasses` (#2175): what was stored of carcass pick-ups (<see cref="Facts.IsCarcass"/>) before the server knew them.</summary>
public sealed partial class State
{
    /// <summary>The kinds of row <see cref="CorrectCarcasses"/> changes: each line's `change`.</summary>
    public static readonly string[] CarcassChanges = ["kill", "harvestEvent", "harvestPage", "sighting", "flag", "huntStatistics", "achievement", "hunterscore"];

    /// <summary>Give every stored carcass pick-up and carcass sighting the carcass's species, flag the pick-up's event (a rolled-back server leaves flagged events out of its missions), and take what the pick-up
    /// itself added off the hunt statistics, the achievement counters that came from them (never an earned time) and the hunterscore; nothing else is counted again. gm$, missions, boards and competitions never
    /// had one: a carcass has no score and no mission accepts it. One line per value that changes, account by account, each account's after its own transaction; without <paramref name="apply"/> the same lines,
    /// read in a deferred transaction (#1199). A second run changes nothing.</summary>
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
            StartPasses.Retry(() =>
            {
                lines.Clear();
                using var con = Con(id);  // closing it ends a transaction left open
                con.Begin(writes: apply);
                CorrectCarcasses(con, id, apply, lines);
                if (!apply)
                    return;
                if (lines.Count > 0)
                {
                    Aggregates.Rebuild(con, id);
                    Store.RotateCardToken(con);
                }
                con.Commit();
            });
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

        // by hunt, each counter a carcass not yet corrected added one to, and where in the statistics' data it is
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
        var seen = new HashSet<long>();  // two kills with one harvest text have the same events
        foreach (var k in con.Rows("SELECT k.kill_id, k.species, k.harvest, h.body, k.individual FROM kills k LEFT JOIN harvests h ON h.account_id = $a AND h.kill_id = k.kill_id"
                                   + " WHERE k.account_id = $a AND json_extract(k.harvest, '$.base_texture') = ? ORDER BY k.kill_id", Facts.CarcassTexture))
        {
            var kill = (long)k[0];
            var page = k[3] is string ? Parse(k[3]) as JsonObject : null;
            var old = (string)k[2];
            var harvest = (JsonObject)Parse(old)!;
            var was = C(harvest["extended_species"]);
            var uncorrected = !Is(was, Facts.CarcassSpecies) || !Is(Py.FromSql(k[1]), Facts.CarcassSpecies);
            if (uncorrected && page is not null && Py.IsNum(page["expedition_id"]))
            {
                var hits = KillHits(con, Py.FromSql(k[4]), old);
                var ethical = Ethical(was, page["texture_id"], hits, HarvestEvent(con, old));
                string[][] paths = hits.Count > 0 ? [["animal", Py.Str(was)], ["weapon", Py.Str(hits[^1]["weapon_id"]), Py.Str(hits[^1]["ammunition_id"])]] : [["animal", Py.Str(was)]];
                foreach (var path in paths)
                {
                    Counted(Py.L(page["expedition_id"]), path, "kills");
                    if (ethical)
                        Counted(Py.L(page["expedition_id"]), path, "ethical_kills");
                }
            }
            var events = con.Rows("SELECT id FROM events WHERE account_id = $a AND event = 3 AND body = ?", old).Select(r => (long)r[0]).Where(seen.Add).ToList();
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
            // its spots and clues: those of its individual until the individual is seen again
            foreach (var c in con.Rows("SELECT id, event, COALESCE((SELECT id FROM expeditions WHERE account_id = $a AND COALESCE(first_event, 0) < c.id ORDER BY id DESC LIMIT 1), 0) FROM events c"
                                       + " WHERE account_id = $a AND event IN (11, 12) AND individual = ?1 AND id > ?2 AND id < COALESCE((SELECT MIN(id) FROM events WHERE account_id = $a AND event = 7"
                                       + " AND individual = ?1 AND id > ?2), 9223372036854775807) ORDER BY id", Py.FromSql(r[2]), r[0]))
            {
                Flag((long)c[0], null);
                var counter = (long)c[1] == 11 ? "spots" : "tracks";
                if (uncorrected && spotted.Add(((long)c[2], (long)c[1], Convert.ToString(r[2], System.Globalization.CultureInfo.InvariantCulture)!)))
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
                                       + " WHERE account_id = $a AND id = ? AND end_ts IS NOT NULL AND stats IS NOT NULL AND json_extract(stats, '$.open') IS NOT 1", hunt))
            {
                var stored = (JsonObject)Parse(e[6])!;
                var (from, to) = TakeCarcasses(stored["data"] as JsonObject, HuntStatsOf(con, account, e)["data"], counted);
                if (from.Count == 0)
                    continue;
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
        // the ethical kills after the kills: they never end above them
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
            var left = had - Math.Clamp(had - Number(reference?[counter]), 0, group.Count());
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
