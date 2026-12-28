// The range session (#2574, docs/server.md#range-session): a start beside a lodge's shooting range with every weapon, scope and ammunition of the store lent. The game gets it as an ordinary hunt's
// connect (`mode` 0), so it reports everything a hunt reports; nothing of it is kept. The session is a mark on the game's launch (Store.SetRangeSession) that lasts as long as the launch: only a new
// start from the launcher leads out of the range. What a request of one gets is decided in one place, before any handler (GameApi.RangeGate), a start of a hunt from that game included. The connect
// below only reads.
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    const long ScopeCategory = 2;
    // the lent items' numbers: above every number an account has and below 2^31, as the game reads them as 32-bit numbers. A move of one touches nothing: MoveMultiple2 ignores a number the account has not
    const long LentGuid = 2_000_000_000;
    static readonly long[] DefaultClothing = [188, 39, 59];
    // one stack per ammunition, far more than a visit shoots: off the mat a shot uses a round, and a shot from an emptied slot closes the game. The inventory page's weight counts a stack once
    const long RangeRounds = 999;

    /// <summary>settings.json `range_session`.</summary>
    public bool RangeSession { get; set; }

    /// <summary>Whether a range session can be started: switched on, on a community server, with a range in the facts file.</summary>
    public bool RangeOffered => RangeSession && Online && facts.Range is not null;

    /// <summary>Whether a hunt of the account runs (its game is still heard from, or its start is recent) or it hosts a multiplayer game: a range session is not started then. Reads only.</summary>
    public bool HuntRunning(long account)
    {
        if (games.Hosts(Clock(), account)) return true;
        using var con = Con(account);
        return con.Scalar("SELECT 1 FROM expeditions WHERE account_id = $a AND end_ts IS NULL AND (last_seen >= ? OR last_seen IS NULL AND start_ts >= ?)",
                          SilenceCut(Clock(), HEARTBEAT_TIMEOUT), SilenceCut(Clock(), NoHeartbeatTimeout)) is not null;
    }

    /// <summary>POST /auth/launch with `range`: the session's launch is a range session. No hunt is opened or closed.</summary>
    public void NoteRange(long account, string session) => Store.SetRangeSession(session);

    bool Lent(long itemId) => items.GetValueOrDefault(itemId) is { } item && Py.IsNum(item["cat"]) && Py.L(item["cat"]) is WeaponCategory or ScopeCategory or AmmoCategory;

    /// <summary>The connect of a range session: the connect sample with the range's start, a lent inventory and no animal. Writes nothing: no hunt, no queued update taken or added, no price note.</summary>
    byte[] RangeConnectReply(long account)
    {
        var range = facts.Range!;
        var location = Py.L(range["location"]);
        var reply = (JsonObject)connect.DeepClone();
        if (reserveData.TryGetValue((int)(location / 100) + 1, out var data))
            foreach (var (k, v) in data)
                reply[k] = C(v);

        var lent = new JsonArray();
        void Lend(long itemId, JsonNode? slot, JsonNode? units) =>
            lent.Add((JsonNode)new JsonObject { ["item_id"] = itemId, ["slot"] = slot, ["guid"] = Py.Str(LentGuid + lent.Count), ["metadata"] = new JsonObject(), ["units"] = units });
        var sample = (JsonObject)connect["inventory"]!;
        // worn from the start: what the connect sample's start kit wears that is not lent below (clothes, binoculars); the game's inventory page fails without clothing of the player's own
        foreach (var row in Arr(sample["items"]).OfType<JsonObject>())
            if (Py.L(row["slot"]) != 0 && !Lent(Py.L(row["item_id"])))
                Lend(Py.L(row["item_id"]), C(row["slot"]), C(row["units"]));
        // the inventory page fills an empty body, legs or feet slot with these when it saves, and cannot save without them (after "Clear equipment")
        foreach (var id in DefaultClothing)
            if (items.ContainsKey(id) && !lent.Any(r => Py.L(r!["item_id"]) == id))
                Lend(id, 0, null);
        // and in the lodge's storage, everything the store sells of the three kinds, owned or not
        foreach (var (id, item) in items.Where(i => Lent(i.Key) && (StoreSells(i.Value, "price") || StoreSells(i.Value, "silver_price"))).OrderBy(i => i.Key))
            Lend(id, 0, Py.L(item["cat"]) == AmmoCategory ? RangeRounds : null);

        var inventory = (JsonObject)sample.DeepClone();
        inventory["infos"] = new JsonArray(lent.Select(r => Py.L(r!["item_id"])).Distinct().Select(ItemInfo).Where(i => i is not null).Select(i => C(i)).ToArray());
        inventory["items"] = lent;
        // no unlimited ammunition: with it the inventory page asks the server to copy a stack and waits for the new number
        var services = inventory["active_services"] as JsonObject ?? [];
        services["UNLIMITED_AMMO"] = 0;
        inventory["active_services"] = services;

        var expedition = (JsonObject)connect["expedition"]!.DeepClone();
        expedition["expedition_id"] = 0;  // as a tutorial: the game uses it for its telemetry only
        expedition["mode"] = 0;
        expedition["lodge"] = location;
        foreach (var key in (string[])["x", "y", "z"])
            expedition[key] = C(range[key]);
        (expedition["start_time"], expedition["weather"], expedition["end_time"], expedition["disruptive"]) = (720, 0.1, 0, 0);

        PlayerReply(reply, account, inventory, expedition);
        DropAddonRows(reply, []);
        TrimAddonSkills(reply["skills"], []);
        // 2 (not available) empties a species' population; a species past the list's end is one as well
        reply["spawn_licenses"] = new JsonArray([.. (reply["spawn_licenses"] as JsonArray ?? []).Select(_ => (JsonNode?)2)]);
        // the game works out unlocks by itself, from these definitions and the statistics, and announces them: with none here, one an earlier hunt left waits for the next real hunt
        reply["achievements"] = new JsonArray();
        reply["spawn"] = new JsonArray();  // no placed or named animal
        reply["ingame_store"] = new JsonArray();  // nothing is sold: a purchase would not be kept (GameApi.RangeGate)
        return Py.DumpBytes(reply, utf8: true);
    }
}
