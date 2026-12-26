// The harvest checks (#1975, docs/server.md#harvest-checks): each harvest the heartbeat stores is checked against the catalogue's and the operator's bounds before it counts. A failed check flags the harvest
// (`harvest_flags`): it stays the player's, paid and listed, but no board, competition, campaign or mission counts it until the operator clears it (`admin harvest-flags --clear`). Under `refuse`, an impossible value
// (a negative weight, score or distance, a harvest outside any hunt, the same animal twice) is refused: no gm$ and nothing counts. A flagged pickup is listed for the operator only.
// The hunterscore, the hunt statistics and the challenges still count a flagged harvest on purpose: they are the player's own record, with no prize.
using System.Globalization;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public enum CheckAction { Off, Flag, Refuse }

/// <summary>A failed check: which one (<see cref="HarvestRules.Checks"/>), why, and whether the value is impossible (the only kind `refuse` refuses).</summary>
public sealed record Finding(string Check, string Reason, bool Impossible = false);

/// <summary>The harvest check of <see cref="State.StoreHarvest"/>: true when the harvest is refused.</summary>
public delegate bool HarvestCheck(Db con, JsonObject e3, long killId, JsonObject page, State.KillInputs inputs);

/// <summary>The settings `harvest_checks` (each check's action, the ceilings, the distance margin) and `harvest_bounds` (weight and score per species or species/gender), as <see cref="Normalize"/> made them.</summary>
public sealed class HarvestRules(JsonObject json)
{
    public static readonly string[] Checks = ["range", "distance", "hits", "timing", "duplicates", "pickups"];
    // `hits` is off because it compares the shot with the items owned now: a dry run on live data flagged 1,043 harvests, 1,037 only for a weapon no longer owned, so it would flag honest players who sold one.
    // `duplicates` refuses, unlike the others: a double harvest is usually the game sending the same one again, and under `flag` the copy is paid a second time.
    static readonly Dictionary<string, string> Defaults = new() { ["range"] = "flag", ["distance"] = "flag", ["hits"] = "off", ["timing"] = "flag", ["duplicates"] = "refuse", ["pickups"] = "flag" };
    static readonly string[] Ceilings = ["max_hits", "harvests_per_hunt", "harvests_per_hour"];

    /// <summary>Every check off: what a <see cref="State"/> holds until the settings are applied (<see cref="Replay.LoadState"/> and <see cref="GmBonusWatch"/> do, with the defaults of <see cref="Normalize"/>).</summary>
    public static readonly HarvestRules Off = new(Normalize(JsonNode.Parse("""{"range": "off", "distance": "off", "hits": "off", "timing": "off", "duplicates": "off", "pickups": "off"}"""), null));

    /// <summary>The settings in force as one value: `{checks: {check: off|flag|refuse}, max_hits?, harvests_per_hunt?, harvests_per_hour?, distance_margin_m, bounds}`.</summary>
    public JsonObject Json { get; } = json;

    public CheckAction Action(string check) => (string)Json["checks"]![check]! switch { "refuse" => CheckAction.Refuse, "flag" => CheckAction.Flag, _ => CheckAction.Off };

    public int? Ceiling(string key) => (int?)Json[key];

    public double Margin => (double)Json["distance_margin_m"]!;

    /// <summary>The operator's bound of `what` (`weight_kg` or `score`) for the species and gender (`species/gender` before `species`); null when none is set.</summary>
    public (double Lo, double Hi)? Bound(long species, long? gender, string what) =>
        (Json["bounds"]![$"{species}/{gender}"]?[what] ?? Json["bounds"]![$"{species}"]?[what]) is JsonArray b ? ((double)b[0]!, (double)b[1]!) : null;

    /// <summary>Checks the two settings and returns them as one value with every check's action (absent: its default); InvalidDataException says what is wrong.</summary>
    public static JsonObject Normalize(JsonNode? checks, JsonNode? bounds)
    {
        var actions = new JsonObject();
        var json = new JsonObject { ["checks"] = actions, ["distance_margin_m"] = 0.0 };
        if (checks is not (null or JsonObject)) throw new InvalidDataException("harvest_checks: an object");
        foreach (var (key, v) in (checks as JsonObject ?? []))
            if (Checks.Contains(key))
                actions[key] = v is JsonValue s && s.TryGetValue<string>(out var a) && a is "off" or "flag" or "refuse" ? a : throw new InvalidDataException($"harvest_checks.{key}: off, flag or refuse");
            else if (Ceilings.Contains(key))
                json[key] = v is JsonValue n && n.TryGetValue<int>(out var max) && max is >= 1 and <= 1_000_000 ? max : throw new InvalidDataException($"harvest_checks.{key}: a whole number from 1 to 1000000");
            else if (key == "distance_margin_m")
                json[key] = v is JsonValue m && m.TryGetValue<double>(out var metres) && metres is >= 0 and <= 100_000 ? metres : throw new InvalidDataException("harvest_checks.distance_margin_m: metres from 0 to 100000");
            else throw new InvalidDataException($"harvest_checks: unknown key {key}");
        foreach (var check in Checks)
            actions[check] ??= Defaults[check];
        if (bounds is not (null or JsonObject)) throw new InvalidDataException("harvest_bounds: an object");
        foreach (var (key, v) in (bounds as JsonObject ?? []))
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(key, @"\A[0-9]+(/[01])?\z")) throw new InvalidDataException($"harvest_bounds: {key} is no species id or species/gender (0 male, 1 female)");
            if (v is not JsonObject b || b.Count == 0) throw new InvalidDataException($"harvest_bounds.{key}: an object with weight_kg or score");
            foreach (var (what, range) in b)
                if (what is not ("weight_kg" or "score") || range is not JsonArray { Count: 2 } r || r.Any(x => x is not JsonValue n || !n.TryGetValue<double>(out var d) || d < 0) || (double)r[0]! > (double)r[1]!)
                    throw new InvalidDataException($"harvest_bounds.{key}: weight_kg and score are [min, max], 0 or more, min not above max");
        }
        json["bounds"] = bounds?.DeepClone() ?? new JsonObject();
        return json;
    }
}

public sealed partial class State
{
    /// <summary>The harvest checks in force (settings `harvest_checks` and `harvest_bounds`, read again by <see cref="GmBonusWatch"/>).</summary>
    public HarvestRules HarvestRules { get; set; } = HarvestRules.Off;

    /// <summary>The SQL condition that a harvest `h` counts: it has no flag that the operator has not cleared and is no carcass pick-up (boards, competitions, the campaign).</summary>
    internal static readonly string Unflagged = "NOT EXISTS (SELECT 1 FROM harvest_flags f WHERE f.account_id = h.account_id AND f.kill_id = h.kill_id AND f.state <> 'cleared')"
                                      + " AND " + Facts.NotCarcass("h.body");

    /// <summary>The SQL condition that an event row of `events` counts for the missions: no flag the operator has not cleared (<see cref="RecordedOf"/>, <see cref="StepsOf"/>), and no carcass pick-up.</summary>
    internal static readonly string UnflaggedEvent = "id NOT IN (SELECT event_id FROM harvest_flags WHERE account_id = $a AND state <> 'cleared')"
                                           + " AND " + Facts.NotCarcass("body");

    /// <summary>Whether the account's event (a harvest) has a flag the operator has not cleared: the missions do not count it.</summary>
    static bool Flagged(Db con, long eventId) => con.Scalar("SELECT 1 FROM harvest_flags WHERE account_id = $a AND event_id = ? AND state <> 'cleared'", eventId) is not null;

    /// <summary>The hunt an event belongs to: (first_event, start_ts, end_ts) of the account's latest hunt begun before it; null when there is none.</summary>
    static (long First, double Start, double? End)? HuntOf(Db con, long eventId) =>
        con.Rows("SELECT COALESCE(first_event, 0), start_ts, end_ts FROM expeditions WHERE account_id = $a AND COALESCE(first_event, 0) < ? ORDER BY id DESC LIMIT 1", eventId).FirstOrDefault() is { } r
            ? ((long)r[0], Convert.ToDouble(r[1], CultureInfo.InvariantCulture), r[2] is DBNull ? null : Convert.ToDouble(r[2], CultureInfo.InvariantCulture)) : null;

    static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>What the checks find wrong with a harvest: its event 3 (row `eventId`, received at `now`), its page (weight in grams, score, species, gender), the row of its own sighting (null: none) and its hits (rows).
    /// Only the checks `on` accepts are made. The hits' weapon and ammunition are compared with the account's items as they are now. `credited`: a harvest another member made of this account's animal
    /// (<see cref="TryCredit"/>): it is judged against this account's hunt, which a stale close may have ended while the credit window was still open, so it is never late.
    /// Two checks were tried on a copy of the live database and dropped as false alarms: the variants' minimum and maximum score (22 real scores just past a tier edge, most under 0.4 points, the largest 3.2 on a tier of 20 to 140)
    /// and the animal's spawn against the hunt's start (9 animals seen before the hunt's first event).</summary>
    internal List<Finding> JudgeHarvest(Db con, HarvestRules rules, Func<string, bool> on, long eventId, double? now, JsonObject e3, JsonObject page, long? sighting, List<(long Id, JsonObject Body)> hits,
                                        bool credited = false)
    {
        var found = new List<Finding>();
        var hunt = HuntOf(con, eventId);
        if (on("range"))
        {
            var (species, gender) = (Py.IsNum(page["species"]) ? Py.L(page["species"]) : -1, Py.IsNum(page["gender"]) ? Py.L(page["gender"]) : (long?)null);
            if (Py.IsNum(page["weight"]) && Py.D(page["weight"]) is var grams)
            {
                if (grams < 0) found.Add(new("range", $"weight {N(grams / 1000)} kg below 0", true));
                else if (rules.Bound(species, gender, "weight_kg") is { } w && (grams / 1000 < w.Lo || grams / 1000 > w.Hi)) found.Add(new("range", $"weight {N(grams / 1000)} kg outside {N(w.Lo)} to {N(w.Hi)}"));
            }
            if (Py.IsNum(page["score"]) && Py.D(page["score"]) is var score && score != 0)  // 0: no score (none, or disqualified)
            {
                if (score < 0) found.Add(new("range", $"score {N(score)} below 0", true));
                else if (rules.Bound(species, gender, "score") is { } s && (score < s.Lo || score > s.Hi))  // not the variants' min/max score: real scores run past those tier edges (dry run)
                    found.Add(new("range", $"score {N(score)} outside {N(s.Lo)} to {N(s.Hi)}"));
            }
        }
        if (on("distance"))
            foreach (var (id, hit) in hits)
            {
                if (!Py.IsNum(hit["distance_cms"])) continue;
                var metres = Py.D(hit["distance_cms"]) / 100;
                if (metres < 0) found.Add(new("distance", $"hit {id}: distance {N(metres)} m below 0", true));
                else if (Py.IsNum(hit["ammunition_id"]) && ballistics.GetValueOrDefault(Py.L(hit["ammunition_id"]))?["ammo_max_range"] is { } range && Py.IsNum(range) && metres > Py.D(range) + rules.Margin)
                    found.Add(new("distance", $"hit {id}: {N(metres)} m beyond ammunition {Py.L(hit["ammunition_id"])}'s {N(Py.D(range))} m"));
            }
        if (on("hits"))
        {
            foreach (var (id, _) in hits.Where(h => hunt is { } t && h.Id <= t.First))
                found.Add(new("hits", $"hit {id} before the hunt began"));
            var owned = con.Rows("SELECT DISTINCT item_id FROM items WHERE account_id = $a").Select(r => Convert.ToInt64(r[0], CultureInfo.InvariantCulture)).ToHashSet();
            var families = owned.Select(i => Weapons.Of(i)?.Representative ?? i).ToHashSet();
            foreach (var weapon in hits.Select(h => h.Body["weapon_id"]).Where(w => Py.IsNum(w) && Py.L(w) > 0).Select(Py.L).Distinct())
                if (!families.Contains(Weapons.Of(weapon)?.Representative ?? weapon)) found.Add(new("hits", $"weapon {weapon} not owned"));
            foreach (var ammo in hits.Select(h => h.Body["ammunition_id"]).Where(a => Py.IsNum(a) && Py.L(a) > 0).Select(Py.L).Distinct())
                if (!owned.Contains(ammo)) found.Add(new("hits", $"ammunition {ammo} not owned"));
            if (rules.Ceiling("max_hits") is { } maxHits && hits.Count > maxHits) found.Add(new("hits", $"{hits.Count} hits, more than {maxHits}"));
        }
        if (on("timing"))
        {
            if (hunt is not { } t) found.Add(new("timing", "outside any hunt", true));
            else
            {
                if (!credited && now is { } at && t.End is { } end && at - end > HEARTBEAT_TIMEOUT) found.Add(new("timing", $"{N(at - end)} s after the hunt ended"));
                if (rules.Ceiling("harvests_per_hunt") is { } perHunt && (long)con.Scalar($"SELECT COUNT(*) FROM events WHERE account_id = $a AND event = 3 AND id > ? AND id <= ? AND {Facts.NotCarcass("body")}", t.First, eventId)! is var inHunt && inHunt > perHunt)
                    found.Add(new("timing", $"harvest {inHunt} of the hunt, more than {perHunt}"));
            }
            if (now is { } ts && rules.Ceiling("harvests_per_hour") is { } perHour
                && (long)con.Scalar($"SELECT COUNT(*) FROM events WHERE account_id = $a AND event = 3 AND ts > ? AND id <= ? AND {Facts.NotCarcass("body")}", ts - 3600, eventId)! is var inHour && inHour > perHour)
                found.Add(new("timing", $"harvest {inHour} of the hour, more than {perHour}"));
        }
        if (on("duplicates") && con.Scalar($"SELECT MIN(id) FROM events WHERE account_id = $a AND event = 3 AND individual = ? AND id > ? AND id < ? AND json_extract(body, '$.extended_species') IS ? AND {Facts.NotCarcass("body")}",
                                           e3["individual"], Math.Max(sighting ?? 0, hunt?.First ?? 0), eventId, e3["extended_species"]) is long earlier)
            found.Add(new("duplicates", $"the same animal was harvested at event {earlier}", true));
        return found;
    }

    HashSet<long>? placed;

    /// <summary>What is wrong with a pickup of `type`: a type the connect reply does not place. Null when nothing is, or the connect lists no collectables. The connect reply's collectables are the
    /// install's connect sample's (<see cref="ConnectReply"/> adds none), so the sample is every hunt's list. No count is checked: `count_per_area` is per area, and a hunt crosses many.
    /// Body parts are not checked, nor a pickup's id (the connect's gamezones are not reserve ids). A package that places a new kind of collectable must add it to the install's connect sample, or every pickup of it is flagged.</summary>
    Finding? JudgePickup(long type)
    {
        placed ??= [.. (G(connect, "collectables", null) as JsonArray ?? []).OfType<JsonObject>().Where(c => Py.IsNum(c["id"])).Select(c => Py.L(c["id"]))];
        return placed.Count == 0 || placed.Contains(type) ? null : new("pickups", $"type {type} is not placed by the connect reply");
    }

    /// <summary>The live check of a harvest (<see cref="StoreHarvest"/>, inside the heartbeat's transaction, its event 3 the account's last event): a failed check writes its flag; true when it is refused.</summary>
    bool CheckHarvest(Db con, JsonObject e3, long killId, JsonObject page, KillInputs inputs) => CheckHarvest(con, e3, killId, page, inputs, false);

    /// <summary><see cref="CheckHarvest(Db, JsonObject, long, JsonObject, KillInputs)"/> of a harvest credited to this account (<see cref="JudgeHarvest"/>'s `credited`).</summary>
    bool CheckCredited(Db con, JsonObject e3, long killId, JsonObject page, KillInputs inputs) => CheckHarvest(con, e3, killId, page, inputs, true);

    bool CheckHarvest(Db con, JsonObject e3, long killId, JsonObject page, KillInputs inputs, bool credited)
    {
        var rules = HarvestRules;
        var eventId = LastEvent(con);
        var found = JudgeHarvest(con, rules, c => rules.Action(c) != CheckAction.Off, eventId, Clock(), e3, page, inputs.Sighting, inputs.Hits, credited);
        if (found.Count == 0) return false;
        var refused = found.Any(f => f.Impossible && rules.Action(f.Check) == CheckAction.Refuse);
        WriteFlag(con, eventId, killId, found, refused ? "refused" : "flagged");
        return refused;
    }

    /// <summary>The live check of a pickup or shed antler (event 24 or 36, stored as row `eventId`): judged once per collectable id in the hunt (the game repeats it until update 7); a failed check writes its flag.</summary>
    void CheckPickup(Db con, JsonObject e, long eventId)
    {
        var antler = Is(e["event"], 36);
        if (HarvestRules.Action("pickups") == CheckAction.Off || PickupType(e, antler) is not { } type) return;
        if (Pickups(con, HuntOf(con, eventId)?.First ?? 0, eventId - 1).Any(p => Py.Eq(p.Body["collectable_id"], e["collectable_id"]))) return;
        if (JudgePickup(type) is { } f)
            WriteFlag(con, eventId, null, [f], "flagged");
    }

    void WriteFlag(Db con, long eventId, long? killId, List<Finding> found, string state) =>
        con.Exec("INSERT OR IGNORE INTO harvest_flags (account_id, event_id, kill_id, checks, state, ts) VALUES ($a, ?, ?, ?, ?, ?)", eventId, killId,
                 Py.Dumps(new JsonArray([.. found.Select(f => (JsonNode?)new JsonObject { ["check"] = f.Check, ["reason"] = f.Reason })])), state, (long)Clock());

    /// <summary>The flag of a carcass's event (#2175), no check's finding: it keeps the event out of a rolled-back server's missions and boards.</summary>
    static void FlagCarcass(Db con, long eventId, long? killId, double now) =>
        con.Exec("INSERT INTO harvest_flags (account_id, event_id, kill_id, checks, state, ts) VALUES ($a, ?, ?, '[]', 'carcass', ?) ON CONFLICT (account_id, event_id) DO UPDATE SET state = 'carcass'",
                 eventId, killId, (long)now);

    /// <summary>`admin harvest-flags`: every flag, oldest first: account, handle, the kill (or pickup event), its state (`flagged`, `refused`, `cleared`, `voided`), when, and the reasons.
    /// The rows of carcasses (state `carcass`, #2175) are no check's finding and are neither listed nor decided: they are there for a rolled-back server, whose missions and boards leave out every flag not cleared.</summary>
    public List<string> HarvestFlagList()
    {
        using var con = Store.Open();
        return [.. con.Rows("SELECT f.account_id, a.handle, f.kill_id, f.event_id, f.state, f.ts, f.checks FROM harvest_flags f JOIN accounts a ON a.id = f.account_id WHERE f.state <> 'carcass' ORDER BY f.ts, f.account_id, f.event_id")
            .Select(r => $"{r[0]} {r[1]}\t{(r[2] is long k ? $"kill {k}" : $"pickup event {r[3]}")}\t{r[4]}\t{RewardEvents.Iso((long)r[5])}\t"
                         + string.Join("; ", JsonNode.Parse((string)r[6])!.AsArray().Select(c => $"{c!["check"]}: {c["reason"]}")))];
    }

    /// <summary>`admin harvest-flags --clear|--void <account> <kill>`: the operator's decision on a flagged kill. Cleared, it counts again (boards, competitions, campaign at once; the missions it meets are finished now,
    /// the daily mission when the harvest is of today, the community missions of the running event); voided, it stays out for good. A refused harvest that is cleared counts the same, its gm$ stay unpaid. Returns the line to print, or the error.
    /// Known limit: a member who picked up a harvest credited to another shooter gets no progress from a clear, as his harvest objectives count only live.</summary>
    public (bool Ok, string Line) HarvestFlagDecide(string who, long kill, bool clear)
    {
        if (AdminApi.ResolveAccount(this, who) is not { } account) return (false, $"no account {who}");
        using var con = Con(account);
        con.Begin();
        // a carcass is nothing to decide, also one a check flagged before `admin carcasses` has made its row a carcass's
        if (con.Rows("SELECT state, event_id, decided FROM harvest_flags WHERE account_id = $a AND kill_id = ? AND state <> 'carcass'"
                     + $" AND NOT EXISTS (SELECT 1 FROM events e WHERE e.account_id = $a AND e.id = harvest_flags.event_id AND NOT ({Facts.NotCarcass("e.body")}))", kill).FirstOrDefault() is not [string was, long eventId, var decided])
        {
            con.Rollback();
            return (false, $"account {account} has no flagged kill {kill}");
        }
        if (clear && was == "voided")
        {
            con.Rollback();
            return (false, $"account {account} kill {kill} is voided: a void is final");
        }
        var now = clear ? "cleared" : "voided";
        con.Exec("UPDATE harvest_flags SET state = ?, decided = ? WHERE account_id = $a AND kill_id = ? AND state <> 'carcass'", now, (long)Clock(), kill);
        Aggregates.Rebuild(con, account);
        if (clear)
        {
            ConfirmAccount(con);  // the active missions
            if (decided is DBNull && con.Scalar("SELECT body FROM events WHERE account_id = $a AND id = ?", eventId) is string body)  // the first decision only: a kill counts once
            {
                var updates = new JsonArray();
                MissionEvent(con, Parse(body), updates, cleared: eventId);  // the daily mission (a harvest of today) and the community missions
                foreach (var u in updates)
                    con.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)", Py.Dumps(u));  // the balance reaches the running game at its next heartbeat
            }
        }
        Recount(con);  // either decision changes what the counts read: a voided harvest, once cleared, leaves them
        con.Commit();
        return (true, $"account {account} kill {kill}: {was} -> {now}");
    }

    /// <summary>`admin harvest-flags --dry-run`: every check over the stored harvests and pickups, read only: one JSON line per harvest or pickup a check finds wrong (by account, then kill or event; `live`
    /// when a check not set to `off` does, which live would flag), then the totals per check of the checks in force (a check set to `off` apart, in `off_checks`) and the busiest hunt and hour (the harvests of one hunt, of one account in 60 minutes) to set the ceilings by. Nothing is flagged: old harvests are only reported.
    /// The weapon and ammunition are compared with today's inventories, so a weapon sold since is reported.</summary>
    public IEnumerable<string> HarvestFlagDryRun()
    {
        var rules = HarvestRules;
        var (perCheck, impossible, offCheck) = (HarvestRules.Checks.ToDictionary(c => c, _ => 0), HarvestRules.Checks.ToDictionary(c => c, _ => 0), HarvestRules.Checks.ToDictionary(c => c, _ => 0));
        bool On(string check) => rules.Action(check) != CheckAction.Off;
        long kills = 0, pickups = 0, flaggedKills = 0, flaggedPickups = 0, busiestHunt = 0, busiestHour = 0;
        List<long> accounts;
        using (var all = Store.Open())
            accounts = [.. all.Rows("SELECT id FROM accounts ORDER BY id").Select(r => (long)r[0])];
        foreach (var account in accounts)
        {
            var lines = new List<string>();
            using (var con = Con(account))
            {
                con.Begin(false);
                var times = new List<double>();
                var huntCounts = new Dictionary<long, long>();
                var copies = new Dictionary<(object?, string), int>();  // two kills of one body are its first and its second event, as live stored them
                foreach (var r in con.Rows($"SELECT k.kill_id, k.individual, k.harvest, h.body FROM kills k JOIN harvests h ON h.account_id = $a AND h.kill_id = k.kill_id WHERE k.account_id = $a AND {Facts.NotCarcass("h.body")} ORDER BY k.kill_id"))
                {
                    var (kill, individual, harvest) = ((long)r[0], Py.FromSql(r[1]), (string)r[2]);
                    var nth = copies[(r[1], harvest)] = copies.GetValueOrDefault((r[1], harvest)) + 1;
                    if (con.Rows("SELECT id, ts, picked FROM events WHERE account_id = $a AND event = 3 AND individual = ? AND body = ? ORDER BY id LIMIT 1 OFFSET ?", individual, harvest, nth - 1).FirstOrDefault() is not { } ev)
                        continue;  // its event went with a move to another account
                    kills++;
                    var (eventId, ts) = ((long)ev[0], ev[1] is DBNull ? (double?)null : Convert.ToDouble(ev[1], CultureInfo.InvariantCulture));
                    var sighting = KillEventRows(con, individual, harvest).E7.Id;
                    var found = JudgeHarvest(con, rules, _ => true, eventId, ts, Parse(harvest), Parse(r[3]), sighting > 0 ? sighting : null, KillHitRows(con, individual, harvest), credited: ev[2] is long);
                    if (ts is { } at) times.Add(at);
                    if (HuntOf(con, eventId) is { } hunt) busiestHunt = Math.Max(busiestHunt, huntCounts[hunt.First] = huntCounts.GetValueOrDefault(hunt.First) + 1);
                    if (found.Count == 0) continue;
                    foreach (var c in found.Select(f => f.Check).Where(c => !On(c)).Distinct()) offCheck[c]++;
                    var live = found.Where(f => On(f.Check)).ToList();
                    if (live.Count > 0) flaggedKills++;
                    foreach (var c in live.Select(f => f.Check).Distinct()) perCheck[c]++;
                    foreach (var c in live.Where(f => f.Impossible).Select(f => f.Check).Distinct()) impossible[c]++;
                    lines.Add(Py.Dumps(new JsonObject { ["account"] = account, ["kill"] = kill, ["live"] = live.Count > 0, ["findings"] = Findings(found) }));
                }
                times.Sort();
                for (int i = 0, j = 0; i < times.Count; i++)
                {
                    while (times[i] - times[j] >= 3600) j++;
                    busiestHour = Math.Max(busiestHour, i - j + 1);
                }
                var firsts = con.Rows("SELECT COALESCE(first_event, 0) FROM expeditions WHERE account_id = $a ORDER BY id").Select(x => (long)x[0]).ToList();
                for (var h = 0; h < firsts.Count; h++)
                {
                    foreach (var p in Pickups(con, firsts[h], h + 1 < firsts.Count ? firsts[h + 1] : long.MaxValue))
                    {
                        pickups++;
                        if (JudgePickup(p.Type) is not { } f) continue;
                        if (!On("pickups")) { offCheck["pickups"]++; continue; }
                        flaggedPickups++;
                        perCheck["pickups"]++;
                        lines.Add(Py.Dumps(new JsonObject { ["account"] = account, ["pickup_event"] = p.Id, ["findings"] = Findings([f]) }));
                    }
                }
            }
            foreach (var line in lines) yield return line;
        }
        yield return Py.Dumps(new JsonObject
        {
            ["kills"] = kills, ["flagged_kills"] = flaggedKills, ["pickups"] = pickups, ["flagged_pickups"] = flaggedPickups,
            ["per_check"] = new JsonObject(perCheck.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))),
            ["impossible"] = new JsonObject(impossible.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))),
            ["off_checks"] = new JsonObject(offCheck.Where(kv => !On(kv.Key)).Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))),  // what a check set to off would find: not in the totals
            ["busiest_hunt_harvests"] = busiestHunt, ["busiest_hour_harvests"] = busiestHour, ["settings"] = rules.Json.DeepClone(),
        });
        yield return "dry run: nothing written; the checks act on new harvests only";
    }

    static JsonArray Findings(List<Finding> found) =>
        new([.. found.Select(f => (JsonNode?)new JsonObject { ["check"] = f.Check, ["reason"] = f.Reason, ["impossible"] = f.Impossible })]);
}
