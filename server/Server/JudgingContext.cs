// What the server knew and decided when it judged a hit, a miss and a kill (#1965): recorded next to the raw event rows, never read back to judge, score or pay.
// The hit and miss are stored in `hit_context` by their event row id, the kill in `kills.context`; both come from the one animal builder (<see cref="AnimalContext"/>).
// The shapes are documented in docs/server.md, "What a kill and its hits recorded". A key with no value is left out: absent means none, unknown or no rule.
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
    /// the gm$ the harvest paid without the bonus and with it, the wallet row of that payment (null: none paid) and the launcher and client version of the hunt it was made in.</summary>
    public sealed record KillOutcome(KillInputs Inputs, bool Disqualified, Unethical? Why, JsonNode? Score, string? Type, string ScoreText, double Css, double Multiplier, long? BonusEvent, long BaseGm, long Paid, long? Wallet, string? Launcher, string? Client);

    /// <summary>Records what a kill was judged and paid by (<see cref="StoreHarvest"/> calls it with its kill, inside the heartbeat's transaction).</summary>
    public delegate void KillRecorder(Db con, JsonObject e3, long killId, KillOutcome outcome);

    /// <summary>The settings the server runs under, as <see cref="SettingsHash"/> of the settings file: at the start (<see cref="Settings.Raw"/>, set when the server starts to serve), then again each time <see cref="GmBonusWatch"/> applies a change, so a kill records the settings in force
    /// when it was decided (empty for a state made by a test).</summary>
    public string SettingsVersion { get; set; } = "";

    /// <summary>The first 8 hex digits of the SHA-256 of a settings file's JSON text.</summary>
    public static string SettingsHash(JsonNode settings) => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(settings.ToJsonString())))[..8];

    static readonly string ServerVersion = typeof(State).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";

    /// <summary>The stored context of the hit or miss whose event row is <paramref name="eventId"/> (null: none was stored: a hit from before #1965, or an event that is no hit). The one read of it: <see cref="RecordHit"/> writes it.</summary>
    public static JsonObject? StoredHitContext(Db con, long eventId) =>
        con.Scalar("SELECT body FROM hit_context WHERE account_id = $a AND event_id = ?", eventId) is string body ? Parse(body) : null;

    /// <summary>The stored context of the kill <paramref name="killId"/> (null: none: a kill from before #1965). The one read of it: <see cref="RecordKill"/> writes it, the missions it counted for are added by <see cref="CountedBy"/>.</summary>
    public static JsonObject? StoredKillContext(Db con, long killId) =>
        con.Scalar("SELECT context FROM kills WHERE account_id = $a AND kill_id = ?", killId) is string body ? Parse(body) : null;

    /// <summary>A number a player sent, as it is (null for anything else): what the context keeps of the weapon, ammunition, scope, species and coat ids.</summary>
    static JsonNode? Sent(JsonNode? n) => Py.IsNum(n) ? C(n) : null;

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
        var (ev, basis, allowed) = Permitted(species, coat, hunt);
        into["species"] = Sent(species);
        into["coat"] = Sent(coat);
        into["kind"] = new JsonObject { ["event"] = ev, ["basis"] = basis };
        into["hunt"] = HuntContext(hunt);
        into["allowed"] = C(allowed);
    }

    static JsonObject HuntContext(HuntRule hunt) => new() { ["event"] = hunt.Event, ["undecided"] = hunt.Undecided };

    /// <summary>The multiplayer game the account is in: its id, its host's account and whether the account is the host; null outside a game.</summary>
    JsonObject? SessionContext(long? account) =>
        account is { } me && games.SnapshotOf(me) is { } g ? new() { ["game"] = g.Id, ["host"] = g.Host, ["is_host"] = g.Host == me } : null;

    /// <summary>The weapon, ammunition and scope of a hit or miss as sent, and whether the catalogue's fit list of the weapon names the ammunition (null: it has no list, or an id is no number).</summary>
    JsonObject GearContext(JsonObject e) => new()
    {
        ["weapon"] = Sent(e["weapon_id"]), ["ammunition"] = Sent(e["ammunition_id"]), ["scope"] = Sent(e["scope_id"]),
        ["fits"] = TryKey(e["weapon_id"], out var weapon) && TryKey(e["ammunition_id"], out var ammo) && AmmoFor(weapon) is { Length: > 0 } fit ? fit.Contains(ammo) : null,
    };

    /// <summary>A hit's `population_key` as a number to find it by: the first 8 bytes of its SHA-256 (the key is an opaque text of about 66 letters; null: none or no text).</summary>
    static long? PopulationHash(JsonNode? key) =>
        key is JsonValue v && v.TryGetValue<string>(out var text) && text.Length is > 0 and <= 512 ? BitConverter.ToInt64(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))) : null;

    /// <summary>Stores the context of a hit (event 1) or a miss (event 21) the heartbeat has just stored, in `hit_context` under its event row id. A hit: the sighting it was matched to (always by the animal's `individual` alone: that is the
    /// match the server makes) and whether the hit's population agrees with the sighting's: the hit carries an opaque `population_key` and the sighting a number, so the key is compared with what this account's earlier hits taught
    /// (the sighting population of the first earlier row with the same key); no earlier row with it, or none with a population: no answer. Then the animal (<see cref="AnimalContext"/>), the verdict of the ammunition rule, the gear, the game, the weapon XP.</summary>
    void RecordHit(Db con, HitJudged j)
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
            ctx["sighting_population"] = Sent(seen["population"]);
        }
        else
            ctx["hunt"] = HuntContext(j.Hunt);  // a hit on an animal with no sighting, or a miss: nothing to judge by, no rule applied
        var key = PopulationHash(e["population_key"]);
        if (key is { } k && j.Sighting?.Body["population"] is { } population && Py.IsNum(population)
            && con.Scalar("SELECT json_extract(body, '$.sighting_population') FROM hit_context WHERE account_id = $a AND pop_key = ? AND event_id < ?"
                          + " AND json_extract(body, '$.sighting_population') IS NOT NULL ORDER BY event_id LIMIT 1", k, j.EventId) is { } learned)
            ctx["population_agrees"] = Convert.ToInt64(learned) == Py.L(population);
        ctx["session"] = SessionContext(con.Account);
        ctx["xp"] = j.Xp is { } xp ? JsonValue.Create(xp) : null;
        con.Exec("INSERT OR REPLACE INTO hit_context (account_id, event_id, pop_key, body) VALUES ($a, ?, ?, ?)", j.EventId, key, Py.Dumps(Trim(ctx), compact: true));
    }

    /// <summary>The context of the harvest just stored as the kill <paramref name="killId"/>, written to `kills.context`: the verdict and the hit that decided it, the animal (<see cref="AnimalContext"/>) and the event rows it was judged from (sighting, trophy
    /// measurement, hits), the score and its variant bounds, the payment (base, bonus, wallet row), whether the campaign counted it, the game, whether it was credited to its shooter (`picked`), the versions in force (facts, settings, server) and the hunt's
    /// launcher and client. The missions it counted for are added after the heartbeat's missions ran (<see cref="CountedBy"/>).</summary>
    void RecordKill(Db con, JsonObject e3, long killId, KillOutcome o, bool credited = false)
    {
        var i = o.Inputs;
        var ctx = new JsonObject();
        AnimalContext(ctx, i.Seen["species"], i.Seen["texture"], i.Hunt);
        ctx["verdict"] = new JsonObject { ["disqualified"] = o.Disqualified, ["reason"] = o.Why?.Reason, ["ammo"] = o.Why?.Ammo, ["hit"] = i.DecidedBy };
        ctx["sighting"] = i.Sighting;
        ctx["trophy"] = i.Trophy;
        ctx["hits"] = new JsonArray([.. i.Hits.Select(h => (JsonNode?)h.Id)]);
        var variant = TryKey(e3["extended_species"], out var species) && Scoring.Variants.TryGetValue((int)species, out var v) ? new JsonObject { ["min"] = v.Lo, ["max"] = v.Hi, ["multiplier"] = v.Mult } : null;
        ctx["score"] = new JsonObject { ["value"] = C(o.Score), ["type"] = o.Type, ["text"] = o.ScoreText, ["variant"] = variant };
        ctx["pay"] = new JsonObject { ["base"] = o.BaseGm, ["multiplier"] = o.Multiplier, ["bonus"] = o.BonusEvent, ["gm"] = o.Paid, ["wallet"] = o.Wallet };
        ctx["campaign"] = con.Campaign is { Event: { } campaign } counter && counter.Count(con, killId) > 0 ? campaign : null;
        ctx["session"] = SessionContext(con.Account);
        ctx["picked"] = credited ? true : null;
        ctx["versions"] = new JsonObject
        {
            ["facts"] = facts.Version, ["settings"] = SettingsVersion == "" ? null : SettingsVersion, ["server"] = ServerVersion == "" ? null : ServerVersion,
            ["launcher"] = o.Launcher, ["client"] = o.Client,
        };
        con.Exec("UPDATE kills SET context = ? WHERE account_id = $a AND kill_id = ?", Py.Dumps(Trim(ctx), compact: true), killId);
    }

    /// <summary>Runs <paramref name="run"/>, the missions and the daily and community counting of the harvest that made the kill <paramref name="killId"/>, and adds what they counted it for to its context as `counted`: one entry per mission
    /// (`mission`, its `objectives` finished and whether it is `done`), `daily` (the day's mission template) or `community` (the community mission), as <see cref="Db.Counted"/> collected them.</summary>
    internal static void CountedBy(Db con, long killId, Action run)
    {
        con.Counted = [];
        try
        {
            run();
            if (con.Counted.Count > 0)
                con.Exec("UPDATE kills SET context = json_set(context, '$.counted', json(?)) WHERE account_id = $a AND kill_id = ?", Py.Dumps(con.Counted, compact: true), killId);
        }
        finally
        {
            con.Counted = null;
        }
    }
}
