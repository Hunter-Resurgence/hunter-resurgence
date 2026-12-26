// What the server knew and decided when it judged a hit, a miss and a kill (#1965): recorded next to the raw event rows, never read back to judge, score or pay.
// The hit and miss are stored in `hit_context` by their event row id, the kill in `kills.context`; both come from the one animal builder (<see cref="AnimalContext"/>).
// `admin kill <account> <kill>` prints them. A key with no value is left out: absent means none, unknown or no rule.
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>What <see cref="Heartbeat"/> judged a hit (event 1) by, for <see cref="RecordHit"/>: the hit and its event row, the sighting the server matched it to (the account's latest event 7 of the same `individual`; null: none), the hunt's event rule,
    /// the verdict of <see cref="AmmoCheck"/> (null: permitted, or the species has no list) and the weapon skill XP the hit gave (null: none).</summary>
    public sealed record HitJudged(JsonObject Hit, long EventId, (long Id, JsonObject Body)? Sighting, HuntRule Hunt, Unethical? Why, double? Xp);

    /// <summary>What <see cref="StoreHarvest"/> scored and paid for a kill, for <see cref="RecordKill"/>: the score text of update 6, the css before the bonus (`BaseCss`) and as paid, the bonus multiplier and its period row (events_log id, null: none),
    /// the gm$ the harvest should pay without the bonus (`BaseGm`) and with it (`Due`), the gm$ the wallet took (`Paid`: 0 when the amount is not above 0 or the wallet refused it), the wallet row of that payment (null: none paid), the launcher and client version
    /// of the hunt it was made in, and the version of the settings the pay was decided under (<see cref="GmAt"/>).
    /// `Due` is negative for a score under the variant's minimum, as the rating is not clamped; the wallet then takes nothing.</summary>
    public sealed record KillOutcome(KillInputs Inputs, bool Disqualified, Unethical? Why, JsonNode? Score, string? Type, string ScoreText, double Css, double Multiplier, long? BonusEvent, long BaseGm, long Due, long Paid, long? Wallet, string? Launcher, string? Client, string? Settings);

    /// <summary>Records what a kill was judged and paid by (<see cref="StoreHarvest"/> calls it with its kill, inside the heartbeat's transaction).</summary>
    public delegate void KillRecorder(Db con, JsonObject e3, long killId, KillOutcome outcome);

    static readonly string ServerVersion = typeof(State).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";

    /// <summary>The stored context of the hit or miss whose event row is <paramref name="eventId"/> (null: none was stored: a hit from before #1965, or an event that is no hit). The one read of it: <see cref="RecordHit"/> writes it.</summary>
    public static JsonObject? StoredHitContext(Db con, long eventId) =>
        con.Scalar("SELECT body FROM hit_context WHERE account_id = $a AND event_id = ?", eventId) is string body ? Parse(body) : null;

    /// <summary>The stored context of the kill <paramref name="killId"/> (null: none: a kill from before #1965). The one read of it: <see cref="RecordKill"/> writes it, the missions it counted for are added by <see cref="CountedBy"/>.</summary>
    public static JsonObject? StoredKillContext(Db con, long killId) =>
        con.Scalar("SELECT context FROM kills WHERE account_id = $a AND kill_id = ?", killId) is string body ? Parse(body) : null;

    /// <summary>Admin (`admin kill`, #1966): one stored kill as the server recorded it, read only: its stored context (null for a kill from before #1965), the hits it was judged on each with its stored context, and the event decision
    /// of its hunt (<see cref="HuntDecisionOf"/>: `event` null = no decision recorded, `source` and `at` null = unknown) with where and when it was made; null when the account has no such kill. Nothing here is a verdict: it is what was stored.
    /// The kill is found by its id and its hunt is the one its page names, never by its harvest's body (two kills can have the same body). The hits are the rows its context names (`hits.first` to `hits.last` of its individual);
    /// a kill with no context has none to name, so they are looked up by body, and null when another kill has the same body (it would be a guess). A copy of an older schema (no `kills.context`, `hit_context` or the hunt decision's
    /// source columns, the read opens it without migrating) reads those parts as null.</summary>
    public JsonObject? KillRead(long account, long kill)
    {
        using var con = Con(account);
        if (con.Rows("SELECT k.individual, k.species, k.harvest, json_extract(h.body, '$.expedition_id') FROM kills k LEFT JOIN harvests h ON h.account_id = $a AND h.kill_id = k.kill_id"
                     + " WHERE k.account_id = $a AND k.kill_id = ?", kill).FirstOrDefault() is not { } k)
            return null;
        var hasContext = Has(con, "kills", "context");
        var context = hasContext ? StoredKillContext(con, kill) : null;
        var hasHits = Has(con, "hit_context");
        List<long>? hitRows;
        if (context is not null)
            hitRows = context["hits"] is JsonObject range && (long?)range["first"] is { } first && (long?)range["last"] is { } last
                ? con.Rows("SELECT id FROM events WHERE account_id = $a AND event = 1 AND individual = ? AND id BETWEEN ? AND ? ORDER BY id", k[0], first, last).Select(r => (long)r[0]).ToList() : [];
        else if (con.Scalar("SELECT COUNT(*) FROM kills WHERE account_id = $a AND harvest = ?", k[2]) is 1L)
            hitRows = KillHitRows(con, Py.FromSql(k[0]), (string)k[2]).Select(h => h.Id).ToList();
        else
            hitRows = null;
        var decided = k[3] is long own && Has(con, "expeditions", "event_source") && Has(con, "expeditions", "event_at") ? HuntDecisionOf(con, own) : null;
        return new JsonObject
        {
            ["account"] = account,
            ["kill"] = kill,
            ["species"] = Py.FromSql(k[1]),
            ["context"] = context,
            ["hits"] = hitRows is null ? null : new JsonArray(hitRows.Select(h => (JsonNode)new JsonObject { ["event"] = h, ["context"] = hasHits ? StoredHitContext(con, h) : null }).ToArray()),
            ["hunt"] = decided is { } d ? new JsonObject
            {
                ["id"] = (long)k[3]!, ["event"] = d.Event, ["sent"] = d.Sent, ["undecided"] = d.Undecided, ["source"] = d.Source,
                ["at"] = d.At is { } at ? DateTimeOffset.FromUnixTimeSeconds((long)at).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) : null,
            } : null,
        };
    }

    /// <summary>Whether the table (and with <paramref name="column"/> that column) exists: a read-only command on a copy made before the table or column was added must not fail on it.</summary>
    static bool Has(Db con, string table, string? column = null) =>
        con.Scalar("SELECT 1 FROM pragma_table_info(?1) WHERE ?2 IS NULL OR name = ?2", table, column) is not null;

    /// <summary>A whole number a player sent that fits 64 bits, written as 57 or 57.0 (null for anything else: a text, a fraction, a number with more digits). The context copies no other number of a request, so its size does not depend on what was sent, and nothing it reads can overflow.</summary>
    static long? WholeId(JsonNode? n) =>
        n is not JsonValue v ? null
        : v.TryGetValue<long>(out var l) ? l
        : v.TryGetValue<int>(out var i) ? (long?)i
        : v.TryGetValue<double>(out var d) && d == Math.Floor(d) && Math.Abs(d) < 9.2e18 ? (long)d : null;

    /// <summary>A whole number written with more digits than 64 bits hold: the rules cannot read it (<see cref="Py.L"/> fails on it), so a record made without a verdict to follow passes none.</summary>
    static bool TooBig(JsonNode? n) => Py.IsInt(n) && WholeId(n) is null;

    /// <summary>What the context keeps of a weapon, ammunition, scope, species or coat id (<see cref="WholeId"/>).</summary>
    static JsonNode? Sent(JsonNode? n) => WholeId(n) is { } l ? JsonValue.Create(l) : null;

    /// <summary>A number the server worked out, as a finite number (null for anything else).</summary>
    static JsonNode? Finite(JsonNode? n) => n is JsonValue v ? v.TryGetValue<long>(out var l) ? JsonValue.Create(l) : v.TryGetValue<double>(out var d) && double.IsFinite(d) ? JsonValue.Create(d) : null : null;

    /// <summary>The object without its null members and empty objects, at every depth.</summary>
    static JsonObject Trim(JsonObject o)
    {
        foreach (var (key, value) in o.ToList())
        {
            if (value is JsonObject child)
                Trim(child);
            if (value is null || value is JsonObject { Count: 0 })
                o.Remove(key);
        }
        return o;
    }

    /// <summary>The part of a context that is about the animal and the rule it is judged by, the one builder of the hit and the kill: its species and coat as the sighting gave them, its kind (<see cref="KindOf"/>: the event whose possessed animal
    /// it is, and the basis), the hunt's event rule and the permitted ammunition list <see cref="AmmoCheck"/> used.</summary>
    void AnimalContext(JsonObject into, JsonNode? species, JsonNode? coat, HuntRule hunt)
    {
        into["species"] = Sent(species);
        into["coat"] = Sent(coat);
        into["hunt"] = HuntContext(hunt);
        if (WholeId(species) is null)
            return;  // no species the rules can be read for: the kind and the list are unknown
        var (ev, basis, allowed) = Permitted(species, TooBig(coat) ? null : coat, hunt);  // the coat as the rule read it
        into["kind"] = new JsonObject { ["event"] = ev, ["basis"] = basis };
        into["allowed"] = C(allowed);
    }

    static JsonObject HuntContext(HuntRule hunt) => new() { ["event"] = hunt.Event, ["undecided"] = hunt.Undecided };

    /// <summary>The multiplayer game <paramref name="game"/> (the heartbeat's one snapshot of the session) the account is in: its id, its host's account and whether the account is the host; null outside a game.</summary>
    static JsonObject? SessionContext(Games.Game? game, long? account) =>
        account is { } me && game is { } g ? new() { ["game"] = g.Id, ["host"] = g.Host, ["is_host"] = g.Host == me } : null;

    /// <summary>The weapon, ammunition and scope of a hit or miss as sent, and whether the catalogue's fit list of the weapon names the ammunition (null: it has no list, or an id is no number).</summary>
    JsonObject GearContext(JsonObject e) => new()
    {
        ["weapon"] = Sent(e["weapon_id"]), ["ammunition"] = Sent(e["ammunition_id"]), ["scope"] = Sent(e["scope_id"]),
        ["fits"] = WholeId(e["weapon_id"]) is { } weapon && WholeId(e["ammunition_id"]) is { } ammo && AmmoFor(weapon) is { Length: > 0 } fit ? fit.Contains(ammo) : null,
    };

    /// <summary>A hit's `population_key` as a number to find it by: the first 8 bytes of its SHA-256 (the key is an opaque text of about 66 letters; null: none or no text).</summary>
    static long? PopulationHash(JsonNode? key) =>
        key is JsonValue v && v.TryGetValue<string>(out var text) && text.Length is > 0 and <= 512 ? BitConverter.ToInt64(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))) : null;

    /// <summary>Stores the context of a hit (event 1) or a miss (event 21) the heartbeat has just stored, in `hit_context` under its event row id. A hit: the sighting it was matched to (always by the animal's `individual` alone: that is the
    /// match the server makes) and whether the hit's population agrees with the sighting's: the hit carries an opaque `population_key` and the sighting a number, so the key is compared with what this account's earlier hits taught
    /// (the sighting population of the first earlier row with the same key); no earlier row with it, or none with a population: no answer. Then the animal (<see cref="AnimalContext"/>), the verdict of the ammunition rule, the gear, the game, the weapon XP.
    /// `population_agrees` false is how an animal id reused for another animal shows: the hit carries the old key but was matched to the newer sighting. A hint only, no proof: an earlier row that was itself matched wrongly can mislead it.</summary>
    void RecordHit(Db con, HitJudged j, Games.Game? game)
    {
        var e = j.Hit;
        var ctx = GearContext(e);
        if (j.Sighting is { } s)
        {
            var seen = s.Body;
            AnimalContext(ctx, seen["species"], seen["texture"], j.Hunt);
            ctx["ammo"] = new JsonObject { ["permitted"] = ctx["allowed"] is null ? null : j.Why is null, ["reason"] = j.Why?.Reason };
            ctx["sighting"] = s.Id;
            ctx["matched_by"] = "individual";
            ctx["sighting_population"] = Sent(seen["population"]);  // a whole number only: any other population is no answer
        }
        else
            ctx["hunt"] = HuntContext(j.Hunt);  // a hit on an animal with no sighting, or a miss: nothing to judge by, no rule applied
        var key = PopulationHash(e["population_key"]);
        if (key is { } k && WholeId(j.Sighting?.Body["population"]) is { } population
            && con.Scalar("SELECT json_extract(body, '$.sighting_population') FROM hit_context WHERE account_id = $a AND pop_key = ? AND event_id < ?"
                          + " AND json_extract(body, '$.sighting_population') IS NOT NULL ORDER BY event_id LIMIT 1", k, j.EventId) is long learned)
            ctx["population_agrees"] = learned == population;
        ctx["session"] = SessionContext(game, con.Account);
        ctx["xp"] = j.Xp is { } xp ? JsonValue.Create(xp) : null;
        con.Exec("INSERT OR REPLACE INTO hit_context (account_id, event_id, pop_key, body) VALUES ($a, ?, ?, ?)", j.EventId, key, Py.Dumps(Trim(ctx), compact: true));
    }

    /// <summary>The context of the harvest just stored as the kill <paramref name="killId"/>, written to `kills.context`: the verdict and the hit that decided it, the animal (<see cref="AnimalContext"/>) and the event rows it was judged from (sighting, trophy
    /// measurement, hits), the score and its variant bounds, the payment (base, bonus, wallet row), whether the campaign counted it, the game, whether it was credited to its shooter (`picked`), the versions in force (facts, settings, server) and the hunt's
    /// launcher and client. The missions it counted for are added after the heartbeat's missions ran (<see cref="CountedBy"/>).</summary>
    void RecordKill(Db con, JsonObject e3, long killId, KillOutcome o, Games.Game? game, bool credited = false)
    {
        var i = o.Inputs;
        var ctx = new JsonObject();
        AnimalContext(ctx, i.Seen["species"], i.Seen["texture"], i.Hunt);
        ctx["verdict"] = new JsonObject { ["disqualified"] = o.Disqualified, ["reason"] = o.Why?.Reason, ["ammo"] = o.Why?.Ammo, ["hit"] = i.DecidedBy };
        ctx["sighting"] = i.Sighting;
        ctx["trophy"] = i.Trophy;
        ctx["fallback"] = i.Fallback is null ? null : new JsonObject { ["source"] = i.Fallback, ["row"] = i.FallbackRow };
        // the hits are the event rows of the animal since its spawn: how many and the first and last row (the rows between them are that individual's hits; the hit that decided is `verdict.hit`)
        ctx["hits"] = i.Hits.Count == 0 ? null : new JsonObject { ["count"] = i.Hits.Count, ["first"] = i.Hits[0].Id, ["last"] = i.Hits[^1].Id };  // the rows are read in order
        var variant = WholeId(e3["extended_species"]) is { } species && species == (int)species && Scoring.Variants.TryGetValue((int)species, out var v) ? new JsonObject { ["min"] = v.Lo, ["max"] = v.Hi, ["multiplier"] = v.Mult } : null;
        ctx["score"] = new JsonObject { ["value"] = Finite(o.Score), ["type"] = o.Type, ["text"] = o.ScoreText, ["variant"] = variant };
        ctx["pay"] = new JsonObject { ["base"] = o.BaseGm, ["due"] = o.Due, ["multiplier"] = o.Multiplier, ["bonus"] = o.BonusEvent, ["gm"] = o.Paid, ["wallet"] = o.Wallet };
        ctx["campaign"] = con.Campaigned is { } counted && counted.Kill == killId ? counted.Event : null;  // what the event campaign counted just before (<see cref="EventCountsTable.OnHarvest"/>)
        ctx["session"] = SessionContext(game, con.Account);
        ctx["picked"] = credited ? true : null;
        ctx["versions"] = new JsonObject
        {
            ["facts"] = facts.Version, ["settings"] = o.Settings, ["server"] = ServerVersion == "" ? null : ServerVersion,
            ["launcher"] = o.Launcher, ["client"] = o.Client,
        };
        con.Exec("UPDATE kills SET context = ? WHERE account_id = $a AND kill_id = ?", Py.Dumps(Trim(ctx), compact: true), killId);
    }

    /// <summary>Runs <paramref name="run"/>, the missions and the daily and community counting of the harvest that made the kill <paramref name="killId"/>, and adds what they counted it for to its context as `counted`: one entry per mission
    /// (`mission`, its `objectives` finished and whether it is `done`), `daily` (the day's mission template) or `community` (the community mission), as <see cref="Db.Counted"/> collected them. <paramref name="collector"/> is the connection
    /// whose missions are counted when they are not those of the kill's account (the harvester's, credited to the shooter: <see cref="TryCredit"/>), recorded under <paramref name="key"/> (`counted_harvester`): mission and objective ids only.</summary>
    internal static void CountedBy(Db con, long killId, Action run, Db? collector = null, string key = "counted")
    {
        var from = collector ?? con;
        from.Counted = [];
        try
        {
            run();
            if (from.Counted.Count > 0)
                con.Exec($"UPDATE kills SET context = json_set(context, '$.{key}', json(?)) WHERE account_id = $a AND kill_id = ?", Py.Dumps(from.Counted, compact: true), killId);
        }
        finally
        {
            from.Counted = null;
        }
    }
}
