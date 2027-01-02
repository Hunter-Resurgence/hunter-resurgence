// Typed inserts for the rows a restored backup writes. Each takes the Db of one account (Store.Open(account)) and
// belongs inside that caller's transaction; nothing here reads a zip.
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

public static class PlayerRows
{
    /// <summary>The tables <see cref="ClearModel"/> empties.</summary>
    public static readonly string[] ModelTables = ["items", "purchases", "wallet", "skills", "profile", "statistics", "achievements", "trophies", "lodges", "extras", "loadouts", "missions", "mission_prefs", "challenges"];

    /// <summary>The shared tables that record what an account was given: `mission_rewards` (#1356), `event_prizes` (#962) and `present_prizes` (#1977) go with the items, wallet and trophies they gave, so a completion after the reset gives them once more.
    /// Except: a restore puts the items and trophies back (#1924), so it keeps `mission_rewards`, `event_prizes` (with its trophy) and the `present_prizes` rows of gifts given as items; and when the wallet is kept, `event_prizes` (its em$ are still in it) and the `present_prizes` rows that paid gm$ (a gift paid back as gm$ must not be paid twice).</summary>
    static readonly string[] GivenTables = ["mission_rewards", "event_prizes", "present_prizes"];

    /// <summary>The tables of the two lists above that a plain archive claim keeps (#2199): the missions, which the archive does not hold, and the records of what missions and present gifts gave here (the items still held are put back, so nothing is given or paid again). The other records of what was won or given here are in neither list and always stay.</summary>
    static readonly string[] ClaimKeeps = ["missions", "mission_prefs", "challenges", "mission_rewards", "present_prizes"];

    /// <summary>Delete the account's profile rows (<see cref="ModelTables"/>: items, wallet, skills, profile, statistics, achievements, trophies,
    /// lodges, extras, loadouts, missions, challenges, and what was recorded as given: <see cref="GivenTables"/>) before a restore writes them again. keepPrizes: the caller keeps the wallet (writes it again), so
    /// `event_prizes` stays (as it does in every restore): the em$ it paid are in that wallet, and a second `admin event-prizes --apply` must not pay them again (it gives back a missing trophy only); so do the `present_prizes` rows that paid gm$. Hunt history (events, expeditions, kills, harvests, photos,
    /// messages, pending) and restore_audit stay, and so do the days of daily missions completed here and the days counted for an event (the calendar and streak are made again).
    /// restore: a restore, not a reset to a new account, so the records of the items given here stay (<see cref="GivenTables"/>).
    /// claim (a plain archive claim): the <see cref="ClaimKeeps"/> and the daily missions' calendar and streak stay as they are.</summary>
    public static void ClearModel(Db con, bool keepPrizes = false, bool claim = false, bool restore = false)
    {
        foreach (var table in ModelTables.Concat(GivenTables).Except(claim ? ClaimKeeps : []))
        {
            if (keepPrizes && table == "event_prizes" || restore && (table is "mission_rewards" or "event_prizes" || keepPrizes && table == "present_prizes")) continue;
            con.Exec($"DELETE FROM {table} WHERE account_id = $a" + (table != "present_prizes" ? "" : restore ? " AND gm > 0" : keepPrizes ? " AND gm = 0" : ""));
        }
        if (!claim)
            con.Exec("UPDATE daily_missions SET body = json_object('days', json_extract(body, '$.days'), 'events', json_extract(body, '$.events'), 'hard_paid', json_extract(body, '$.hard_paid')) WHERE account_id = $a");
    }

    /// <summary>guid comes from the zip; the client sees it as is. metadata carries anything else the item row has.</summary>
    public static void AddItem(Db con, long guid, long itemId, long slot, object? units, JsonObject metadata) =>
        con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, ?, ?, ?, ?, ?)",
                 guid, itemId, slot, Py.Dumps(metadata), units);

    /// <summary>A restored or claimed copy is sold back at the catalogue's gm$ price (State.WebSell): its mark in `purchases` (Store.Purchases).</summary>
    public static void MarkRestored(Db con, long guid, long itemId) =>
        con.Exec("INSERT OR REPLACE INTO purchases (account_id, guid, item_id, currency, paid, ts, restored) VALUES ($a, ?, ?, 'gm', 0, ?, 1)", guid, itemId, (long)Py.Now());

    /// <summary>A copy bought here, or given back for a purchase made here (#1473), is sold back at the price paid, in the currency paid: its mark in `purchases` (Store.Purchases), as `State.Charge` writes it.</summary>
    public static void MarkBought(Db con, long guid, long itemId, string currency, long paid, long ts, long? payment = null) =>
        con.Exec("INSERT OR REPLACE INTO purchases (account_id, guid, item_id, currency, paid, ts, restored, payment) VALUES ($a, ?, ?, ?, ?, ?, 0, ?)", guid, itemId, currency, paid, ts, payment);

    /// <summary>Adds each start item (<paramref name="kit"/>: the rows a new account gets) the account does not own, as a new account gets it: in its slot unless
    /// that is taken, else in the backpack; returns how many. <paramref name="have"/> is the (item id, slot) of the items it owns and <paramref name="guid"/> the highest of their guids.
    /// The caller judges the equipped slots afterwards (<see cref="State.SettleEquipped"/>): a kit ammunition may sit under a weapon it does not fit.</summary>
    public static int AddMissingStart(Db con, JsonArray kit, IEnumerable<(long ItemId, long Slot)> have, long guid)
    {
        var (owned, slots) = (new HashSet<long>(), new HashSet<long>());
        foreach (var (itemId, slot) in have)
        {
            owned.Add(itemId);
            slots.Add(slot);
        }
        var added = 0;
        foreach (var k in kit)
        {
            var id = Py.L(k!["item_id"]);
            if (!owned.Add(id)) continue;
            var slot = Py.L(k["slot"]);
            if (slot > 1 && !slots.Add(slot)) slot = 0;
            AddItem(con, ++guid, id, slot, k["units"] is { } u ? Py.L(u) : null, []);
            added++;
        }
        return added;
    }

    public static void SetWallet(Db con, string currency, double amount) =>
        con.Exec("INSERT OR REPLACE INTO wallet (account_id, currency, amount) VALUES ($a, ?, ?)", currency, amount);

    /// <summary>kind: weapon (key: item id), tracking or spotting (key: species slot); xp as the skills table holds it.</summary>
    public static void SetSkill(Db con, string kind, long key, double xp) =>
        con.Exec("INSERT OR REPLACE INTO skills (account_id, kind, key, xp) VALUES ($a, ?, ?, ?)", kind, key, xp);

    public static void SetProfile(Db con, JsonNode profile) =>
        con.Exec("INSERT OR REPLACE INTO profile (account_id, body) VALUES ($a, ?)", Py.Dumps(profile));

    public static void SetStatistics(Db con, JsonObject userStats, double distance, double duration, long? bustThroughScore, long? laneBanditScore) =>
        con.Exec("INSERT OR REPLACE INTO statistics (account_id, user_stats, distance, duration, bust_through_score, lane_bandit_score)"
                 + " VALUES ($a, ?, ?, ?, ?, ?)", Py.Dumps(userStats), distance, duration, bustThroughScore, laneBanditScore);

    public static void AddAchievement(Db con, long id, long categoryId, long groupId, JsonNode? value, JsonObject triggers) =>
        con.Exec("INSERT OR REPLACE INTO achievements (account_id, id, category_id, group_id, value, triggers)"
                 + " VALUES ($a, ?, ?, ?, ?, ?)", id, categoryId, groupId, Py.Dumps(value), Py.Dumps(triggers));

    /// <summary>A reply row as sent; source: the endpoint it came from, id: its id (not unique: rows are kept as read).</summary>
    public static void AddTrophy(Db con, string source, string id, JsonNode? node) =>
        con.Exec("INSERT INTO trophies (account_id, source, id, node) VALUES ($a, ?, ?, ?)", source, id, Py.Dumps(node));

    public static void AddLodge(Db con, string source, string id, JsonNode? node)
    {
        State.ReadableTrophyIds(node);  // only an id the game can read, else an empty slot
        con.Exec("INSERT INTO lodges (account_id, source, id, node) VALUES ($a, ?, ?, ?)", source, id, Py.Dumps(node));
    }

    /// <summary>A saved reply with no typed home, keyed by its path in the zip.</summary>
    public static void SetExtra(Db con, string path, JsonNode? body) =>
        con.Exec("INSERT OR REPLACE INTO extras (account_id, path, body) VALUES ($a, ?, ?)", path, Py.Dumps(body));

    /// <summary>The same, only under a path the account has no extra for; false when it has one (it stays).</summary>
    public static bool AddExtra(Db con, string path, JsonNode? body) =>
        con.Exec("INSERT OR IGNORE INTO extras (account_id, path, body) VALUES ($a, ?, ?)", path, Py.Dumps(body)) > 0;

    /// <summary>The conversations a backup zip held (`Chat/conversations`), as saved; none without one.</summary>
    public static List<JsonNode?> RestoredConversations(Db con) =>
        con.Scalar("SELECT body FROM extras WHERE account_id = $a AND path = 'Chat_conversations.json'") is string s && JsonNode.Parse(s) is JsonArray a ? [.. a.Where(c => c is JsonObject)] : [];

    /// <summary>The saved reply of `Chat/conversation` for a partner's user id (`{total, messages}`), or null.</summary>
    public static JsonNode? RestoredThread(Db con, string userId) =>
        con.Scalar("SELECT body FROM extras WHERE account_id = $a AND path = ?", $"Chat_conversation__user_id={userId}.json") is string s ? JsonNode.Parse(s) : null;

    /// <summary>The hunts a backup zip held, as saved: every `Expedition/list` page (by offset) joined, newest first as saved, each hunt once.
    /// Only shown: they are never added to the statistics or the hunterscore, because the restored statistics already hold them.</summary>
    public static List<JsonNode?> RestoredHunts(Db con)
    {
        var seen = new HashSet<string>();
        return [.. con.Rows("SELECT path, body FROM extras WHERE account_id = $a AND path LIKE 'Expedition!_list%' ESCAPE '!'")
            .Select(r => (Offset: Regex.Match((string)r[0], @"__offset=(\d+)").Groups[1].Value, Body: (string)r[1]))
            .OrderBy(p => p.Offset.Length == 0 ? 0 : long.Parse(p.Offset))
            .SelectMany(p => JsonNode.Parse(p.Body)?["expeditions"] is JsonArray page ? (IEnumerable<JsonNode?>)page : [])
            .Where(e => e is not null && seen.Add(Py.Dumps(e["id"])))];
    }

    /// <summary>The saved `Public_user/expedition` reply of hunt `id`, else (null) of the newest one; null when none was saved.</summary>
    public static JsonNode? RestoredHunt(Db con, long? id)
    {
        var row = id is { } want
            ? con.Rows("SELECT body FROM extras WHERE account_id = $a AND path LIKE 'Public!_user!_expedition%!_!_expedition!_id=' || ? || '.json' ESCAPE '!' LIMIT 1", want.ToString()).FirstOrDefault()
            : con.Rows("SELECT body FROM extras WHERE account_id = $a AND path = (SELECT path FROM extras WHERE account_id = $a AND path GLOB 'Public_user_expedition*__expedition_id=[0-9]*.json' " +
                       "AND path NOT GLOB '*__expedition_id=*[^0-9]*.json' ORDER BY CAST(substr(path, instr(path, '__expedition_id=') + 16) AS INTEGER) DESC LIMIT 1)").FirstOrDefault();
        return row is null ? null : JsonNode.Parse((string)row[0]);
    }

    /// <summary>The kill `killId` as a saved hunt (`Public_user/expedition`) lists it; null when no saved hunt has it.</summary>
    public static JsonObject? RestoredKill(Db con, long killId) =>
        con.Rows("SELECT body FROM extras WHERE account_id = $a AND path LIKE 'Public!_user!_expedition%' ESCAPE '!'")
            .Select(r => (JsonNode.Parse((string)r[0]) as JsonObject)?["kills"] as JsonArray).OfType<JsonArray>().SelectMany(k => k).OfType<JsonObject>()
            .FirstOrDefault(k => Py.IsNum(k["id"]) && Py.L(k["id"]) == killId);

    /// <summary>Which of the kills `ids` a saved hunt (`Public_user/expedition`) lists: read in SQLite (`json_each`), none of the bodies is parsed or held here.</summary>
    public static HashSet<long> RestoredKillIds(Db con, IEnumerable<long> ids)
    {
        var wanted = ids.ToList();
        // what <see cref="RestoredKill"/> accepts: `kills` an array, an entry an object, its `id` a number (a string id, or an entry that is no object, is not a kill); CASE does not evaluate the branch it does not take
        return wanted.Count == 0 ? [] : con.Rows("SELECT DISTINCT kid FROM (SELECT CASE WHEN k.type = 'object' AND json_type(k.value, '$.id') IN ('integer', 'real') THEN CAST(json_extract(k.value, '$.id') AS INTEGER) END AS kid"
                                                 + " FROM extras e, json_each(e.body, '$.kills') k WHERE e.account_id = $a AND e.path LIKE 'Public!_user!_expedition%' ESCAPE '!' AND json_valid(e.body) AND json_type(e.body, '$.kills') = 'array')"
                                                 + $" WHERE kid IN ({string.Join(',', wanted)})").Select(r => (long)r[0]).ToHashSet();
    }

    /// <summary>The saved hunt (`Public_user/expedition`, with its `expedition.id`) that lists the shed antler `antlerId` as an `antler_collectables` entry; null when no saved hunt has it.</summary>
    public static JsonObject? RestoredAntlerHunt(Db con, long antlerId) =>
        con.Rows("SELECT body FROM extras WHERE account_id = $a AND path LIKE 'Public!_user!_expedition%' ESCAPE '!'")
            .Select(r => JsonNode.Parse((string)r[0]) as JsonObject)
            .FirstOrDefault(h => h?["antler_collectables"] is JsonArray a && Py.IsNum(h["expedition"]?["id"]) && a.OfType<JsonObject>().Any(x => Py.IsNum(x["id"]) && Py.L(x["id"]) == antlerId));

    /// <summary>One row per restore of a zip (its SHA-256, hex), kept when the profile rows are replaced.</summary>
    public static void AddAudit(Db con, string zipSha256, string mode, string report) =>
        con.Exec("INSERT INTO restore_audit (account_id, ts, zip_sha256, mode, report) VALUES ($a, ?, ?, ?, ?)",
                 Store.Now(), zipSha256, mode, report);
}
