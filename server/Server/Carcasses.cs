using System.Text.Json.Nodes;

namespace Resurgence.Server;

/// <summary>`admin carcasses` (#2175): what was stored of carcass pick-ups (<see cref="Facts.IsCarcass"/>) before the server knew them.</summary>
public sealed partial class State
{
    /// <summary>The kinds of row <see cref="CorrectCarcasses"/> changes: each line's `change`.</summary>
    public static readonly string[] CarcassChanges = ["kill", "harvestEvent", "harvestPage", "sighting", "huntStatistics", "achievement", "hunterscore"];

    /// <summary>Give every stored carcass pick-up and carcass sighting the carcass's species, and take the pick-ups out of what they counted for: the hunt statistics, the achievement counters that came
    /// from them (never an earned time) and the hunterscore. gm$, missions, boards and competitions never had one: a carcass has no score and no mission accepts it. One line per row that changes;
    /// without <paramref name="apply"/> the same lines, read in a deferred transaction (#1199). Each account has its own transaction. A second run changes nothing.</summary>
    public List<JsonObject> CorrectCarcasses(bool apply)
    {
        List<long> ids;
        using (var all = Store.Open())
            ids = all.Rows("SELECT id FROM accounts ORDER BY id").Select(r => (long)r[0]).ToList();
        var lines = new List<JsonObject>();
        foreach (var id in ids)
        {
            using var con = Con(id);
            // only an account with a carcass row takes the write lock
            if (con.Scalar("SELECT 1 FROM kills WHERE account_id = $a AND json_extract(harvest, '$.base_texture') = ? UNION ALL SELECT 1 FROM events"
                           + " WHERE account_id = $a AND event = 7 AND json_extract(body, '$.texture') = ? AND json_extract(body, '$.population') = 0 LIMIT 1", Facts.CarcassTexture, Facts.CarcassCoat) is null)
                continue;
            con.Begin(writes: apply);
            var had = lines.Count;
            CorrectCarcasses(con, id, apply, lines);
            if (!apply)
                continue;  // the read transaction ends with the connection
            var changed = lines.Count > had;
            if (changed)
            {
                Aggregates.Rebuild(con, id);
                Store.RotateCardToken(con);
            }
            con.Commit();
            if (changed && TrySweepCards(id) is { } sweepFailure)
                Console.Error.WriteLine(sweepFailure);
        }
        return lines;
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

        var hunts = new SortedSet<long>();
        foreach (var k in con.Rows("SELECT k.kill_id, k.species, k.harvest, h.body FROM kills k LEFT JOIN harvests h ON h.account_id = $a AND h.kill_id = k.kill_id"
                                   + " WHERE k.account_id = $a AND json_extract(k.harvest, '$.base_texture') = ? ORDER BY k.kill_id", Facts.CarcassTexture))
        {
            var kill = (long)k[0];
            var page = k[3] is string ? Parse(k[3]) as JsonObject : null;
            if (page is not null && Py.IsNum(page["expedition_id"]))
                hunts.Add(Py.L(page["expedition_id"]));
            var old = (string)k[2];
            var harvest = (JsonObject)Parse(old)!;
            var was = C(harvest["extended_species"]);
            if (!Is(was, Facts.CarcassSpecies) || !Is(Py.FromSql(k[1]), Facts.CarcassSpecies))
            {
                harvest["extended_species"] = Facts.CarcassSpecies;
                var body = Py.Dumps(harvest);
                Write("UPDATE kills SET species = ?, harvest = ? WHERE account_id = $a AND kill_id = ?", Facts.CarcassSpecies, body, kill);
                Line("kill", "kill", kill, was, Facts.CarcassSpecies);
                // the kill's harvest event is the same text: its hits are found by it, so it is rewritten with it
                foreach (var r in con.Rows("SELECT id FROM events WHERE account_id = $a AND event = 3 AND body = ?", old))
                {
                    Write("UPDATE events SET body = ? WHERE account_id = $a AND id = ?", body, r[0]);
                    Line("harvestEvent", "event", (long)r[0], C(was), Facts.CarcassSpecies);
                }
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
        foreach (var r in con.Rows("SELECT id, body FROM events WHERE account_id = $a AND event = 7 AND json_extract(body, '$.texture') = ? AND json_extract(body, '$.population') = 0 ORDER BY id", Facts.CarcassCoat))
            if (Parse(r[1]) is JsonObject sighting && Facts.IsCarcassSighting(sighting) && !Is(sighting["species"], Facts.CarcassSpecies))
            {
                var was = C(sighting["species"]);
                sighting["species"] = Facts.CarcassSpecies;
                Write("UPDATE events SET body = ? WHERE account_id = $a AND id = ?", Py.Dumps(sighting), r[0]);
                Line("sighting", "event", (long)r[0], was, Facts.CarcassSpecies);
            }

        // the statistics leave a carcass out by its harvest page's texture, so they count the same before and after the rows above are written
        var recounted = new Dictionary<long, string>();
        foreach (var hunt in hunts)
            foreach (var e in con.Rows("SELECT id, start_ts, end_ts, first_event, distance, (SELECT MIN(n.first_event) FROM expeditions n WHERE n.account_id = $a AND n.id > e.id), stats FROM expeditions e"
                                       + " WHERE account_id = $a AND id = ? AND end_ts IS NOT NULL AND stats IS NOT NULL AND json_extract(stats, '$.open') IS NOT 1", hunt))
            {
                var stored = Parse(e[6]);
                var fresh = HuntStatsOf(con, account, e);
                if (JsonNode.DeepEquals(stored?["data"]?["animal"], fresh["data"]?["animal"]) && JsonNode.DeepEquals(stored?["data"]?["weapon"], fresh["data"]?["weapon"]))
                    continue;
                recounted[hunt] = Py.Dumps(fresh);
                Line("huntStatistics", "hunt", hunt, Kills(stored), Kills(fresh));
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

        if (Online && account != LocalAccount)  // as HunterscoreIn: the recorded player keeps his own
        {
            var score = Py.FromSql(con.Scalar("SELECT json_extract(account, '$.hunterscore') FROM accounts WHERE id = ?", account)!);
            var scored = Score(facts, (JsonObject)StoredStats(con, account, withOpen: true, recounted)["data"]!, ArchivedRanks(con, account));
            if (!Is(score, scored))
                Line("hunterscore", "id", account, score, scored);
        }
        if (!apply)
            return;
        foreach (var (hunt, stats) in recounted)
            con.Exec("UPDATE expeditions SET stats = ? WHERE account_id = $a AND id = ?", stats, hunt);
        HunterscoreIn(con, account, true);

        static JsonObject Kills(JsonNode? stats) =>
            new((stats?["data"]?["animal"] as JsonObject ?? []).Select(a => KeyValuePair.Create(a.Key, C(a.Value?["kills"]))));
    }
}
